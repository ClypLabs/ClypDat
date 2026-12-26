using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using ClypDat.Capture.Abstractions;
using ClypDat.App.Controls;
using ClypDat.App.Converters;
using ClypDat.App.Services;
using ClypDat.App.ViewModels;
using ClypDat.Core.Settings;
using LibVLCSharp.Shared;

namespace ClypDat.App.Views;

public sealed partial class MainWindow : Window
{
    private static readonly Thickness OffscreenPark = new(-100000, 0, 100000, 0);
    private readonly DispatcherTimer _playbackTimer;
    private readonly DispatcherTimer _gameDetectionTimer;
    private readonly ForegroundGameDetector _gameDetector = new();
    private Cs2GsiListener? _cs2GsiListener;
    private DotaGsiListener? _dotaGsiListener;
    private LeagueAutoClipListener? _leagueAutoClipListener;
    // Detector games have no round or match structure to finalize against the way
    // the GSI listeners do, so their escalation window lives here instead.
    private readonly Dictionary<string, AutoClipEscalationBuffer> _autoClipEscalation = new(StringComparer.OrdinalIgnoreCase);
    // GSI listeners run off the UI thread. Never let their settings callback
    // reach ViewModel/Avalonia objects; immutable snapshots cross that boundary.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AutoClipGameSettings> _autoClipSettingsSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private PlaybackSession? _playback;
    private readonly PlaybackSessionOwner _playbackSessionOwner = new();
    private readonly TaskCompletionSource _openedForPlayback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _playbackStartCts;
    // Held from the moment a clip open starts until its picture AND sound are up, so
    // background library work parks instead of competing for the UI thread and for
    // ffmpeg. See EditorForegroundWork.
    private IDisposable? _editorForegroundScope;
    private CancellationTokenSource? _editorSeekCts;
    // Target and resume intent of the seek _editorSeekCts belongs to, so a
    // repeated request for the same frame joins it instead of cancelling and
    // restarting it - clicking the same spot twice used to throw away a seek
    // that was about to land.
    private TimeSpan _editorSeekTarget;
    private bool _editorSeekTargetResume;
    private TimelineDragMode _timelineDragMode = TimelineDragMode.None;
    // Distance between where the pointer went down and the trim boundary it
    // grabbed. The handle's grab area is far wider than the line drawn in it,
    // so without carrying this offset through the drag, pressing anywhere but
    // dead-centre would snap the boundary to the pointer - moving the trim by
    // up to half the grab area before the drag even started, which is exactly
    // the precision the wider target is meant to provide.
    private double _trimDragGrabOffsetMs;
    private bool _endedAtTrimBoundary;
    // Press-drag-release state for the playbar seek rails (see
    // FullscreenProgressBar_OnPointerPressed). Only one rail is ever on
    // screen at a time - the fullscreen bar and the hover bar are mutually
    // exclusive - so a single flag covers both.
    private readonly SeekRailScrub _seekRailScrub = new();
    private bool _seekRailScrubActive => _seekRailScrub.Active;
    // Armed whenever a play session starts at/before TrimEnd, so playback
    // naturally running into it still auto-stops there (trim preview);
    // disarmed when the session instead started already past TrimEnd (user
    // explicitly seeked past it), so it can keep playing freely from there
    // instead of getting immediately stopped on the very next tick. Set once
    // per play session in StartPlayheadClock, the single place a play session
    // actually begins at a given base time.
    private bool _trimEndGuardArmed = true;
    // A play session starting this close to TrimEnd counts as starting AT the
    // boundary, not past it. Dragging the trim-end handle parks the playhead
    // exactly on the new TrimEnd (UpdateTimelineFromPointer), which used to
    // read as "started past it" and disarm the guard for the rest of the
    // session - so right after moving TrimEnd, playback sailed straight
    // through it to the end of the clip. A seek meant as "preview the footage
    // after the trim point" lands well clear of this.
    private static readonly TimeSpan TrimBoundaryTolerance = TimeSpan.FromMilliseconds(80);
    // How close to the end of the media the editor will park or seek. A seek
    // to the last instant makes libvlc report end-of-media and tear down its
    // video output, which showed as a black flash. An untrimmed clip's TrimEnd
    // is exactly that instant, so every park at the end used to land on it.
    private static readonly TimeSpan MediaEndMargin = TimeSpan.FromMilliseconds(150);

    private TimeSpan ParkableTime(TimeSpan time)
    {
        var duration = ViewModel?.Duration ?? TimeSpan.Zero;
        if (duration <= MediaEndMargin) return time;
        var limit = duration - MediaEndMargin;
        return time > limit ? limit : time;
    }
    // Where the playhead stopped on the last pause, while libvlc still agrees.
    // LibVLC 3 publishes its time on a ~250ms grid (a play from 44.102s paused
    // 245ms later reported 44.601s; one from 40.352s paused 184ms later still
    // reported 40.352s), so snapping to it on pause threw the playhead up to a
    // quarter second back or forward. The smooth position is held instead, and
    // resume continues from libvlc's own position so no seek is needed.
    private TimeSpan? _pauseHoldPosition;
    private static readonly TimeSpan PauseHoldTolerance = TimeSpan.FromMilliseconds(300);
    private bool _timelineWasPlayingBeforeDrag;
    private long _timelineGestureGeneration;
    private TimelineGesture? _timelineGesture;
    private const double TimelineMinimumZoom = 1;
    // A flat 8x ceiling is a ceiling on the clip's length, not on the zoom: it
    // means 7.5s across the viewport for a minute-long clip and five and a half
    // MINUTES for a 44-minute session, where a frame is what you are trying to
    // land on. The cap is what it takes to bring TimelineMinimumVisibleSeconds
    // into the viewport instead, with the old 8x kept as the floor so short
    // clips do not lose zoom they already had.
    private const double TimelineMinimumZoomCeiling = 8;
    private const double TimelineMaximumZoomCeiling = 512;
    private const double TimelineMaximumContentWidth = 24000;
    private const double TimelineMinimumVisibleSeconds = 1.5;
    private const double TimelineZoomStep = 1.25;
    // A wheel notch is 120 units, and a free-spinning or high-resolution wheel
    // sends fractions of one - Avalonia hands those over as a fractional
    // Delta.Y. Treating every event as a whole step, which is what a bare
    // multiply by the step does, turned one flick of such a wheel into five or
    // six steps in a single frame: the timeline went from fully out to 3x
    // between two rendered frames. The step is raised to the delta instead, so
    // a notch is still exactly one step and a fraction of a notch is a
    // fraction of one, and a single event is capped at one step either way so
    // one coarse event cannot leap the whole range.
    private const double TimelineMaximumZoomEventSteps = 1;
    private double _timelineZoom = TimelineMinimumZoom;
    // Set whenever the user zooms or scrolls the timeline themselves. The
    // playhead auto-follow below yanks the viewport back to the playhead on
    // every chrome update, which during playback is every frame - so a zoom
    // anchored on the pointer was dragged off it before the user let go of the
    // wheel. Their scroll wins for a moment, then follow resumes.
    private long _timelineViewportHeldUntilTicks;
    private static readonly long TimelineViewportHold = TimeSpan.FromSeconds(2).Ticks;
    private readonly Stopwatch _playheadClock = new();
    private TimeSpan _playheadBaseTime = TimeSpan.Zero;
    // Live-previews the actual video frame while dragging the playhead instead
    // of only updating the marker and seeking once on release - throttled since
    // PointerMoved can fire far faster than a LibVLC seek+settle round-trip can
    // keep up with; ApplyTimelineSeekAsync/PlaybackSession.SeekAsync already
    // cancel/supersede a still-in-flight seek when a newer one arrives, so a
    // throttle here just caps how often that cancel-and-restart happens rather
    // than needing any new synchronization of its own.
    // VLC reloads a logo image synchronously inside its video filter. Keep crop
    // input live, but never turn a slider's pointer-move flood into a matching
    // flood of full-resolution PNG encodes and filter reloads.
    private readonly DispatcherTimer _cropPreviewTimer;
    private readonly Stopwatch _cropPreviewThrottle = new();
    private CropPreviewRequest? _pendingCropPreview;
    private bool _cropPreviewRenderInFlight;
    private int _cropPreviewGeneration;
    private static readonly TimeSpan CropPreviewMinimumInterval = TimeSpan.FromMilliseconds(100);
    // True only while a settling (non-preview) seek is awaiting confirmation -
    // see ApplyTimelineSeekAsync and SyncPlaybackPosition.
    private bool _editorSeekInFlight;
    // A replacement seek can arrive after LibVLC has temporarily reported the
    // previous seek as paused. Keep user playback intent independent from that
    // transient transport state so quick timeline clicks still resume.
    private bool _editorSeekResumeIntent;
    private readonly DispatcherTimer _keyboardSeekSettleTimer;
    private bool _keyboardSeekActive;
    private bool _keyboardSeekWasPlaying;
    // Now that scrubbing goes through PlaybackSession.SeekPreview - no lock, no
    // confirmation wait, no audio work - there is no longer a slow round-trip
    // for this to pace around, so it can do its actual job of capping the
    // update rate at roughly one per displayed frame. It was 120ms, then 60ms,
    // both chosen to sit above a seek cost that no longer exists.
    private IReplayBuffer? _replayBuffer;
    private bool _workerCrashMessageShown;
    private ReplayBufferConfig? _replayConfigSnapshot;
    private ReplayBufferConfig? _activeReplayConfigSnapshot;
    // Burned or editable overlay layers: last sent to the worker, and the
    // mode the running replay session was started with.
    private string? _sentOverlayRecordingMode, _activeOverlayRecordingMode;
    private readonly HashSet<string> _capturedHotkeyKeys = new(StringComparer.OrdinalIgnoreCase);
    private CustomGameTabViewModel? _hotkeyCaptureCustomGame;
    private bool _hotkeyCaptureFullSession;
    // Set only while capture was started from a control living in a popup
    // (the Replay Buffer flyout), so its handlers can be detached again.
    private TopLevel? _hotkeyCaptureTopLevel;
    private DispatcherTimer? _hotkeyCaptureTimeout;
    private bool _replayTransitioning;
    private DispatcherTimer? _replayRestartDebounceTimer;
    // The detector runs continuously while a game is active. Remembering the
    // target already queued for restart stops identical polls from extending
    // the debounce forever and leaving the UI on "Switching capture...".
    private string _pendingReplayTargetIdentity = string.Empty;
    private bool _startNewGameSessionAfterReplayRestart;
    // Capture backends bind to either a monitor or one concrete game window.
    // Keep the target that started the current buffer so detector ticks only
    // restart when that identity really changes.
    private string _activeReplayTargetIdentity = string.Empty;
    // Per game: only one detector runs at a time, but the identity has to be
    // keyed by game or switching titles would look like "no change".
    private readonly Dictionary<string, string> _detectorPolicyIdentity = new(StringComparer.OrdinalIgnoreCase);
    private readonly EncoderTuningService _encoderTuning = new();
    private readonly SemaphoreSlim _clipSaveLock = new(1, 1);
    private bool _updateDialogOpen;
    private AppUpdateInfo? _availableUpdate;
    private NightlyDialog? _nightlyDialog;
    private DateTime _nightlyCheckedUtc = DateTime.MinValue;
    // Switching to Nightly restarts into the first build at once; later
    // builds wait for the user.
    private bool _nightlyInstallWhenDone;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly ClipHoverPreviewController _clipHoverPreview = new();
    // The card preview is an FFmpeg stream and cannot transfer its decoder to
    // LibVLC. This owns the one real editor player warmed by a hovered card;
    // the click path claims it instead of constructing/loading it again.
    private EditorHoverWarmup? _editorHoverWarmup;
    private EditorHoverWarmup? _claimedEditorHoverWarmup;
    private EditorHoverWarmup? _adoptingEditorHoverWarmup;
    private Task? _editorHoverStopTask;
    private static readonly TimeSpan EditorHoverWarmupMaximumDecode = TimeSpan.FromSeconds(2);
    // 530 of 1274 logged warm-ups started under 75ms after the previous one:
    // the pointer crossing tiles. Each paid a libvlc open plus a 125-330ms
    // stop the next tile then waited behind. A click ends the wait at once.
    private static readonly TimeSpan EditorHoverWarmupSweepDelay = TimeSpan.FromMilliseconds(75);
    // Loading poster (EditorLoadingOverlay in MainWindow.axaml): the clip's
    // thumbnail shows the moment it is clicked, and only an open still going
    // after this long dims it and adds the spinner - a warm or fast open goes
    // straight from poster to moving video without a spinner flash.
    private static readonly TimeSpan EditorLoadingIndicatorDelay = TimeSpan.FromMilliseconds(150);
    // Past every per-stage timeout (5s first picture, 1s/3s audio budget, 1.5s
    // roll). An open still loading by now is stuck somewhere none of those
    // cover - a LoadVideoAsync wedged behind the previous clip's stop, say -
    // and would otherwise spin forever.
    private static readonly TimeSpan EditorOpenStallTimeout = TimeSpan.FromSeconds(15);
    private readonly DispatcherTimer _editorLoadingIndicatorTimer;
    private bool _editorLoadingIndicatorDue;
    private string? _editorLoadError;
    private string? _editorLoadErrorDetail;
    private ClypDatLoader? _editorLoadingSpinner;
    // Closing the window (the X button) hides to the tray instead of quitting,
    // so the replay buffer/Full Session keeps recording - matches the tray
    // icon's own "Open"/"Quit" menu, which otherwise had no way to actually be
    // reached since the X button always fully exited first. Only the tray's
    // own Quit item sets this true before closing for real.
    public bool AllowRealClose { get; set; }
    // Top-level dialogs need their own native window to cover VLC's video
    // surface. While one is up, editor-owned overlays must stay down rather
    // than polling/repositioning themselves back above the dialog.
    private readonly EditorSurfaceCovers _editorSurfaceCovers = new();
    // A cover left behind by a window that went away without releasing it is
    // reclaimed after this long, so a missed release costs seconds, not the
    // rest of the session.
    private static readonly TimeSpan EditorSurfaceOrphanedCoverAge = TimeSpan.FromSeconds(5);
    private IDisposable? _newClipsEditorSurfaceCover;
    private Window? _editorHoverControlsWindow;
    private DispatcherTimer? _hoverControlsHideTimer;
    // Grace between the pointer leaving the video (and the bar) and the bar
    // going away. Short enough to still read as "leaves as soon as you do",
    // long enough to absorb a single stray poll tick. Zero was a mistake: the
    // poll runs at frame rate, and one tick that momentarily read as outside
    // started the slide-down under the pointer, so a click landed on a
    // control that had just moved and the bar looked like it flashed.
    private static readonly TimeSpan HoverControlsGrace = TimeSpan.FromMilliseconds(80);
    private DateTime _hoverControlsActiveUntilUtc = DateTime.MinValue;
    // While the window is being resized the bar is taken down entirely and
    // held down until this long after the last SizeChanged - long enough that
    // a continuous drag never lets it back up mid-resize, short enough not to
    // feel like a lag once the drag ends.
    private static readonly TimeSpan HoverControlsResizeSettle = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan LibraryResizeAnchorSettle = TimeSpan.FromMilliseconds(120);
    private const double LibraryScrollOffsetTolerance = 0.01;
    private DateTime _hoverControlsSuppressedUntilUtc = DateTime.MinValue;
    // The hover bar moves inside a fixed window, clipped at the video's lower
    // edge so it slips behind the timeline. On Server, native per-pixel
    // compositing keeps empty area transparent; see ServerPerPixelOverlay.
    private const double HoverControlsTopInset = 8;
    private const double HoverControlsRailInset = 6; // (16-DIP seek strip - 4-DIP rail) / 2.
    private const double HoverControlsSlideDistance = 62;
    private static readonly TimeSpan HoverControlsSlideDuration = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FullscreenControlsSlideDuration = TimeSpan.FromMilliseconds(220);
    // Fullscreen uses a fraction so a changing panel height or display scale
    // cannot leave an in-flight animation short of the screen edge.
    private double HoverControlsHiddenOffset => _hoverControlsFullscreen ? 1 : HoverControlsSlideDistance;
    private TimeSpan HoverControlsAnimationDuration => _hoverControlsFullscreen ? FullscreenControlsSlideDuration : HoverControlsSlideDuration;
    private static readonly TimeSpan HoverControlsAnimationStallGrace = TimeSpan.FromMilliseconds(250);
    private DateTime _hoverControlsAnimationStartedUtc;
    private TranslateTransform? _hoverControlsTranslate;
    private ServerPerPixelOverlay? _hoverControlsPerPixelOverlay;
    private Border? _hoverControlsBackdrop;
    private bool _hoverControlsVisibleFallback;
    private double _hoverControlsAnimationStartOffset;
    private double _hoverControlsAnimationTargetOffset;
    private double _hoverControlsOffset = HoverControlsSlideDistance;
    private Action? _hoverControlsAnimationComplete;
    private int _hoverControlsAnimationId;
    private bool _hoverControlsAnimationRunning;
    private bool _hoverControlsSlidingOut;
    private LibraryViewportAnchor? _libraryResizeAnchor;
    private DispatcherTimer? _libraryResizeAnchorSettleTimer;
    private int _libraryResizeAnchorGeneration;
    private double? _libraryResizeExpectedOffsetY;
    // Separate from the drag-resize anchor above: captured right before
    // opening a clip into the editor (OpenClipCardAsync), and restored on
    // the way back if the window was resized while away.
    // CaptureLibraryResizeAnchor bails out whenever Library isn't visible,
    // so a resize taken entirely inside the editor previously left
    // LibraryScrollViewer's Offset.Y pointing at pixels from the OLD
    // cards-per-row layout once Library became visible (and re-measured
    // with the new width) again.
    private LibraryViewportAnchor? _libraryReturnAnchor;
    private bool _libraryReturnAnchorDirty;
    private bool _libraryResizeAnchorRestorePending;
    private LibraryViewportAnchor? _libraryReturnAnchorRestore;
    private readonly Stopwatch _libraryReturnClock = new();
    private string? _libraryReturnSource;
    private int _libraryReturnTimingGeneration;
    private bool _libraryReturnFramePending;
    // Win32 can present a newly-created client area before Avalonia's first
    // compositor frame. DWM cloaks that first native frame until two Avalonia
    // frame callbacks have passed, leaving a dark rendered surface to reveal.
    private bool _awaitingFirstDarkFrame = true;
    private bool _startupWindowCloaked;
    private bool _startupLoaderActive;
    private bool _startupInitialized;
    private bool _startupDialogsStarted;
    private const double ScrollToTopButtonThreshold = 320;
    private static readonly TimeSpan ScrollToTopDuration = TimeSpan.FromMilliseconds(380);
    private static readonly TimeSpan LibraryMotionSettle = TimeSpan.FromMilliseconds(120);
    private readonly LibraryRowRealization _libraryRowRealization = new();
    private readonly HashSet<ClipCardViewModel> _activeLibraryClips = [];
    private readonly LibraryMotionGate _libraryMotionGate = new();
    private DispatcherTimer? _libraryMotionSettleTimer;
    private bool _libraryResizeActive;
    private bool _libraryLayoutUpdateQueued;
    private Control? _hoveredLibraryCard;
    private ClipCardViewModel? _hoveredLibraryClip;
    public MainWindow()
    {
        Background = Brushes.Black;
        InitializeComponent();
        InitializeSpotifyPreview();
        InitializeTimedEffects();
        // A hard-killed export leaves its half-written overlay tracks behind,
        // and a camera track is far larger than a Spotify card.
        Task.Run(ClipOverlayBurn.SweepWorkFiles);
        UpdateEditorSurfaceVisibility();
        _startupWindowCloaked = StartupWindowPresentation.TryCloak(this);
        if (!_startupWindowCloaked) Opacity = 0;
        EditorVideoView.VideoClicked += EditorVideoView_OnVideoClicked;
        TimelineMarkers.MarkerActivated += TimelineMarker_OnActivated;
        // The popup's buttons live inside NewClipsPanel now, so their handlers
        // are subscribed here instead of through Click= in this window's XAML.
        NewClipsPanelHost.CloseRequested += NewClipsCloseButton_OnClick;
        NewClipsPanelHost.DeleteRequested += NewClipsDeleteButton_OnClick;
        NewClipsPanelHost.ViewAllRequested += NewClipsViewAllButton_OnClick;
        // ApplySavedWindowBounds can restore straight into Maximized, which
        // won't raise an OffScreenMargin change of its own.
        RootLayout.Margin = OffScreenMargin;
        UpdateViewNavButtons();
        LibraryScrollViewer.ScrollChanged += LibraryScrollViewer_OnScrollChanged;
        LibraryScrollViewer.AddHandler(PointerWheelChangedEvent, LibraryScrollViewer_OnMotionWheel, RoutingStrategies.Tunnel, true);
        LibraryScrollViewer.SizeChanged += (_, _) => QueueLibraryLayoutUpdate();
        LibraryItemsControl.ContainerPrepared += LibraryItemsControl_OnContainerPrepared;
        LibraryItemsControl.ContainerClearing += LibraryItemsControl_OnContainerClearing;
        TimelineScrollViewer.AddHandler(PointerWheelChangedEvent, TimelineScrollViewer_OnPointerWheelChanged, RoutingStrategies.Tunnel, true);
        QueueLibraryLayoutUpdate();
        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        // Guarded like the hover-bar poll timer below (see SetupEditorHoverControls) -
        // an unguarded throw here kills this tick subscription for the rest of
        // the session, and everything this timer drives vanishes with it.
        _playbackTimer.Tick += (_, _) =>
        {
            try
            {
                SyncPlaybackPosition();
            }
            catch (Exception error)
            {
                AppLog.Error("Playback position sync failed (recovered)", error);
            }
        };
        _cropPreviewTimer = new DispatcherTimer { Interval = CropPreviewMinimumInterval };
        _cropPreviewTimer.Tick += (_, _) =>
        {
            _cropPreviewTimer.Stop();
            StartPendingCropPreview();
        };
        // Restarted on every arrow-key seek, so it only fires once the key has
        // actually stopped repeating - see ApplyKeyboardSeek. 220ms sits above
        // Windows' fastest key-repeat interval (~30ms) with margin, and is
        // short enough that a single tap still settles immediately enough to
        // feel like one action.
        _keyboardSeekSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _keyboardSeekSettleTimer.Tick += (_, _) => KeyboardSeekSettle();
        _editorLoadingIndicatorTimer = new DispatcherTimer { Interval = EditorLoadingIndicatorDelay };
        _editorLoadingIndicatorTimer.Tick += (_, _) =>
        {
            _editorLoadingIndicatorTimer.Stop();
            _editorLoadingIndicatorDue = true;
            if (ViewModel?.IsEditorVideoLoading == true) AppLog.Debug($"Editor loading indicator shown: {Path.GetFileName(ViewModel.SelectedVideoPath)}.");
            SyncEditorLoadingOverlay();
        };
        _gameDetectionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _gameDetectionTimer.Tick += (_, _) => UpdateDetectedGame();
        // 5 minutes, not the 4 hours this used to be: ClypDat is usually left
        // running for a whole session, so a 4-hour cadence meant a release
        // could sit unnoticed for most of a day. Cheap now that the releases
        // requests are conditional (see AppUpdateService's ETag cache) - an
        // unchanged check is a header-only 304 instead of a 10KB payload, and
        // skips the deserialize entirely. Those 304s still count against
        // GitHub's 60/hour unauthenticated limit (measured - the docs imply
        // otherwise), so it's the interval that keeps this in budget: 12/hour
        // leaves plenty of headroom.
        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _updateCheckTimer.Tick += async (_, _) => await CheckForUpdatesAsync();
        NightlyBuild.Changed += report => Dispatcher.UIThread.Post(() => OnNightlyChanged(report));
        NightlyHeaderButton.CheckRequested += () => _ = CheckNightlyFromHeaderAsync();
        NightlyHeaderButton.ShowRequested += ShowNightlyDialog;
        NightlyHeaderButton.RestartRequested += () => _ = RestartIntoNightlyAsync();
        Activated += (_, _) => StartStartupDialogsAfterUserActivation();
        Opened += (_, _) =>
        {
            _openedForPlayback.TrySetResult();
            RevealAfterFirstDarkFrame();
            ShowPendingNewClipsDialog();
            if (_startupInitialized) return;
            _startupInitialized = true;
            UpdateEditorSurfaceVisibility();
            // Only known once there is a visual root - thumbnails decode to
            // card pixels, not card DIPs.
            ViewModel?.SetCardRenderScaling(RenderScaling);
            UpdateRealizedLibraryClips();
            ClearLibraryResizeAnchor();
            LibraryScrollViewer.Offset = default;
            InitializeReplayServices();
            UpdateDetectedGame();
            _gameDetectionTimer.Start();
            _updateCheckTimer.Start();
            StartNoticeBoardTimer();
            _ = EnsureLibraryFolderAsync();
            if (ViewModel is not null && ViewModel.Settings.GameDiscoveryFolders.Count > 0) _ = ViewModel.ScanGameFoldersAsync();
            // Four independent HTTPS calls used to fire in the same instant here.
            // At logon the network stack is often not up yet, so each one can
            // sit in its own DNS/TLS timeout concurrently - staggering them
            // costs nothing (none of this gates the UI) and avoids piling that
            // wait onto the exact moment everything else is also starting up.
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => RefreshRemoteGameIconsAsync(), TaskScheduler.Default);
            _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => RefreshRemoteGameCatalogAsync(), TaskScheduler.Default);
            // Sends any saves counted while offline or on a previous run.
            _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => ClipStatsReporter.FlushAsync(), TaskScheduler.Default);
            if (ViewModel is not null)
            {
                _gameDetector.ApplyCustomGameNames(ViewModel.Settings.GameCaptureOverrides);
                _gameDetector.ApplyUserIgnoredExecutables(ViewModel.Settings.IgnoredGameExecutables);
                ViewModel.GameCatalogChanged += (_, _) =>
                {
                    _gameDetector.ApplyCustomGameNames(ViewModel.Settings.GameCaptureOverrides);
                    _gameDetector.ApplyUserIgnoredExecutables(ViewModel.Settings.IgnoredGameExecutables);
                };
                ViewModel.ClipAdded += ViewModel_OnClipAdded;
                ViewModel.CustomGameSettingChanged += ViewModel_CustomGameSettingChanged;
                ViewModel.OverlayPreviewRequested += (_, _) =>
                {
                    // Always a fresh monitor decision: a preview exists to
                    // answer "where would it show NOW", so it must never inherit
                    // the session a save left behind seconds ago.
                    ShowClipNotification("preview", "Clip Saved", playSound: true);
                };
                // Redraws the editor's Spotify line when the placement dialog
                // changes it, so the choice is visible against the clip that is
                // already open behind the dialog.
                ViewModel.SpotifyOverlayPreviewChanged += (_, _) =>
                {
                    _spotifyPreviewDirty = true;
                    Dispatcher.UIThread.Post(UpdateSpotifyPreview);
                };
                ViewModel.RecordingOverlayPreviewRequested += (_, _) =>
                    ShowGameDetectedNotification(ViewModel.ActiveGameDetection.IsDetected
                        ? ViewModel.ActiveGameDetection.DisplayName : "Your game", preview: true);
                ViewModel.RecordingSettingsSaved += ApplySavedRecordingSettings;
                InitializeOscControls();
                ViewModel.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.IsOnboardingVisible) && ViewModel.IsOnboardingVisible)
                        Dispatcher.UIThread.Post(() => this.FindControl<Button>("OnboardingNextButton")?.Focus());
                    if (e.PropertyName == nameof(MainWindowViewModel.ActiveGameDetection)) _ = UpdateVideoOverlaySettingsAsync();
                    if (AffectsRecordingStatusOverlay(e.PropertyName)) UpdateRecordingStatusOverlay();
                    if (e.PropertyName == nameof(MainWindowViewModel.IsEditorVideoLoading)) RestartEditorLoadingIndicator();
                    if (e.PropertyName == nameof(MainWindowViewModel.IsVideoFullscreen) && !ViewModel.IsVideoFullscreen)
                    {
                        _fullscreenActivity.Suspend();
                        _fullscreenCursor.Restore();
                    }
                    if (e.PropertyName is nameof(MainWindowViewModel.IsSettingsVisible) or nameof(MainWindowViewModel.IsHelpVisible) or nameof(MainWindowViewModel.IsSharedClipsVisible) or nameof(MainWindowViewModel.IsEditorVisible) or nameof(MainWindowViewModel.IsEditorVideoLoading))
                        UpdateEditorSurfaceVisibility();
                    if ((e.PropertyName == nameof(MainWindowViewModel.IsHelpVisible) && ViewModel.IsHelpVisible)
                        || (e.PropertyName == nameof(MainWindowViewModel.IsSharedClipsVisible) && ViewModel.IsSharedClipsVisible))
                    {
                        PauseEditorPlayback();
                        _clipHoverPreview.Stop("help navigation");
                        CancelEditorHoverWarmup();
                    }
                    if (e.PropertyName is nameof(MainWindowViewModel.AutoClippingEnabled)
                        or nameof(MainWindowViewModel.DiscordRichPresenceEnabled)
                        or nameof(MainWindowViewModel.DiscordRichPresenceShowMatchDetails)
                        or nameof(MainWindowViewModel.WantsCs2MatchStats)) UpdateAutoClipStates();
                    if (e.PropertyName == nameof(MainWindowViewModel.SelectedAutoClipMarkers)) TimelineMarkers.Markers = ViewModel.SelectedAutoClipMarkers;
                    if (e.PropertyName == nameof(MainWindowViewModel.SelectedFullSessionFormat) && _replayBuffer is IReplayCaptureWorkerControl formatWorker)
                        _ = formatWorker.UpdateFullSessionContainerAsync(ViewModel.Settings.FullSessionContainer);
                    if (e.PropertyName == nameof(MainWindowViewModel.FullSessionRecordingEnabled) && !_applyingWorkerSessionToggle) ScheduleReplayRestart();
                    if (e.PropertyName == nameof(MainWindowViewModel.ReplayBufferEnabled)) _ = ApplyReplayBufferEnabledAsync();
                    if (e.PropertyName == nameof(MainWindowViewModel.ReplayAdaptiveFrameRateEnabled))
                    {
                        _encoderTuning.SetEnabled(ViewModel.ReplayAdaptiveFrameRateEnabled);
                        ScheduleReplayRestart();
                    }
                    if (e.PropertyName is nameof(MainWindowViewModel.SelectedReplayCaptureSource)
                        or nameof(MainWindowViewModel.SelectedDesktopMonitor)
                        or nameof(MainWindowViewModel.ReplayDesktopCaptureCursor)
                        or nameof(MainWindowViewModel.ReplayAutoSwitchToGameCapture)
                        ) ScheduleReplayRestart();
                    if (e.PropertyName is nameof(MainWindowViewModel.XboxCurrentTitle)
                        or nameof(MainWindowViewModel.XboxActivityForDesktop)
                        or nameof(MainWindowViewModel.SelectedReplayCaptureSource)
                        or nameof(MainWindowViewModel.ActiveGameDetection))
                        QueueWorkerClipGameNameUpdate();
                    if (e.PropertyName is nameof(MainWindowViewModel.MasterVolumePercent) or nameof(MainWindowViewModel.IsMasterMuted)) _playback?.SetMasterVolume(ViewModel.EffectiveMasterVolumePercent);
                    if (e.PropertyName is nameof(MainWindowViewModel.VideoZoom) or nameof(MainWindowViewModel.VideoPanY)) UpdateVideoTransform();
                    if (e.PropertyName == nameof(MainWindowViewModel.SelectedVideoPath)) ResetTimelineZoom();
                    if (e.PropertyName == nameof(MainWindowViewModel.IsSettingsVisible) && ViewModel.IsSettingsVisible) PauseEditorPlayback();
                    if (e.PropertyName == nameof(MainWindowViewModel.IsSelectedSpotifyProcessing)) UpdateEditorSurfaceVisibility();
                    if (e.PropertyName == nameof(MainWindowViewModel.EnableClipHoverPreview) && !ViewModel.EnableClipHoverPreview) _clipHoverPreview.Stop("setting disabled");
                    if (e.PropertyName is nameof(MainWindowViewModel.IsSettingsVisible) or nameof(MainWindowViewModel.IsEditorVisible))
                    {
                        if (!ViewModel.IsLibraryVisible)
                        {
                            _clipHoverPreview.Stop("navigation");
                            CancelEditorHoverWarmup();
                        }
                        UpdateRealizedLibraryClips();
                        if (ViewModel.IsLibraryVisible) QueueLibraryLayoutUpdate();
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.ReplayQualityRestartRequired) && ViewModel.ReplayQualityRestartRequired)
                    {
                        // Debounced rather than restarting on every keystroke/click -
                        // a user dragging through resolutions or typing a bitrate
                        // digit by digit shouldn't tear the buffer down each time.
                        ScheduleReplayRestart();
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.IsEditorVisible) && ViewModel.IsLibraryVisible && _libraryReturnAnchorDirty)
                    {
                        _libraryReturnAnchorDirty = false;
                        _libraryReturnAnchorRestore = _libraryReturnAnchor;
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.IsEditorVisible) && ViewModel.IsLibraryVisible)
                    {
                        StartLibraryReturnTiming("Editor");
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.IsSettingsVisible) && ViewModel.IsLibraryVisible)
                    {
                        StartLibraryReturnTiming("Settings");
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.StartupLibraryIndexVersion)) QueueDateScrubberRebuild();
                    if (e.PropertyName == nameof(MainWindowViewModel.LibraryProjection))
                    {
                        UpdateRealizedLibraryClips();
                        _scrubberSignature = (-1, -1, -1, -1);
                        QueueDateScrubberRebuild();
                        QueueLibraryLayoutUpdate();
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.ClipSpeed)) ApplyEditorSpeedPreview();
                    if (e.PropertyName == nameof(MainWindowViewModel.ClipCropMode)) QueueEditorCropPreview();
                    if (e.PropertyName is nameof(MainWindowViewModel.SelectedThemePreset) or nameof(MainWindowViewModel.UseSystemAccentColor))
                    {
                        UpdateHoverControlsTheme();
                        QueueEditorCropPreview(flush: true);
                    }
                    if (e.PropertyName is nameof(MainWindowViewModel.IsSettingsVisible)
                        or nameof(MainWindowViewModel.IsHelpVisible)
                        or nameof(MainWindowViewModel.IsSharedClipsVisible)
                        or nameof(MainWindowViewModel.IsEditorVisible)
                        or nameof(MainWindowViewModel.SelectedVideoPath)
                        or nameof(MainWindowViewModel.IsGameFilterActive)
                        or nameof(MainWindowViewModel.IsClipTypeFilterActive)) OnViewHistoryStateChanged();
                };
                NoticeBoardService.PolicyChanged += MainWindow_PolicyChanged;
                foreach (var autoClipGame in ViewModel.AutoClipGames)
                {
                    autoClipGame.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(AutoClipGameViewModel.IsEnabled)) UpdateAutoClipStates();
                    };
                    autoClipGame.SettingsChanged += (_, _) =>
                    {
                        UpdateAutoClipSettingsSnapshot(autoClipGame.Id);
                        ApplySavedRecordingSettings();
                    };
                }
                // TryDeploy for CS2/Dota does registry reads, Steam library
                // enumeration and file IO synchronously - fine on demand, but
                // running it inline in Opened blocked the window's first paint
                // on it. Posted so the window shows first; still on the UI
                // thread (these touch bound StatusText/listener state), just
                // not gating Opened itself.
                Dispatcher.UIThread.Post(UpdateAutoClipStates, DispatcherPriority.Background);
            }
        };
        Activated += (_, _) =>
        {
            ShowPendingNewClipsDialog();
            ViewModel?.OnWindowActivated();
        };
        // Tunnel, not bubble - a focused Button (Export, a transport button,
        // anything clicked most recently) otherwise intercepts Space itself
        // before this handler ever sees it (Button's own gesture recognizer
        // treats focused+Space as "activate me"), so Space would trigger
        // whatever was last clicked instead of always meaning play/pause.
        // Tunnel fires on the way down to the focused element, winning the race.
        // Avalonia's Button activates Space on KeyUp specifically, so KeyUp
        // needs the same Tunnel treatment as KeyDown - a plain (bubble) KeyUp
        // handler runs AFTER the focused Button's own KeyUp already fired
        // Click, too late to swallow it.
        AddHandler(KeyDownEvent, MainWindow_OnKeyDown, RoutingStrategies.Tunnel);
        TrackEditorOverlaysToWindow();
        SetupEditorHoverControls();
        Activated += (_, _) => RecordFullscreenActivity();
        Deactivated += (_, _) =>
        {
            if (ViewModel?.IsVideoFullscreen != true) return;
            _fullscreenCursor.Reveal();
            // Win32's Avalonia backend calls SetFocus on pointer press even
            // with WS_EX_NOACTIVATE. Wait for that handoff before deciding
            // whether focus left fullscreen; hiding here cancels the click.
            Dispatcher.UIThread.Post(() =>
            {
                if (ViewModel?.IsVideoFullscreen == true && !HasFullscreenForeground(GetForegroundWindow()))
                    SuspendFullscreenPresentation();
            });
        };
        // Realise the clip badge now, off-screen, rather than on the first
        // notification: that first realise is the one show that happens before
        // WS_EX_NOACTIVATE is on the hwnd, and it used to land mid-game.
        _ = ClipNotifications;
        AddHandler(KeyUpEvent, MainWindow_OnKeyUp, RoutingStrategies.Tunnel);
        // Owned windows (the hover bar) can get hidden by
        // Windows itself - owner minimized (alt-tab into an exclusive-
        // fullscreen game), owner loses foreground (alt-tab away, clicking
        // another window), even a transient focus blip mid interactive-resize
        // - none of which goes through our own Hide() calls, so Avalonia's
        // window.IsVisible for them goes stale (still true) while the native
        // window is actually gone. ShowEditorHoverControls only calls Show()
        // again when IsVisible reads false, so a stale true meant the bar
        // never came back - "vanishes, never returns" on exactly resize/
        // alt-tab/unfocus. Force both back to a known-good hidden state on
        // either side of a focus transition so the next poll tick (which
        // reads IsVisible honestly false now) re-shows the bar correctly
        // instead of trusting state the OS already invalidated behind us.
        // No Activated/Deactivated hiding here on purpose. Resyncing the
        // overlays on focus changes was an attempt at the stale-IsVisible bug
        // that PollEditorHoverControls' IsWindowVisible check now handles
        // properly and directly. Keeping both meant any focus change - including
        // one caused by clicking the bar itself - yanked the bar out from under
        // the pointer mid-click.
        Closing += (_, e) =>
        {
            SaveWindowBounds();
            ViewModel?.SaveSettings();
            if (AllowRealClose) return;
            e.Cancel = true;
            // A close from outside the app - Alt+F4, the taskbar's Close
            // window, Task Manager's End task - is a real quit and goes through
            // the Closing Safely guard. The title bar's own X calls Close()
            // programmatically and keeps closing to tray.
            if (!e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                _ = QuitAsync("window-close");
                return;
            }
            if (IsQuitting) return;
            if (ViewModel?.IsOnboardingVisible == true) return;
            // Hiding to tray keeps the app (and replay buffer) running,
            // but PlaybackSession itself - LibVLC's video output and the
            // NAudio WasapiOut mixer - has nothing to do with the window
            // being visible. Without this, a clip actively playing in
            // the editor when the window closes just kept playing audio
            // (and technically video, decoding for nobody) indefinitely
            // in the background. A real quit already covers this via
            // _playback?.Dispose() in Closed below.
            HideToTray();
        };
        Closed += (_, _) =>
        {
            StopOscControls();
            SuspendFullscreenPresentation(settleSeek: false);
            _hoverControlsHideTimer?.Stop();
            _fullscreenCursor.Dispose();
            _clipHoverPreview.Dispose();
            CancelEditorHoverWarmup();
            CancelEditorHoverWarmup(_claimedEditorHoverWarmup);
            CancelEditorHoverWarmup(_adoptingEditorHoverWarmup);
            _libraryResizeAnchorSettleTimer?.Stop();
            _hiddenLibraryThumbnailReleaseTimer?.Stop();
            _cs2GsiListener?.Dispose();
            _dotaGsiListener?.Dispose();
            _leagueAutoClipListener?.Dispose();
            foreach (var buffer in _autoClipEscalation.Values) buffer.Dispose();
            _gameDetectionTimer.Stop();
            _updateCheckTimer.Stop();
            StopNoticeBoardTimer();
            if (_replayBuffer is not null) _replayBuffer.RecordingStopped -= ReplayBuffer_OnRecordingStopped;
            if (_replayBuffer is IReplayCaptureWorkerEvents workerEvents)
            {
                workerEvents.RecordingStateChanged -= Worker_RecordingStateChanged;
                workerEvents.SaveStarted -= Worker_SaveStarted;
                workerEvents.SaveCompleted -= Worker_SaveCompleted;
                workerEvents.FullSessionRecordingToggled -= Worker_FullSessionRecordingToggled;
                workerEvents.AutoClipDetected -= Worker_AutoClipDetected;
                workerEvents.AutoClipStatusChanged -= Worker_AutoClipStatusChanged;
                workerEvents.FullSessionClosed -= Worker_FullSessionClosed;
            }
            _replayBuffer?.Dispose();
            _clipOverlayCoordinator?.Dispose();
            DisposeRecordingStatusOverlay();
            // The view's native host is destroyed after Closed and clears Hwnd
            // on whatever player it still holds. Disposing the session first
            // handed libvlc a freed player there - an access violation .NET
            // cannot catch, so the process died with nothing logged. Stop and
            // detach while the player is alive (the Synchronous stop's order).
            try
            {
                _editorHoverStopTask?.GetAwaiter().GetResult();
                _playback?.Stop();
                EditorVideoView.WatchMediaPlayer(null);
                EditorVideoView.MediaPlayer = null;
            }
            catch (Exception error) { AppLog.Error("Editor video detach on close failed.", error); }
            _playbackSessionOwner.Dispose();
            _editorHoverControlsWindow?.Close();
            EditorVideoView.DisposeClickHandling();
            ViewModel?.Dispose();
        };
        AddHandler(PointerPressedEvent, VolumeSlider_OnPointerPressedAny, RoutingStrategies.Tunnel, true);
        AddHandler(PointerReleasedEvent, VolumeSlider_OnPointerReleasedAny, RoutingStrategies.Tunnel, true);
        // Inline title editing (BeginInlineTitleEdit) needs to close/commit
        // the instant a click lands anywhere else - LostFocus alone only
        // fires when the newly clicked target is itself focusable, so a
        // click on a non-focusable area (e.g. a thumbnail, plain text) would
        // otherwise leave the box open with focus untouched.
        AddHandler(PointerPressedEvent, SpotifyOverlayDeselect_OnAnyPointerPressed, RoutingStrategies.Bubble, true);
        AddHandler(PointerPressedEvent, ClipTitleEdit_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        // Covers the Settings page's own hotkey button, which lives in this
        // window rather than a popup.
        AddHandler(PointerPressedEvent, HotkeyCapture_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        // Same reasoning as the clip-title box above: the editor's Title and
        // Description boxes stayed focused and highlighted after clicking away
        // onto anything non-focusable (the video, a lane, plain text), which
        // reads as an edit still in progress long after the user has moved on.
        AddHandler(PointerPressedEvent, EditorDetails_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        // Tunnel, so it runs BEFORE TextBox's own class handler. With
        // AcceptsReturn the class handler swallows Enter to insert a newline,
        // and a class handler beats an instance handler on the same element -
        // so the KeyDown="..." this box used to carry in XAML never ran, and
        // Enter just added a line instead of committing. Shift+Enter still
        // falls through to that class handler for a real newline.
        EditorDescriptionBox.AddHandler(KeyDownEvent, EditorDescription_OnKeyDown, RoutingStrategies.Tunnel);
        // Both search boxes: Enter means "done typing", and a click anywhere
        // else means the same. Neither clears the query - the results stay up,
        // the caret just stops owning the keyboard, so Space plays and the
        // editor's own shortcuts work again without a detour through the mouse.
        // Every text box in the window, rather than the handful that had been
        // given the behaviour one at a time. A box the user cannot click out of
        // keeps its focus ring and its caret for the rest of the session, and
        // that was the default for anything nobody had wired up: the font box,
        // the auto-clipping search, every provider and custom-game field.
        AddHandler(PointerPressedEvent, TextEntry_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        // Bubbling, and only for events nobody else claimed. The boxes that
        // treat Enter as their own commit - the clip title, the editor's
        // description - mark it handled on the way up, and this must not
        // swallow it out from under them.
        AddHandler(KeyDownEvent, TextEntry_OnKeyDown, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, SearchBox_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        LibrarySearchBox.AddHandler(KeyDownEvent, SearchBox_OnKeyDown, RoutingStrategies.Tunnel);
        SettingsPanelView.SearchBox.AddHandler(KeyDownEvent, SearchBox_OnKeyDown, RoutingStrategies.Tunnel);
        // Game-rail drag - same reasoning as KeyDown/KeyUp above: a plain
        // (bubble) PointerPressed wired directly on a rail Button never saw
        // the press at all, because Button's OWN internal press handling (it
        // captures the pointer and tracks click state) runs first and marks
        // the event Handled before a same-element bubble handler gets a
        // turn. Tunnel runs top-down BEFORE that, so it sees every press
        // regardless of what the Button goes on to do with it.
        AddHandler(PointerPressedEvent, GameRailItem_OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, GameRailItem_OnPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, GameRailItem_OnPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, LibraryFilterButton_OnPointerPressed, RoutingStrategies.Tunnel, true);
        AddHandler(PointerPressedEvent, AllClipsFilterButton_OnPointerPressed, RoutingStrategies.Tunnel, true);

        // Change Game's flyout (see ClipContextSetGame_OnClick) never
        // light-dismissed on an outside click on its own, through three
        // different popup approaches - something about this window's own
        // input handling swallows whatever signal a Popup normally listens
        // for. A popup renders on its own separate surface, so any pointer
        // press that reaches THIS window's own pipeline at all necessarily
        // landed outside it - closing on every such press, rather than
        // trusting the popup to notice on its own, sidesteps the problem
        // entirely instead of chasing why light-dismiss itself won't fire.
        AddHandler(PointerPressedEvent, (_, _) => _changeGameFlyout?.Hide(), RoutingStrategies.Tunnel);
    }

    private void MainWindow_PolicyChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_availableUpdate is { } update && NoticeBoardService.IsBlocked("block-update-version", update.LatestVersion.ToString(3)))
                SetAvailableUpdate(null);
            ViewModel?.ApplyRemotePolicy();
            UpdateAutoClipStates();
        });
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private bool _gameDetectionInFlight;
    private readonly GameRecordingNotificationState _gameRecordingNotification = new();

    private void RevealAfterFirstDarkFrame()
    {
        if (_startupLoaderActive) return;
        if (!_awaitingFirstDarkFrame) return;
        _awaitingFirstDarkFrame = false;

        DispatcherTimer? fallback = null;
        var revealed = false;
        void Reveal()
        {
            if (revealed) return;
            revealed = true;
            fallback?.Stop();
            if (_startupWindowCloaked) StartupWindowPresentation.Reveal(this);
            else Opacity = 1;
        }

        // First callback belongs to first frame. Reveal on second callback,
        // when DWM already owns one completed Avalonia surface.
        RequestAnimationFrame(_ => RequestAnimationFrame(_ => Reveal()));
        fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        fallback.Tick += (_, _) => Reveal();
        fallback.Start();
    }

    internal void SetStartupLoaderActive(bool active)
    {
        _startupLoaderActive = active;
        if (active) ShowInTaskbar = false;
    }

    internal void RevealFromStartupLoader()
    {
        _startupLoaderActive = false;
        ShowInTaskbar = true;
        RevealAfterFirstDarkFrame();
    }

    /// <summary>
    /// Releases the startup-only presentation state without surfacing the main
    /// window. Used after the loader on a Windows autostart launch.
    /// </summary>
    internal async Task PreparePlaybackAsync()
    {
        await _openedForPlayback.Task.ConfigureAwait(false);
        await _playbackSessionOwner.GetAsync().ConfigureAwait(false);
    }

    internal void FinishStartupInTray()
    {
        _startupLoaderActive = false;
        ShowInTaskbar = false;
        if (_startupWindowCloaked) StartupWindowPresentation.Reveal(this);
        else Opacity = 1;
        Hide();
    }

    private async void UpdateDetectedGame()
    {
        // async void with no catch: an exception here is rethrown on the captured
        // context and terminates the process. Detect() does EnumWindows, OpenProcess,
        // QueryFullProcessImageName, NtQueryInformationProcess and registry/Steam/Epic
        // library scanning - all of it throwable I/O - and this runs from a
        // DispatcherTimer tick. The finally below only reset the in-flight flag.
        if (ViewModel is null || _gameDetectionInFlight) return;
        _gameDetectionInFlight = true;
        GameDetection detection;
        try
        {
            detection = await Task.Run(() => _gameDetector.Detect());
        }
        catch (Exception error)
        {
            AppLog.Error("Active game detection failed", error);
            return;
        }
        finally
        {
            _gameDetectionInFlight = false;
        }

        if (ViewModel is null) return;
        var previousDetection = ViewModel.ActiveGameDetection;
        ViewModel.ActiveGameDetection = detection;
        EndFullSessionHotkey(onlyIfSessionChanged: true);
        ViewModel.ActiveGame = detection.DisplayName;
        ViewModel.SetGameActiveForTimelineHydration(detection.IsDetected);

        var previousAutoClipGame = AutoClipCatalog.MatchGame(previousDetection.DetectionKey, previousDetection.ExeName, previousDetection.DisplayName);
        var activeAutoClipGame = AutoClipCatalog.MatchGame(detection.DetectionKey, detection.ExeName, detection.DisplayName);
        if (!string.Equals(previousAutoClipGame, activeAutoClipGame, StringComparison.OrdinalIgnoreCase))
        {
            ResetAutoClipEscalation();
            UpdateAutoClipStates();
        }

        // A new game owns whatever it saves; a clip still landing from the last
        // one must not pull ClypDat over it.
        if (detection.IsDetected && _awaitingLateSessionClip) ArmLateSessionClip(false);
        var gameEnded = previousDetection.IsDetected && !detection.IsDetected;
        if (gameEnded)
        {
            var hasSessionClips = HasUnseenSessionClips();
            _lastGameExitUtc = DateTime.UtcNow;
            ArmLateSessionClip(!hasSessionClips);
            if (ViewModel.AutomaticallyFocusOnGameExit && hasSessionClips)
                (Application.Current as App)?.FocusMainWindow();
            // The session ends here, regardless of whether capture stops or
            // automatically switches back to Desktop Capture afterwards.
            ShowNewClipsDialog();
        }

        // Cheap per-window resolution now (see ForegroundGameDetector), but no
        // reason to poll as fast while nothing is running - back off to 3s with
        // no game present, snap back to 1s the moment one shows up so capture
        // still starts promptly.
        _gameDetectionTimer.Interval = TimeSpan.FromSeconds(detection.IsDetected ? 1 : 3);

        HarvestGameIcons();

        if (_replayBuffer is { IsRecording: true } && !ShouldRecordReplay(detection) && !_replayTransitioning)
        {
            // Explicit Game Capture ends with its game. Desktop Capture stays
            // armed, including when it has just returned from automatic game
            // capture.
            _ = StopReplayBufferAsync().ContinueWith(
                _ =>
                {
                    Task.Run(() => GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true));
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.FromCurrentSynchronizationContext());
        }
        else if (ReplayAutoStart.ShouldStart(ShouldRecordReplay(detection), _replayBuffer, _replayTransitioning))
        {
            _ = StartReplayBufferAsync(showErrors: false);
        }
        else if (_replayBuffer is { IsRecording: true } && !_replayTransitioning)
        {
            ReconcileReplayTarget();
        }

        TryShowGameRecordingNotification(detection);
    }

    private DateTime _lastIconSweepUtc = DateTime.MinValue;

    // A game's executable path is only knowable while it's running, so icons
    // are harvested opportunistically from every game that currently has a
    // window - not just the one detection settled on, which would only ever
    // yield a single icon per session. Rate-limited because the sweep enumerates
    // every top-level window; GameIconService itself then skips anything already
    // cached or already tried.
    private void HarvestGameIcons()
    {
        if ((DateTime.UtcNow - _lastIconSweepUtc).TotalSeconds < 30) return;
        _lastIconSweepUtc = DateTime.UtcNow;

        _ = Task.Run(() =>
        {
            IReadOnlyList<GameDetection> running;
            try
            {
                running = _gameDetector.DetectAllRunningGames();
            }
            catch (Exception error)
            {
                AppLog.Error("Game icon sweep failed", error);
                return;
            }

            foreach (var game in running)
            {
                if (!GameIconService.EnsureCached(game.DisplayName, game.ProcessId)) continue;
                var cachedGame = game.DisplayName;
                Dispatcher.UIThread.Post(() => ViewModel?.ApplyGameIcon(cachedGame));
            }
        });
    }

    // Header menu lets user exclude a detected game.
    private void ActiveGameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is null) return;
        var detection = ViewModel.ActiveGameDetection;
        var detectionKey = string.IsNullOrWhiteSpace(detection.DetectionKey) ? detection.ExeName : detection.DetectionKey;
        if (detection is not { IsDetected: true } || string.IsNullOrWhiteSpace(detectionKey)) return;

        var flyout = new MenuFlyout();
        var exclude = new MenuItem
        {
            Header = new TextBlock
            {
                // detectionKey is what actually gets ignored (it's how Steam/Epic/
                // BattleNet/Riot matches get grouped - see ForegroundGameDetector's
                // GroupBy), but it is an internal id, not something to show a user:
                // "steam-548430", "epic-somenormalizedname", "battlenet-...",
                // "riot-..." depending on source. ExeName is what a player actually
                // recognises the game by, so that's what the menu item shows -
                // detectionKey itself is unchanged below, so the ignore still
                // groups correctly regardless of which name is on screen.
                Text = $"Don't detect \"{detection.DisplayName}\" ({detection.ExeName}) as a game",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320
            }
        };
        exclude.Click += (_, _) =>
        {
            ViewModel.AddIgnoredGameExecutable(detectionKey);
            _gameDetector.ApplyUserIgnoredExecutables(ViewModel.Settings.IgnoredGameExecutables);
            UpdateDetectedGame();
        };
        flyout.Items.Add(exclude);
        flyout.ShowAt(button);
    }

    internal void RemoveIgnoredGameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: IgnoredGameRowViewModel row } || ViewModel is null) return;
        var executableName = row.Key;
        ViewModel.RemoveIgnoredGameExecutable(executableName);
        _gameDetector.ApplyUserIgnoredExecutables(ViewModel.Settings.IgnoredGameExecutables);
        UpdateDetectedGame();
    }

    // Encoder tuning may lower live frame pacing temporarily. User-selected
    // capture quality remains the ceiling for the replay session.
    private void AttachEncoderTuning(IReplayBuffer buffer)
    {
        if (buffer is IReplayCaptureDiagnostics diagnostics)
        {
            diagnostics.HealthChanged += EncoderTuning_OnHealthChanged;
        }
        if (buffer is IReplayCaptureWorkerEvents workerEvents)
        {
            workerEvents.RecordingStateChanged += Worker_RecordingStateChanged;
            workerEvents.SaveStarted += Worker_SaveStarted;
            workerEvents.SaveCompleted += Worker_SaveCompleted;
            workerEvents.FullSessionRecordingToggled += Worker_FullSessionRecordingToggled;
            workerEvents.AutoClipDetected += Worker_AutoClipDetected;
            workerEvents.AutoClipStatusChanged += Worker_AutoClipStatusChanged;
            workerEvents.FullSessionClosed += Worker_FullSessionClosed;
        }
    }

    private void Worker_RecordingStateChanged(object? sender, EventArgs args)
    {
        if (sender is not IReplayBuffer buffer) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_replayBuffer, buffer) || ViewModel is null) return;
            // A display-off or locked-session suspension keeps replay armed:
            // IsReplayRecording stays true and only the suspension changes.
            var suspended = buffer is IReplayCaptureWorkerEvents { IsCaptureSuspended: true };
            if (suspended && !ViewModel.IsReplaySuspended)
                AppLog.Info("Replay suspended: the display or session is unavailable. Replay stays on and resumes automatically.");
            else if (!suspended && ViewModel.IsReplaySuspended && buffer.IsRecording)
                AppLog.Info("Replay resumed: the display or session is available again.");
            ViewModel.IsReplaySuspended = suspended;
            ViewModel.IsReplayRecording = buffer.IsRecording;
            RefreshOscCaptureSnapshot();
            if (!buffer.IsRecording) UpdateRecorderStatusFromState();
            UpdateDetectorPackAutoClipStates();
        });
    }

    private void Worker_SaveStarted(object? sender, ReplaySaveStarted started)
    {
        if (sender is not IReplayBuffer buffer) return;
        if (!ReferenceEquals(_replayBuffer, buffer) || ViewModel is null) return;
        ShutdownGuard.BeginKeyed(WorkerSaveGuardKey(started.SaveId), "Saving clip");
        ViewModel.PinSpotifySave(started.SaveId);
        if (_uiOwnedSaveIds.ContainsKey(started.SaveId))
        {
            AppLog.Info($"Clip overlay skipped: trigger=save-started, id={started.SaveId}, reason=ui-owned-save.");
            return;
        }

        ShowClipNotification("save-started", "Clip Saving…", playSound: false, saveStart: true, saveId: started.SaveId, requestedUtc: started.RequestedUtc);
    }

    private void Worker_AutoClipDetected(object? sender, AutoClipDetectorEvent detected)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_replayBuffer, sender) || ViewModel is null || !IsActiveAutoClipGame(detected.GameId)) return;
            var settings = GetAutoClipSettingsSnapshot(detected.GameId);
            if (!ViewModel.AutoClippingEnabled || !settings.Enabled || !settings.Events.TryGetValue(detected.EventId, out var enabled) || !enabled) return;
            AppLog.Info($"Live auto-clip detected: game={detected.GameId}, event={detected.EventId}, confidence={detected.Confidence:F2}.");
            // Not a save yet: a Double Kill is given a moment to become a Triple.
            // The buffer decides when the streak is over and raises AutoClip_OnReady.
            GetAutoClipEscalationBuffer(detected.GameId).Offer(detected);
        });
    }

    /// <summary>
    /// One buffer per detector game, created on first detection. Its ready event
    /// joins the same path Dota and League already save through.
    /// </summary>
    private AutoClipEscalationBuffer GetAutoClipEscalationBuffer(string gameId)
    {
        if (_autoClipEscalation.TryGetValue(gameId, out var existing)) return existing;
        var definition = AutoClipCatalog.Get(gameId);
        var buffer = new AutoClipEscalationBuffer(definition.Id, definition.Name, definition.Events);
        buffer.Pending += AutoClip_OnPending;
        buffer.Ready += AutoClip_OnReady;
        _autoClipEscalation[gameId] = buffer;
        return buffer;
    }

    /// <summary>
    /// Drops any half-open streak window. Called when the watched game changes so
    /// a window opened in the last game cannot flush a clip into the next one.
    /// </summary>
    private void ResetAutoClipEscalation()
    {
        foreach (var buffer in _autoClipEscalation.Values) buffer.Reset();
    }

    private void Worker_FullSessionClosed(object? sender, string path)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (!ReferenceEquals(_replayBuffer, sender)) return;
            if (ViewModel is { } model)
            {
                try
                {
                    await KeepSavedMatchContextAsync(path);
                    await model.RecordingClosedAsync(path);
                }
                catch (Exception error) { AppLog.Error("Closed session could not be added to the library", error); }
            }
        });
    }

    private void Worker_AutoClipStatusChanged(object? sender, AutoClipDetectorStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_replayBuffer, sender) || ViewModel?.FindAutoClipGame(status.GameId) is not { } game) return;
            game.StatusText = status.Status;
        });
    }

    private static string WorkerSaveGuardKey(Guid saveId) => $"worker-save:{saveId}";

    private void Worker_SaveCompleted(object? sender, ReplaySaveCompleted completed)
    {
        // The recorder-side save stays registered with ShutdownGuard until its
        // post-save processing below has run, so a quit in between still waits.
        var guardKey = WorkerSaveGuardKey(completed.SaveId);
        // Runs before dispatch and before UI-owned SaveReplayAsync resumes.
        if (string.IsNullOrWhiteSpace(completed.Error) && !string.IsNullOrWhiteSpace(completed.Path))
            SpotifyProcessingPaths.Reserve(completed.Path);
        if (completed.IsRecovered)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (ViewModel is not null && !string.IsNullOrWhiteSpace(completed.Path))
                    {
                        await ProcessSavedClipAsync(completed.Path, completed.SaveId.ToString());
                    }
                }
                finally { ShutdownGuard.EndKeyed(guardKey); }
            });
            return;
        }
        if (_uiOwnedSaveIds.ContainsKey(completed.SaveId))
        {
            ShutdownGuard.EndKeyed(guardKey);
            AppLog.Info($"Clip overlay skipped: trigger=save-completed, id={completed.SaveId}, reason=ui-owned-save.");
            return;
        }
        if (!string.IsNullOrWhiteSpace(completed.Error))
        {
            ShutdownGuard.EndKeyed(guardKey);
            ViewModel?.ReleaseSpotifySave(completed.SaveId);
            // A press refused because a save is already running needs neither
            // card nor dialog: that save carries on under its own card. A burst
            // of presses used to stack a modal each, then a "Clip Failed" card
            // each, outranking the "Clip Saved" of the clip that did save.
            if (CaptureWorkerSaveErrors.IsBusy(completed.Error))
            {
                AppLog.Info($"Clip save refused while another save runs: id={completed.SaveId}; no card.");
                return;
            }
            ShowClipNotification("save-failed", "Clip Failed", playSound: false, saveCompletion: true, saveId: completed.SaveId, requestedUtc: completed.RequestedUtc);
            Dispatcher.UIThread.Post(async () => await ShowMessageAsync("Clip Failed", completed.Error));
            return;
        }
        if (string.IsNullOrWhiteSpace(completed.Path))
        {
            ShutdownGuard.EndKeyed(guardKey);
            AppLog.Info("Clip overlay skipped: trigger=save-completed, reason=empty-path.");
            return;
        }
        ShowClipSavedNotification("save-completed", completed.SaveId, completed.RequestedUtc);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                RememberSessionClip(completed.Path);
                NoteLateSessionClip(completed.Path, completed.RequestedUtc);
                // Saves reaching this path are the worker's own hotkey saves: every
                // UI-started save, auto-clips included, is UI-owned and returned
                // above, and is counted where SaveReplayClipAsync finishes instead.
                if (ViewModel is not null)
                {
                    _ = ClipStatsReporter.RecordFileAsync(ClipStatKind.Clip, completed.Path, ViewModel.MediaProbe);
                    ViewModel.RecordDiscordClipSaved();
                    await ProcessSavedClipAsync(completed.Path, completed.SaveId.ToString());
                }
            }
            finally { ShutdownGuard.EndKeyed(guardKey); }
        });
    }

    private EditorHoverWarmup[] CancelEditorHoverWarmupsFor(string path)
    {
        var warmups = new[] { _editorHoverWarmup, _claimedEditorHoverWarmup, _adoptingEditorHoverWarmup }
            .Where(w => w is not null && string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var warmup in warmups) CancelEditorHoverWarmup(warmup);
        if (warmups.Contains(_editorHoverWarmup)) _editorHoverWarmup = null;
        if (warmups.Contains(_claimedEditorHoverWarmup)) _claimedEditorHoverWarmup = null;
        if (warmups.Contains(_adoptingEditorHoverWarmup)) _adoptingEditorHoverWarmup = null;
        return warmups!;
    }

    private async Task UnloadEditorSessionsAsync(string path, IEnumerable<EditorHoverWarmup> warmups)
    {
        var playback = _playback;
        await AwaitEditorHoverStopAsync();
        var sessions = warmups.Select(w => w.Session).Append(string.Equals(playback?.LoadedPath, path, StringComparison.OrdinalIgnoreCase) ? playback : null)
            .Where(session => session is not null).Distinct().ToArray();
        foreach (var session in sessions) await session!.UnloadMediaAsync(path);
    }

    // A hover warm-up, or an editor closed earlier, leaves the clip loaded in
    // the reused session, and libvlc opens it without FILE_SHARE_DELETE, so a
    // Library delete of that clip failed with a sharing violation.
    private async Task ReleaseClipsFromEditorAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            if (ViewModel is { IsEditorVisible: true } model &&
                string.Equals(model.SelectedVideoPath, path, StringComparison.OrdinalIgnoreCase)) continue;
            var warmups = CancelEditorHoverWarmupsFor(path);
            await UnloadEditorSessionsAsync(path, warmups);
        }
    }

    private async Task ProcessSavedClipAsync(string path, string? saveId = null, bool retry = false)
    {
        if (ViewModel is not { } model) return;
        // Worker-owned hotkey saves reach this same path. Add their replay
        // identity before the library reads the finished clip's metadata.
        await KeepSavedMatchContextAsync(path);
        var restoreEditor = false;
        var position = TimeSpan.Zero;
        var resume = false;
        await model.ProcessSavedClipAsync(path, saveId, async () =>
        {
            restoreEditor = model.IsEditorVisible && string.Equals(model.SelectedVideoPath, path, StringComparison.OrdinalIgnoreCase);
            position = model.CurrentTime;
            resume = model.IsPlaying;
            var warmups = CancelEditorHoverWarmupsFor(path);
            if (restoreEditor) StopEditorPlayback(stopMode: PlaybackStopMode.Background);
            await _clipHoverPreview.StopAsync("Spotify overlay");
            // A load that started before the reservation must finish before unload.
            await SpotifyProcessingPaths.DrainAsync(path, CancellationToken.None);
            await UnloadEditorSessionsAsync(path, warmups);
        }, retry);
        if (restoreEditor && model.IsEditorVisible && string.Equals(model.SelectedVideoPath, path, StringComparison.OrdinalIgnoreCase))
        {
            model.CurrentTime = position;
            _spotifyPlaybackRestore = (path, position, resume);
            QueueEditorPlayback();
        }
    }

    private async Task KeepSavedMatchContextAsync(string path)
    {
        if (ViewModel is not { } model || !model.FortniteMatchStatsEnabled || string.IsNullOrWhiteSpace(model.Settings.LibraryFolder)) return;
        var libraryRoot = model.Settings.LibraryFolder;
        try
        {
            var info = await Task.Run(() =>
            {
                var saved = ClipInfoSidecar.Load(libraryRoot, path);
                if (saved is null || !FortniteMatchStats.IsFortnite(GameFilterResolver.Resolve(saved, Path.GetFileName(path)), saved.AutoClipGameId)) return null;
                // Capture windows survive process/boot changes once stored.
                // For a new save this boot, preserve any recorder pause gaps.
                var source = SpotifySourceWindow.Load(libraryRoot, path);
                return source is not null && !saved.IsTrimmed && !saved.IsExport ? ClipCaptureWindow.FromSource(saved, source) : saved;
            });
            if (info is null || info.MatchSessionId is not null || info.CaptureStartUtc is not { } start || info.CaptureEndUtc is not { } end) return;
            var replay = await Task.Run(() => model.FortniteReplayAt(start, end));
            if (replay is not null) info = info with { MatchSessionId = replay.FileName, MatchSessionStartUtc = replay.StartUtc };
            await Task.Run(() => ClipInfoSidecar.SaveCaptureDetails(libraryRoot, path, info));
        }
        catch (Exception error)
        {
            // A stats problem cannot prevent a user-requested video save.
            AppLog.Error("Saved recording match context could not be kept", error);
        }
    }

    private (string Path, TimeSpan Position, bool Resume)? _spotifyPlaybackRestore;

    private async void SpotifyOverlayRetry_OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: ClipCardViewModel clip })
            await ProcessSavedClipAsync(clip.Path, retry: true);
    }

    private bool _applyingWorkerSessionToggle;

    // The capture change that ended the session already stops or restarts the
    // recorder, so the property change must not schedule another restart.
    private void EndFullSessionHotkey(bool onlyIfSessionChanged)
    {
        _applyingWorkerSessionToggle = true;
        try { ViewModel?.EndFullSessionHotkey(onlyIfSessionChanged); }
        finally { _applyingWorkerSessionToggle = false; }
    }

    private void Worker_FullSessionRecordingToggled(object? sender, bool enabled)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Worker_FullSessionRecordingToggled(sender, enabled));
            return;
        }
        if (!ReferenceEquals(_replayBuffer, sender)) return;
        _applyingWorkerSessionToggle = true;
        try
        {
            ViewModel?.ApplyFullSessionToggle(enabled);
            if (_activeReplayConfigSnapshot is { } config) _activeReplayConfigSnapshot = config with { FullSessionRecordingEnabled = enabled };
        }
        finally { _applyingWorkerSessionToggle = false; }
        ShowClipNotification("full-session-hotkey",
            enabled ? "Full Session Recording Started" : "Full Session Recording Stopped",
            playSound: false);
    }

    private string _lastFullSessionFailure = string.Empty;
    private void EncoderTuning_OnHealthChanged(object? sender, ReplayCaptureHealth health)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => EncoderTuning_OnHealthChanged(sender, health));
            return;
        }

        _encoderTuning.OnHealth(health);
        SampleRecordingStatus(health);
        ViewModel?.UpdateReplayStorageHealth(health.Storage);
        ViewModel?.UpdateReplayEncoderHealth(health);
        RefreshOscCaptureSnapshot();
        if (ViewModel is null) return;
        if (health.FullSession.State == FullSessionState.Failed)
        {
            var failure = health.FullSession.OutputPath + "|" + health.FullSession.Failure;
            if (_lastFullSessionFailure != failure)
            {
                _lastFullSessionFailure = failure;
                ShowClipNotification("full-session-failure", $"Full Session stopped: {health.FullSession.Failure}", playSound: false);
            }
        }
        else _lastFullSessionFailure = string.Empty;
        if (health.State == ReplayCaptureState.Recovering)
        {
            // Proxy keeps IsRecording logically true while worker reconnects.
            ViewModel.IsReplayRecording = true;
            ViewModel.RecorderStatus = "Replay Recovering";
            return;
        }
        if (health.WorkerCrashLoopDetected)
        {
            CaptureBackgroundWorkGate.EndCapture();
            ViewModel.IsReplayRecording = false;
            ViewModel.ReplayBufferEnabled = false;
            if (!_workerCrashMessageShown)
            {
                _workerCrashMessageShown = true;
                ShowReplayStoppedNotice("Capture worker crashed repeatedly and automatic recovery was stopped. Turn Replay Buffer off and on to retry.");
            }
            return;
        }
        if (health.RecoveryStopReason == ReplayRecoveryStopReason.CapturePipelineStall)
        {
            CaptureBackgroundWorkGate.EndCapture();
            ViewModel.IsReplayRecording = false;
            ViewModel.ReplayBufferEnabled = false;
            if (!_workerCrashMessageShown)
            {
                _workerCrashMessageShown = true;
                ShowReplayStoppedNotice("Capture pipeline stalled after recovery. Turn Replay Buffer off and on to retry.");
            }
            return;
        }
        _workerCrashMessageShown = false;
        if (ViewModel is not null && ViewModel.IsReplayRecording)
            ViewModel.RecorderStatus = ViewModel.IsReplayArming ? "Replay Arming" :
                health.CapturePaused ? "Video Capture Paused" :
                health.CaptureMode.Contains("Graphics Capture", StringComparison.OrdinalIgnoreCase) ? "Replay WGC Recovery" :
                "Replay On";
    }

    private void EncoderTuning_OnFrameRateChangeRequested(object? sender, EncoderFrameRateChange change)
    {
        Dispatcher.UIThread.Post(() => ApplyEncoderFrameRateChange(change));
    }

    private void ApplyEncoderFrameRateChange(EncoderFrameRateChange change)
    {
        if (_replayBuffer is IAdaptiveCaptureFrameRate adaptive)
            adaptive.RequestFrameRate(change.FrameRate);
    }

    private void InitializeReplayServices()
    {
        if (ViewModel is null || _replayBuffer is not null) return;

        var initialConfig = ViewModel.CreateReplayConfig();
        _replayConfigSnapshot = initialConfig;
        _replayBuffer = ReplayBufferFactory.Create(() => _replayConfigSnapshot ?? throw new InvalidOperationException("Replay configuration unavailable."));
        _replayBuffer.RecordingStopped += ReplayBuffer_OnRecordingStopped;
        AttachEncoderTuning(_replayBuffer);
        _encoderTuning.FrameRateChangeRequested += EncoderTuning_OnFrameRateChangeRequested;
        ViewModel.RecorderStatus = ReplayIdleStatus;
        UpdateDetectedGame();
    }

    public async Task ShutdownCaptureWorkerAsync()
    {
        StopOscControls();
        if (_replayBuffer is IReplayCaptureWorkerControl worker)
        {
            try { await worker.ShutdownWorkerAsync(); }
            catch (Exception error) { AppLog.Info($"Capture worker shutdown failed: {error.Message}"); }
        }
    }

    private async void ResetLibraryFolderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var path = DefaultLibraryFolder();
        Directory.CreateDirectory(path);
        LibraryLayout.EnsureRoots(path);
        await ViewModel.LoadLibraryFolderAsync(path);
    }

    // Shared by the sidebar's "All Games"/per-game buttons - the "All"
    // button has no FilterOptionViewModel DataContext (it inherits the
    // window's own), so the cast falls through to null and clears the
    // filter the same way a per-game click sets it. The rail now stays
    // visible over Settings too, so a click there needs to jump back to
    // the Library to actually see the filtered result.
    private void LibraryGameSectionButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (ViewModel.IsEditorVisible) CloseEditorButton_OnClick(sender, e);
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
        ViewModel.CloseSharedClips();
        var key = (sender as Button)?.DataContext as FilterOptionViewModel;
        ViewModel.SelectGameSection(key?.Key);
        ResetLibraryFilterScroll();
    }

    private void LibraryClipTypeSectionButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
        ViewModel.CloseSharedClips();
        var key = (sender as Button)?.DataContext as FilterOptionViewModel;
        if (key is null) ResetLibraryToAllClips();
        else ViewModel.SelectClipTypeSection(key.Key);
        ResetLibraryFilterScroll();
    }

    private void AllClipsFilterButton_OnClick(object? sender, RoutedEventArgs e) =>
        ResetLibraryToAllClips();

    private void AllClipsFilterButton_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        var source = e.Source as Control;
        if (source != AllClipsFilterButton &&
            source?.GetVisualAncestors().Contains(AllClipsFilterButton) != true)
            return;

        e.Handled = true;
        ResetLibraryToAllClips();
    }

    private void ResetLibraryToAllClips()
    {
        if (ViewModel is null) return;
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
        ViewModel.CloseSharedClips();
        ViewModel.ClearAllFilters();
        ResetLibraryFilterScroll();
    }

    private void ResetLibraryFilterScroll()
    {
        ClearLibraryResizeAnchor();
        _libraryResizeExpectedOffsetY = null;
        if (LibraryScrollViewer.Offset.Y != 0)
            LibraryScrollViewer.Offset = new Vector(LibraryScrollViewer.Offset.X, 0);
    }

    // Custom rail template/input routing can consume Button.Click before it
    // reaches these filter tiles. Handle marked tiles at tunnel time so mouse
    // activation remains reliable; game tiles stay on normal Click/drag flow.
    private void LibraryFilterButton_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var source = e.Source as Control;
        var button = source is Button sourceButton && sourceButton.Classes.Contains("libraryFilterButton")
            ? sourceButton
            : source?.GetVisualAncestors().OfType<Button>()
                .FirstOrDefault(candidate => candidate.Classes.Contains("libraryFilterButton"));
        if (button is null) return;

        e.Handled = true;
        LibraryClipTypeSectionButton_OnClick(button, new RoutedEventArgs());
    }

    // ---- Sidebar game rail: folders, ordering, drag/drop -------------------
    //
    // Drag is fully manual pointer-tracking, not Avalonia's DragDrop.DoDragDrop
    // (tried first - never actually engaged when started from inside a
    // Button's own PointerMoved, apparently losing the gesture to the
    // Button's own internal press/capture handling before the native OS drag
    // ever got going). This instead just captures the pointer to the source
    // control on press-and-move, hit-tests whatever's actually under the
    // cursor on every subsequent move via InputHitTest, and applies the move
    // directly on release - no native drag session, no DataObject, entirely
    // Avalonia's own input pipeline start to finish.
    //
    // Drop zones, based on where inside the TARGET tile the release lands:
    // the top ~30% inserts the source before it, the bottom ~30% after it,
    // and the middle ~40% - the bulk of the tile - merges the two into a
    // folder (or files into one, if the target already is a folder). A
    // dragged FOLDER never merges (folders don't nest), so for a folder
    // source the split is just top-half/bottom-half, always a reorder.

    private enum GameDropZone { Before, After, Merge }

    private Point? _gameDragStartPoint;
    private Control? _gameDragCandidate;
    private bool _gameDragActive;
    private string? _gameDragToken;
    private Control? _gameDragSourceControl;
    private Control? _gameDragTargetControl;
    private GameDropZone _gameDragTargetZone;
    private Image? _gameDragGhost;
    private const double GameDragThreshold = 6;

    // Registered at the window level (Tunnel - see the constructor) rather
    // than per-button, so "sender" here is always the window; the actual
    // rail tile, if any, comes from walking up from e.Source (the specific
    // PathIcon/Image/TextBlock the press actually landed on).
    private void GameRailItem_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var tile = FindRailTileAncestor(e.Source as Control);
        if (tile is null) return;

        _gameDragCandidate = tile;
        _gameDragStartPoint = e.GetPosition(this);
    }

    private void GameRailItem_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_gameDragActive)
        {
            // The pointer is captured to the control the drag started on, so
            // this SAME handler keeps firing for every subsequent move no
            // matter what the cursor is actually over now - that's what makes
            // hit-testing against the live cursor position necessary here,
            // rather than trusting where the event says it originated.
            var point = e.GetPosition(this);
            UpdateGameDragTarget(point);
            PositionGameDragGhost(point);
            return;
        }

        if (_gameDragCandidate is null || _gameDragStartPoint is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _gameDragCandidate = null;
            _gameDragStartPoint = null;
            return;
        }

        var delta = e.GetPosition(this) - _gameDragStartPoint.Value;
        if (Math.Abs(delta.X) < GameDragThreshold && Math.Abs(delta.Y) < GameDragThreshold) return;

        var token = GameRailTokenFor(_gameDragCandidate);
        if (token is null)
        {
            _gameDragCandidate = null;
            _gameDragStartPoint = null;
            return;
        }

        _gameDragActive = true;
        _gameDragToken = token;
        _gameDragSourceControl = _gameDragCandidate;
        _gameDragCandidate = null;
        _gameDragStartPoint = null;

        // Snapshotted BEFORE dimming, so the floating ghost that follows the
        // cursor shows the tile at full brightness rather than doubly-faded
        // (once from this snapshot, again from the ghost's own opacity).
        _gameDragGhost = CreateGameDragGhost(_gameDragSourceControl);

        // Dimmed noticeably (not just hidden), so there's clear confirmation
        // something is actually being picked up - the previous 0.45 read as
        // barely different from resting.
        _gameDragSourceControl.Opacity = 0.3;
        Cursor = new Cursor(StandardCursorType.Hand);
        e.Pointer.Capture(_gameDragSourceControl);
        e.Handled = true;

        var startPoint = e.GetPosition(this);
        UpdateGameDragTarget(startPoint);
        PositionGameDragGhost(startPoint);
    }

    // A live VisualBrush of the source tile would keep reflecting its
    // Opacity as the drag proceeds (dimmed to 0.3 right after this runs),
    // so the ghost is a static bitmap snapshot taken now, while the tile is
    // still at full brightness.
    private static Image? CreateGameDragGhost(Control source)
    {
        var bounds = source.Bounds;
        var width = Math.Max(1, (int)Math.Ceiling(bounds.Width));
        var height = Math.Max(1, (int)Math.Ceiling(bounds.Height));
        var snapshot = new RenderTargetBitmap(new PixelSize(width, height));
        snapshot.Render(source);

        var overlay = OverlayLayer.GetOverlayLayer(source);
        if (overlay is null) return null;

        var ghost = new Image
        {
            Source = snapshot,
            Width = bounds.Width,
            Height = bounds.Height,
            Opacity = 0.9,
            IsHitTestVisible = false,
        };
        overlay.Children.Add(ghost);
        return ghost;
    }

    private void PositionGameDragGhost(Point windowPoint)
    {
        if (_gameDragGhost is null) return;
        Canvas.SetLeft(_gameDragGhost, windowPoint.X - _gameDragGhost.Width / 2);
        Canvas.SetTop(_gameDragGhost, windowPoint.Y - _gameDragGhost.Height / 2);
    }

    private void RemoveGameDragGhost()
    {
        if (_gameDragGhost is null) return;
        var overlay = OverlayLayer.GetOverlayLayer(this);
        overlay?.Children.Remove(_gameDragGhost);
        _gameDragGhost = null;
    }

    private void GameRailItem_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_gameDragActive)
        {
            e.Pointer.Capture(null);
            FinishGameDrag(e.GetPosition(this));
            e.Handled = true;
        }

        _gameDragCandidate = null;
        _gameDragStartPoint = null;
    }

    // The reorder/merge target the drag will land on - a bar on the target
    // tile's top or bottom edge for a reorder, a ring around the whole tile
    // for a merge/file-into (the floating ghost, see CreateGameDragGhost,
    // only shows what's being carried - this highlight is still what says
    // where it'll land). Only touches styling when the target or zone has
    // actually changed, so this can run on every pointer move without
    // constantly rewriting the same values.
    private void UpdateGameDragTarget(Point windowPoint)
    {
        var hit = this.InputHitTest(windowPoint) as Control;
        var target = FindRailTileAncestor(hit);
        if (target is not null && ReferenceEquals(target, _gameDragSourceControl)) target = null;

        // A direct hit-test only resolves when the cursor is literally over
        // another tile's bounds - the gap between tiles, or past the top/
        // bottom of the rail, used to leave the target unresolved and the
        // drag looking like it wasn't doing anything. Falling back to the
        // nearest tile by vertical distance (the rail is a single column,
        // so Y alone identifies the right neighbor) makes a reorder register
        // anywhere near the rail. Bounded to the rail's own horizontal
        // extent so a drag that's left the sidebar entirely (over the main
        // content pane, say) still correctly resolves to "no target" instead
        // of always snapping to whichever rail tile is nearest vertically.
        if (target is null && IsWithinGameRailBounds(windowPoint))
        {
            target = FindNearestGameRailTile(windowPoint);
        }

        var zone = target is null ? GameDropZone.Before : ComputeDropZone(target, windowPoint);
        if (ReferenceEquals(target, _gameDragTargetControl) && zone == _gameDragTargetZone) return;

        ClearGameDragHighlight(_gameDragTargetControl);
        _gameDragTargetControl = target;
        _gameDragTargetZone = zone;
        if (target is not null) ApplyGameDragHighlight(target, zone);
    }

    // Horizontal containment only, deliberately - the nearest-tile fallback
    // below already handles a cursor above the top tile or below the bottom
    // one by distance, so the only thing worth gating here is a drag that's
    // left the rail's COLUMN entirely (e.g. drifted over the main content
    // pane), which shouldn't snap to whatever rail tile happens to be
    // nearest vertically.
    private bool IsWithinGameRailBounds(Point windowPoint)
    {
        var topLeft = GameRailContainer.TranslatePoint(new Point(0, 0), this);
        if (topLeft is null) return false;
        return windowPoint.X >= topLeft.Value.X && windowPoint.X <= topLeft.Value.X + GameRailContainer.Bounds.Width;
    }

    private Control? FindNearestGameRailTile(Point windowPoint)
    {
        Control? nearest = null;
        var nearestDistance = double.MaxValue;
        foreach (var candidate in this.GetVisualDescendants().OfType<Button>())
        {
            if (candidate.DataContext is not (FilterOptionViewModel or GameRailFolderViewModel)) continue;
            if (ReferenceEquals(candidate, _gameDragSourceControl)) continue;

            var topLeft = candidate.TranslatePoint(new Point(0, 0), this);
            if (topLeft is null) continue;
            var bounds = new Rect(topLeft.Value, candidate.Bounds.Size);

            var distance = windowPoint.Y < bounds.Top ? bounds.Top - windowPoint.Y
                : windowPoint.Y > bounds.Bottom ? windowPoint.Y - bounds.Bottom
                : 0;
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = candidate;
            }
        }
        return nearest;
    }

    private static IBrush GameDragAccentBrush => Application.Current?.Resources["AccentBrush"] as IBrush ?? Brushes.CornflowerBlue;

    private static void ApplyGameDragHighlight(Control target, GameDropZone zone)
    {
        if (target is not Button button) return;
        button.BorderBrush = GameDragAccentBrush;
        button.BorderThickness = zone switch
        {
            GameDropZone.Before => new Thickness(0, 3, 0, 0),
            GameDropZone.After => new Thickness(0, 0, 0, 3),
            _ => new Thickness(2),
        };
    }

    // ClearValue rather than setting a hardcoded "off" value - restores
    // whatever railIconButton's own style would normally supply (0 thickness,
    // no explicit brush) instead of assuming what that is.
    private static void ClearGameDragHighlight(Control? target)
    {
        if (target is not Button button) return;
        button.ClearValue(Button.BorderBrushProperty);
        button.ClearValue(Button.BorderThicknessProperty);
    }

    private void FinishGameDrag(Point releasePoint)
    {
        var sourceToken = _gameDragToken;
        var sourceControl = _gameDragSourceControl;
        var targetControl = _gameDragTargetControl;
        var zone = _gameDragTargetZone;

        ClearGameDragHighlight(targetControl);
        Cursor = Cursor.Default;
        RemoveGameDragGhost();

        _gameDragActive = false;
        _gameDragToken = null;
        _gameDragSourceControl = null;
        _gameDragTargetControl = null;

        if (sourceControl is not null) sourceControl.Opacity = 1;
        if (ViewModel is null || sourceToken is null) return;

        if (targetControl is not null)
        {
            ApplyGameDrag(sourceToken, targetControl, zone);
            return;
        }

        // No target under the cursor at release. If that's because the
        // pointer never really left the source (dragged out and back), treat
        // it as a cancel rather than shoving the game to the end of the rail
        // for what amounted to no real move.
        if (sourceControl is not null && IsPointWithin(sourceControl, releasePoint)) return;
        ApplyGameDragToEnd(sourceToken);
    }

    private bool IsPointWithin(Control control, Point windowPoint)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), this);
        if (topLeft is null) return false;
        return new Rect(topLeft.Value, control.Bounds.Size).Contains(windowPoint);
    }

    // Where in TARGET's own bounds windowPoint falls, top to bottom - see the
    // region comment above for what each third means.
    private GameDropZone ComputeDropZone(Control target, Point windowPoint)
    {
        var topLeft = target.TranslatePoint(new Point(0, 0), this) ?? default;
        var height = target.Bounds.Height;
        var fraction = height > 0 ? (windowPoint.Y - topLeft.Y) / height : 0.5;

        var draggingFolder = _gameDragToken is not null && _gameDragToken.StartsWith("folder:", StringComparison.Ordinal);
        if (draggingFolder) return fraction <= 0.5 ? GameDropZone.Before : GameDropZone.After;

        // A folder target gets wider Before/After margins than a loose game
        // does - reordering a game past an EXISTING folder is the far more
        // common intent than merging into it, but the tight 30% margins
        // (about 13px on a 44px tile) made landing a reorder past a folder
        // fiddly, tipping into "merge into folder" more often than intended.
        var targetIsFolder = target.DataContext is GameRailFolderViewModel;
        var margin = targetIsFolder ? 0.4 : 0.3;
        if (fraction < margin) return GameDropZone.Before;
        if (fraction > 1 - margin) return GameDropZone.After;
        return GameDropZone.Merge;
    }

    private static Control? FindRailTileAncestor(Control? control)
    {
        var current = control;
        while (current is not null)
        {
            if (current is Button && current.DataContext is FilterOptionViewModel or GameRailFolderViewModel) return current;
            current = current.GetVisualParent() as Control;
        }
        return null;
    }

    private void ApplyGameDrag(string sourceToken, Control targetControl, GameDropZone zone)
    {
        if (ViewModel is null) return;

        if (targetControl.DataContext is GameRailFolderViewModel targetFolder)
        {
            if (TryParseGameRailGameToken(sourceToken, out var sourceGameKey))
            {
                // Only the middle band ("Merge") means "file into me" - top/
                // bottom now reorder the game as a top-level entry relative
                // to the folder instead, same as dropping it near a loose
                // game already does. RelocateGame has no "before this
                // FOLDER" targeting of its own, so this moves the game to
                // top level first (also handles removing it from wherever
                // it currently lives, including a different folder) and
                // then repositions that top-level token precisely.
                if (zone == GameDropZone.Merge)
                {
                    ViewModel.RelocateGame(sourceGameKey, targetFolder.Id, null);
                }
                else
                {
                    var beforeToken = zone == GameDropZone.After ? NextTopLevelTokenAfter("folder:" + targetFolder.Id) : "folder:" + targetFolder.Id;
                    ViewModel.RelocateGame(sourceGameKey, null, null);
                    ViewModel.RelocateTopLevelEntry("game:" + sourceGameKey, beforeToken);
                }
            }
            else if (TryParseGameRailFolderToken(sourceToken, out var sourceFolderId) && !string.Equals(sourceFolderId, targetFolder.Id, StringComparison.OrdinalIgnoreCase))
            {
                var beforeToken = zone == GameDropZone.After ? NextTopLevelTokenAfter("folder:" + targetFolder.Id) : "folder:" + targetFolder.Id;
                ViewModel.RelocateTopLevelEntry("folder:" + sourceFolderId, beforeToken);
            }
            return;
        }

        if (targetControl.DataContext is not FilterOptionViewModel targetGame) return;
        var enclosingFolder = FindEnclosingFolder(targetControl);

        if (TryParseGameRailFolderToken(sourceToken, out var draggedFolderId))
        {
            // Folders only ever reorder among top-level entries - dropping one
            // on a game that's inside another folder has nowhere sensible to
            // land (folders don't nest), so it's ignored.
            if (enclosingFolder is not null) return;
            var beforeToken = zone == GameDropZone.After ? NextTopLevelTokenAfter("game:" + targetGame.Key) : "game:" + targetGame.Key;
            ViewModel.RelocateTopLevelEntry("folder:" + draggedFolderId, beforeToken);
            return;
        }

        if (!TryParseGameRailGameToken(sourceToken, out var sourceKey)) return;
        if (string.Equals(sourceKey, targetGame.Key, StringComparison.OrdinalIgnoreCase)) return;

        switch (zone)
        {
            case GameDropZone.Merge when enclosingFolder is not null:
                // Target already belongs to a folder - join it there instead
                // of trying to nest a second folder inside it.
                ViewModel.RelocateGame(sourceKey, enclosingFolder.Id, null);
                break;
            case GameDropZone.Merge:
                // Anchored on the TARGET (goes first into the new folder) -
                // dropping A onto B should read as "B absorbed A", landing
                // where B was, not where A came from.
                ViewModel.CreateGameFolder(new[] { targetGame.Key, sourceKey });
                break;
            case GameDropZone.Before:
                ViewModel.RelocateGame(sourceKey, enclosingFolder?.Id, targetGame.Key);
                break;
            case GameDropZone.After:
                var afterKey = enclosingFolder is null
                    ? NextTopLevelGameKeyAfter(targetGame.Key)
                    : NextFolderGameKeyAfter(enclosingFolder, targetGame.Key);
                ViewModel.RelocateGame(sourceKey, enclosingFolder?.Id, afterKey);
                break;
        }
    }

    private void ApplyGameDragToEnd(string sourceToken)
    {
        if (ViewModel is null) return;
        if (TryParseGameRailGameToken(sourceToken, out var sourceKey))
        {
            ViewModel.RelocateGame(sourceKey, destinationFolderId: null, beforeGameKey: null);
        }
        else if (TryParseGameRailFolderToken(sourceToken, out _))
        {
            ViewModel.RelocateTopLevelEntry(sourceToken, beforeToken: null);
        }
    }

    // The top-level token (game or folder) rendered immediately after the
    // given one, or null if it's last - used to express "insert AFTER target"
    // in terms RelocateTopLevelEntry already understands ("insert before X").
    private string? NextTopLevelTokenAfter(string token)
    {
        if (ViewModel is null) return null;
        var entries = ViewModel.GameRailEntries;
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(GameRailTokenForEntry(entries[i]), token, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < entries.Count ? GameRailTokenForEntry(entries[i + 1]) : null;
            }
        }
        return null;
    }

    // Same idea for a GAME landing at the top level specifically - null when
    // the target is last, or when the very next entry is a folder rather than
    // a game (RelocateGame's beforeGameKey only understands games), in which
    // case the source just appends at the end instead of slotting exactly
    // between the two. A minor imprecision in that one case, not worth a
    // bigger API for.
    private string? NextTopLevelGameKeyAfter(string gameKey)
    {
        if (ViewModel is null) return null;
        var entries = ViewModel.GameRailEntries;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is FilterOptionViewModel game && string.Equals(game.Key, gameKey, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < entries.Count && entries[i + 1] is FilterOptionViewModel next ? next.Key : null;
            }
        }
        return null;
    }

    // Within a folder every entry is a game, so this one's always exact.
    private static string? NextFolderGameKeyAfter(GameRailFolderViewModel folder, string gameKey)
    {
        for (var i = 0; i < folder.Games.Count; i++)
        {
            if (string.Equals(folder.Games[i].Key, gameKey, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < folder.Games.Count ? folder.Games[i + 1].Key : null;
            }
        }
        return null;
    }

    private static string? GameRailTokenForEntry(object entry) => entry switch
    {
        FilterOptionViewModel game => "game:" + game.Key,
        GameRailFolderViewModel folder => "folder:" + folder.Id,
        _ => null
    };

    private static string? GameRailTokenFor(Control control) => GameRailTokenForEntry(control.DataContext!);

    private static bool TryParseGameRailGameToken(string token, out string key)
    {
        if (token.StartsWith("game:", StringComparison.Ordinal))
        {
            key = token["game:".Length..];
            return true;
        }
        key = string.Empty;
        return false;
    }

    private static bool TryParseGameRailFolderToken(string token, out string id)
    {
        if (token.StartsWith("folder:", StringComparison.Ordinal))
        {
            id = token["folder:".Length..];
            return true;
        }
        id = string.Empty;
        return false;
    }

    // Walks up from a rail control to find the folder it's rendered inside
    // (null for anything at the top level) - how a drop target's own
    // location in the rail is determined, regardless of how deep the
    // DataTemplate nesting that put it there actually is.
    private static GameRailFolderViewModel? FindEnclosingFolder(Control control)
    {
        foreach (var ancestor in control.GetVisualAncestors())
        {
            if (ancestor is Control ancestorControl && ancestorControl.DataContext is GameRailFolderViewModel folder) return folder;
        }
        return null;
    }

    private void GameRailFolder_OnClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is GameRailFolderViewModel folder) folder.ToggleExpanded();
    }

    // Rebuilds the dynamic parts of a game's context menu right before it
    // shows: the "Move to folder" submenu (which folders exist changes
    // constantly) and whether "Remove from folder" applies to this
    // particular game at all.
    private void GameContextMenu_OnOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (ViewModel is null) return;
        if (sender is not ContextMenu contextMenu) return;
        if (contextMenu.PlacementTarget?.DataContext is not FilterOptionViewModel option) return;

        var currentFolderId = ViewModel.FindContainingFolderId(option.Key);

        if (contextMenu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, "MoveToFolder")) is { } moveSubmenu)
        {
            moveSubmenu.Items.Clear();

            var newFolder = new MenuItem { Header = "New Folder..." };
            newFolder.Click += async (_, _) => await CreateGameFolderViaPromptAsync(option.Key);
            moveSubmenu.Items.Add(newFolder);

            var otherFolders = ViewModel.GameRailEntries.OfType<GameRailFolderViewModel>()
                .Where(folder => !string.Equals(folder.Id, currentFolderId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (otherFolders.Length > 0) moveSubmenu.Items.Add(new Separator());
            foreach (var folder in otherFolders)
            {
                var item = new MenuItem { Header = folder.Name };
                var folderId = folder.Id;
                item.Click += (_, _) => ViewModel.RelocateGame(option.Key, folderId, null);
                moveSubmenu.Items.Add(item);
            }
        }

        if (contextMenu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, "RemoveFromFolder")) is { } removeItem)
        {
            removeItem.IsVisible = currentFolderId is not null;
        }
    }

    private async Task CreateGameFolderViaPromptAsync(string gameKey)
    {
        if (ViewModel is null) return;
        var name = await PromptRenameAsync(gameKey, "New folder", "Folder name");
        if (string.IsNullOrWhiteSpace(name)) return;
        ViewModel.CreateGameFolder(new[] { gameKey }, name);
    }

    private void RemoveGameFromFolderMenuItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is not FilterOptionViewModel option) return;
        ViewModel.RelocateGame(option.Key, destinationFolderId: null, beforeGameKey: null);
    }

    private async void RenameFolderMenuItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is not GameRailFolderViewModel folder) return;
        var newName = await PromptRenameAsync(folder.Name, "Rename folder", "Folder name");
        if (string.IsNullOrWhiteSpace(newName)) return;
        ViewModel.RenameGameFolder(folder.Id, newName);
    }

    private void UngroupFolderMenuItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is not GameRailFolderViewModel folder) return;
        ViewModel.UngroupGameFolder(folder.Id);
    }

    private async void RenameGameMenuItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        // The MenuItem inherits the rail button's DataContext, which is the
        // filter row for that game.
        if ((sender as Control)?.DataContext is not FilterOptionViewModel option) return;

        var newName = await PromptRenameAsync(option.Key, "Rename game", "Game name");
        if (string.IsNullOrWhiteSpace(newName)) return;

        var (renamed, failed) = await ViewModel.RenameGameAsync(option.Key, newName);
        // Only surfaced when something actually went wrong - a clean rename
        // speaks for itself in the sidebar a moment later.
        if (failed > 0)
        {
            await ShowMessageAsync(
                "Rename incomplete",
                $"Renamed {renamed} clip(s) to \"{newName}\", but {failed} could not be moved - they're probably open in another program. " +
                "Those clips still show under the old name; renaming again once they're free will finish the job.");
        }
    }

    internal async void RefreshGameIconsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        await ViewModel.RefreshGameIconsAsync();
        // The harvest sweep is rate-limited to once every 30s and would
        // otherwise sit out the window right after a wipe - the icons of games
        // running RIGHT NOW are the cheapest ones to get back.
        _lastIconSweepUtc = DateTime.MinValue;
        HarvestGameIcons();
    }

    private void HelpSupportButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || ViewModel.IsHelpVisible) return;
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings(returnToEditor: false);
        ViewModel.CloseSharedClips();
        ViewModel.OpenHelp();
    }

    private void SharedClipsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || ViewModel.IsSharedClipsVisible) return;
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings(returnToEditor: false);
        if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
        CloseEditorForNavigation();
        ViewModel.OpenSharedClips();
    }

    private async Task ReadChangelogAsync()
    {
        try
        {
            var (whatsNew, fixes) = await AppUpdateService.GetCurrentVersionNotesAsync();
            await ShowUpdateDialogAsync(CreateUpToDateDialog(whatsNew, fixes, changelog: true));
        }
        catch (Exception error)
        {
            AppLog.Error("Load current release notes failed", error);
            await ShowUpdateDialogAsync(CreateUpToDateDialog([], [], changelog: true));
        }
    }

    internal async Task RunHelpActionAsync(HelpSupportAction action)
    {
        try
        {
            switch (action)
            {
                case HelpSupportAction.Changelog: await ReadChangelogAsync(); break;
                case HelpSupportAction.Updates: await CheckUpdatesAsync(); break;
                case HelpSupportAction.Faq: OpenSupportUrl("https://clypdat.xyz/#faq"); break;
                case HelpSupportAction.Bug: ReportBug(); break;
                case HelpSupportAction.Feature: SuggestFeature(); break;
                case HelpSupportAction.Discord: OpenSupportUrl("https://discord.gg/jt3eJf238t"); break;
                case HelpSupportAction.Diagnostics: await ExportCaptureDiagnosticsAsync(); break;
                case HelpSupportAction.SendDiagnostics: await ShowSendDiagnosticsAsync(); break;
                case HelpSupportAction.Logs: AppLog.OpenFolder(); break;
            }
        }
        catch (Exception error)
        {
            AppLog.Error($"Help action {action} failed", error);
            await ShowMessageAsync("Could not complete action", $"Please try again.\n\n{error.Message}");
        }
    }

    private void ReportBug()
    {
        var body = SupportIssueDrafts.Bug(AppUpdateService.CurrentVersion.ToString(), GetBuildIdentifier(),
            System.Runtime.InteropServices.RuntimeInformation.OSDescription, ViewModel?.Settings);
        OpenIssueDraft("Bug report", body);
    }

    private void SuggestFeature()
    {
        var body = SupportIssueDrafts.Feature(AppUpdateService.CurrentVersion.ToString(), GetBuildIdentifier());
        OpenIssueDraft("Feature request", body);
    }

    private static string GetBuildIdentifier() => System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private void OpenIssueDraft(string title, string body) => OpenSupportUrl($"https://github.com/ClypLabs/ClypDat/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}");

    private void OpenSupportUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error)
        {
            AppLog.Error("Open support link failed", error);
            _ = ShowMessageAsync("Could not open link", $"ClypDat could not open this link. Copy it into your browser:\n\n{url}");
        }
    }

    private void LibraryStorageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.Settings.LibraryFolder)) return;
        ExplorerService.Open(ViewModel.Settings.LibraryFolder, selectFile: false);
    }

    private async void FolderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select library folder",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault();
        if (folder?.Path.LocalPath is { Length: > 0 } path)
        {
            await ViewModel!.LoadLibraryFolderAsync(path);
        }
    }

    private async void RefreshButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RefreshLibraryAsync();
        }
    }

    private void Window_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // The hover bar is a separate top-level window sized and placed
        // against the video pane, and dragging a window edge fires this
        // continuously - trying to keep a second native window matched to a
        // rect that's changing every frame is what makes it tear, lag behind
        // and end up misplaced. Drop it for the duration instead: the poll
        // brings it straight back, correctly placed, once the drag stops and
        // the layout has settled.
        SuspendHoverControlsForResize();
        BeginLibraryMotion(resizing: true);
        CaptureLibraryResizeAnchor();
        if (ViewModel?.IsLibraryVisible == true && _libraryResizeAnchor is not null)
        {
            QueueLibraryResizeAnchorRestore();
            ResetLibraryResizeAnchorSettleTimer();
        }
        else if (ViewModel?.IsLibraryVisible != true && _libraryReturnAnchor is not null)
        {
            // Library is collapsed right now (editor's open) - it won't see
            // its own SizeChanged/reflow until it becomes visible again, so
            // just flag that a restore is owed once that happens (see the
            // IsEditorVisible handler above) instead of trying to act now.
            _libraryReturnAnchorDirty = true;
        }

        QueueLibraryLayoutUpdate();
        UpdateTimelineChrome();
    }

    // The editor deliberately does NOT touch the window's size. It used to:
    // collapsing audio lanes to their compact height shrank the window by the
    // exact amount saved, so the video row kept its pixel height instead of
    // growing. That meant opening a clip resized the app out from under the
    // user, and dragged MinHeight down with it. The window is the user's to
    // size - whatever height the lanes give back now goes to the star-sized
    // video row, the same way every other panel in this window behaves.

    private void CaptureLibraryResizeAnchor()
    {
        if (ViewModel?.IsLibraryVisible != true) return;
        if (_libraryResizeAnchor is not null) return;
        _libraryResizeAnchor = ComputeLibraryAnchor();
    }

    private LibraryViewportAnchor? ComputeLibraryAnchor()
    {
        if (ViewModel is null || ViewModel.LibraryProjection.VisibleCount == 0) return null;
        return ViewModel.LibraryProjection.CaptureAnchor(
            LibraryScrollViewer.Offset.Y, ViewModel.StartupLibraryRowPitch, ViewModel.CardColumns);
    }

    private void CompleteLibraryLayoutPass()
    {
        if (_libraryReturnAnchorRestore is { } returnAnchor)
        {
            _libraryReturnAnchorRestore = null;
            RestoreLibraryResizeAnchor(returnAnchor);
        }

        if (!_libraryResizeAnchorRestorePending) return;
        _libraryResizeAnchorRestorePending = false;
        RestoreLibraryResizeAnchor(_libraryResizeAnchor);
    }

    private void StartLibraryReturnTiming(string source)
    {
        _libraryReturnClock.Restart();
        _libraryReturnSource = source;
        _libraryReturnFramePending = false;
        _libraryReturnTimingGeneration++;
        Dispatcher.UIThread.Post(TryCompleteLibraryReturnTiming, DispatcherPriority.Loaded);
    }

    private void TryCompleteLibraryReturnTiming()
    {
        if (_libraryReturnSource is null
            || _libraryReturnFramePending
            || ViewModel?.IsLibraryVisible != true
            || LibraryScrollViewer.Bounds.Width <= 0
            || LibraryScrollViewer.Viewport.Height <= 0) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        _libraryReturnFramePending = true;
        var generation = _libraryReturnTimingGeneration;
        topLevel.RequestAnimationFrame(_ =>
        {
            if (generation != _libraryReturnTimingGeneration
                || _libraryReturnSource is null
                || ViewModel?.IsLibraryVisible != true) return;

            AppLog.Info($"Library return: source={_libraryReturnSource}, clips={ViewModel.AllClips.Count}, realizedRows={_libraryRowRealization.Rows.Count}, activeClips={_activeLibraryClips.Count}, elapsed={_libraryReturnClock.ElapsedMilliseconds}ms.");
            _libraryReturnSource = null;
            _libraryReturnFramePending = false;
        });
    }

    private void LibraryCardPanel_OnMetricsChanged(object? sender, LibraryCardLayout layout) =>
        ViewModel?.UpdateCardLayout(layout);

    private void QueueLibraryLayoutUpdate()
    {
        if (_libraryLayoutUpdateQueued) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            Dispatcher.UIThread.Post(ApplyLibraryLayoutUpdate, DispatcherPriority.Loaded);
            _libraryLayoutUpdateQueued = true;
            return;
        }
        _libraryLayoutUpdateQueued = true;
        topLevel.RequestAnimationFrame(_ => ApplyLibraryLayoutUpdate());
    }

    private void ApplyLibraryLayoutUpdate()
    {
        _libraryLayoutUpdateQueued = false;
        if (LibraryScrollViewer.Bounds.Width > 0)
            ViewModel?.UpdateCardLayout(LibraryCardLayoutCalculator.Calculate(
                LibraryScrollViewer.Bounds.Width, ViewModel.ScaleClipsWithWindow));
        CompleteLibraryLayoutPass();
        UpdateRealizedLibraryClips();
        TryCompleteLibraryReturnTiming();
        TryCompleteInitialLibraryLayout();
        QueueDateScrubberRebuild();
    }

    private void LibraryItemsControl_OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container.DataContext is not LibraryGridRow row) return;
        _libraryRowRealization.Prepared(e.Container, row);
        UpdateRealizedLibraryClips();
        if (_libraryResizeActive)
            Dispatcher.UIThread.Post(() => SetRealizedLibraryCardShadows(false), DispatcherPriority.Loaded);
        TryCompleteInitialLibraryLayout();
    }

    private void LibraryItemsControl_OnContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (!_libraryRowRealization.Cleared(e.Container)) return;
        UpdateRealizedLibraryClips();
    }

    private bool _libraryThumbnailsSuspended;
    private bool _libraryThumbnailResumePending;
    private DispatcherTimer? _hiddenLibraryThumbnailReleaseTimer;

    private void ScheduleHiddenLibraryThumbnailRelease()
    {
        if (_hiddenLibraryThumbnailReleaseTimer is null)
        {
            _hiddenLibraryThumbnailReleaseTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(20)
            };
            _hiddenLibraryThumbnailReleaseTimer.Tick += (_, _) =>
            {
                _hiddenLibraryThumbnailReleaseTimer?.Stop();
                if (!_libraryThumbnailsSuspended || ViewModel?.IsLibraryVisible != false) return;
                foreach (var clip in _activeLibraryClips) clip.ReleaseInactivePreviewImage();
                // Editor trims retain audio and overlay caches. Library pixels
                // have their own idle lifetime once this navigation has settled.
                CardThumbnailCache.Clear();
                MemoryTrimmer.RequestTrim("hidden library thumbnails released");
            };
        }
        _hiddenLibraryThumbnailReleaseTimer.Start();
    }

    private void UpdateRealizedLibraryClips()
    {
        if (ViewModel?.IsLibraryVisible != true)
        {
            _libraryThumbnailsSuspended = true;
            foreach (var clip in _activeLibraryClips.ToArray())
            {
                var retained = ViewModel?.AllClips.Contains(clip) == true && clip.IsVisibleInLibrary;
                clip.SetPreviewLifecycle(retained, active: false);
                _clipHoverPreview.StopIfActive(clip, "library suspended");
                CancelEditorHoverWarmup(clip.Path);
                if (!retained) _activeLibraryClips.Remove(clip);
            }
            // Keep immediate navigation warm, then let the bounded cache own
            // these pixels. The card set still preserves the return viewport.
            if (_activeLibraryClips.Count > 0) ScheduleHiddenLibraryThumbnailRelease();
            return;
        }
        _hiddenLibraryThumbnailReleaseTimer?.Stop();
        if (_libraryThumbnailsSuspended)
        {
            // Keep the previous viewport until return layout restores its scroll
            // anchor. Container clearing/preparation can arrive during navigation.
            foreach (var clip in _activeLibraryClips) clip.SetPreviewLifecycle(true, active: true);
            if (!_libraryThumbnailResumePending)
            {
                _libraryThumbnailResumePending = true;
                RequestAnimationFrame(_ =>
                {
                    _libraryThumbnailResumePending = false;
                    if (ViewModel?.IsLibraryVisible != true) return;
                    _libraryThumbnailsSuspended = false;
                    UpdateRealizedLibraryClips();
                });
            }
            return;
        }
        HashSet<ClipCardViewModel> next = _libraryRowRealization.Rows
            .Where(row => row.IsRealized && ViewModel.LibraryRows.Contains(row))
            .SelectMany(row => row.ProjectedClips).ToHashSet();
        foreach (var clip in _activeLibraryClips.Except(next).ToArray())
        {
            _clipHoverPreview.StopIfActive(clip, "row unrealized");
            CancelEditorHoverWarmup(clip.Path);
            clip.SetPreviewVisible(false);
            _activeLibraryClips.Remove(clip);
        }
        foreach (var clip in next)
        {
            clip.SetPreviewLifecycle(true, active: true);
            _activeLibraryClips.Add(clip);
        }
    }

    private void BeginLibraryMotion(bool resizing)
    {
        if (ViewModel?.IsLibraryVisible != true) return;
        _libraryMotionGate.Begin();
        _clipHoverPreview.Stop(resizing ? "library resize" : "library scroll");
        CancelEditorHoverWarmup();
        if (resizing && !_libraryResizeActive)
        {
            _libraryResizeActive = true;
            SetRealizedLibraryCardShadows(false);
        }
        if (_libraryMotionSettleTimer is null)
        {
            _libraryMotionSettleTimer = new DispatcherTimer { Interval = LibraryMotionSettle };
            _libraryMotionSettleTimer.Tick += (_, _) => CompleteLibraryMotion();
        }
        _libraryMotionSettleTimer.Stop();
        _libraryMotionSettleTimer.Start();
    }

    private void CompleteLibraryMotion()
    {
        _libraryMotionSettleTimer?.Stop();
        if (_libraryResizeActive)
        {
            _libraryResizeActive = false;
            SetRealizedLibraryCardShadows(true);
        }
        var control = _hoveredLibraryCard;
        var clip = _hoveredLibraryClip;
        var canResume = control is { IsPointerOver: true }
            && control.IsAttachedToVisualTree()
            && clip is not null
            && ViewModel?.IsLibraryVisible == true
            && _activeLibraryClips.Contains(clip)
            && ReferenceEquals(control.DataContext, clip);
        if (!_libraryMotionGate.TrySettle(_libraryMotionGate.Generation, canResume) || control is null || clip is null) return;
        RequestLibraryHoverPreview(control, clip);
    }

    private void SetRealizedLibraryCardShadows(bool enabled)
    {
        var shadows = enabled ? BoxShadows.Parse("0 6 18 -6 #66000000") : default;
        foreach (var container in LibraryItemsControl.GetRealizedContainers() ?? Enumerable.Empty<Control>())
        foreach (var surface in container.GetVisualDescendants().OfType<Border>().Where(border => border.Name == "LibraryClipCardSurface"))
            surface.BoxShadow = shadows;
    }

    private void LibraryScrollViewer_OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        LibraryLoadingTilesOverlay.ScrollOffsetY = LibraryScrollViewer.Offset.Y;
        UpdateDateScrubberThumb();
        UpdateScrollToTopButtonVisibility();
        if (e.ExtentDelta.X != 0 || e.ExtentDelta.Y != 0 || e.ViewportDelta.X != 0 || e.ViewportDelta.Y != 0)
        {
            QueueDateScrubberRebuild();
            QueueLibraryLayoutUpdate();
        }
        if (e.OffsetDelta.Y == 0) return;
        BeginLibraryMotion(resizing: false);

        if (_libraryResizeExpectedOffsetY is double expectedOffsetY)
        {
            _libraryResizeExpectedOffsetY = null;
            if (Math.Abs(LibraryScrollViewer.Offset.Y - expectedOffsetY) <= LibraryScrollOffsetTolerance) return;
        }

        if (e.ExtentDelta.X != 0 || e.ExtentDelta.Y != 0 || e.ViewportDelta.X != 0 || e.ViewportDelta.Y != 0) return;

        // User wheel, keyboard, and date-scrubber navigation become the next
        // resize baseline. Extent/layout changes are revalidated on resize.
        ClearLibraryResizeAnchor();
    }

    private void UpdateScrollToTopButtonVisibility()
    {
        if (ViewModel is null) return;
        ViewModel.ShowScrollToTopButton = LibraryScrollViewer.Offset.Y > ScrollToTopButtonThreshold;
    }

    private void ScrollToTopButton_OnClick(object? sender, RoutedEventArgs e) => AnimateLibraryScrollToTop();

    private void LibraryScrollViewer_OnMotionWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0) BeginLibraryMotion(resizing: false);
    }

    // Eased Offset animation, stepped off TopLevel.RequestAnimationFrame
    // rather than a plain DispatcherTimer - a fixed-interval timer isn't
    // synced to the compositor's actual frame clock (and assumes 60Hz),
    // so its ticks drift against real vsync and the scroll reads as
    // jittery instead of smooth. RequestAnimationFrame's callback gets the
    // real frame timestamp, so progress tracks actual elapsed time exactly
    // regardless of refresh rate or scheduling jitter.
    private int _scrollToTopAnimationId;

    private void AnimateLibraryScrollToTop()
    {
        var startOffsetY = LibraryScrollViewer.Offset.Y;
        if (startOffsetY <= 0) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            LibraryScrollViewer.Offset = new Vector(LibraryScrollViewer.Offset.X, 0);
            return;
        }

        // Bumping this invalidates any still-running loop from a previous
        // click (e.g. clicked again mid-animation) without needing to track
        // or cancel the old callback directly.
        var animationId = ++_scrollToTopAnimationId;
        TimeSpan? startTime = null;

        void Step(TimeSpan frameTime)
        {
            if (animationId != _scrollToTopAnimationId) return;
            startTime ??= frameTime;
            var t = Math.Min(1.0, (frameTime - startTime.Value).TotalMilliseconds / ScrollToTopDuration.TotalMilliseconds);
            var eased = 1 - Math.Pow(1 - t, 3);
            LibraryScrollViewer.Offset = new Vector(LibraryScrollViewer.Offset.X, startOffsetY * (1 - eased));
            if (t < 1.0) topLevel.RequestAnimationFrame(Step);
        }

        topLevel.RequestAnimationFrame(Step);
    }

    private void QueueLibraryResizeAnchorRestore()
    {
        if (_libraryResizeAnchor is null) return;
        _libraryResizeAnchorRestorePending = true;
    }

    private void ResetLibraryResizeAnchorSettleTimer()
    {
        if (_libraryResizeAnchor is null) return;

        _libraryResizeAnchorGeneration++;
        if (_libraryResizeAnchorSettleTimer is null)
        {
            _libraryResizeAnchorSettleTimer = new DispatcherTimer { Interval = LibraryResizeAnchorSettle };
            _libraryResizeAnchorSettleTimer.Tick += LibraryResizeAnchorSettleTimer_OnTick;
        }

        _libraryResizeAnchorSettleTimer.Stop();
        _libraryResizeAnchorSettleTimer.Start();
    }

    private void LibraryResizeAnchorSettleTimer_OnTick(object? sender, EventArgs e)
    {
        _libraryResizeAnchorSettleTimer?.Stop();
        var generation = _libraryResizeAnchorGeneration;
        if (generation != _libraryResizeAnchorGeneration) return;
        RestoreLibraryResizeAnchor(_libraryResizeAnchor);
        ClearLibraryResizeAnchor();
    }

    private bool RestoreLibraryResizeAnchor(LibraryViewportAnchor? anchor)
    {
        if (anchor is null || ViewModel is null || LibraryScrollViewer.Viewport.Height <= 0) return false;
        var maxOffset = Math.Max(0, LibraryScrollViewer.Extent.Height - LibraryScrollViewer.Viewport.Height);
        var targetOffset = ViewModel.LibraryProjection.ResolveAnchor(
            anchor.Value, ViewModel.StartupLibraryRowPitch, ViewModel.CardColumns, maxOffset);
        LibraryScrollViewer.Offset = new Vector(LibraryScrollViewer.Offset.X, targetOffset);
        _libraryResizeExpectedOffsetY = LibraryScrollViewer.Offset.Y;
        return true;
    }

    private void ClearLibraryResizeAnchor()
    {
        _libraryResizeAnchor = null;
        _libraryResizeExpectedOffsetY = null;
    }

    // ---- Library date scrubber ----------------------------------------
    // Replaces the library scrollbar with projection-derived date markers and
    // a viewport thumb. Row index and stable row pitch avoid visual-tree scans.
    private bool _scrubberRebuildQueued;
    private bool _draggingScrubber;
    private bool _scrubberOffsetQueued;
    private double _pendingScrubberOffsetY;
    private int _activeScrubberDateIndex = -1;
    // Where inside the thumb the drag started, so the thumb keeps its grab
    // point under the cursor instead of snapping its top (or center) there.
    private double _scrubberGrabOffset;
    // Keyed on everything marker layout depends on.
    private (double Extent, double Viewport, double Track, int VisibleClips) _scrubberSignature = (-1, -1, -1, -1);
    private const double ScrubberTrackHeightBucket = 8;
    // Each distinct date, the content offset it starts at, and how many
    // visible clips fall on it - backs both the thumb's own bubble (whichever
    // date the viewport currently sits in) and the hover bubble/line
    // indicators (whichever date the CURSOR currently sits over).
    private readonly List<(string Text, double ContentY, int Count)> _scrubberDates = new();
    // One tick per date, added/removed in RebuildDateScrubber - lets the
    // track itself show where each day's clips start, not just the single
    // date the thumb or cursor currently happens to be over.
    private readonly List<Border> _scrubberTicks = new();
    private const double ScrubberTickTopInset = 5;
    private const double ScrubberTickRailOverlap = 3;

    private void QueueDateScrubberRebuild()
    {
        if (_scrubberRebuildQueued) return;
        _scrubberRebuildQueued = true;
        // Loaded priority so this runs after the layout pass that prompted
        // it - measuring before that gives every card an offset of 0.
        Dispatcher.UIThread.Post(() =>
        {
            _scrubberRebuildQueued = false;
            RebuildDateScrubber();
        }, DispatcherPriority.Loaded);
    }

    private void RebuildDateScrubber()
    {
        if (DateScrubberCanvas is null || DateScrubberTicksCanvas is null || ViewModel is null || !ViewModel.IsLibraryVisible) return;

        var trackHeight = DateScrubberHost.Bounds.Height;
        var extentHeight = LibraryScrollViewer.Extent.Height;
        var viewportHeight = LibraryScrollViewer.Viewport.Height;

        var signature = (extentHeight, viewportHeight, Math.Floor(trackHeight / ScrubberTrackHeightBucket) * ScrubberTrackHeightBucket,
            ViewModel.LibraryProjection.VisibleCount);
        if (signature == _scrubberSignature) return;
        _scrubberSignature = signature;

        _scrubberDates.Clear();
        _activeScrubberDateIndex = -1;

        UpdateDateScrubberThumb();

        // Nothing to scrub through - everything already fits on screen.
        if (trackHeight <= 0 || extentHeight <= 0 || viewportHeight >= extentHeight) return;

        foreach (var marker in ViewModel.LibraryProjection.DateMarkers)
            _scrubberDates.Add((marker.Text, marker.RowIndex * ViewModel.StartupLibraryRowPitch, marker.Count));

        // Ticks only actually exist in the visual tree while hovered (see
        // DateScrubber_OnPointerEntered/Exited) - rebuilding N Border
        // controls on every single call here otherwise meant every resize
        // frame (trackHeight changes continuously while dragging the window
        // edge, so the early "nothing changed" return above doesn't help)
        // churned the whole tick set, which was visibly laggy on anything
        // but a tiny library. Not hovered right now just means the data is
        // stale for next time; ClearScrubberTicks() below (called from
        // PointerExited) is what actually empties the canvas.
        if (_scrubberHovered) RebuildScrubberTicks();
        HighlightCurrentScrubberDate();
    }

    private void TryCompleteInitialLibraryLayout()
    {
        if (ViewModel is null) return;

        // Called only by relevant container/layout events. Both halves are
        // one-shot, so later calls bail before walking realized visuals.
        if (ViewModel.IsInitialLibraryLoadComplete && ViewModel.IsLibraryFirstViewportRendered) return;

        var container = LibraryItemsControl.GetRealizedContainers()?
            .FirstOrDefault(control => control.DataContext is ClipCardViewModel or LibraryGridRow && control.Bounds.Height > 0);
        if (container is not null)
        {
            var cardSurface = container.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(border => border.Name == "LibraryClipCardSurface" && border.Bounds.Height > 0);
            var surfaceTop = cardSurface?.TranslatePoint(default, container)?.Y ?? 0;
            if (!ViewModel.IsInitialLibraryLoadComplete && ViewModel.HasStartupLibraryIndex)
            {
                ViewModel.CompleteInitialLibraryLayout(container.Bounds.Height, surfaceTop, cardSurface?.Bounds.Height ?? 0);
            }
        }

        // Container bookkeeping can precede measured bounds by one dispatcher
        // turn. Layout completion must not become a splash timeout.
        if (ViewModel.AllClips.Count == 0) return;

        // RequestAnimationFrame runs after the layout which realized this
        // card. It is the splash hand-off gate: cache commit alone is not a
        // usable library until one viewport has painted.
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        topLevel.RequestAnimationFrame(_ =>
        {
            var realized = LibraryItemsControl.GetRealizedContainers()?.Count(control => control.Bounds.Height > 0) ?? 0;
            if (realized > 0) ViewModel?.NotifyLibraryFirstViewportRendered(realized);
        });
    }

    private bool _scrubberHovered;

    private void ClearScrubberTicks()
    {
        if (DateScrubberTicksCanvas is not null)
        {
            foreach (var tick in _scrubberTicks) DateScrubberTicksCanvas.Children.Remove(tick);
        }
        _scrubberTicks.Clear();
    }

    // A thin line at each date's own track position - so the track itself
    // shows where each day's clips start, not just whichever single date the
    // thumb or cursor currently happens to be over. Only built while
    // actually hovered - see the dirty-tracking comment above.
    private void RebuildScrubberTicks()
    {
        ClearScrubberTicks();

        foreach (var (_, contentY, clipCount) in _scrubberDates)
        {
            var tickWidth = Math.Clamp(6 + Math.Log2(Math.Max(1, clipCount)) * 3, 6, 18);
            var tick = new Border
            {
                // Dense dates stand out with a slightly longer pill without
                // turning the timeline into a second set of text labels.
                // Extra width disappears beneath the rail. Visible length
                // stays at tickWidth while no bright edge shows through it.
                Width = tickWidth + ScrubberTickRailOverlap,
                Height = 1,
                CornerRadius = new CornerRadius(1),
                Background = AppThemeService.Brush("Text_8296AC", "#8296AC"),
                IsHitTestVisible = false,
                // Starts invisible - UpdateTickProximity (called right after
                // this, and on every subsequent hover move) is what actually
                // fades each one in, only near the cursor.
                Opacity = 0,
                Transitions = new Transitions { new DoubleTransition { Property = Border.OpacityProperty, Duration = TimeSpan.FromSeconds(0.08) } }
            };
            var scrollbarLeft = Canvas.GetLeft(DateScrubberThumb);
            if (double.IsNaN(scrollbarLeft)) scrollbarLeft = 34;
            Canvas.SetLeft(tick, scrollbarLeft - tickWidth);
            // Markers are centred on their mapped content position. Keep the
            // first one five pixels below the rail's top edge, never above it.
            var tickTop = ContentOffsetToTrackY(contentY) - tick.Height / 2;
            Canvas.SetTop(tick, Math.Clamp(tickTop, ScrubberTickTopInset, Math.Max(ScrubberTickTopInset, DateScrubberHost.Bounds.Height - tick.Height)));
            DateScrubberTicksCanvas.Children.Add(tick);
            _scrubberTicks.Add(tick);
        }
    }

    // Only ticks near the cursor actually show, fading out with distance -
    // showing the whole timeline at once on a long library was cluttered
    // (dozens of lines competing for attention) and defeated the point of a
    // hover preview; this reads more like a magnifier following the cursor.
    private void UpdateTickProximity(double cursorTrackY)
    {
        const double fadeDistance = 90;
        for (var i = 0; i < _scrubberTicks.Count && i < _scrubberDates.Count; i++)
        {
            var tickY = ContentOffsetToTrackY(_scrubberDates[i].ContentY);
            var distance = Math.Abs(tickY - cursorTrackY);
            _scrubberTicks[i].Opacity = Math.Clamp(1 - distance / fadeDistance, 0, 1);
        }
    }

    // Date markers map the whole content onto the whole rail. The thumb uses
    // the scrollable range below: its minimum height means its travel cannot
    // use this direct mapping without reaching the rail bottom too early.
    private double ContentOffsetToTrackY(double contentY)
    {
        var extentHeight = LibraryScrollViewer.Extent.Height;
        if (extentHeight <= 0) return 0;
        return contentY / extentHeight * DateScrubberHost.Bounds.Height;
    }

    private void UpdateDateScrubberThumb()
    {
        if (DateScrubberThumb is null) return;

        var trackHeight = DateScrubberHost.Bounds.Height;
        var extentHeight = LibraryScrollViewer.Extent.Height;
        var viewportHeight = LibraryScrollViewer.Viewport.Height;

        if (trackHeight <= 0 || extentHeight <= 0 || viewportHeight >= extentHeight)
        {
            if (DateScrubberThumb.IsVisible) DateScrubberThumb.IsVisible = false;
            if (DateScrubberTrack is { IsVisible: true }) DateScrubberTrack.IsVisible = false;
            return;
        }

        if (!DateScrubberThumb.IsVisible) DateScrubberThumb.IsVisible = true;
        if (DateScrubberTrack is { IsVisible: false }) DateScrubberTrack.IsVisible = true;
        var thumbHeight = Math.Min(trackHeight, Math.Max(28, viewportHeight / extentHeight * trackHeight));
        if (Math.Abs(DateScrubberThumb.Height - thumbHeight) > 0.01) DateScrubberThumb.Height = thumbHeight;
        var maxOffset = Math.Max(0, extentHeight - viewportHeight);
        var maxThumbTop = Math.Max(0, trackHeight - thumbHeight);
        var top = maxOffset <= 0 ? 0 : LibraryScrollViewer.Offset.Y / maxOffset * maxThumbTop;
        Canvas.SetTop(DateScrubberThumb, Math.Clamp(top, 0, maxThumbTop));

        HighlightCurrentScrubberDate();
    }

    // Feeds the bubble on the thumb whichever date the top of the viewport is
    // currently inside.
    private void HighlightCurrentScrubberDate()
    {
        if (_scrubberDates.Count == 0)
        {
            if (DateScrubberBubble is not null) DateScrubberBubble.Opacity = 0;
            return;
        }

        var offsetY = LibraryScrollViewer.Offset.Y + 1;
        var low = 0;
        var high = _scrubberDates.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_scrubberDates[middle].ContentY <= offsetY) low = middle;
            else high = middle - 1;
        }

        var currentIndex = low;
        if (_activeScrubberDateIndex != currentIndex)
        {
            _activeScrubberDateIndex = currentIndex;
            if (DateScrubberBubbleText is not null) DateScrubberBubbleText.Text = FormatScrubberBubbleText(_scrubberDates[currentIndex]);
        }
        PositionDateScrubberBubble();
    }

    private static string FormatScrubberBubbleText((string Text, double ContentY, int Count) entry) =>
        $"{entry.Text} · {entry.Count} clip{(entry.Count == 1 ? "" : "s")}";

    // Vertically centred on the thumb and hung off the left of the rail, so
    // it reads as attached to the handle you're actually dragging.
    private void PositionDateScrubberBubble()
    {
        if (DateScrubberBubble is null || DateScrubberThumb is null) return;

        var thumbTop = Canvas.GetTop(DateScrubberThumb);
        if (double.IsNaN(thumbTop)) thumbTop = 0;
        var bubbleHeight = DateScrubberBubble.Bounds.Height;
        var bubbleWidth = DateScrubberBubble.Bounds.Width;
        if (bubbleHeight <= 0) bubbleHeight = 24;

        Canvas.SetTop(DateScrubberBubble, thumbTop + DateScrubberThumb.Bounds.Height / 2 - bubbleHeight / 2);
        // The hit target extends 22px left of the visual rail. Keep this
        // bubble attached to the rail, not the expanded invisible hit area.
        Canvas.SetLeft(DateScrubberBubble, -(bubbleWidth > 0 ? bubbleWidth : 64) + 12);
    }

    // Hover (not dragging) variant - shows whichever date the CURSOR is over
    // rather than whichever date the viewport/thumb is on, and follows the
    // cursor's own Y instead of the thumb's.
    private void ShowHoverDateBubble(double trackY)
    {
        if (DateScrubberBubble is null || DateScrubberBubbleText is null || _scrubberDates.Count == 0)
        {
            if (DateScrubberBubble is not null) DateScrubberBubble.Opacity = 0;
            return;
        }

        var index = -1;
        for (var i = 0; i < _scrubberDates.Count; i++)
        {
            if (ContentOffsetToTrackY(_scrubberDates[i].ContentY) <= trackY + 1) index = i;
        }
        if (index < 0) index = 0;

        DateScrubberBubbleText.Text = FormatScrubberBubbleText(_scrubberDates[index]);
        DateScrubberBubble.Opacity = 1;

        var bubbleHeight = DateScrubberBubble.Bounds.Height;
        var bubbleWidth = DateScrubberBubble.Bounds.Width;
        if (bubbleHeight <= 0) bubbleHeight = 24;
        Canvas.SetTop(DateScrubberBubble, trackY - bubbleHeight / 2);
        Canvas.SetLeft(DateScrubberBubble, -(bubbleWidth > 0 ? bubbleWidth : 64) - 10);
    }

    // Map thumb travel onto actual scrollable content. This keeps the thumb
    // flush with the rail bottom only when the final library rows are shown.
    private void SeekLibraryToThumbTop(double y)
    {
        var trackHeight = DateScrubberHost.Bounds.Height;
        var extentHeight = LibraryScrollViewer.Extent.Height;
        var viewportHeight = LibraryScrollViewer.Viewport.Height;
        if (trackHeight <= 0 || extentHeight <= 0) return;

        var maxOffset = Math.Max(0, extentHeight - viewportHeight);
        var thumbHeight = DateScrubberThumb.Bounds.Height > 0
            ? DateScrubberThumb.Bounds.Height
            : Math.Min(trackHeight, Math.Max(28, viewportHeight / extentHeight * trackHeight));
        var maxThumbTop = Math.Max(0, trackHeight - thumbHeight);
        var thumbTop = Math.Clamp(y, 0, maxThumbTop);
        var target = maxThumbTop <= 0 ? 0 : thumbTop / maxThumbTop * maxOffset;
        // Keep handle under pointer now. Offset work waits for next compositor
        // frame, coalescing high-rate pointer moves into one layout update.
        Canvas.SetTop(DateScrubberThumb, thumbTop);
        PositionDateScrubberBubble();
        QueueScrubberOffset(target);
    }

    private void QueueScrubberOffset(double target)
    {
        _pendingScrubberOffsetY = target;
        if (_scrubberOffsetQueued) return;
        _scrubberOffsetQueued = true;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            ApplyQueuedScrubberOffset();
            return;
        }

        topLevel.RequestAnimationFrame(_ => ApplyQueuedScrubberOffset());
    }

    private void ApplyQueuedScrubberOffset()
    {
        if (!_scrubberOffsetQueued) return;
        _scrubberOffsetQueued = false;
        LibraryScrollViewer.Offset = new Vector(LibraryScrollViewer.Offset.X, _pendingScrubberOffsetY);
    }

    private void DateScrubber_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DateScrubberHost).Properties.IsLeftButtonPressed) return;
        if (!DateScrubberThumb.IsVisible) return;

        var y = e.GetPosition(DateScrubberHost).Y;
        var thumbTop = Canvas.GetTop(DateScrubberThumb);
        var thumbHeight = DateScrubberThumb.Bounds.Height;

        if (y >= thumbTop && y <= thumbTop + thumbHeight)
        {
            // Grabbed the thumb itself - keep the grab point pinned to the
            // cursor for the rest of the drag.
            _scrubberGrabOffset = y - thumbTop;
        }
        else
        {
            // Clicked the bare track - center the thumb there and drag from
            // its middle.
            _scrubberGrabOffset = thumbHeight / 2;
            SeekLibraryToThumbTop(y - _scrubberGrabOffset);
        }

        _draggingScrubber = true;
        e.Pointer.Capture(DateScrubberHost);
        SetScrubberThumbState(hovered: true, dragging: true);
        // The date timeline is a drag-time affordance only - it floats over
        // the library rather than reserving space, so it stays hidden until
        // there's actually a scrub in progress to label.
        DateScrubberBubble.Opacity = _scrubberDates.Count > 0 ? 1 : 0;
        PositionDateScrubberBubble();
        e.Handled = true;
    }

    // Solid rail keeps date ticks visually outside the scrollbar; hover and
    // dragging make only the handle stronger.
    private void SetScrubberThumbState(bool hovered, bool dragging)
    {
        if (DateScrubberThumb is null) return;

        DateScrubberThumb.Background = dragging
            ? (Avalonia.Media.IBrush?)Application.Current?.FindResource("AccentBrush") ?? AppThemeService.Brush("AccentBrush", "#5864E8")
            : Avalonia.Media.Brush.Parse(hovered ? "#C4D7E5" : "#91A9BB");
        DateScrubberThumb.Opacity = hovered ? 1 : 0;
        DateScrubberThumb.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(hovered ? "scaleX(1.75)" : "scaleX(1)");
        if (DateScrubberTrack is not null)
        {
            DateScrubberTrack.Background = Avalonia.Media.Brush.Parse(hovered ? "#526979" : "#405262");
            DateScrubberTrack.Opacity = hovered ? 1 : 0;
        }
    }

    private void DateScrubber_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var y = e.GetPosition(DateScrubberHost).Y;
        if (_draggingScrubber)
        {
            SeekLibraryToThumbTop(y - _scrubberGrabOffset);
            // Ticks are already built (PointerEntered always fires before a
            // drag can start) but this early return used to skip the one
            // call that actually keeps them tracking the cursor - only the
            // hover-not-dragging branch below updated proximity, so the
            // ticks just froze wherever they were the instant a drag began.
            UpdateTickProximity(y);
            return;
        }

        // Hovering (not dragging) previews whichever date/count is under the
        // cursor, following the cursor rather than the thumb - lets you scan
        // the whole timeline without committing to a scroll.
        ShowHoverDateBubble(y);
        UpdateTickProximity(y);
    }

    private void DateScrubber_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_draggingScrubber) return;
        ApplyQueuedScrubberOffset();
        _draggingScrubber = false;
        e.Pointer.Capture(null);
        // Still under the cursor right after releasing, so settle into hover
        // rather than all the way back to idle.
        SetScrubberThumbState(hovered: DateScrubberHost.IsPointerOver, dragging: false);
        DateScrubberBubble.Opacity = 0;
    }

    private void DateScrubber_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_draggingScrubber) return;
        _scrubberHovered = true;
        RebuildScrubberTicks();
        var y = e.GetPosition(DateScrubberHost).Y;
        SetScrubberThumbState(hovered: true, dragging: false);
        ShowHoverDateBubble(y);
        UpdateTickProximity(y);
    }

    private void DateScrubber_OnPointerExited(object? sender, PointerEventArgs e)
    {
        // Pointer capture keeps a drag alive past the track's edges, so this
        // only handles the plain hover-out case.
        if (_draggingScrubber) return;
        _scrubberHovered = false;
        ClearScrubberTicks();
        SetScrubberThumbState(hovered: false, dragging: false);
        if (DateScrubberBubble is not null) DateScrubberBubble.Opacity = 0;
    }

    private async void OpenReplaySettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        CloseHeaderFlyouts();
        ViewModel.SettingsSearchText = string.Empty;
        ViewModel.SelectSettingsSection("Replay Buffer");
        ViewModel.OpenSettings();
        SettingsPanelView.ScrollViewer.Offset = default;
        await ViewModel.RefreshOpenProcessesAsync();
    }

    private void CloseHeaderFlyouts()
    {
        ReplayHeaderButton.Flyout?.Hide();
        ClipsHeaderButton.Flyout?.Hide();
    }

    private void OpenReplayQualitySettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        CloseHeaderFlyouts();
        ViewModel.SettingsSearchText = string.Empty;
        ViewModel.SelectSettingsSection("Replay Buffer");
        ViewModel.OpenSettings();
        Dispatcher.UIThread.Post(() =>
        {
            var target = SettingsPanelView.ScrollViewer.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(border => border.Name == "RecordingQualityCard");
            var scroll = SettingsPanelView.ScrollViewer;
            if (target?.TranslatePoint(default, scroll) is { } position)
                scroll.Offset = new Vector(0, scroll.Offset.Y + position.Y);
        }, DispatcherPriority.Loaded);
    }

    internal void ApplyReplayBitrateRecommendationButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ApplyReplayBitrateRecommendation();
    }

    // Idle (not-recording) status text. With the buffer switched off it has
    // to say so - "Replay Armed" while the master switch is off would be a
    // flat lie about whether anything is being captured.
    private string ReplayIdleStatus => ViewModel?.Settings.ReplayBufferEnabled == false ? "Replay Off" : "Replay Armed";

    // IsRecordingEnabledForActiveGame is the per-game half of the same
    // question: a game whose Custom Game Settings set Recording Mode to "Off"
    // must not be recorded even though the buffer is armed for everything else.
    private bool ShouldRecordReplay(GameDetection detection) =>
        ViewModel is { Settings.ReplayBufferEnabled: true, IsRecordingEnabledForActiveGame: true }
        && (ViewModel.IsDesktopCapture || detection.IsDetected);

    internal static string ReplayTargetIdentity(ReplayBufferConfig config) => string.Join('|',
        config.CaptureSource,
        config.CaptureMonitorDeviceName,
        config.GameExecutableName,
        config.GameWindowHandle,
        config.Backend);

    private void ReconcileReplayTarget()
    {
        if (ViewModel is null || _replayBuffer is not { IsRecording: true }) return;
        var target = ReplayTargetIdentity(ViewModel.CreateReplayConfig());
        if (string.Equals(target, _activeReplayTargetIdentity, StringComparison.Ordinal)) return;
        if (string.Equals(target, _pendingReplayTargetIdentity, StringComparison.Ordinal)) return;
        var wasGameCapture = _activeReplayTargetIdentity.StartsWith("Game|", StringComparison.Ordinal);
        _startNewGameSessionAfterReplayRestart |= !wasGameCapture && !ViewModel.IsEffectiveDesktopCapture;
        _pendingReplayTargetIdentity = target;
        ViewModel.RecorderStatus = "Switching capture...";
        // A detection-driven switch is not something the user just did, and
        // capture recovery keeps retrying a failed start, so no modal.
        ScheduleReplayRestart(showErrors: false);
    }

    private void ScheduleReplayRestart(bool showErrors = true)
    {
        _replayRestartDebounceTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _replayRestartDebounceTimer = timer;
        InvalidateOscCapture();
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            // A newer setting change owns the current debounce. Its callback
            // must be the one that restarts capture, not this stale timer.
            if (!ReferenceEquals(_replayRestartDebounceTimer, timer)) return;
            _replayRestartDebounceTimer = null;
            _pendingReplayTargetIdentity = string.Empty;
            if (ViewModel is not { Settings.ReplayBufferEnabled: true })
            {
                UpdateRecorderStatusFromState();
                return;
            }

            // A setting/detection update can land while another start or stop
            // still owns the buffer. Keep the request alive instead of bailing
            // out and leaving its temporary status behind.
            if (_replayTransitioning)
            {
                ScheduleReplayRestart(showErrors);
                return;
            }

            var startNewGameSession = _startNewGameSessionAfterReplayRestart;
            _startNewGameSessionAfterReplayRestart = false;
            try
            {
                if (ViewModel.IsReplayRecording) await StopReplayBufferAsync();
                if (ViewModel is not null) ViewModel.RecorderStatus = "Switching capture...";
                await StartReplayBufferAsync(showErrors, isQualityRestart: !startNewGameSession);
            }
            finally
            {
                UpdateRecorderStatusFromState();
            }
        };
        timer.Start();
    }

    private void UpdateRecorderStatusFromState()
    {
        RefreshOscCaptureSnapshot();
        if (ViewModel is null) return;
        ViewModel.RecorderStatus = ViewModel.IsReplayRecording
            ? ViewModel.IsReplayArming ? "Replay Arming" : "Replay On"
            : ReplayIdleStatus;
    }

    private void ViewModel_CustomGameSettingChanged(string detectionKey, CustomGameSettingChange change) =>
        _ = ApplyCustomGameSettingChangeAsync(detectionKey, change);

    private async Task ApplyCustomGameSettingChangeAsync(string detectionKey, CustomGameSettingChange change)
    {
        await UpdateVideoOverlaySettingsAsync();
        if (ViewModel is null || ViewModel.IsEffectiveDesktopCapture) return;
        var activeKey = string.IsNullOrWhiteSpace(ViewModel.ActiveGameDetection.DetectionKey)
            ? ViewModel.ActiveGameDetection.ExeName : ViewModel.ActiveGameDetection.DetectionKey;
        if (!ReferenceEquals(CustomGameSettingsResolver.Find(ViewModel.Settings, activeKey),
                ViewModel.Settings.CustomGameSettings.GetValueOrDefault(detectionKey))) return;

        var desired = ViewModel.CreateReplayConfig();
        if (_activeReplayConfigSnapshot is { } active && !string.Equals(active.SaveReplayHotkey, desired.SaveReplayHotkey, StringComparison.Ordinal))
        {
            if (_replayBuffer is IReplayCaptureWorkerControl worker) await worker.UpdateHotkeyAsync(desired.SaveReplayHotkey);
            _activeReplayConfigSnapshot = active with { SaveReplayHotkey = desired.SaveReplayHotkey };
        }
        if (_activeReplayConfigSnapshot is { } hotkeySnapshot && !string.Equals(hotkeySnapshot.FullSessionHotkey, desired.FullSessionHotkey, StringComparison.Ordinal))
        {
            if (_replayBuffer is IReplayCaptureWorkerControl worker) await worker.UpdateFullSessionHotkeyAsync(desired.FullSessionHotkey);
            _activeReplayConfigSnapshot = hotkeySnapshot with { FullSessionHotkey = desired.FullSessionHotkey };
        }
        if (!ViewModel.IsRecordingEnabledForActiveGame)
        {
            _replayRestartDebounceTimer?.Stop();
            _replayRestartDebounceTimer = null;
            if (_replayBuffer is { IsRecording: true }) await StopReplayBufferAsync();
            return;
        }
        if (ReplayAutoStart.ShouldStart(true, _replayBuffer, _replayTransitioning))
        {
            await StartReplayBufferAsync(showErrors: false);
            return;
        }
        if (_activeReplayConfigSnapshot is { } snapshot && RuntimeSettingsDiffer(snapshot, desired)) ScheduleReplayRestart(showErrors: false);
    }

    private void ApplySavedRecordingSettings()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ApplySavedRecordingSettings); return; }
        if (_applyingWorkerSessionToggle || ViewModel is null || _activeReplayConfigSnapshot is not { } active) return;
        if (ViewModel.IsReplayRecording && RuntimeSettingsDiffer(active, ViewModel.CreateReplayConfig())) ScheduleReplayRestart(showErrors: !_applyingOscDuration);
    }

    private static bool RuntimeSettingsDiffer(ReplayBufferConfig active, ReplayBufferConfig desired) =>
        active.DurationSeconds != desired.DurationSeconds || active.AutoClipRetentionSeconds != desired.AutoClipRetentionSeconds ||
        active.MaxHeight != desired.MaxHeight || active.FrameRate != desired.FrameRate ||
        active.BitrateMbps != desired.BitrateMbps || !string.Equals(active.VideoCodec, desired.VideoCodec, StringComparison.Ordinal) ||
        !string.Equals(active.EncoderMode, desired.EncoderMode, StringComparison.Ordinal) || !string.Equals(active.FrameRateMode, desired.FrameRateMode, StringComparison.Ordinal) ||
        active.FullSessionRecordingEnabled != desired.FullSessionRecordingEnabled ||
        !string.Equals(active.MicrophoneChannelMode, desired.MicrophoneChannelMode, StringComparison.Ordinal) ||
        !active.MicrophoneDeviceIds.SequenceEqual(desired.MicrophoneDeviceIds, StringComparer.OrdinalIgnoreCase) ||
        !active.ChatAudioProcessNames.SequenceEqual(desired.ChatAudioProcessNames, StringComparer.OrdinalIgnoreCase) ||
        !active.GameAudioExcludedProcesses.SequenceEqual(desired.GameAudioExcludedProcesses, StringComparer.OrdinalIgnoreCase) ||
        active.GameAudioVolumePercent != desired.GameAudioVolumePercent || active.MicrophoneVolumePercent != desired.MicrophoneVolumePercent ||
        active.SystemAudioEnabled != desired.SystemAudioEnabled || active.SystemAudioVolumePercent != desired.SystemAudioVolumePercent ||
        active.MicrophoneNoiseSuppressionEnabled != desired.MicrophoneNoiseSuppressionEnabled || active.MicrophoneNoiseGateThresholdDb != desired.MicrophoneNoiseGateThresholdDb ||
        !AudioProcessesEqual(active.AdditionalAudioProcesses, desired.AdditionalAudioProcesses);

    private static bool AudioProcessesEqual(IReadOnlyDictionary<string, int>? left, IReadOnlyDictionary<string, int>? right) =>
        ReferenceEquals(left, right) || (left?.Count ?? 0) == (right?.Count ?? 0) &&
        (left ?? new Dictionary<string, int>()).All(pair => right?.TryGetValue(pair.Key, out var value) == true && value == pair.Value);

    // Flipping the master switch takes effect now rather than at the next
    // game-detection tick: on arms (and starts capturing straight away if a
    // game is already up), off tears the capture down.
    private async Task ApplyReplayBufferEnabledAsync()
    {
        if (ViewModel is null) return;
        if (ViewModel.Settings.ReplayBufferEnabled)
        {
            await StartReplayBufferAsync(showErrors: false);
        }
        else
        {
            EndFullSessionHotkey(onlyIfSessionChanged: false);
            var endedDesktopSession = ViewModel.IsEffectiveDesktopCapture
                                      && _replayBuffer is { IsRecording: true };
            await StopReplayBufferAsync();
            if (endedDesktopSession) ShowNewClipsDialog();
        }

        if (!ViewModel.IsReplayRecording) ViewModel.RecorderStatus = ReplayIdleStatus;
    }

    private async Task StopReplayBufferAsync()
    {
        if (ViewModel is null || _replayBuffer is null || _replayTransitioning) return;
        _replayTransitioning = true;
        InvalidateOscCapture();
        // Full Session recording's finalization (ffmpeg muxing the whole
        // session's audio against the video, "-c:v copy" but still real time
        // for a long session) runs inside _replayBuffer.StopAsync() below -
        // shown so a long stop reads as "still working" instead of looking
        // stuck and inviting more clicks.
        var wasFullSessionRecording = _activeReplayConfigSnapshot?.FullSessionRecordingEnabled == true;
        if (wasFullSessionRecording) ViewModel.RecorderStatus = "Saving Session...";
        try
        {
            if (_replayBuffer.IsRecording) await _replayBuffer.StopAsync();
            CaptureBackgroundWorkGate.EndCapture();
            _activeReplayTargetIdentity = string.Empty;
            _activeReplayConfigSnapshot = null;
            _activeOverlayRecordingMode = null;
            _encoderTuning.EndSession();
            ViewModel.ClearReplayEncoderHealth();
            ViewModel.IsReplaySuspended = false;
            ViewModel.IsReplayRecording = false;
            ViewModel.RecorderStatus = ReplayIdleStatus;
        }
        finally
        {
            CaptureBackgroundWorkGate.EndCapture();
            _replayTransitioning = false;
            RefreshOscCaptureSnapshot();
        }
    }

    // isQualityRestart: true for the debounced restart that fires when a
    // resolution/frame rate/encoder setting changes mid-session (see
    // ReplayQualityRestartRequired's PropertyChanged handler) - the SAME game
    // session is continuing, just with a fresh buffer underneath it, so the
    // clips already saved this session must not be forgotten. Getting this
    // wrong silently emptied _sessionNewClipPaths on every such restart: any
    // clip taken before the setting change vanished from the eventual
    // "New Clips!" popup, and if none were taken after it, the popup didn't
    // appear at all despite the session having real clips in the library the
    // whole time - exactly the "finished playing, got a few clips, no popup"
    // report this was chasing down.
    private async Task StartReplayBufferAsync(bool showErrors, bool isQualityRestart = false)
    {
        if (ViewModel is null) return;
        InitializeReplayServices();
        if (_replayBuffer is null) return;
        if (_replayTransitioning) return;

        try
        {
            _replayTransitioning = true;
            InvalidateOscCapture();
            if (!ShouldRecordReplay(ViewModel.ActiveGameDetection))
            {
                ViewModel.RecorderStatus = ReplayIdleStatus;
                return;
            }
            if (_replayBuffer is null) return;
            await EnsureLibraryFolderAsync();
            ApplyCaptureBounds();
            _replayConfigSnapshot = ViewModel.CreateReplayConfig();
            await UpdateWorkerClipGameNameAsync(_replayConfigSnapshot);
            // The worker opens selected overlay sources when capture starts.
            // Apply this before StartAsync so first segments retain selection.
            await UpdateVideoOverlaySettingsAsync();
            CaptureBackgroundWorkGate.BeginCapture();
            await Task.Run(() => _replayBuffer.StartAsync());
            AppLog.Info("Replay started.");
            var activeConfig = _replayConfigSnapshot ?? throw new InvalidOperationException("Replay configuration unavailable after start.");
            _activeReplayConfigSnapshot = activeConfig;
            _activeOverlayRecordingMode = _sentOverlayRecordingMode;
            _activeReplayTargetIdentity = ReplayTargetIdentity(activeConfig);
            _encoderTuning.BeginSession(activeConfig.EncoderProfile, activeConfig.FrameRate, activeConfig.MaxHeight,
                activeConfig.AdaptiveFrameRateProtectionEnabled);
            // Fresh session, fresh list - but only for a GENUINELY new session
            // (a game was just detected). A quality restart is left open (not
            // cleared here either) so a Full Session VOD that finalizes minutes
            // after the game closed still has somewhere to land - see
            // ViewModel_OnClipAdded.
            if (!isQualityRestart)
            {
                _sessionNewClipPaths.Clear();
                // New session, so nothing has been "already seen" for it yet.
                _dismissedNewClipPaths.Clear();
            }
            _sessionCollectingClips = true;
            ViewModel.IsReplayRecording = _replayBuffer.IsRecording;
            // The IsReplayRecording setter intentionally does nothing for an
            // unchanged value. A successful restart can therefore otherwise
            // retain the temporary switching label from the scheduler.
            UpdateRecorderStatusFromState();
            UpdateDetectorPackAutoClipStates();
        }
        catch (Exception error)
        {
            AppLog.Error("Replay start failed", error);
            CaptureBackgroundWorkGate.EndCapture();
            _activeReplayConfigSnapshot = null;
            _activeOverlayRecordingMode = null;
            ViewModel.IsReplayRecording = false;
            // IsReplayRecording's setter is a no-op when the value doesn't change
            // (e.g. a second consecutive failed start while already false), which
            // would otherwise leave the status text frozen on stale "Replay Armed" -
            // set it directly so a failure always reflects in the UI.
            ViewModel.RecorderStatus = ReplayIdleStatus;
            if (showErrors)
            {
                await ShowMessageAsync("Replay unavailable", error.Message);
            }
        }
        finally
        {
            _replayTransitioning = false;
            ReconcileOscDuration();
            RefreshOscCaptureSnapshot();
        }
    }

    private async Task<bool> SaveReplayClipAsync(string? autoClipLabel = null, ReplayClipWindow? clipWindow = null, string? autoClipGameName = null, string? autoClipEventType = null, IReadOnlyList<AutoClipEvent>? autoClipEvents = null, bool clampToReplayHistory = false, OscClipRequest? oscRequest = null)
    {
        var isAutoClip = autoClipLabel is not null;
        var isOsc = oscRequest is not null;
        if (oscRequest is not null && OscClipPolicy.Validate(oscRequest, CreateOscCaptureSnapshot()) is { } initialRefusal)
        {
            AppLog.Info($"[OSC] Clip rejected: {initialRefusal}.");
            return false;
        }
        var saveId = Guid.NewGuid();
        ViewModel?.PinSpotifySave(saveId);
        var requestedUtc = oscRequest?.ReceivedUtc ?? DateTime.UtcNow;
        // A replay save (segment hydrate/mux) can take 20-30+ seconds. Manual clip
        // presses reject outright while one's already running (spam-clicking
        // shouldn't queue a pile of saves), but auto-clip triggers queue instead -
        // a 3K's save still being in flight when the round's 4K/Ace happen a few
        // seconds later used to just silently drop those, because this used to be
        // "reject if busy" for everyone. Each distinct kill-streak milestone
        // should still get its own clip even if it has to wait its turn.
        if (isAutoClip)
        {
            await _clipSaveLock.WaitAsync();
        }
        else if (!await _clipSaveLock.WaitAsync(0))
        {
            // The running save's own card already covers this press; a
            // "Clip Failed" here read as that save failing.
            ViewModel?.ReleaseSpotifySave(saveId);
            AppLog.Info($"Clip save refused while another save runs: id={saveId}; no card.");
            return false;
        }
        if (!isAutoClip)
        {
            RememberUiOwnedSave(saveId);
            ShowClipNotification("ui-save", "Clip Saving…", playSound: false, saveStart: true, saveId: saveId, requestedUtc: requestedUtc);
        }

        using var shutdownGuard = ShutdownGuard.Begin("Saving clip");
        try
        {
            if (ViewModel is null) return false;
            ViewModel.IsSavingReplayClip = true;
            RefreshOscCaptureSnapshot();
            InitializeReplayServices();
            // Suspended capture keeps replay on but holds no video: the
            // existing no-save policy, with the reason named.
            if (_replayBuffer is IReplayCaptureWorkerEvents { IsCaptureSuspended: true })
            {
                if (isAutoClip) return false;
                ShowClipNotification("ui-save", "Clip Failed", playSound: false, saveCompletion: true, saveId: saveId, requestedUtc: requestedUtc);
                if (!isOsc) await ShowMessageAsync("Clip failed", CaptureWorkerProxy.SuspendedSaveMessage);
                return false;
            }
            if (_replayBuffer is null || !_replayBuffer.IsRecording)
            {
                if (!isAutoClip) ShowClipNotification("ui-save", "Clip Failed", playSound: false, saveCompletion: true, saveId: saveId, requestedUtc: requestedUtc);
                // A background auto-clip trigger firing before the buffer is actually
                // recording (e.g. CS2 launched but ClypDat hasn't caught up yet) isn't
                // worth interrupting the user over - just drop it.
                if (isAutoClip) return false;
                if (isOsc) return false;
                if (ViewModel.IsReplayRecording) ViewModel.IsReplayRecording = false;
                await ShowMessageAsync("Clip failed", ViewModel.Settings.ReplayBufferEnabled
                    ? "Replay is armed, but no game is being captured yet."
                    : "The replay buffer is turned off, so there's nothing to clip. Turn it back on from the Replay Buffer menu.");
                return false;
            }

            var outputFolder = ViewModel.Settings.LibraryFolder;
            var folderReady = !string.IsNullOrWhiteSpace(outputFolder) && Directory.Exists(outputFolder);

            try
            {
                if (!folderReady)
                {
                    if (isOsc) throw new IOException("Configured library folder is unavailable. Restore it before sending OSC clips.");
                    await EnsureLibraryFolderAsync();
                    outputFolder = ViewModel.Settings.LibraryFolder;
                }
                // Directory creation is disk IO with no UI affinity - it has no
                // business blocking the UI thread mid-save, which is exactly
                // when the app most needs to stay responsive.
                var rootFolder = outputFolder;
                outputFolder = await Task.Run(() =>
                {
                    LibraryLayout.EnsureRoots(rootFolder);
                    return LibraryLayout.ClipsRoot(rootFolder);
                });

                AppLog.Info(isAutoClip ? $"Auto-clip triggered: {autoClipLabel}." : "Replay clip save requested.");

                // The event tail belongs to the selected kill, not whatever is
                // happening when the round finishes. Wait for it before the
                // replay buffer snapshots its requested UTC window.
                if (clipWindow is not null)
                {
                    var wait = clipWindow.EndUtc - MonotonicClock.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                    if (clampToReplayHistory)
                    {
                        var clamped = AutoClipWindowPolicy.ClampToHistory(clipWindow.StartUtc, clipWindow.EndUtc,
                            _replayBuffer.Duration, MonotonicClock.UtcNow);
                        if (clamped.StartUtc >= clamped.EndUtc) return false;
                        clipWindow = clipWindow with { StartUtc = clamped.StartUtc };
                    }
                    if (isAutoClip)
                    {
                        RememberUiOwnedSave(saveId);
                        ShowClipNotification("ui-save", $"Saving {autoClipLabel} Clip…", playSound: false, saveStart: true, saveId: saveId, requestedUtc: requestedUtc);
                    }
                }

                var replayConfig = oscRequest?.Capture.Config ?? _activeReplayConfigSnapshot ?? _replayConfigSnapshot ?? ViewModel.CreateReplayConfig();
                // Snapshot Xbox activity before encoding starts. Folder, filename,
                // sidecar, and tile must retain this one capture identity.
                var effectiveGameName = oscRequest?.Capture.GameName ?? ViewModel.EffectiveClipGameName(replayConfig.GameDisplayName, replayConfig.CaptureSource);
                if (oscRequest is not null && OscClipPolicy.Validate(oscRequest, CreateOscCaptureSnapshot(ownsSave: true)) is { } refusal)
                    throw new InvalidOperationException($"OSC clip rejected before submission: {refusal}.");
                var captureBuffer = oscRequest?.Capture.Buffer ?? _replayBuffer;
                // The OSC check and IPC submission share this UI turn. Capturing
                // the buffer also keeps metadata tied to the reception identity.
                var outputPath = isOsc
                    ? await captureBuffer.SaveReplayAsync(outputFolder, clipWindow: clipWindow, gameDisplayNameOverride: effectiveGameName, saveId: saveId)
                    : await Task.Run(() => captureBuffer.SaveReplayAsync(outputFolder, titleOverride: autoClipLabel, clipWindow: clipWindow, gameDisplayNameOverride: effectiveGameName, saveId: saveId));
                SpotifyProcessingPaths.Reserve(outputPath);
                AppLog.Info($"Replay clip saved: {outputPath}");
                RememberSessionClip(outputPath);
                NoteLateSessionClip(outputPath, requestedUtc);
                ViewModel.RecordDiscordClipSaved();
                _ = ClipStatsReporter.RecordFileAsync(isAutoClip ? ClipStatKind.AutoClip : ClipStatKind.Clip, outputPath, ViewModel.MediaProbe);
                // The save itself succeeded, but if the capture source had
                // stopped delivering frames the video is a single frozen frame -
                // say so now rather than let it be discovered on playback later.
                if (captureBuffer.LastSaveVideoWasFrozen)
                {
                    ShowClipNotification("ui-save", "Clip Saved - video was frozen", playSound: true, saveCompletion: true, saveId: saveId, requestedUtc: requestedUtc);
                }
                else
                {
                    ShowClipSavedNotification("ui-save", saveId, requestedUtc);
                }
                // Emoji display title and stable plain event type are carried
                // separately, so tile icons/counts never parse presentation text.
                var viewModel = ViewModel;
                var libraryFolder = viewModel.Settings.LibraryFolder;
                // The clip is on disk and the user has been told so. Details
                // written from here on are extras: one failing must not turn
                // that "Clip Saved" into "Clip Failed" for a clip that exists.
                try
                {
                    // The recorder's own record of what it kept: the clip's exact
                    // span on this boot's clock, which match stats line up with
                    // the game's replay.
                    var savedSource = await Task.Run(() => SpotifySourceWindow.Load(libraryFolder, outputPath));
                    var savedMarkerSource = clampToReplayHistory ? savedSource : null;
                    var clipInfo = new ClipInfo(
                        effectiveGameName,
                        autoClipEventType ?? autoClipLabel?.Split(" - ", 2)[0],
                        autoClipLabel ?? effectiveGameName,
                        File.GetCreationTimeUtc(outputPath),
                        CaptureSource: replayConfig.CaptureSource,
                        AutoClipMarkers: clipWindow is { } window && autoClipEvents is not null
                            ? ClipEventMarkerMapping.FromSavedWindow(autoClipEvents, window.StartUtc, window.EndUtc, savedMarkerSource)
                            : null);
                    if (savedSource is not null) clipInfo = ClipCaptureWindow.FromSource(clipInfo, savedSource);
                    if (clipInfo.CaptureStartUtc is { } sessionStart && clipInfo.CaptureEndUtc is { } sessionEnd && FortniteMatchStats.IsFortnite(effectiveGameName, null))
                    {
                        // Captured above: ViewModel reads DataContext, which
                        // throws off the UI thread. Fortnite clips hit that and
                        // reported "Clip Failed" after saving.
                        var matchSession = await Task.Run(() => viewModel.FortniteReplayAt(sessionStart, sessionEnd));
                        if (matchSession is not null) clipInfo = clipInfo with { MatchSessionId = matchSession.FileName, MatchSessionStartUtc = matchSession.StartUtc };
                    }
                    // Another plain file write with no UI affinity.
                    await Task.Run(() => ClipInfoSidecar.SaveCaptureDetails(libraryFolder, outputPath, clipInfo));
                }
                catch (Exception error)
                {
                    AppLog.Error($"Clip details after save failed; the clip itself is saved: {outputPath}", error);
                }
                await ProcessSavedClipAsync(outputPath, saveId.ToString());
                // Saving a clip muxes the whole window and decodes a thumbnail
                // for it - a burst with a definite end, so hand the memory back
                // rather than carrying it for the rest of the session. The
                // trimmer itself decides how hard it can collect; mid-game it
                // stays out of the way.
                MemoryTrimmer.RequestTrim("clip saved");
                return true;
            }
            catch (Exception error)
            {
                AppLog.Error("Replay clip save failed", error);
                if (isAutoClip) ShowAutoClipFailedNotification();
                ShowClipNotification("ui-save", "Clip Failed", playSound: false, saveCompletion: true, saveId: saveId, requestedUtc: requestedUtc);
                if (!isAutoClip && !isOsc) await ShowMessageAsync("Clip Failed", error.Message);
                return false;
            }
        }
        finally
        {
            ViewModel?.ReleaseSpotifySave(saveId);
            if (ViewModel is not null) ViewModel.IsSavingReplayClip = false;
            _clipSaveLock.Release();
            RefreshOscCaptureSnapshot();
        }
    }

    private void QueueWorkerClipGameNameUpdate()
    {
        // Xbox activity polling raises PropertyChanged from a background thread.
        // This path reads DataContext and creates a replay config, both UI-owned.
        // Marshal before either operation so a new Xbox title reaches the worker.
        if (Dispatcher.UIThread.CheckAccess()) _ = UpdateWorkerClipGameNameAsync();
        else Dispatcher.UIThread.Post(() => _ = UpdateWorkerClipGameNameAsync());
    }

    private string? _sentWorkerClipGameName;

    private async Task UpdateWorkerClipGameNameAsync(ReplayBufferConfig? config = null)
    {
        try
        {
            var viewModel = ViewModel;
            if (viewModel is null || _replayBuffer is not IReplayCaptureWorkerControl worker) return;
            // Replay start passes its config and always sends. Live changes
            // (game detection fires on every focus switch) only matter to a
            // running buffer, and must not wake a worker for replay that is off.
            var starting = config is not null;
            if (!starting && _replayBuffer?.IsRecording != true) return;
            config ??= _activeReplayConfigSnapshot ?? viewModel.CreateReplayConfig();
            var gameDisplayName = viewModel.EffectiveClipGameName(config.GameDisplayName, config.CaptureSource);
            if (!starting && gameDisplayName == _sentWorkerClipGameName) return;
            _sentWorkerClipGameName = gameDisplayName;
            await worker.UpdateClipGameNameAsync(gameDisplayName);
            if (!starting) AppLog.Info($"Clip game name for replay saves: '{gameDisplayName}'.");
        }
        catch (Exception error)
        {
            _sentWorkerClipGameName = null;
            AppLog.Info($"Capture worker clip name update failed: {error.Message}");
        }
    }

    // Everything the current (or most recent) session put in the library, in
    // the order it arrived, for the "New Clips!" popup shown when the game
    // closes. Paths rather than cards so a deleted clip can be dropped by
    // identity without holding a card alive.
    private readonly List<string> _sessionNewClipPaths = new();
    private bool _sessionCollectingClips;

    // Same test the popup applies: a session clip still in the library that the
    // user hasn't dismissed. Game-exit focus keys off this so a session that
    // saved nothing leaves ClypDat alone - Activate() from the background only
    // flashes the taskbar button orange when Windows refuses the foreground.
    private bool HasUnseenSessionClips()
        => ViewModel is not null && _sessionNewClipPaths.Any(path =>
            !_dismissedNewClipPaths.Contains(path)
            && ViewModel.AllClips.Any(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase)));

    // Set when a game exits before anything from its session reached the
    // library: a hotkey save pressed just before closing is still writing, or
    // the Full Session VOD is still muxing. The first such clip to land gets the
    // game-exit treatment late - focus (when nothing else has the foreground)
    // and the New Clips popup. Only those clips qualify: a Desktop Capture save
    // made after the game closed is not news about that game.
    private bool _awaitingLateSessionClip;
    private DateTime _lastGameExitUtc;
    private readonly HashSet<string> _lateSessionClipPaths = new(StringComparer.OrdinalIgnoreCase);

    private void ArmLateSessionClip(bool armed)
    {
        _awaitingLateSessionClip = armed;
        _lateSessionClipPaths.Clear();
    }

    private void NoteLateSessionClip(string path, DateTime? requestedUtc)
    {
        if (!_awaitingLateSessionClip || string.IsNullOrWhiteSpace(path)) return;
        if (requestedUtc is { } requested && requested > _lastGameExitUtc) return;
        _lateSessionClipPaths.Add(path);
        TryPresentLateSessionClip();
    }

    // Called from both ends of a save's arrival - the path being noted and the
    // card reaching the library - since either can happen second.
    private bool TryPresentLateSessionClip()
    {
        if (!_awaitingLateSessionClip || ViewModel is null) return false;
        if (!_lateSessionClipPaths.Any(path => !_dismissedNewClipPaths.Contains(path)
                && ViewModel.AllClips.Any(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase))))
            return false;
        ArmLateSessionClip(false);
        if (ViewModel.AutomaticallyFocusOnGameExit && QuietForegroundPolicy.AllowsCurrent())
            (Application.Current as App)?.FocusMainWindow();
        ShowNewClipsDialog();
        return true;
    }

    // Replay ending on its own happens mid-game, with ClypDat in the tray where
    // the dialog is skipped. Without a card nothing said so: every press after
    // that saved nothing until the user opened ClypDat and found replay off.
    private void ShowReplayStoppedNotice(string message)
    {
        if (!IsVisible) ShowClipNotification("replay-stopped", "Replay Stopped", playSound: false);
        _ = ShowMessageAsync("Replay stopped", message);
    }

    private void ShowClipSavedNotification(string trigger, Guid? saveId = null, DateTime? requestedUtc = null)
    {
        ShowClipNotification(trigger, "Clip Saved", playSound: true, saveCompletion: true, saveId: saveId, requestedUtc: requestedUtc);
    }

    private void ShowClipNotification(string trigger, string text, bool playSound, bool saveStart = false, bool saveCompletion = false, Guid? saveId = null, DateTime? requestedUtc = null)
    {
        if (ViewModel is null)
        {
            AppLog.Info($"Clip overlay skipped: trigger={trigger}, id={saveId}, reason=no-view-model.");
            return;
        }
        try
        {
            ShowClipOverlay(trigger, ViewModel.Settings.ClipOverlayPosition, text, playSound, saveStart, saveCompletion,
                saveId: saveId, requestedUtc: requestedUtc, showVisual: ViewModel.Settings.EnableClipOverlay);
        }
        catch (Exception error)
        {
            AppLog.Error("Clip notification overlay failed", error);
        }
    }

    // Shown when a game closes, listing what that session actually captured.
    // Re-entrant on purpose: a Full Session VOD landing later calls straight
    // back in, which rebuilds the open popup around the larger set rather than
    // stacking a second window on top of the first.
    // clipPaths defaults to the real session list; the buffer-arm test hook
    // (see StartReplayBufferAsync) passes its own preview list instead, so
    // testing the popup's layout never touches _sessionNewClipPaths or
    // interferes with the real end-of-session summary it drives.
    // Backs the fixed Delete/View All Clips buttons (NewClipsDeleteButton_OnClick
    // /NewClipsViewAllButton_OnClick below) - those live on the shared
    // NewClipsPanel rather than being rebuilt per show, so their handlers are
    // wired once per panel and read whatever's current from here instead of each
    // getting a fresh closure-captured delegate stacked on top of the last one.
    private List<NewClipEntryViewModel> _currentNewClipsEntries = new();
    private readonly List<string> _newClipsSelectionOrder = new();
    private NewClipsDialog? _editorNewClipsDialog;
    private ShareBackdropWindow? _editorNewClipsBackdrop;
    // Which panel the popup on show is actually using. Held as a field, not
    // derived from _editorNewClipsDialog: on the library path that dialog is
    // still non-null while the cards are being built (it isn't closed until the
    // end of ShowNewClipsDialog), so deriving it would target the wrong panel.
    // SyncNewClipsDeleteButton is also called from a per-entry SelectionChanged
    // closure, long after the show call has returned.
    private NewClipsPanel? _activeNewClipsPanel;
    private bool _newClipsNotificationPending;
    // Clips the user has already been shown and dismissed (closed the popup, or
    // clicked one to open it). Without this the popup came straight back for the
    // same clips - a late Full Session VOD landing re-shows it via
    // ViewModel_OnClipAdded - so dismissing it did not stick. Only a clip that is
    // NOT in here can bring it up again, which is what makes "don't reappear
    // until there are more clips" true. Cleared when a new session starts.
    private readonly HashSet<string> _dismissedNewClipPaths = new(StringComparer.OrdinalIgnoreCase);

    // clipPaths defaults to the real session list. The delete handler passes the
    // set that was on show instead, so rebuilding after deleting some of them
    // re-resolves exactly those - survivors stay, deleted ones stop resolving and
    // drop out - rather than whatever the session list has since become.
    private void ShowNewClipsDialog(IReadOnlyList<string>? clipPaths = null)
    {
        if (ViewModel is null || !ViewModel.Settings.ShowNewClipsOnGameClose) return;
        clipPaths ??= _sessionNewClipPaths;

        var presentation = NewClipsPresentationPolicy.Resolve(
            IsVisible,
            WindowState == WindowState.Minimized,
            ViewModel.IsEditorVisible);
        if (presentation == NewClipsPresentation.Deferred)
        {
            _newClipsNotificationPending = true;
            CloseEditorNewClipsDialog();
            NewClipsOverlay.IsVisible = false;
            AppLog.Info("New Clips popup deferred until ClypDat is restored.");
            return;
        }

        // Resolve paths to live cards each time - anything deleted (from here or
        // from the library behind it) simply stops resolving and drops out.
        var entries = clipPaths
            .Select(path => ViewModel.AllClips.FirstOrDefault(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase)))
            .Where(clip => clip is not null)
            .Select(clip => new NewClipEntryViewModel(clip!))
            .ToList();

        if (entries.Count == 0)
        {
            _newClipsNotificationPending = false;
            CloseEditorNewClipsDialog();
            NewClipsOverlay.IsVisible = false;
            _currentNewClipsEntries = new();
            return;
        }

        // Nothing here the user hasn't already seen and dismissed - stay down.
        // A single genuinely new clip is enough to bring it back, showing the
        // whole set again for context rather than that one clip alone.
        if (entries.All(entry => _dismissedNewClipPaths.Contains(entry.Path)))
        {
            _newClipsNotificationPending = false;
            CloseEditorNewClipsDialog();
            NewClipsOverlay.IsVisible = false;
            return;
        }

        _currentNewClipsEntries = entries;
        _newClipsSelectionOrder.Clear();
        _newClipsNotificationPending = false;

        var clipCount = entries.Count(entry => !entry.IsVod);
        var vodCount = entries.Count - clipCount;
        var summaryTitle = (clipCount, vodCount) switch
        {
            (0, 1) => "VOD saved",
            (0, _) => $"{vodCount} VODs saved",
            (1, 0) => "Clip saved",
            (_, 0) => $"{clipCount} clips saved",
            (1, 1) => "Clip and VOD saved",
            (1, _) => $"Clip and {vodCount} VODs saved",
            (_, 1) => $"{clipCount} clips and VOD saved",
            _ => $"{clipCount} clips and {vodCount} VODs saved"
        };
        var summarySubtitle = FormatFileSize(entries.Sum(entry => entry.Clip.TotalSizeBytes));

        // Both presentations render the same NewClipsPanel; everything below
        // targets whichever one this show is using. EnsureEditorNewClipsDialog
        // only constructs the window - it isn't shown until the end.
        var editorDialog = presentation == NewClipsPresentation.EditorWindow;
        var panel = editorDialog ? EnsureEditorNewClipsDialog().Panel : NewClipsPanelHost;
        _activeNewClipsPanel = panel;
        panel.SetSummary(summaryTitle, summarySubtitle);

        foreach (var entry in entries)
        {
            entry.SelectionChanged += (_, _) =>
            {
                UpdateNewClipsSelectionOrder(entry);
                SyncNewClipsDeleteButton();
            };
        }
        var single = entries.Count == 1;
        const int cardSpacing = 16;
        // The same 24px gutter NewClipsPanel gives its title and buttons, so the
        // cards share their left and right edges. The top inset clears the
        // separator under the header.
        const int gutter = 24;
        var cardsPanel = panel.Cards;
        cardsPanel.Margin = new Thickness(gutter, 20, gutter, 0);
        var columns = single ? 1 : Math.Min(NewClipsCardLayoutPolicy.CardsPerRow, entries.Count);
        var maximumDialogWidth = Math.Max(320d, Bounds.Width - 32);
        var availableCardWidth = (maximumDialogWidth - cardsPanel.Margin.Left - cardsPanel.Margin.Right - (columns - 1) * cardSpacing) / columns;
        // Three saved clips use all safe dialog width, capped at the deliberately
        // larger library-like size. This keeps desktop captures readable.
        var cardWidth = single ? 440d : Math.Min(235d, Math.Max(215d, availableCardWidth));
        // The editor presentation is created lazily.  Sync only after it
        // exists so its Delete button cannot be born with empty content.
        SyncNewClipsDeleteButton();
        var primaryAction = single ? "View Clip" : "View All Clips";
        panel.SetPrimaryAction(primaryAction);
        cardsPanel.Children.Clear();
        var entryIndex = 0;
        foreach (var rowLength in NewClipsCardLayoutPolicy.CreateRowLengths(entries.Count))
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Width = rowLength * cardWidth + (rowLength - 1) * cardSpacing,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            for (var cardIndex = 0; cardIndex < rowLength; cardIndex++)
            {
                var card = BuildNewClipCard(entries[entryIndex++], cardWidth * 9d / 16d);
                card.Width = cardWidth;
                card.Margin = new Thickness(0, 0, cardIndex == rowLength - 1 ? 0 : cardSpacing, cardSpacing);
                row.Children.Add(card);
            }
            cardsPanel.Children.Add(row);
        }
        // Size to what is visible, not to a permanently-empty three-card row.
        // A one-clip save becomes a deliberate preview instead of a mostly
        // blank modal; multi-card saves still grow to their actual columns.
        var dialogWidth = cardsPanel.Margin.Left + columns * cardWidth + (columns - 1) * cardSpacing + cardsPanel.Margin.Right;
        dialogWidth = Math.Min(dialogWidth, Math.Max(320d, Bounds.Width - 32));

        if (editorDialog)
        {
            NewClipsOverlay.IsVisible = false;
            CoverEditorSurfaceForNewClips();
            // Backdrop first, then the popup owned BY it: the dim is its own
            // window (see NewClipsDialog), and the ownership chain is what keeps
            // the popup above it without making either one modal. A popup with
            // no backdrop is still worth showing - undimmed beats absent.
            try
            {
                _editorNewClipsBackdrop?.Show(this);
                _editorNewClipsDialog!.SetCardWidth(dialogWidth);
                _editorNewClipsDialog.Show((Window?)_editorNewClipsBackdrop ?? this);
                _editorNewClipsDialog.RefreshOwnerBounds();
            }
            catch (Exception error)
            {
                // Same non-visible-owner failure ShowModalDialogAsync guards.
                // Tear it down so the editor-surface cover goes with it.
                AppLog.Error("Failed to show editor new clips dialog", error);
                CloseEditorNewClipsDialog();
            }
        }
        else
        {
            CloseEditorNewClipsDialog();
            panel.SetCardWidth(dialogWidth);
            NewClipsOverlay.IsVisible = true;
        }
        ScheduleNewClipsThumbnailLoading(entries, panel);
        AppLog.Info($"New Clips popup shown: {entries.Count} clip(s).");
    }

    private void ScheduleNewClipsThumbnailLoading(IReadOnlyList<NewClipEntryViewModel> entries, NewClipsPanel panel)
    {
        var scheduledEntries = entries.ToArray();
        _ = LoadNewClipsThumbnailsWhenIdleAsync(scheduledEntries, panel);
    }

    private async Task LoadNewClipsThumbnailsWhenIdleAsync(NewClipEntryViewModel[] scheduledEntries, NewClipsPanel panel)
    {
        // Give the native hover decoder a short head start. New clips can all
        // miss the thumbnail cache, so starting their poster decodes together
        // can compete with the first moving frame in the popup.
        await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_activeNewClipsPanel, panel)
                || !panel.IsVisible
                || scheduledEntries.Any(entry => !_currentNewClipsEntries.Contains(entry))) return;

            // Let the popup paint and service pointer input first. A hover can
            // then start the native preview before poster-image decodes use the
            // same CPU and disk bandwidth. Posters fill in in the background;
            // a card skipped while hovered is loaded when the pointer leaves.
            foreach (var entry in scheduledEntries)
            {
                if (!entry.IsHovered) entry.Clip.SetPreviewVisible(true);
            }
        }, DispatcherPriority.Background);
    }

    private void ShowPendingNewClipsDialog()
    {
        if (_newClipsNotificationPending) ShowNewClipsDialog();
    }

    // Which clips Delete will actually act on: whatever is ticked, or - with
    // nothing ticked - every clip on show, matching the reference's bulk
    // "Delete N clips". Kept in one place so the button's label can never
    // disagree with what pressing it does.
    private NewClipEntryViewModel[] ChosenNewClips()
    {
        var ticked = _currentNewClipsEntries.Where(entry => entry.IsSelected).ToArray();
        return ticked.Length > 0 ? ticked : _currentNewClipsEntries.ToArray();
    }

    private void UpdateNewClipsSelectionOrder(NewClipEntryViewModel entry)
    {
        if (entry.IsSelected)
        {
            if (!_newClipsSelectionOrder.Any(path => string.Equals(path, entry.Path, StringComparison.OrdinalIgnoreCase)))
                _newClipsSelectionOrder.Add(entry.Path);
        }
        else
        {
            _newClipsSelectionOrder.RemoveAll(path => string.Equals(path, entry.Path, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var current in _currentNewClipsEntries)
            current.SelectionOrder = _newClipsSelectionOrder.FindIndex(path => string.Equals(path, current.Path, StringComparison.OrdinalIgnoreCase)) + 1;
    }

    private void SyncNewClipsDeleteButton()
    {
        var count = ChosenNewClips().Length;
        var label = count == 1 ? "Delete clip" : $"Delete {count} clips";
        (_activeNewClipsPanel ?? NewClipsPanelHost).SetDeleteLabel(label);
    }

    // Hides the popup AND records what was on show, so the same clips can't
    // bring it straight back (ViewModel_OnClipAdded and the buffer-arm hook both
    // re-show it otherwise). Only a clip that has never been dismissed will.
    private void DismissNewClipsDialog()
    {
        foreach (var entry in _currentNewClipsEntries) _dismissedNewClipPaths.Add(entry.Path);
        NewClipsOverlay.IsVisible = false;
        CloseEditorNewClipsDialog();
    }

    private NewClipsDialog EnsureEditorNewClipsDialog()
    {
        if (_editorNewClipsDialog is not null) return _editorNewClipsDialog;
        // The dim is a separate window so no transparency fallback can fade the
        // popup along with it. Keeping the popup's own #C7000000 rather than the
        // backdrop's default #DD000000 leaves the editor as visible behind it as
        // it has always been.
        var backdrop = new ShareBackdropWindow(this, scrimColor: "#C7000000");
        // Clicking the dark area outside the popup dismisses it, matching the
        // library presentation - the editor one never had light dismiss because
        // its scrim was part of the popup window itself.
        backdrop.DismissRequested += (_, _) => DismissNewClipsDialog();
        _editorNewClipsBackdrop = backdrop;
        _editorNewClipsDialog = new NewClipsDialog(this, NewClipsCloseButton_OnClick, NewClipsDeleteButton_OnClick, NewClipsViewAllButton_OnClick);
        _editorNewClipsDialog.Closed += (_, _) =>
        {
            if (_editorNewClipsDialog is not null) DismissNewClipsDialog();
            _editorNewClipsDialog = null;
            var stranded = _editorNewClipsBackdrop;
            _editorNewClipsBackdrop = null;
            stranded?.Close();
        };
        return _editorNewClipsDialog;
    }

    private void CloseEditorNewClipsDialog()
    {
        var dialog = _editorNewClipsDialog;
        var backdrop = _editorNewClipsBackdrop;
        _editorNewClipsDialog = null;
        _editorNewClipsBackdrop = null;
        if (ReferenceEquals(_activeNewClipsPanel, dialog?.Panel)) _activeNewClipsPanel = null;
        UncoverEditorSurfaceForNewClips();
        dialog?.Close();
        backdrop?.Close();
    }

    private void NewClipsCloseButton_OnClick(object? sender, RoutedEventArgs e) => DismissNewClipsDialog();

    // Gates PollEditorHoverControls - the floating bar is a separate always-on-top
    // window over the video, so with Share up it punched through the dimmed
    // backdrop and sat on top of the dialog. Down for as long as Share is
    // open, back on its own the moment the poll sees this clear again.
    private bool IsEditorSurfaceCovered => _editorSurfaceCovers.IsCovered;

    // Dispose the result to release. With tiedTo, the cover also releases when
    // that window closes, and is reclaimed by the hover poll if the window is
    // no longer visible - a dialog that never made it on screen, or one that
    // vanished without closing, cannot hold the bar down for good.
    private IDisposable CoverEditorSurface(string reason, Window? tiedTo = null)
    {
        var cover = _editorSurfaceCovers.Acquire(reason, tiedTo is null ? null : () => !tiedTo.IsVisible);
        if (tiedTo is not null) tiedTo.Closed += (_, _) => cover.Dispose();
        AppLog.Debug($"Editor surface covered: {reason} (covers={_editorSurfaceCovers.Describe()}).");
        HideEditorHoverControls(immediate: true);
        if (ViewModel?.IsVideoFullscreen == true) SuspendFullscreenPresentation();
        return cover;
    }

    private void CoverEditorSurfaceForNewClips()
    {
        if (_newClipsEditorSurfaceCover is not null) return;
        _newClipsEditorSurfaceCover = CoverEditorSurface("new clips", _editorNewClipsDialog);
    }

    private void UncoverEditorSurfaceForNewClips()
    {
        _newClipsEditorSurfaceCover?.Dispose();
        _newClipsEditorSurfaceCover = null;
    }

    // Embedded, non-destructive dialogs light-dismiss through their scrim. A
    // hit on the card has a different source, so controls inside it keep their
    // normal pointer handling.
    private void NewClipsOverlay_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(NewClipsOverlay).Properties.IsLeftButtonPressed) return;
        if (!ReferenceEquals(e.Source, NewClipsOverlay)) return;
        DismissNewClipsDialog();
    }

    private async void NewClipsDeleteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _currentNewClipsEntries.Count == 0) return;
        var selected = ChosenNewClips();
        if (!await ConfirmDeleteAsync(selected.Select(entry => entry.Clip).ToArray())) return;

        _clipHoverPreview.Stop("new clips deleted");
        await ReleaseClipsFromEditorAsync(selected.Select(entry => entry.Path));
        foreach (var entry in selected)
        {
            _sessionNewClipPaths.RemoveAll(path => string.Equals(path, entry.Path, StringComparison.OrdinalIgnoreCase));
            await ViewModel.DeleteClipAsync(entry.Clip);
        }
        // Rebuild around whatever survived - or close, when nothing did.
        ShowNewClipsDialog(_currentNewClipsEntries.Select(entry => entry.Path).ToList());
    }

    private async void NewClipsViewAllButton_OnClick(object? sender, RoutedEventArgs e)
    {
        DismissNewClipsDialog();
        if (ViewModel is null) return;
        if (_currentNewClipsEntries.Count == 1)
        {
            await OpenClipCardAsync(_currentNewClipsEntries[0].Clip);
            return;
        }
        // Land on the library regardless of which view was open underneath -
        // same "close whatever's open first" approach ApplyViewHistoryEntryAsync
        // uses for its own Settings case.
        CloseEditorForNavigation();
        if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
    }

    internal static string FormatFileSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.##} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.##} KB";
        return $"{bytes} B";
    }

    private static string FormatTimeAgo(DateTimeOffset createdAt)
    {
        var elapsed = DateTimeOffset.UtcNow - createdAt.ToUniversalTime();
        if (elapsed < TimeSpan.FromSeconds(60)) return "A FEW SECONDS AGO";
        if (elapsed < TimeSpan.FromMinutes(2)) return "A MINUTE AGO";
        if (elapsed < TimeSpan.FromHours(1)) return $"{(int)elapsed.TotalMinutes} MINUTES AGO";
        if (elapsed < TimeSpan.FromHours(2)) return "AN HOUR AGO";
        if (elapsed < TimeSpan.FromDays(1)) return $"{(int)elapsed.TotalHours} HOURS AGO";
        return $"{(int)elapsed.TotalDays} DAYS AGO";
    }

    private Border BuildNewClipCard(NewClipEntryViewModel entry, double previewHeight)
    {
        var thumbnail = new Image
        {
            Source = entry.Clip.PreviewImage,
            Stretch = entry.Clip.PreviewImageStretch,
            Height = previewHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var preview = new ClipPreviewPresenter
        {
            IsHitTestVisible = false
        };
        var progressTransform = new ScaleTransform();
        progressTransform.Bind(ScaleTransform.ScaleXProperty, new Binding(nameof(ClipPreviewPresenter.Progress)) { Source = preview });
        var progress = new Border
        {
            Height = 4,
            Background = AppThemeService.Brush("AccentBrush", "#5864E8"),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            RenderTransform = progressTransform,
            IsHitTestVisible = false,
            ZIndex = 3
        };
        progress.Bind(Visual.IsVisibleProperty, new Binding(nameof(NewClipEntryViewModel.IsHovered)) { Source = entry });
        // The decode is asynchronous, so a card built before it finishes has to
        // pick the bitmap up when it lands.
        entry.Clip.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ClipCardViewModel.PreviewImage)) thumbnail.Source = entry.Clip.PreviewImage;
            if (args.PropertyName == nameof(ClipCardViewModel.PreviewImageStretch)) thumbnail.Stretch = entry.Clip.PreviewImageStretch;
        };

        // Everything drawn over the thumbnail is the library tile's own
        // (MainWindow.axaml's clip card), value for value: the duration pill,
        // the checkbox, the tint and the pick-order number. These are the same
        // clips the user is about to see in the library behind the popup, so
        // how one is read and how one is selected should not change between
        // the two.
        var duration = new Border
        {
            Background = AppThemeService.Brush("Surface_1A2530", "#1A2530"),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(10, 6),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = entry.Clip.DurationLabel,
                Foreground = AppThemeService.Brush("Text_D8E2EE", "#D8E2EE"),
                FontSize = 14,
                FontWeight = Avalonia.Media.FontWeight.Bold,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var check = new CheckBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = entry.IsSelected,
            IsVisible = entry.IsCheckVisible
        };
        check.Click += (_, _) => entry.IsSelected = check.IsChecked == true;
        // Clicking the card body opens the clip (below), so the checkbox has to
        // stop its own click reaching that handler - otherwise ticking a box
        // would also fling the user into the editor.
        check.PointerPressed += (_, args) => args.Handled = true;

        // The checkbox only exists while hovered or ticked and can be taller
        // than the pill; the pill is anchored to this grid's top edge so that
        // coming and going never moves it.
        var pictureChrome = new Grid
        {
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children = { check, duration }
        };
        Grid.SetColumn(duration, 2);

        var selectionOverlay = new Border
        {
            Background = AppThemeService.Brush("Surface_661A2040", "#661A2040"),
            IsHitTestVisible = false
        };
        var selectionOrder = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 48,
            FontWeight = Avalonia.Media.FontWeight.Bold,
            Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10,
                Opacity = 0.6
            }
        };

        // The card's edge in every state: a hairline at rest, the two-pixel
        // ring on hover or selection. It is an overlay rather than the card's
        // own BorderThickness so that thickening it never moves the thumbnail
        // or the text by a pixel.
        var outline = new Border
        {
            CornerRadius = new CornerRadius(12),
            IsHitTestVisible = false
        };
        var restOutlineBrush = AppThemeService.Brush("Surface_2C3B48", "#2C3B48");
        var hoverOutlineBrush = Brush.Parse("#66FFFFFF");

        var picture = new Panel
        {
            Background = AppThemeService.Brush("Surface_16202A", "#16202A"),
            Height = previewHeight,
            Children = { thumbnail, preview, selectionOverlay, selectionOrder, pictureChrome }
        };

        var metaBrush = AppThemeService.Brush("Text_8C98A7", "#8C98A7");
        var game = new TextBlock
        {
            Text = entry.Clip.TileTopLabel,
            Foreground = metaBrush,
            FontSize = 12,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            IsVisible = !string.IsNullOrWhiteSpace(entry.Clip.TileTopLabel)
        };
        var age = new TextBlock
        {
            Text = game.IsVisible ? $"• {entry.Clip.RelativeDateLabel}" : entry.Clip.RelativeDateLabel,
            Foreground = metaBrush,
            FontSize = 12,
            Margin = new Thickness(game.IsVisible ? 6 : 0, 0, 0, 0)
        };
        // Age is docked first so it is measured first: a long game name is what
        // gives way and trims, and "2 hours ago" is never the part cut off.
        // Left-aligned, the panel is only as wide as the two need, so the age
        // follows the name instead of being flung to the tile's right edge.
        DockPanel.SetDock(age, Dock.Right);
        var meta = new DockPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { age, game }
        };

        // Title first, then one quiet line for game and age.
        var info = new StackPanel
        {
            Spacing = 3,
            Margin = new Thickness(14, 11, 14, 13),
            Children =
            {
                new TextBlock
                {
                    Text = entry.Clip.TileMainLabel,
                    Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                    FontSize = 14,
                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
                },
                meta
            }
        };

        // Progress goes in after the outline, so the bar's ends reach the card's
        // edge instead of sitting inset beneath the ring's two-pixel stroke.
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        Grid.SetRow(picture, 0);
        Grid.SetRow(info, 1);
        Grid.SetRowSpan(outline, 2);
        Grid.SetRow(progress, 0);
        layout.Children.Add(picture);
        layout.Children.Add(info);
        layout.Children.Add(outline);
        layout.Children.Add(progress);

        // A quiet card: one step above the popup's surface with a hairline
        // edge, no shadow. Thumbnails floating straight on the popup left it
        // looking empty, and the earlier, much lighter fill with a drop shadow
        // turned every clip into a slab competing with its own thumbnail.
        var card = new Border
        {
            Background = AppThemeService.Brush("Surface_1A2530", "#1A2530"),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = layout
        };

        void SyncCardState()
        {
            check.IsChecked = entry.IsSelected;
            check.IsVisible = entry.IsCheckVisible;
            selectionOverlay.IsVisible = entry.IsSelected;
            selectionOrder.Text = entry.SelectionOrder.ToString();
            selectionOrder.IsVisible = entry.HasSelectionOrder;
            // Hover is a neutral ring and selection the accent one, so a card
            // under the pointer never reads as already ticked.
            var emphasised = entry.IsSelected || entry.IsHovered;
            outline.BorderThickness = new Thickness(emphasised ? 2 : 1);
            outline.BorderBrush = entry.IsSelected
                ? AppThemeService.Brush("AccentBrush", "#5864E8")
                : entry.IsHovered ? hoverOutlineBrush : restOutlineBrush;
        }

        entry.PropertyChanged += (_, _) => SyncCardState();
        SyncCardState();
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerEntered += (_, _) =>
        {
            entry.IsHovered = true;
            RequestClipHoverPreview(entry.Clip, preview, allowWhenLibraryHidden: true);
        };
        card.PointerExited += (_, _) =>
        {
            entry.IsHovered = false;
            _clipHoverPreview.PointerLeft(entry.Clip);
            CancelEditorHoverWarmup(entry.Clip.Path);
            if (_activeNewClipsPanel is { } activePanel)
                ScheduleNewClipsThumbnailLoading(new[] { entry }, activePanel);
            else
                entry.Clip.SetPreviewVisible(true);
        };
        // Card body opens the clip; the checkbox above marks it for the Delete
        // button instead, and swallows its own click so the two don't collide.
        card.PointerPressed += async (_, _) =>
        {
            // Dismiss before opening: the editor is what the user asked for, and
            // leaving the popup up over it (or letting it come back) would bury
            // the very clip they just chose.
            DismissNewClipsDialog();
            await OpenClipCardAsync(entry.Clip);
        };

        return card;
    }

    private void RememberSessionClip(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_sessionNewClipPaths.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))) return;
        _sessionNewClipPaths.Add(path);
    }

    // A Full Session VOD is muxed on a background thread and can land minutes
    // after the game closed, so it is never available at the moment the popup
    // would first be shown. Collecting it here instead means it either joins a
    // popup that is still open, or brings up its own - both correct, and
    // neither makes the clips wait on the mux.
    private void ViewModel_OnClipAdded(object? sender, ClipCardViewModel clip)
    {
        if (!_sessionCollectingClips || ViewModel is null) return;
        if (clip.IsVod)
        {
            RememberSessionClip(clip.Path);
            // The session VOD always belongs to the game that just closed.
            if (_awaitingLateSessionClip) _lateSessionClipPaths.Add(clip.Path);
        }
        if (TryPresentLateSessionClip() || !clip.IsVod) return;
        if (NewClipsOverlay.IsVisible) ShowNewClipsDialog();
        else if (!ViewModel.IsReplayRecording) ShowNewClipsDialog();
    }

    private void TryShowGameRecordingNotification(GameDetection detection)
    {
        if (ViewModel is null) return;
        var active = _activeReplayConfigSnapshot;
        var targetMatches = active is not null && (ViewModel.IsEffectiveDesktopCapture
            ? string.Equals(active.CaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase)
            : (nint)active.GameWindowHandle == detection.WindowHandle);
        var ready = targetMatches && !_replayTransitioning && string.IsNullOrEmpty(_pendingReplayTargetIdentity)
            && _replayBuffer is { IsRecording: true };
        if (_gameRecordingNotification.TryAnnounce(detection, ready, ViewModel.Settings.EnableGameDetectedOverlay))
            ShowGameDetectedNotification(detection.DisplayName);
    }

    private void ShowGameDetectedNotification(string gameName, bool preview = false)
    {
        if (ViewModel is null) return;
        if (!preview && !ViewModel.Settings.EnableGameDetectedOverlay)
        {
            AppLog.Info("Clip overlay skipped: trigger=game-detected, reason=EnableGameDetectedOverlay=false.");
            return;
        }

        try
        {
            ShowClipOverlay("game-detected", ViewModel.Settings.ClipOverlayPosition, $"Recording: {gameName}", playSound: false,
                hotkey: preview ? ViewModel.EffectiveSaveReplayHotkey : _activeReplayConfigSnapshot?.SaveReplayHotkey ?? ViewModel.EffectiveSaveReplayHotkey,
                hotkeyHint: "to save a clip");
        }
        catch (Exception error)
        {
            AppLog.Error("Game detected overlay failed", error);
        }
    }

    // "Auto clip started - X detected, ..." - a GSI listener spotting a
    // highlight-worthy event, separate from the clip-saved family below
    // (EnableClipOverlay covers the actual save lifecycle).
    private void ShowAutoClipPendingNotification(string message)
    {
        if (ViewModel is null) return;
        if (!ViewModel.Settings.EnableAutoClipPendingOverlay)
        {
            AppLog.Info("Clip overlay skipped: trigger=auto-clip-pending, reason=EnableAutoClipPendingOverlay=false.");
            return;
        }

        try
        {
            ShowClipOverlay("auto-clip-pending", ViewModel.Settings.ClipOverlayPosition, message, playSound: false);
        }
        catch (Exception error)
        {
            AppLog.Error("Auto clip pending overlay failed", error);
        }
    }

    private void ShowAutoClipFailedNotification()
    {
        if (ViewModel is null) return;
        if (!ViewModel.Settings.EnableAutoClipFailedOverlay)
        {
            AppLog.Info("Clip overlay skipped: trigger=auto-clip-failed, reason=EnableAutoClipFailedOverlay=false.");
            return;
        }

        try
        {
            ShowClipOverlay("auto-clip-failed", ViewModel.Settings.ClipOverlayPosition, "Auto Clip Failed", playSound: false);
        }
        catch (Exception error)
        {
            AppLog.Error("Auto clip failed overlay failed", error);
        }
    }

    private readonly ConcurrentDictionary<Guid, byte> _uiOwnedSaveIds = new();
    private readonly Queue<Guid> _uiOwnedSaveOrder = new();
    private ClipOverlayCoordinator? _clipOverlayCoordinator;

    private ClipOverlayCoordinator ClipNotifications => _clipOverlayCoordinator ??= new ClipOverlayCoordinator(
        new NativeClipOverlaySurface(),
        new ClipOverlayScheduler(),
        ClipNotificationSound.Play);

    private void RememberUiOwnedSave(Guid saveId)
    {
        if (_uiOwnedSaveIds.ContainsKey(saveId)) return;
        _uiOwnedSaveIds[saveId] = 0;
        _uiOwnedSaveOrder.Enqueue(saveId);
        while (_uiOwnedSaveOrder.Count > 256) _uiOwnedSaveIds.TryRemove(_uiOwnedSaveOrder.Dequeue(), out _);
    }

    private void ShowClipOverlay(string trigger, string position, string text, bool playSound, bool saveStart = false, bool saveCompletion = false, string? hotkey = null, string hotkeyHint = "", Guid? saveId = null, DateTime? requestedUtc = null, bool showVisual = true)
    {
        var now = DateTime.UtcNow;
        var workflowId = saveId.GetValueOrDefault();
        if (workflowId == Guid.Empty) workflowId = Guid.NewGuid();
        var kind = text.Contains("Failed", StringComparison.OrdinalIgnoreCase) || trigger == "replay-stopped" ? ClipOverlayKind.Failure
            : saveStart ? ClipOverlayKind.Saving
            : saveCompletion || playSound && text.Contains("Saved", StringComparison.OrdinalIgnoreCase) ? ClipOverlayKind.Saved
            : trigger.Contains("auto-clip", StringComparison.OrdinalIgnoreCase) ? ClipOverlayKind.AutoClip
            : trigger.Contains("game-detected", StringComparison.OrdinalIgnoreCase) ? ClipOverlayKind.GameStarted
            : trigger.Contains("full-session", StringComparison.OrdinalIgnoreCase) ? ClipOverlayKind.Recording
            : ClipOverlayKind.Standalone;
        var title = text;
        string? detail = null;
        if (text.StartsWith("Clipping started - ", StringComparison.OrdinalIgnoreCase))
        {
            title = "Clipping started";
            detail = text[19..];
        }
        else if (text.StartsWith("Auto clip started", StringComparison.OrdinalIgnoreCase))
        {
            title = "Auto clip started";
            var separator = text.IndexOf('—');
            if (separator >= 0) detail = text[(separator + 1)..].Trim();
        }
        else if (text.Contains("video was frozen", StringComparison.OrdinalIgnoreCase))
        {
            title = "Clip Saved";
            detail = "Video was frozen";
        }
        else if (saveStart && !string.Equals(text, "Clip Saving…", StringComparison.Ordinal))
        {
            title = "Clip Saving…";
            detail = text.Replace("Saving ", string.Empty, StringComparison.OrdinalIgnoreCase).Replace(" Clip…", string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // The coordinator deliberately queues sound off the UI thread. Capture
        // current settings here while this UI-owned window is still the caller,
        // so its callback has no Avalonia state to read on that worker thread.
        var soundVolume = playSound && ViewModel?.Settings.EnableClipOverlaySound == true
            ? ViewModel.Settings.ClipOverlayVolume
            : null;
        var target = ClipOverlayTargeting.Resolve(ClipOverlayHints());
        AppLog.Info($"Clip overlay publish: id={workflowId}, trigger={trigger}, stage={(saveCompletion ? 1 : 0)}, kind={kind}, monitor={target.DeviceName}, reason={target.ReasonLabel}.");
        ClipNotifications.Publish(new ClipOverlayEvent(
            workflowId,
            saveCompletion ? 1 : 0,
            requestedUtc ?? now,
            now,
            kind switch { ClipOverlayKind.Failure => 100, ClipOverlayKind.Saving or ClipOverlayKind.Saved => 80, ClipOverlayKind.AutoClip => 50, ClipOverlayKind.Recording or ClipOverlayKind.GameStarted => 40, _ => 30 },
            kind,
            title,
            detail,
            target,
            ClipOverlayPlacementParser.Parse(position),
            ViewModel?.Settings.ExcludeOverlaysFromCapture ?? true,
            ShowVisual: showVisual,
            Hotkey: string.IsNullOrWhiteSpace(hotkey) ? null : hotkey,
            HotkeyHint: hotkeyHint,
            SoundVolume: soundVolume));
    }

    // Where the user is playing, as far as ClypDat knows right now: the
    // detected game's window, the window or monitor replay is capturing, and
    // the desktop-capture monitor when capturing the desktop.
    private ClipOverlayTargetHints ClipOverlayHints()
    {
        var active = _activeReplayConfigSnapshot;
        var detection = ViewModel?.ActiveGameDetection;
        var desktop = ViewModel?.IsEffectiveDesktopCapture == true;
        var capturingDesktop = active is not null && string.Equals(active.CaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase);
        return new ClipOverlayTargetHints(
            GameWindow: detection is { IsDetected: true } ? detection.WindowHandle : 0,
            CaptureWindow: active is { GameWindowHandle: not 0 } && !capturingDesktop ? (nint)active.GameWindowHandle : 0,
            CaptureMonitorDeviceName: capturingDesktop ? active!.CaptureMonitorDeviceName : null,
            DesktopMonitorDeviceName: desktop ? ViewModel!.Settings.ReplayDesktopMonitorDeviceName : null);
    }

    private void ReplayBuffer_OnRecordingStopped(object? sender, EventArgs e)
    {
        CaptureBackgroundWorkGate.EndCapture();
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel is not null)
            {
                ViewModel.IsReplayRecording = false;
                ViewModel.RecorderStatus = ReplayIdleStatus;
            }
        });
    }

    private async Task RefreshRemoteGameIconsAsync()
    {
        // Curated icon overrides ride the same once-a-day cadence. Only used
        // for games the Steam store search resolves wrongly or not at all, so
        // a failure here costs nothing.
        if (CaptureBackgroundWorkGate.IsCaptureActive) return;
        try { await RemoteGameIconsService.RefreshAsync(CaptureBackgroundWorkGate.CaptureCancellation); }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshRemoteGameCatalogAsync()
    {
        var updated = await RemoteGameCatalogService.RefreshAsync();
        if (updated is not null) _gameDetector.ApplyRemoteCatalog(updated);
    }

    private async Task EnsureLibraryFolderAsync()
    {
        if (ViewModel is null) return;
        var configured = ViewModel.Settings.LibraryFolder;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (await Task.Run(() => Directory.Exists(configured))) return;
            // A configured folder (often a network share) that's just not reachable
            // THIS MOMENT (not yet mounted, VPN not up, drive letter not remapped)
            // must NOT fall through to creating a new local folder and overwriting
            // the setting below - that would silently redirect every future
            // recording to local disk while the user's whole existing library on
            // the share becomes invisible, with no way back short of manually
            // re-entering the path. Leave the setting alone; RefreshLibraryAsync
            // will just show an empty library until the share comes back.
            AppLog.Error($"Library folder unreachable at startup: {configured} - leaving the setting as-is instead of switching to a local default.");
            return;
        }

        var path = DefaultLibraryFolder();
        Directory.CreateDirectory(path);
        LibraryLayout.EnsureRoots(path);
        await ViewModel.LoadLibraryFolderAsync(path);
    }

    // First run: ClypDat gets a Videos\ClypDat folder with the standard Clips/VODs
    // layout, so recording never blocks behind a folder picker.
    private static string DefaultLibraryFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "ClypDat");

    private void TimelineSurface_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateTimelineChrome();
    }

    private void TimelineViewport_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateTimelineContentWidth();
        UpdateTimelineChrome();
    }

    private void TimelineScrollViewer_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Delta.Y == 0) return;

        var viewportWidth = TimelineViewportWidth();
        if (viewportWidth <= 0) return;

        var oldWidth = Math.Max(viewportWidth, TimelineContent.Bounds.Width);
        var pointerX = Math.Clamp(e.GetPosition(TimelineScrollViewer).X, 0, viewportWidth);
        var contentFraction = Math.Clamp((TimelineScrollViewer.Offset.X + pointerX) / oldWidth, 0, 1);
        var steps = Math.Clamp(e.Delta.Y, -TimelineMaximumZoomEventSteps, TimelineMaximumZoomEventSteps);
        var zoom = Math.Clamp(_timelineZoom * Math.Pow(TimelineZoomStep, steps),
            TimelineMinimumZoom, TimelineMaximumZoom());
        if (Math.Abs(zoom - _timelineZoom) < 0.001)
        {
            e.Handled = true;
            return;
        }

        _timelineZoom = zoom;
        HoldTimelineViewport();
        var newWidth = UpdateTimelineContentWidth();
        UpdateTimelineChrome();
        var targetOffset = Math.Clamp(contentFraction * newWidth - pointerX, 0, Math.Max(0, newWidth - viewportWidth));
        // Twice, deliberately. The ScrollViewer still clamps an offset against
        // the extent it measured before the width changed, so this one can come
        // up short - but leaving it to the posted callback alone renders a frame
        // at the new width with the old offset, which is a sideways lurch away
        // from whatever the pointer was on.
        TimelineScrollViewer.Offset = new Vector(targetOffset, 0);
        Dispatcher.UIThread.Post(() =>
        {
            if (Math.Abs(_timelineZoom - zoom) < 0.001)
            {
                HoldTimelineViewport();
                TimelineScrollViewer.Offset = new Vector(targetOffset, 0);
            }
        }, DispatcherPriority.Loaded);
        e.Handled = true;
    }

    // How far in the timeline can go for the clip that is open. Duration is
    // read per gesture rather than cached: the editor keeps the same timeline
    // across clips of very different lengths.
    private double TimelineMaximumZoom()
    {
        var seconds = ViewModel?.Duration.TotalSeconds ?? 0;
        if (seconds <= 0) return TimelineMinimumZoomCeiling;

        // Zoom widens the content rather than windowing it, so the ceiling is
        // also a ceiling on how wide a surface every lane is asked to draw:
        // one waveform point per pixel column, one filmstrip stretched across
        // the lot. Past this the arithmetic per lane per render stops being
        // free, and no clip is short enough to need it.
        var viewportWidth = TimelineViewportWidth();
        var widthCeiling = viewportWidth > 0
            ? TimelineMaximumContentWidth / viewportWidth
            : TimelineMaximumZoomCeiling;

        return Math.Clamp(Math.Min(seconds / TimelineMinimumVisibleSeconds, widthCeiling),
            TimelineMinimumZoomCeiling, TimelineMaximumZoomCeiling);
    }

    private void HoldTimelineViewport() =>
        _timelineViewportHeldUntilTicks = DateTime.UtcNow.Ticks + TimelineViewportHold;

    private double TimelineViewportWidth()
    {
        var width = TimelineScrollViewer.Viewport.Width;
        if (!double.IsFinite(width) || width <= 0) width = TimelineScrollViewer.Bounds.Width;
        return double.IsFinite(width) ? Math.Max(0, width) : 0;
    }

    private double UpdateTimelineContentWidth()
    {
        var width = TimelineViewportWidth() * _timelineZoom;
        if (width > 0) TimelineContent.Width = width;
        return Math.Max(1, width);
    }

    private void ResetTimelineZoom()
    {
        _timelineZoom = TimelineMinimumZoom;
        UpdateTimelineContentWidth();
        TimelineScrollViewer.Offset = default;
    }

    private async void ClipCard_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A title click is an inline rename request, never a card-open. The
        // editor's open path starts asynchronous timeline hydration, and if
        // that won the routed-pointer race a clip without a filmstrip looked
        // like it could not be renamed until its timeline image arrived.
        if (sender is not Control control || !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        if (IsCardChromeSource(e.Source, control)) return;
        if (sender is not Control { DataContext: ClipCardViewModel clip } || ViewModel is null) return;

        e.Handled = true;
        await OpenClipCardAsync(clip);
    }

    private void ClipGame_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ClipCardViewModel clip } gameBlock ||
            !e.GetCurrentPoint(gameBlock).Properties.IsLeftButtonPressed ||
            ViewModel is null) return;

        e.Handled = true;
        _clipHoverPreview.Stop("game filter selected");
        ViewModel.SelectGameSection(clip.GameFilterKey);
        ResetLibraryFilterScroll();
    }

    private ContextMenu? _clipContextMenu;

    private void ClipCard_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: ClipCardViewModel clip } card) return;

        _changeGameFlyout?.Hide();
        var menu = _clipContextMenu ??= CreateClipContextMenu();
        menu.DataContext = clip;
        menu.Open(card);
        e.Handled = true;
    }

    private ContextMenu CreateClipContextMenu()
    {
        MenuItem Item(string header, EventHandler<RoutedEventArgs> click)
        {
            var item = new MenuItem { Header = header };
            item.Click += click;
            item.PointerEntered += ClipContextMenuItem_OnPointerEntered;
            return item;
        }

        var rename = Item("Rename", ClipContextRename_OnClick);
        rename.Bind(MenuItem.HeaderProperty, new Binding(nameof(ClipCardViewModel.RenameActionLabel)));

        var changeGame = new MenuItem { Classes = { "changeGameMenuItem" }, StaysOpenOnClick = true };
        changeGame.Bind(Visual.IsVisibleProperty, new Binding(nameof(ClipCardViewModel.CanChangeGame)));
        changeGame.Bind(MenuItem.HeaderProperty, new Binding(nameof(ClipCardViewModel.SetGameActionLabel)));
        changeGame.PointerEntered += ClipContextSetGame_OnPointerEntered;

        var delete = new MenuItem { Header = "Delete", Foreground = AppThemeService.Brush("Semantic_D85E61", "#D85E61") };
        delete.Click += ClipContextDelete_OnClick;
        delete.PointerEntered += ClipContextMenuItem_OnPointerEntered;

        return new ContextMenu
        {
            Classes = { "clipContextMenu" },
            Width = 190,
            Items =
            {
                Item("Export", ClipContextExport_OnClick),
                Item("Share", ClipContextShare_OnClick),
                Item("Open", ClipContextOpen_OnClick),
                rename,
                changeGame,
                Item("Open file location", ClipContextOpenLocation_OnClick),
                new Separator(),
                delete
            }
        };
    }

    // Whether a press landed on one of the card's own interactive controls
    // rather than on the card itself.
    //
    // This used to test e.Source's own type. Hit testing reports the INNERMOST
    // visual, and for a templated Button that is normally its ContentPresenter -
    // the themed Background that makes the button hit-testable at all lives
    // there, not on the Button. So only the share button's 17x17 PathIcon and
    // its bare edges ever matched; a press anywhere else inside its 40x40 box
    // fell through and opened the clip in the editor instead of sharing it.
    //
    // Walking up to the card root instead means a press is attributed to
    // whatever control actually owns it, however that control is templated.
    private static bool IsCardChromeSource(object? source, Control cardRoot)
    {
        for (var visual = source as Visual; visual is not null && !ReferenceEquals(visual, cardRoot); visual = visual.GetVisualParent())
        {
            if (visual is CheckBox or Button or PathIcon or TextBox) return true;
            if (visual is TextBlock { Classes: var textClasses } && textClasses.Contains("editableTitle")) return true;
            if (visual is Border { Classes: var borderClasses } && borderClasses.Contains("clipGameFilter")) return true;
        }

        return false;
    }

    // Wall clock from the user's click to the first decoded frame appearing.
    // "Editor first frame after Xms" only ever measured the tail of that - it
    // starts once the video load has already finished - so the part of the wait
    // the user actually stares at the thumbnail placeholder for (engine
    // construction, thread-pool pickup, the previous clip's teardown) was
    // entirely invisible in the logs. Marked at each stage below.
    private async Task<bool> OpenClipCardAsync(ClipCardViewModel clip)
    {
        try
        {
            return await OpenClipCardCoreAsync(clip);
        }
        catch (Exception error)
        {
            // Every card entry point is async void; unhandled, this reached the
            // app-wide handler and left the editor half-open on a poster that
            // never lifted.
            AppLog.Error($"Clip open failed: {clip.Path}", error);
            if (ViewModel?.IsEditorVisible == true) ShowEditorLoadError("This clip couldn't be opened.");
            return false;
        }
    }

    private async Task<bool> OpenClipCardCoreAsync(ClipCardViewModel clip)
    {
        if (ViewModel is null) return false;
        var openClock = System.Diagnostics.Stopwatch.StartNew();
        var warmup = ClaimEditorHoverWarmup(clip.Path);
        _clipHoverPreview.Stop("clip opened");
        // Snapshot while Library is still visible/laid out - once
        // OpenClipAsync flips IsEditorVisible, LibraryScrollViewer collapses
        // and its containers stop reflecting real layout until it's shown
        // again. See the IsEditorVisible PropertyChanged handler for the
        // restore half of this.
        if (ViewModel.IsLibraryVisible)
        {
            _libraryReturnAnchor = ComputeLibraryAnchor();
            _libraryReturnAnchorDirty = false;
        }
        if (!await ViewModel.OpenClipAsync(clip))
        {
            CancelEditorHoverWarmup(warmup);
            return false;
        }
        _claimedEditorHoverWarmup = warmup;
        AppLog.Debug($"Editor open trace: editor state ready at {openClock.ElapsedMilliseconds}ms (UI thread).");
        QueueEditorPlayback(openClock);
        return true;
    }

    // A parked margin keeps the native hosts alive, correctly sized, and out
    // of the window. IsVisible would hide and shrink the holder to 1x1; opacity
    // alone would leave the native child painting over Avalonia siblings.
    private void UpdateEditorSurfaceVisibility()
    {
        if (ViewModel is null) return;
        // Settings becomes visible before the editor flag is cleared. Treat it
        // as covering the editor now, so its native Spotify card cannot linger
        // until the preview timer gets a turn.
        var showEditor = ViewModel.IsEditorVisible && !ViewModel.IsSettingsVisible;
        if (ViewModel.IsVideoFullscreen && (!showEditor || ViewModel.IsEditorVideoLoading)) SuspendFullscreenPresentation();
        if (!showEditor) HideSpotifyPreview();
        EditorPanelRoot.Opacity = showEditor ? 1 : 0;
        EditorPanelRoot.IsHitTestVisible = showEditor;
        EditorPanelRoot.IsEnabled = showEditor && !ViewModel.IsSelectedSpotifyProcessing;
        EditorPanelRoot.Margin = showEditor ? default : OffscreenPark;
        EditorVideoView.Margin = ViewModel.IsEditorVideoAreaVisible ? default : OffscreenPark;
        SyncEditorLoadingOverlay();
    }

    // A new loading stretch starts the spinner delay over; the end of one
    // (the video revealed) also clears any error it was showing.
    private void RestartEditorLoadingIndicator()
    {
        _editorLoadingIndicatorTimer.Stop();
        _editorLoadingIndicatorDue = false;
        if (ViewModel?.IsEditorVideoLoading == true) _editorLoadingIndicatorTimer.Start();
        else _editorLoadError = null;
    }

    // The poster itself binds to IsEditorVideoLoading. This decides what sits
    // on it: nothing, the dimmed spinner once the delay has passed, or a
    // failed open's message with Try again. The spinner is only in the tree
    // while it shows - ClypDatLoader's compositor animations run for as long
    // as it is attached, and the editor panel stays attached (parked) all the
    // time the Library is up.
    private void SyncEditorLoadingOverlay()
    {
        if (ViewModel is null) return;
        var showing = ViewModel.IsEditorVideoLoading && ViewModel.IsEditorVisible && !ViewModel.IsSettingsVisible;
        var error = showing ? _editorLoadError : null;
        var spinner = showing && error is null && _editorLoadingIndicatorDue;
        EditorLoadingScrim.Opacity = error is not null || spinner ? 1 : 0;
        EditorLoadingSpinnerHost.Child = spinner
            ? _editorLoadingSpinner ??= new ClypDatLoader { Width = 64, Height = 64, Foreground = Brushes.White }
            : null;
        EditorLoadErrorPanel.IsVisible = error is not null;
        EditorLoadErrorText.Text = error ?? string.Empty;
        EditorLoadErrorDetail.Text = _editorLoadErrorDetail ?? string.Empty;
        EditorLoadErrorDetail.IsVisible = error is not null && !string.IsNullOrWhiteSpace(_editorLoadErrorDetail);
        EditorLoadingOverlay.IsHitTestVisible = error is not null;
    }

    // Leaves the clip on its poster (re-parking the native view if it had been
    // revealed, so no half-started picture shows through) with a message and
    // Try again - never a spinner that runs forever, never a silent dead end.
    private void ShowEditorLoadError(string message, string? detail = null)
    {
        if (ViewModel is null || _editorLoadError is not null) return;
        // Failure settles this open. Keep its poster, but cancel all work that
        // could later reveal it or replace the original error.
        _playbackStartCts?.Cancel();
        if (_playback is { } failedPlayback)
        {
            failedPlayback.Pause();
            QueueEditorBackgroundStop(failedPlayback);
        }
        AppLog.Info($"Editor open failed on screen: path={ViewModel.SelectedVideoPath}, message={message}, detail={detail ?? "none"}");
        ViewModel.IsPlaying = false;
        ViewModel.IsEditorVideoLoading = true;
        _editorLoadingIndicatorTimer.Stop();
        _editorLoadError = message;
        _editorLoadErrorDetail = detail;
        SyncEditorLoadingOverlay();
    }

    private void EditorLoadRetryButton_OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RetryEditorLoad();
    }

    private void RetryEditorLoad()
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        AppLog.Info($"Editor open retried: {ViewModel.SelectedVideoPath}");
        _editorLoadError = null;
        RestartEditorLoadingIndicator();
        SyncEditorLoadingOverlay();
        QueueEditorPlayback();
    }

    // Starts the audio an open is about to wait on before the video load, not
    // after it. See PlaybackSession.PrefetchOpeningAudio.
    private static void PrefetchEditorOpeningAudio(MainWindowViewModel model)
    {
        var streams = model.TimelineTracks.Where(track => track.IsAudio).Select(track => track.StreamIndex).ToArray();
        PlaybackSession.PrefetchOpeningAudio(model.SelectedVideoPath, streams, model.Duration, model.CurrentTime, "open");
    }

    private async Task WatchEditorOpenAsync(MainWindowViewModel model, string path, System.Diagnostics.Stopwatch openClock, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(RemainingEditorOpenTime(openClock), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested || !ReferenceEquals(ViewModel, model) || !model.IsEditorVideoLoading ||
            _editorLoadError is not null || !string.Equals(model.SelectedVideoPath, path, StringComparison.OrdinalIgnoreCase)) return;
        AppLog.Error($"Editor open stalled: path={path}, clickMs={openClock.ElapsedMilliseconds}, playback={_playback is not null}, composition={(_playback?.Composition is { } output ? DescribeCompositionStatus(output) : "none")}.");
        ShowEditorLoadError(PlaybackSession.IsNetworkPath(path)
            ? "This network clip took too long to load."
            : "This clip is taking too long to load.",
            PlaybackSession.IsNetworkPath(path) ? "Check the network drive connection, then try again." : null);
    }

    private async void ClipContextExport_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip } || ViewModel is null) return;
        if (!await OpenClipCardAsync(clip)) return;
        await ExportCurrentClipAsync();
    }

    private async void ClipContextOpen_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip }) return;
        await OpenClipCardAsync(clip);
    }

    private async void ClipContextShare_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip } || ViewModel is null) return;
        if (!await ViewModel.PrepareClipForShareAsync(clip)) return;
        await ShareCurrentClipAsync();
    }

    private async void ClipCardShare_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ClipCardViewModel clip } || ViewModel is null) return;
        if (!await ViewModel.PrepareClipForShareAsync(clip)) return;
        await ShareCurrentClipAsync();
    }

    // The link button on a library tile: the Share dialog, already getting the
    // link, so its progress, cancel and errors all live in one place.
    private async void ClipCardGetLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ClipCardViewModel clip } || ViewModel is null) return;
        // Already shared and still live: copy that link rather than upload the
        // clip again (which would also count against storage twice).
        if (await ViewModel.TryCopySharedLinkAsync(clip, async text => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text); }))
            return;
        // No plan: the plans to pick from, rather than an encode that the
        // site would refuse at the end.
        if (!ViewModel.ClipPlanActive)
        {
            await new ClipPlansDialog(ViewModel).ShowDialog(this);
            return;
        }
        if (!await ViewModel.PrepareClipForShareAsync(clip)) return;
        await ShareCurrentClipAsync(getLink: true);
    }

    private async void ClipContextRename_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip } || ViewModel is null) return;

        // Renaming from inside a multi-selection applies to all of it; a
        // right-click on a card that isn't part of the selection is still a
        // plain single rename of that card.
        var selected = ViewModel.AllClips.Where(item => item.IsSelected).ToArray();
        if (clip.IsSelected && selected.Length > 1)
        {
            await RenameClipsAsync(selected);
            return;
        }

        await RenameClipCardAsync(clip);
    }

    // Medal imports whose game came through wrong or unparseable - they land
    // in "Unknown Game" together despite being from different games, so this
    // is per clip rather than a rename of the whole group.
    //
    // A nested MenuItem submenu (Items populated dynamically from the
    // ContextMenu's own Opening event, same pattern GameContextMenu_OnOpening
    // already uses for "Move to folder") never actually showed its dropdown
    // here. MenuFlyout next - fixed showing it up (see git history for the
    // detached-anchor cause), but its Menu-based dismiss semantics never
    // reliably light-dismissed on an outside click when built ad hoc like
    // this. Plain Flyout is a simpler primitive built specifically for "show
    // a popover, close it on an outside click", with its Content just a
    // StackPanel of ordinary Buttons styled to look like menu rows.
    //
    // StaysOpenOnClick on the XAML MenuItem keeps the parent ContextMenu
    // open (rather than the whole menu vanishing the instant "Change game"
    // is interacted with, only for this flyout to then appear in its place)
    // - the MenuItem itself is now guaranteed to stay attached to the tree
    // too, so it doubles as a real anchor: the flyout opens beside it, to
    // the right, like a genuine submenu would. Opens on hover
    // (PointerEntered), same as a real submenu, rather than requiring a
    // click - the row's own header carries a right-pointing arrow (in XAML)
    // to signal that.
    private Flyout? _changeGameFlyout;
    private MenuItem? _changeGameMenuItem;
    private Control? _changeGameFlyoutContent;
    private DispatcherTimer? _changeGameFlyoutHoverTimer;

    // Since Change Game opens on hover rather than a click, hovering any
    // OTHER row in the same context menu needs to close it too - otherwise
    // it just sits there covering/blocking the rest of the menu. This alone
    // turned out not to be enough: an open Popup captures the pointer for
    // its own light-dismiss tracking, which means the sibling rows stop
    // receiving PointerEntered at all while the flyout is open, not just
    // while the cursor happens to be over it - "hovering another row" never
    // fires in the first place. Kept as a harmless backup for whichever
    // path (if any) still gets through.
    private void ClipContextMenuItem_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        _changeGameFlyout?.Hide();
    }

    // A Flyout lives on a separate popup surface and captures pointer input,
    // so neither the trigger row nor sibling menu rows reliably receive
    // leave/enter events while it is open. Poll the screen cursor while this
    // one flyout is visible instead; both controls can always report their
    // screen bounds regardless of the popup's input routing.
    private void StartChangeGameFlyoutHoverTracking()
    {
        _changeGameFlyoutHoverTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(30)
        };
        _changeGameFlyoutHoverTimer.Tick -= ChangeGameFlyoutHoverTimer_OnTick;
        _changeGameFlyoutHoverTimer.Tick += ChangeGameFlyoutHoverTimer_OnTick;
        _changeGameFlyoutHoverTimer.Start();
    }

    private void StopChangeGameFlyoutHoverTracking()
    {
        _changeGameFlyoutHoverTimer?.Stop();
    }

    private void ChangeGameFlyoutHoverTimer_OnTick(object? sender, EventArgs e)
    {
        if (_changeGameFlyout is null)
        {
            StopChangeGameFlyoutHoverTracking();
            return;
        }

        if (!GetCursorPos(out var cursor)) return;
        if (!IsCursorOverChangeGameFlyout(cursor)) _changeGameFlyout.Hide();
    }

    private bool IsCursorOverChangeGameFlyout(CursorPoint cursor)
    {
        if (_changeGameMenuItem is null || _changeGameFlyoutContent is null) return false;
        if (!TryGetScreenBounds(_changeGameMenuItem, out var rowTopLeft, out var rowBottomRight)) return false;

        if (IsCursorWithin(cursor, rowTopLeft, rowBottomRight)) return true;
        if (!TryGetScreenBounds(_changeGameFlyoutContent, out var flyoutTopLeft, out var flyoutBottomRight)) return false;

        // Includes the presenter's border/padding around the ScrollViewer.
        const int flyoutPadding = 8;
        if (IsCursorWithin(cursor, flyoutTopLeft, flyoutBottomRight, flyoutPadding)) return true;

        // Keep a narrow bridge across the intentional placement offset, so
        // crossing from the parent row into the submenu cannot dismiss it.
        var bridgeLeft = Math.Min(rowBottomRight.X, flyoutTopLeft.X - flyoutPadding);
        var bridgeRight = Math.Max(rowBottomRight.X, flyoutTopLeft.X - flyoutPadding);
        var bridgeTop = Math.Max(rowTopLeft.Y, flyoutTopLeft.Y - flyoutPadding);
        var bridgeBottom = Math.Min(rowBottomRight.Y, flyoutBottomRight.Y + flyoutPadding);
        return cursor.X >= bridgeLeft && cursor.X < bridgeRight
               && cursor.Y >= bridgeTop && cursor.Y < bridgeBottom;
    }

    private static bool TryGetScreenBounds(Control control, out PixelPoint topLeft, out PixelPoint bottomRight)
    {
        topLeft = default;
        bottomRight = default;
        if (control.Bounds.Width <= 0 || control.Bounds.Height <= 0) return false;

        try
        {
            topLeft = control.PointToScreen(new Point(0, 0));
            bottomRight = control.PointToScreen(new Point(control.Bounds.Width, control.Bounds.Height));
            return bottomRight.X > topLeft.X && bottomRight.Y > topLeft.Y;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsCursorWithin(CursorPoint cursor, PixelPoint topLeft, PixelPoint bottomRight, int padding = 0)
    {
        return cursor.X >= topLeft.X - padding && cursor.X < bottomRight.X + padding
               && cursor.Y >= topLeft.Y - padding && cursor.Y < bottomRight.Y + padding;
    }

    private void ClipContextSetGame_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (ViewModel is null) return;
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip } menuItem) return;

        _changeGameFlyout?.Hide();
        _changeGameMenuItem = menuItem;

        var flyout = new Flyout
        {
            Placement = Avalonia.Controls.PlacementMode.RightEdgeAlignedTop,
            HorizontalOffset = 8
        };
        _changeGameFlyout = flyout;
        if (!menuItem.Classes.Contains("changeGameMenuItemOpen")) menuItem.Classes.Add("changeGameMenuItemOpen");
        flyout.Closed += (_, _) =>
        {
            menuItem.Classes.Remove("changeGameMenuItemOpen");
            if (_changeGameFlyout == flyout)
            {
                _changeGameFlyout = null;
                _changeGameMenuItem = null;
                _changeGameFlyoutContent = null;
                StopChangeGameFlyoutHoverTracking();
            }
        };

        void PickGame(string? gameName)
        {
            flyout.Hide();
            _ = ChangeClipGameAsync(clip, gameName);
        }

        var list = new StackPanel { Spacing = 2, MinWidth = 160 };

        // Null gameName tells ChangeClipGameAsync to prompt for a brand new
        // name instead of using one already in the library.
        var addGame = new Button { Classes = { "flyoutMenuItem" }, Content = "+ Add Game" };
        addGame.Click += (_, _) => PickGame(null);
        list.Children.Add(addGame);

        var otherGames = ViewModel.GameFilterOptions
            .Select(option => option.Key)
            .Where(key => !string.Equals(key, clip.GameFilterKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (otherGames.Length > 0) list.Children.Add(new Separator());
        foreach (var game in otherGames)
        {
            var item = new Button { Classes = { "flyoutMenuItem" }, Content = game };
            item.Click += (_, _) => PickGame(game);
            list.Children.Add(item);
        }

        var flyoutContent = new ScrollViewer { MaxHeight = 320, Content = list };
        _changeGameFlyoutContent = flyoutContent;
        flyout.Content = flyoutContent;

        flyout.ShowAt(menuItem);
        StartChangeGameFlyoutHoverTracking();
    }

    private async Task ChangeClipGameAsync(ClipCardViewModel clip, string? gameName)
    {
        if (ViewModel is null) return;

        var selected = ViewModel.AllClips.Where(item => item.IsSelected).ToArray();
        var targets = clip.IsSelected && selected.Length > 1 ? selected : new[] { clip };

        if (gameName is null)
        {
            var heading = targets.Length > 1 ? $"Change game for {targets.Length} clips" : "Change game";
            // Prefilled with what it's filed under now, so correcting a
            // spelling doesn't mean retyping the whole name.
            gameName = await PromptRenameAsync(clip.GameFilterKey, heading, "Game name");
            if (string.IsNullOrWhiteSpace(gameName)) return;
        }

        var (moved, failed) = await ViewModel.SetClipsGameAsync(targets, gameName);
        if (failed > 0)
        {
            await ShowMessageAsync(
                "Some clips couldn't be moved",
                $"Filed {moved} clip(s) under \"{gameName.Trim()}\", but {failed} could not be moved - they're probably open in another program.");
        }
    }

    private async Task RenameClipsAsync(IReadOnlyList<ClipCardViewModel> clips)
    {
        if (ViewModel is null || clips.Count == 0) return;

        var newTitle = await PromptRenameAsync(string.Empty, $"Rename {clips.Count} clips", "Clip title");
        if (newTitle is null) return;
        var trimmed = newTitle.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;

        // Batch naming gives every selected clip a filename from its own
        // timestamp and makes the visible title match that resolved filename
        // stem, so a run of clips named together remains distinguishable.
        foreach (var clip in clips)
        {
            try
            {
                await ViewModel.RenameClipForBatchAsync(clip, trimmed);
            }
            catch (Exception error)
            {
                await ShowMessageAsync("Rename failed", error.Message);
            }
        }
    }

    // At most one inline title edit is open at a time - BeginInlineTitleEdit
    // resolves whichever of these is set before starting a new one, and the
    // window-level tunnel handler (registered in the constructor) uses them
    // to close/commit the box the instant a click lands anywhere else.
    private TextBox? _activeInlineTitleEdit;
    private Action<bool>? _resolveActiveInlineTitleEdit;

    // Hovering the title (TextBlock.editableTitle's underline in
    // AppStyles.axaml) is the only affordance now - clicking it swaps it for
    // a boxless TextBox in place, so the title itself becomes editable instead
    // of opening a separate "type a new name" dialog.
    private void ClipTitle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TextBlock { DataContext: ClipCardViewModel clip } titleBlock) return;
        if (!e.GetCurrentPoint(titleBlock).Properties.IsLeftButtonPressed) return;
        if (titleBlock.Parent is not Panel container) return;

        e.Handled = true;
        BeginInlineTitleEdit(container, titleBlock, clip);
    }

    private void ClipTitleEdit_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_activeInlineTitleEdit is not { } editBox) return;
        if (e.Source is Visual visual && (visual == editBox || editBox.IsVisualAncestorOf(visual))) return;
        _resolveActiveInlineTitleEdit?.Invoke(true);
    }

    private void BeginInlineTitleEdit(Panel container, TextBlock titleBlock, ClipCardViewModel clip)
    {
        // Only one at a time - starting a new one commits/closes whatever
        // was already open elsewhere in the library.
        _resolveActiveInlineTitleEdit?.Invoke(true);

        var isFileTitle = clip.IsAutoClip || clip.IsMedalImport;
        var originalText = isFileTitle ? clip.GameNameLabel : (clip.CustomTitle ?? string.Empty);

        var editBox = new TextBox
        {
            Text = originalText,
            // Manual clips with no CustomTitle start empty (so committing an
            // unchanged blank field stays a no-op / typing straight away
            // replaces the placeholder) - the watermark shows what's
            // actually on the card right now (clip.TileMainLabel, e.g.
            // "Clip from July 23, 2026") so the empty box doesn't look blank
            // for no reason.
            PlaceholderText = clip.TileMainLabel,
            Classes = { "inlineTitleEdit" },
            FontSize = 15,
            FontWeight = Avalonia.Media.FontWeight.Bold,
            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
            // No box (inlineTitleEdit in AppStyles.axaml) and no padding, so
            // the text stays exactly where the TextBlock drew it.
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            // Fluent's TextBox defaults to a much taller MinHeight (~32px)
            // than a plain 15px Bold TextBlock's own line height - without
            // pinning this down explicitly, swapping the two made the whole
            // card visibly jump/reflow the instant editing started, then
            // snapping back when it ended.
            MinHeight = 0,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        titleBlock.IsVisible = false;
        container.Children.Add(editBox);
        _activeInlineTitleEdit = editBox;

        Dispatcher.UIThread.Post(() =>
        {
            editBox.Focus();
            editBox.SelectAll();
        });

        // Enter/blur/click-elsewhere all commit, Escape cancels - guarded by
        // resolved so removing the box (which can itself trigger a blur)
        // can't re-fire and commit a second time.
        var resolved = false;

        async void Resolve(bool save)
        {
            if (resolved) return;
            resolved = true;

            container.Children.Remove(editBox);
            titleBlock.IsVisible = true;
            _activeInlineTitleEdit = null;
            _resolveActiveInlineTitleEdit = null;

            if (!save) return;
            var newTitle = (editBox.Text ?? string.Empty).Trim();
            if (isFileTitle && string.IsNullOrWhiteSpace(newTitle)) return;
            if (newTitle == originalText) return;

            // Same async void hazard: the rename does File.Move and sidecar writes,
            // and an IOException escaping here would take the process down.
            try
            {
                await ApplyClipTitleRenameAsync(clip, newTitle);
            }
            catch (Exception error)
            {
                AppLog.Error("Inline clip title rename failed", error);
            }
        }

        _resolveActiveInlineTitleEdit = Resolve;

        editBox.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == Key.Enter) { keyArgs.Handled = true; Resolve(true); }
            else if (keyArgs.Key == Key.Escape) { keyArgs.Handled = true; Resolve(false); }
        };
        editBox.LostFocus += (_, _) => Resolve(true);
    }

    private async Task RenameClipCardAsync(ClipCardViewModel clip)
    {
        if (ViewModel is null) return;

        // Auto-clips (CS2 kill clips etc.) and Medal imports both show their
        // filename-derived title ("<event> - <map>" / the imported clip's own
        // title) as the main tile label, so renaming that IS the clip's
        // title - it has to go through RenameClipAsync to actually change
        // the game-name portion of the file on disk (leaving the trailing
        // date/time suffix untouched). Everything else (manual clips, VODs)
        // shows "Clip from {date}" as a placeholder there instead - rename
        // that card's own custom label, not a title baked into the filename.
        var isFileTitle = clip.IsAutoClip || clip.IsMedalImport;
        var currentTitle = isFileTitle ? clip.GameNameLabel : (clip.CustomTitle ?? string.Empty);

        var newTitle = await PromptRenameAsync(currentTitle);
        if (newTitle is null) return;
        var trimmed = newTitle.Trim();
        if (trimmed == currentTitle) return;

        await ApplyClipTitleRenameAsync(clip, trimmed);
    }

    private async Task ApplyClipTitleRenameAsync(ClipCardViewModel clip, string newTitle)
    {
        if (ViewModel is null) return;

        var isFileTitle = clip.IsAutoClip || clip.IsMedalImport;
        if (isFileTitle && string.IsNullOrWhiteSpace(newTitle)) return;

        try
        {
            if (isFileTitle) await ViewModel.RenameClipAsync(clip, newTitle);
            else await ViewModel.RenameClipTitleAsync(clip, newTitle);
        }
        catch (Exception error)
        {
            await ShowMessageAsync("Rename failed", error.Message);
        }
    }

    // Enter in the editor's own Title field renames the clip the same way
    // Library's pencil/inline-edit does, instead of the field only ever
    // being read later as an export filename suggestion.
    private async void EditorTitle_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is null) return;
        e.Handled = true;
        await SubmitEditorTitleAsync();
        DropEditorDetailsFocus();
    }

    // Description is AcceptsReturn, so plain Enter would otherwise just insert
    // a newline. Enter commits and drops focus like the title box; Shift+Enter
    // is how you add a second line.
    private void EditorDescription_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        // Writes the sidecar now rather than leaving it to the editor-close
        // save. Enter reads as a commit, so it should survive a crash or a
        // force-quit before the editor is closed the normal way.
        ViewModel?.SaveSelectedClipEditState();
        DropEditorDetailsFocus();
    }

    // The text is already committed by the time this runs (both boxes bind
    // TwoWay and update per keystroke) - this exists purely so the change LOOKS
    // committed. Leaving the caret blinking in a still-highlighted box after
    // Enter reads as "nothing happened", which is the actual complaint.
    private void DropEditorDetailsFocus()
    {
        EditorDetailsCard.Focus();
    }

    private void SearchBox_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        DropFocus();
    }

    private void SearchBox_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return;
        if (focused != LibrarySearchBox && focused != SettingsPanelView.SearchBox) return;
        // A click on the box itself (or its clear button) is not "done".
        if (e.Source is Visual source && (LibrarySearchBox.IsVisualAncestorOf(source) || SettingsPanelView.SearchBox.IsVisualAncestorOf(source))) return;
        DropFocus();
    }

    internal void DropFocus() => FocusSink.Focus();

    // A press anywhere that is not inside the focused box ends the edit. The
    // ancestor test is what keeps the box's own chrome - the clear button, a
    // selection drag that leaves the bounds - from counting as clicking away.
    private void TextEntry_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox focused) return;
        if (e.Source is Visual source && (ReferenceEquals(source, focused) || focused.IsVisualAncestorOf(source))) return;
        DropFocus();
    }

    // Escape and Enter both leave the box. Enter only where the box does not
    // take newlines - in a multi-line box Enter is a newline and nothing else.
    private void TextEntry_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Source is not TextBox box) return;
        if (e.Key is not (Key.Escape or Key.Enter)) return;
        if (e.Key == Key.Enter && (box.AcceptsReturn || e.KeyModifiers.HasFlag(KeyModifiers.Shift))) return;

        e.Handled = true;
        DropFocus();
    }

    // Commits and drops focus when a click lands anywhere outside the details
    // card. Clicks INSIDE it are left alone - moving between Title and
    // Description is still one editing session, not the end of one.
    private void EditorDetails_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.IsEditorVisible || EditorDetailsCard is null) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return;
        // Only act while one of the two boxes actually has the caret; without
        // this every click in the editor would keep re-saving the sidecar.
        if (!EditorDetailsCard.IsVisualAncestorOf(focused)) return;
        if (e.Source is Visual source && EditorDetailsCard.IsVisualAncestorOf(source)) return;

        ViewModel.SaveSelectedClipEditState();
        DropEditorDetailsFocus();
    }

    private async Task SubmitEditorTitleAsync()
    {
        if (ViewModel is null) return;

        var clip = ViewModel.AllClips.FirstOrDefault(c => string.Equals(c.Path, ViewModel.SelectedVideoPath, StringComparison.OrdinalIgnoreCase));
        if (clip is null) return;

        // EditorTitle defaults to the clip's filename stem, which already
        // ends in a date/time suffix (see the export flow's identical strip
        // below) - pass that through unstripped and RenameClipAsync would
        // treat the WHOLE thing as the title, doubling the timestamp onto
        // the renamed file.
        var newTitle = ClipFileNaming.StripTimestampSuffix(ViewModel.EditorTitle).Trim();
        if (string.IsNullOrWhiteSpace(newTitle)) return;

        await ApplyClipTitleRenameAsync(clip, newTitle);
    }

    private void ClipContextOpenLocation_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip }) return;
        ExplorerService.Open(clip.Path, selectFile: true);
    }

    private async void ClipContextDelete_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ClipCardViewModel clip } || ViewModel is null) return;

        var confirmed = await ConfirmDeleteAsync(new[] { clip });
        if (!confirmed) return;

        try
        {
            _clipHoverPreview.Stop("clip deleted");
            await ReleaseClipsFromEditorAsync([clip.Path]);
            await ViewModel.DeleteClipAsync(clip);
        }
        catch (Exception error)
        {
            await ShowMessageAsync("Delete failed", error.Message);
        }
    }

    private void ClipCard_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Control { DataContext: ClipCardViewModel clip } control) return;
        clip.IsHovered = true;
        _hoveredLibraryCard = control;
        _hoveredLibraryClip = clip;
        if (_libraryMotionGate.IsActive) return;
        RequestLibraryHoverPreview(control, clip);
    }

    private void RequestLibraryHoverPreview(Control control, ClipCardViewModel clip)
    {
        var presenter = control.GetVisualDescendants().OfType<ClipPreviewPresenter>().FirstOrDefault();
        RequestClipHoverPreview(clip, presenter, allowWhenLibraryHidden: false);
    }

    private void RequestClipHoverPreview(ClipCardViewModel clip, ClipPreviewPresenter? presenter, bool allowWhenLibraryHidden)
    {
        // A live recording owns this file until its mux worker closes it.
        if (RecordingFileOwnership.IsActive(clip.Path)) return;
        // Decode at the size this card actually paints at, not the clip's own
        // resolution - see ClipHoverPreviewController's class comment.
        var previewSize = ClipHoverPreviewController.ResolvePreviewSize(
            presenter?.Bounds.Size ?? default, RenderScaling);
        var enabled = ViewModel?.EnableClipHoverPreview == true
            && (allowWhenLibraryHidden || ViewModel.IsLibraryVisible);
        _clipHoverPreview.Request(clip, enabled,
            presenter, previewSize);
        if (ViewModel?.EnableClipHoverPreview == true) StartEditorHoverWarmup(clip);
    }

    private void ClipCard_OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not Control { DataContext: ClipCardViewModel clip }) return;
        clip.IsHovered = false;
        if (ReferenceEquals(_hoveredLibraryClip, clip))
        {
            _hoveredLibraryCard = null;
            _hoveredLibraryClip = null;
        }
        _clipHoverPreview.PointerLeft(clip);
        CancelEditorHoverWarmup(clip.Path);
    }

    private sealed class EditorHoverWarmup
    {
        public EditorHoverWarmup(string path, string codec, TimeSpan start, bool replayArmed, IReadOnlyList<int> audioStreams, TimeSpan duration)
        {
            Path = path;
            Codec = codec;
            Start = start;
            ReplayArmed = replayArmed;
            AudioStreams = audioStreams;
            Duration = duration;
        }

        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public IReadOnlyList<int> AudioStreams { get; }
        public TimeSpan Duration { get; }
        public string Path { get; }
        public string Codec { get; }
        public TimeSpan Start { get; }
        public bool ReplayArmed { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<PlaybackSession> SessionReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource VideoLoaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ClaimSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EditorHoverWarmupReadiness Readiness { get; } = new();
        public Task? FramePreparation { get; set; }
        public PlaybackSession? Session { get; set; }
        public bool Claimed { get; set; }
        private int _playerAttached;
        private int _firstFrameReady;
        private int _failed;
        public bool Failed => Volatile.Read(ref _failed) != 0;
        public void MarkFailed() => Volatile.Write(ref _failed, 1);

        public bool PlayerAttached => Volatile.Read(ref _playerAttached) != 0;
        public bool FirstFrameReady => Volatile.Read(ref _firstFrameReady) != 0;
        public void MarkPlayerAttached()
        {
            Volatile.Write(ref _playerAttached, 1);
            Readiness.MarkPlayerAttached();
        }
        public void MarkFirstFrameReady() => Volatile.Write(ref _firstFrameReady, 1);
    }

    // One small interface for callers: begin on tile enter, cancel on leave,
    // claim on click. Everything else (engine/media ownership, native vout,
    // first-frame pause and late-work cancellation) remains local here.
    private void StartEditorHoverWarmup(ClipCardViewModel clip)
    {
        if (ViewModel?.IsLibraryVisible != true || !clip.IsOpenable || !File.Exists(clip.Path)) return;
        if (_editorHoverWarmup is { } current && string.Equals(current.Path, clip.Path, StringComparison.OrdinalIgnoreCase)) return;

        CancelEditorHoverWarmup();
        var range = clip.HoverPreviewRange;
        var warmup = new EditorHoverWarmup(clip.Path, clip.Media.Tracks.FirstOrDefault(track => track.Type == "video")?.Codec ?? string.Empty,
            range.Start, ViewModel.IsReplayRecording,
            MainWindowViewModel.PlayableAudioStreamIndexes(clip.Media.Tracks, clip.IsMedalImport), clip.Media.Duration);
        _editorHoverWarmup = warmup;
        AppLog.Debug($"[DEBUG-editor-open-latency] warm-up started: {Path.GetFileName(warmup.Path)} at={warmup.Start.TotalSeconds:0.###}s.");
        _ = PrepareEditorHoverWarmupAsync(warmup);
    }

    private async Task PrepareEditorHoverWarmupAsync(EditorHoverWarmup warmup)
    {
        PlaybackSession? session = null;
        try
        {
            // Cancelled here, a passed-over tile costs nothing: no Session yet, so
            // CancelEditorHoverWarmup queues no libvlc stop.
            await Task.WhenAny(Task.Delay(EditorHoverWarmupSweepDelay, warmup.Cancellation.Token), warmup.ClaimSignal.Task).ConfigureAwait(false);
            warmup.Cancellation.Token.ThrowIfCancellationRequested();
            // Audio, not video, decides when an open reveals: chunk 0 of every
            // track took 511ms against a 218ms first frame. Waiting for the warm
            // frame before extracting left a quick click to start it itself.
            // Not while a game runs - the extraction is ffmpeg CPU it would lose.
            if (!MemoryTrimmer.GameRunning)
                PlaybackSession.PrefetchOpeningAudio(warmup.Path, warmup.AudioStreams, warmup.Duration, warmup.Start, "hover");
            // Keep the native target attached until Stop has completely unwound.
            // Reusing or replacing the player earlier lets libvlc set Hwnd to zero
            // while its old vout is still active, which creates VLC's fallback window.
            var stopClock = Stopwatch.StartNew();
            await AwaitEditorHoverStopAsync().ConfigureAwait(false);
            AppLog.Debug($"[DEBUG-editor-open-latency] warm-up stop wait: {Path.GetFileName(warmup.Path)} waitMs={stopClock.ElapsedMilliseconds}, sinceStartMs={warmup.Clock.ElapsedMilliseconds}.");
            warmup.Cancellation.Token.ThrowIfCancellationRequested();
            var sessionClock = Stopwatch.StartNew();
            session = _playback ?? await _playbackSessionOwner.GetAsync().WaitAsync(warmup.Cancellation.Token).ConfigureAwait(false);
            warmup.Session = session;
            warmup.SessionReady.TrySetResult(session);
            AppLog.Debug($"[DEBUG-editor-open-latency] warm-up session ready: {Path.GetFileName(warmup.Path)} waitMs={sessionClock.ElapsedMilliseconds}, sinceStartMs={warmup.Clock.ElapsedMilliseconds}.");
            var loadClock = Stopwatch.StartNew();
            await session.LoadVideoAsync(warmup.Path, warmup.Codec, warmup.ReplayArmed, warmup.Cancellation.Token).ConfigureAwait(false);
            warmup.VideoLoaded.TrySetResult();
            AppLog.Debug($"[DEBUG-editor-open-latency] warm-up video loaded: {Path.GetFileName(warmup.Path)} loadMs={loadClock.ElapsedMilliseconds}, sinceStartMs={warmup.Clock.ElapsedMilliseconds}.");
            await Dispatcher.UIThread.InvokeAsync(() => StartWarmEditorOutput(warmup, session));
        }
        catch (OperationCanceledException)
        {
            AppLog.Debug($"[DEBUG-editor-open-latency] warm-up cancelled: {Path.GetFileName(warmup.Path)} sinceStartMs={warmup.Clock.ElapsedMilliseconds}.");
            warmup.SessionReady.TrySetCanceled();
            warmup.VideoLoaded.TrySetCanceled();
            warmup.Readiness.Complete(false);
        }
        catch (Exception error)
        {
            warmup.MarkFailed();
            warmup.SessionReady.TrySetException(error);
            warmup.VideoLoaded.TrySetException(error);
            warmup.Readiness.Complete(false);
            AppLog.Error($"Editor hover warm-up failed: {Path.GetFileName(warmup.Path)}", error);
        }
        finally
        {
            // Window owns shared session. Hover cancellation must not tear down
            // construction another editor request may already await.
        }
    }

    private void StartWarmEditorOutput(EditorHoverWarmup warmup, PlaybackSession session)
    {
        if (warmup.Cancellation.IsCancellationRequested || (!warmup.Claimed && !ReferenceEquals(_editorHoverWarmup, warmup)))
        {
            warmup.Readiness.Complete(false);
            return;
        }

        // This is the exact native EditorVideoView which will remain attached
        // after the click. LibVLC only promises a stable HWND at play start;
        // decoding through a dummy vout cannot be transferred later.
        _playback = session;
        EditorVideoView.MediaPlayer = session.VideoPlayer;
        EditorVideoView.WatchMediaPlayer(session.VideoPlayer);
        // Refresh the owned Spotify card after attaching this video surface.
        _spotifyPreviewDirty = true;
        warmup.MarkPlayerAttached();

        session.PublishSceneAsync = (position, current, token) =>
        {
            if (token.IsCancellationRequested || !current()) return Task.FromResult(false);
            if (session.Composition is not { } output) return Task.FromResult(false);
            output.Submit([], [], position, session.EffectiveOverlayRate);
            return Task.FromResult(true);
        };
        async Task PrepareWarmFrameAsync()
        {
            var succeeded = false;
            try
            {
                var seekClock = Stopwatch.StartNew();
                var result = await session.SeekAsync(warmup.Start, cancellationToken: warmup.Cancellation.Token);
                AppLog.Debug($"[DEBUG-editor-open-latency] warm-up seek finished: {Path.GetFileName(warmup.Path)} outcome={result.Outcome}, seekMs={seekClock.ElapsedMilliseconds}, sinceStartMs={warmup.Clock.ElapsedMilliseconds}.");
                if (result.Outcome == PlaybackSeekOutcome.Failed) warmup.MarkFailed();
                if (result.Outcome == PlaybackSeekOutcome.Completed && !warmup.Cancellation.IsCancellationRequested)
                {
                    succeeded = true;
                    warmup.MarkFirstFrameReady();
                    AppLog.Debug($"Editor hover warm-up frame ready: {Path.GetFileName(warmup.Path)}.");
                    // Older clips get qualified here, after the frame has landed
                    // so the probe never competes with it.
                    if (PlaybackSession.IsH264(warmup.Codec)) _ = H264HardwareDecodeProbe.QualifyWhenIdle(warmup.Path);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { warmup.MarkFailed(); AppLog.Error("Editor warm frame failed", error); }
            finally { warmup.Readiness.Complete(succeeded); }
        }
        warmup.FramePreparation = PrepareWarmFrameAsync();
        _ = PauseWarmEditorOutputAfterAsync(warmup, session);
    }

    private async Task PauseWarmEditorOutputAfterAsync(EditorHoverWarmup warmup, PlaybackSession session)
    {
        try
        {
            await Task.Delay(EditorHoverWarmupMaximumDecode, warmup.Cancellation.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!warmup.Cancellation.IsCancellationRequested && !warmup.Claimed && ReferenceEquals(_editorHoverWarmup, warmup))
                {
                    if (!warmup.FirstFrameReady) warmup.MarkFailed();
                    session.Pause();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private EditorHoverWarmup? ClaimEditorHoverWarmup(string path)
    {
        var warmup = _editorHoverWarmup;
        if (warmup is null || !string.Equals(warmup.Path, path, StringComparison.OrdinalIgnoreCase)) return null;
        _editorHoverWarmup = null;
        warmup.Claimed = true;
        warmup.ClaimSignal.TrySetResult();
        return warmup;
    }

    private void CancelEditorHoverWarmup(string? path = null)
    {
        var warmup = _editorHoverWarmup;
        if (warmup is null || (path is not null && !string.Equals(warmup.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        _editorHoverWarmup = null;
        CancelEditorHoverWarmup(warmup);
    }

    private void CancelEditorHoverWarmup(EditorHoverWarmup? warmup)
    {
        if (warmup is null) return;
        warmup.Cancellation.Cancel();
        warmup.Readiness.Complete(false);
        if (warmup.Session is not { } session) return;
        if (ReferenceEquals(EditorVideoView.MediaPlayer, session.VideoPlayer))
        {
            EditorVideoView.WatchMediaPlayer(null);
        }
        QueueEditorBackgroundStop(session);
    }

    private void ClipCheckBox_OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is CheckBox { DataContext: ClipCardViewModel clip, IsChecked: var isChecked } && ViewModel is not null)
        {
            ViewModel.SetClipSelected(clip, isChecked == true);
        }
    }

    private void ClipDayCheckBox_OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is CheckBox { DataContext: ClipCardViewModel clip, IsChecked: var isChecked } && ViewModel is not null)
        {
            ViewModel.ToggleDaySelection(clip, isChecked == true);
        }
    }

    private void LibraryHeaderCheckBox_OnClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is CheckBox { IsChecked: var isChecked } && ViewModel is not null)
        {
            ViewModel.ToggleVisibleLibrarySelection(isChecked == true);
        }
    }

    private async void DeleteSelectedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.HasSelection) return;
        // The same filter DeleteSelectedAsync applies, so the dialog counts what
        // will actually go rather than everything that happens to be ticked.
        var selected = ViewModel.AllClips.Where(clip => clip.IsSelected && !clip.IsSpotifyProcessing).ToArray();
        if (selected.Length == 0) return;
        var confirmed = await ConfirmDeleteAsync(selected);
        if (!confirmed) return;

        try
        {
            _clipHoverPreview.Stop("selected clips deleted");
            await ReleaseClipsFromEditorAsync(selected.Select(clip => clip.Path));
            await ViewModel.DeleteSelectedAsync();
        }
        catch (Exception error)
        {
            await ShowMessageAsync("Delete failed", error.Message);
        }
    }

    internal async void RenameAllClipsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.CanRenameAllClips) return;
        var dialog = CreateDialog("Rename all clips?", "This renames every video in the current library to the selected filename scheme. Existing files are never overwritten.", true, "Rename", destructive: false);
        if (!await ShowModalDialogAsync<bool>(dialog)) return;
        await ViewModel.RenameAllClipsAsync();
    }

    // Custom title bar (native caption buttons removed via
    // WindowDecorations="None") - clicking anywhere else in
    // the header bar drags the window, matching native title bar behavior;
    // a second click within Avalonia's double-click window toggles
    // maximize instead, same as double-clicking a native title bar.
    private void HeaderBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }
        BeginMoveDrag(e);
    }

    private void MinimizeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximizeRestore();
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseWindowButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    // Keeps the custom maximize/restore glyph in sync however WindowState
    // changes - the button itself, the double-click-header shortcut above,
    // OS-level snap/restore, and ApplySavedWindowBounds restoring a
    // maximized state on startup all go through this same property.
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Windows oversizes a maximized window by the resize-border width so
        // the border sits offscreen. With the client area extended into the
        // decorations there's no chrome absorbing that, so the layout has to
        // inset itself by the same amount or its edges are clipped away.
        if (change.Property == OffScreenMarginProperty && RootLayout is not null)
        {
            RootLayout.Margin = OffScreenMargin;
        }

        if (change.Property == WindowStateProperty && change.GetOldValue<WindowState>() == WindowState.Minimized && WindowState != WindowState.Minimized)
        {
            // Restoring from minimized (e.g. alt-tabbing back out of an
            // exclusive-fullscreen game that forced this window down) is the
            // same owned-window desync as Activated/Deactivated above - reset
            // both so the next poll tick re-shows them correctly instead of
            // trusting IsVisible state the OS invalidated while minimized.
            HideEditorHoverControls(immediate: true);
            if (ViewModel?.IsVideoFullscreen == true) WindowState = WindowState.FullScreen;
        }

        if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized && ViewModel?.IsVideoFullscreen == true)
            SuspendFullscreenPresentation();

        if (change.Property == WindowStateProperty && MaximizeRestoreButton?.Content is PathIcon icon)
        {
            var isMaximized = WindowState == WindowState.Maximized;
            // Restore used to be two full rounded squares, which reads as a
            // copy/duplicate glyph rather than "shrink this window back".
            // Windows' own restore glyph is a single square with only the
            // top and right EDGES of a second one peeking out behind it -
            // that's the L-shape here (F0 = even-odd, so the front square
            // renders as an outline instead of a filled block).
            icon.Data = Geometry.Parse(isMaximized
                ? "F0 M5,8H16V19H5V8z M7,10V17H14V10H7z M8,5H19V16H17V7H8V5z"
                : "F0 M4,4H20V20H4V4z M6,6V18H18V6H6z");
        }
    }

    // Back/Forward header nav across all three top-level views. The Editor
    // needs its clip path recorded alongside the view kind, since re-entering
    // it means reopening one specific clip rather than just flipping a flag -
    // without that it couldn't be in the history at all, which is why Back
    // sat permanently disabled while a clip was open.
    private enum ViewHistoryKind { Library, Settings, Help, SharedClips, Editor }

    // GameKey/ClipTypeKey only mean anything for a Library entry - the rail
    // selection active at that point, so Back/Forward step through the
    // sequence of game/section filters visited, not just editor and settings
    // (which is all this used to track).
    private readonly record struct ViewHistoryEntry(ViewHistoryKind Kind, string? ClipPath, string? GameKey = null, string? ClipTypeKey = null);

    private readonly List<ViewHistoryEntry> _viewHistory = new() { new ViewHistoryEntry(ViewHistoryKind.Library, null) };
    private int _viewHistoryIndex;
    private bool _navigatingViewHistory;

    private ViewHistoryEntry CurrentViewState()
    {
        if (ViewModel is null) return new ViewHistoryEntry(ViewHistoryKind.Library, null);
        if (ViewModel.IsEditorVisible) return new ViewHistoryEntry(ViewHistoryKind.Editor, ViewModel.SelectedVideoPath);
        if (ViewModel.IsHelpVisible) return new ViewHistoryEntry(ViewHistoryKind.Help, null);
        if (ViewModel.IsSharedClipsVisible) return new ViewHistoryEntry(ViewHistoryKind.SharedClips, null);
        if (ViewModel.IsSettingsVisible) return new ViewHistoryEntry(ViewHistoryKind.Settings, null);
        return new ViewHistoryEntry(ViewHistoryKind.Library, null, ViewModel.ActiveGameFilterKey, ViewModel.ActiveClipTypeFilterKey);
    }

    private void OnViewHistoryStateChanged()
    {
        if (_navigatingViewHistory || ViewModel is null) return;

        var state = CurrentViewState();
        // Opening a clip raises IsEditorVisible and SelectedVideoPath
        // separately, so this runs twice per open - the equality check keeps
        // that from pushing a duplicate entry.
        if (_viewHistory[_viewHistoryIndex] == state) return;

        // An editor entry that arrives before its path is set would record a
        // clip-less Editor state that Forward can't reopen.
        if (state.Kind == ViewHistoryKind.Editor && string.IsNullOrWhiteSpace(state.ClipPath)) return;

        _viewHistory.RemoveRange(_viewHistoryIndex + 1, _viewHistory.Count - _viewHistoryIndex - 1);
        _viewHistory.Add(state);
        _viewHistoryIndex++;
        UpdateViewNavButtons();
    }

    private void UpdateViewNavButtons()
    {
        BackNavButton.IsEnabled = _viewHistoryIndex > 0;
        ForwardNavButton.IsEnabled = _viewHistoryIndex < _viewHistory.Count - 1;
    }

    // Shared by history navigation and the editor's own close button so both
    // tear playback down the same way.
    private void CloseEditorForNavigation()
    {
        if (ViewModel is null || !ViewModel.IsEditorVisible) return;
        ViewModel.SaveSelectedClipEditState();
        StopEditorPlayback(stopMode: PlaybackStopMode.Background);
        ViewModel.CloseEditor();
    }

    private async Task ApplyViewHistoryEntryAsync()
    {
        if (ViewModel is null) return;
        _navigatingViewHistory = true;
        try
        {
            var entry = _viewHistory[_viewHistoryIndex];
            switch (entry.Kind)
            {
                case ViewHistoryKind.Editor:
                    if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
                    ViewModel.CloseSharedClips();
                    var clip = ViewModel.AllClips.FirstOrDefault(c => string.Equals(c.Path, entry.ClipPath, StringComparison.OrdinalIgnoreCase));
                    // Deleted or renamed since it was visited - drop the entry
                    // rather than stranding the user on a dead history slot.
                    if (clip is null)
                    {
                        _viewHistory.RemoveAt(_viewHistoryIndex);
                        _viewHistoryIndex = Math.Max(0, _viewHistoryIndex - 1);
                        break;
                    }
                    if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
                    if (!string.Equals(ViewModel.SelectedVideoPath, entry.ClipPath, StringComparison.OrdinalIgnoreCase) || !ViewModel.IsEditorVisible)
                    {
                        await OpenClipCardAsync(clip);
                    }
                    break;

                case ViewHistoryKind.Settings:
                    if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
                    ViewModel.CloseSharedClips();
                    // Close the editor first so CloseSettings' own
                    // "restore whatever was open before" doesn't bring it back.
                    CloseEditorForNavigation();
                    if (!ViewModel.IsSettingsVisible) ViewModel.OpenSettings();
                    break;

                case ViewHistoryKind.Help:
                    if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings(returnToEditor: false);
                    ViewModel.CloseSharedClips();
                    CloseEditorForNavigation();
                    ViewModel.OpenHelp();
                    break;

                case ViewHistoryKind.SharedClips:
                    if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings(returnToEditor: false);
                    if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
                    CloseEditorForNavigation();
                    ViewModel.OpenSharedClips();
                    break;

                default:
                    if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
                    ViewModel.CloseSharedClips();
                    if (ViewModel.IsSettingsVisible) ViewModel.CloseSettings();
                    CloseEditorForNavigation();
                    // Game first, then clip-type - SelectClipTypeSection's own
                    // non-Combine clearing of the game side runs after the
                    // game is already set, so it only fires (harmlessly) when
                    // there really is no game to restore. Order matters; the
                    // other way round would let it wipe out the game restore.
                    ViewModel.SelectGameSection(entry.GameKey);
                    ViewModel.SelectClipTypeSection(entry.ClipTypeKey);
                    break;
            }
        }
        finally
        {
            _navigatingViewHistory = false;
        }
        UpdateViewNavButtons();
    }

    private async void BackNavButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_viewHistoryIndex <= 0) return;
        _viewHistoryIndex--;
        await ApplyViewHistoryEntryAsync();
    }

    private async void ForwardNavButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_viewHistoryIndex >= _viewHistory.Count - 1) return;
        _viewHistoryIndex++;
        await ApplyViewHistoryEntryAsync();
    }

    private WindowState _preFullscreenWindowState = WindowState.Normal;

    private void FullscreenButton_OnClick(object? sender, RoutedEventArgs e)
    {
        // Fullscreen reparents the parked view into FullscreenVideoHost, which
        // has no loading poster - it would show an empty black screen.
        if (ViewModel is { IsVideoFullscreen: false, IsEditorVideoLoading: true }) return;
        if (ViewModel?.IsVideoFullscreen == true)
        {
            ExitVideoFullscreen();
            return;
        }

        _preFullscreenWindowState = WindowState;
        SaveWindowBounds();
        WindowState = WindowState.FullScreen;
        ViewModel?.SetVideoFullscreen(true);
        HideEditorHoverControls(immediate: true);
        // Same reparent hazard as the hover bar above - hide the badge before
        // the Remove/Add below instead of leaving it to reposition itself
        // against a momentarily-detached EditorVideoView. It's re-evaluated
        // (and re-shown if still applicable) by the next timer tick or layout
        // event once the view has settled into FullscreenVideoHost.

        // Move the SAME EditorVideoView (already playing) into the
        // fullscreen host instead of hot-swapping MediaPlayer onto a second
        // VideoView - that never actually rendered a frame into the new
        // surface (tried twice, confirmed via logs the swap ran but stayed
        // black). The control's MediaPlayer is never touched here.
        EditorVideoHost.Children.Remove(EditorVideoView);
        FullscreenVideoHost.Children.Add(EditorVideoView);
        Dispatcher.UIThread.Post(EditorVideoView.RefreshClickHook, DispatcherPriority.Loaded);
        RecordFullscreenActivity();
        Dispatcher.UIThread.Post(PollFullscreenControls, DispatcherPriority.Loaded);
        AppLog.Info("Video fullscreen entered: EditorVideoView reparented into FullscreenVideoHost.");
    }

    // Scroll up = zoom in, scroll down = zoom out - wired to both
    // EditorVideoHost and FullscreenVideoHost (same handler, same
    // ViewModel.VideoZoom either way, since it's the same EditorVideoView
    // reparented between them).
    private void VideoHost_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        if (e.Delta.Y == 0) return;
        const double zoomStep = 0.25;
        ViewModel.VideoZoom += e.Delta.Y > 0 ? zoomStep : -zoomStep;
        e.Handled = true;
    }

    // Turns VideoZoom/VideoPanY (both normalized ViewModel values with no
    // notion of pixels) into the actual RenderTransform on EditorVideoView -
    // needs its current rendered size, which only code-behind has, so this
    // can't just be a plain XAML binding. Called on every VideoZoom/VideoPanY
    // change and on EditorVideoView's own LayoutUpdated (covers window
    // resize and the fullscreen reparent, both of which change the height
    // the pan range is computed from).
    private void UpdateVideoTransform()
    {
        if (ViewModel is null) return;
        // x:Name on a Transform nested inside a TransformGroup property
        // element doesn't generate a code-behind field the way a named
        // Control does - looked up by index instead (matches XAML order:
        // ScaleTransform then TranslateTransform).
        if (EditorVideoView.RenderTransform is not TransformGroup group) return;
        if (group.Children is not [ScaleTransform scale, TranslateTransform translate]) return;

        scale.ScaleX = ViewModel.VideoZoom;
        scale.ScaleY = ViewModel.VideoZoom;

        var height = EditorVideoView.Bounds.Height;
        var maxPanPixels = height * (ViewModel.VideoZoom - 1) / 2;
        translate.Y = ViewModel.VideoPanY * maxPanPixels;
    }

    private void ExitVideoFullscreen(bool settleSeek = true)
    {
        if (ViewModel?.IsVideoFullscreen != true) return;
        SuspendFullscreenPresentation(settleSeek);
        ViewModel?.SetVideoFullscreen(false);
        // Avalonia's fullscreen transition restores the native rectangle and
        // decorations saved on entry, including a maximized owner's bounds.
        WindowState = _preFullscreenWindowState;

        FullscreenVideoHost.Children.Remove(EditorVideoView);
        EditorVideoHost.Children.Insert(0, EditorVideoView);
        Dispatcher.UIThread.Post(EditorVideoView.RefreshClickHook, DispatcherPriority.Loaded);
        AppLog.Info("Video fullscreen exited: EditorVideoView reparented back into EditorVideoHost.");
    }

    // Press-drag-release scrubbing on the seek rail (both the fullscreen bar
    // and the floating hover bar, which wires the same three handlers). The
    // press and every move issue the instant no-wait SeekPreview - the same
    // path held arrow keys take - and only the release settles the transport
    // once. A plain click still lands as press+release, so it settles exactly
    // as the old click-only handler did; dragging no longer queues a full
    // settling seek per pixel moved.
    private void FullscreenProgressBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || sender is not Control control || ViewModel.Duration <= TimeSpan.Zero) return;
        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        RecordFullscreenActivity();
        if (!_seekRailScrub.Begin(ViewModel.IsPlaying)) return;
        _seekRailPointer = e.Pointer;
        e.Pointer.Capture(control);
        ScrubSeekRail(control, e.GetPosition(control).X);
        e.Handled = true;
    }

    private void FullscreenProgressBar_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_seekRailScrubActive || ViewModel is null || sender is not Control control) return;
        RecordFullscreenActivity();
        ScrubSeekRail(control, e.GetPosition(control).X);
        e.Handled = true;
    }

    private void FullscreenProgressBar_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_seekRailScrubActive || ViewModel is null) return;
        FinishSeekRailScrub();
        e.Handled = true;
    }

    private void ScrubSeekRail(Control control, double x)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        _endedAtTrimBoundary = false;
        var rail = (control as Border)?.Child as SeekRailControl;
        ViewModel.CurrentTime = SeekRailControl.PositionForPointer(ViewModel.Duration, x, control.Bounds.Width,
            rail?.ThumbDiameter ?? 0, rail?.InsetForThumb ?? true);
        ResetPlayheadClockAfterSeek(ViewModel.CurrentTime);
        UpdateTimelineChrome();
        _playback?.SeekPreview(ViewModel.CurrentTime);
    }

    private void CloseEditorButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SaveSelectedClipEditState();
        StopEditorPlayback(stopMode: PlaybackStopMode.Background);
        ViewModel?.CloseEditor();
    }

    // The ClypDat logo button is a universal "go back to Library" from anywhere
    // else in the app (editor or Settings). Opening Settings has its own
    // dedicated button now (bottom-left of the Library). It's also the way
    // back to the unfiltered library - "home" that left a game filter applied
    // wasn't home, and with multi-select on there could be several to undo.
    private void LibraryHomeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        ViewModel.ClearAllFilters();

        if (ViewModel.IsSharedClipsVisible)
        {
            ViewModel.CloseSharedClips();
            return;
        }

        if (ViewModel.IsHelpVisible)
        {
            ViewModel.CloseHelp(restoreEditor: false);
            return;
        }

        if (ViewModel.IsEditorVisible)
        {
            CloseEditorButton_OnClick(sender, e);
            return;
        }

        if (ViewModel.IsSettingsVisible)
        {
            // returnToEditor: false - this button means Library, and it says so
            // above. CloseSettings' default is to put back whatever Settings was
            // opened over, which for "open a clip, open Settings, press home"
            // landed back in the editor rather than the library.
            ViewModel.CloseSettings(returnToEditor: false);
        }
    }

    private async void OpenSettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (ViewModel.IsHelpVisible) ViewModel.CloseHelp(restoreEditor: false);
        ViewModel.CloseSharedClips();
        ViewModel.OpenSettings();
        await ViewModel.RefreshOpenProcessesAsync();
    }


    internal void ClearSettingsSearchButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.SettingsSearchText = string.Empty;
    }

    private void ClearLibrarySearchButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.LibrarySearchText = string.Empty;
    }

    internal void SettingsNavButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string section } && ViewModel is not null)
        {
            ViewModel.SelectSettingsSection(section);
            ScrollSettingsSectionIntoView(section);
        }
    }

    internal void ChooseImportSourceButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string source }) ViewModel?.SelectImportSource(source);
    }

    internal void BackToImportSourcesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.BackToImportSources();
    }

    // While a search is active every matching section renders at once
    // (SettingsSectionVisibleConverter), so the nav list stops being a switcher
    // and becomes a list of results - and clicking one did nothing visible if
    // that section happened to be below the fold. Outside a search only one
    // section is rendered at a time, so there is nothing to scroll to and the
    // scroll position should be left alone.
    //
    // Posted at Loaded priority: the click above may have just changed which
    // sections are visible, and the target has no position to scroll to until
    // that layout pass has run.
    private void ScrollSettingsSectionIntoView(string section)
    {
        if (ViewModel?.IsSettingsSearchActive != true) return;
        Dispatcher.UIThread.Post(() =>
        {
            var target = SettingsPanelView.ScrollViewer.GetVisualDescendants()
                .OfType<StackPanel>()
                .FirstOrDefault(panel => panel.Tag as string == section && panel.IsEffectivelyVisible);
            target?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    internal void OpenLogsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        AppLog.OpenFolder();
    }

    internal async void ExportCaptureDiagnosticsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var button = sender as Button;
        var previousContent = button?.Content;
        if (button is not null) { button.IsEnabled = false; button.Content = "Exporting…"; }
        try { await ExportCaptureDiagnosticsAsync(); }
        finally
        {
            if (button is not null) { button.Content = previousContent; button.IsEnabled = true; }
        }
    }

    private Task? _diagnosticExportTask;
    internal Task ExportCaptureDiagnosticsAsync() =>
        _diagnosticExportTask is { IsCompleted: false } pending
            ? pending
            : _diagnosticExportTask = ExportCaptureDiagnosticsCoreAsync();

    private async Task ExportCaptureDiagnosticsCoreAsync()
    {
        try
        {
            var replayBuffer = _replayBuffer;
            var cs2GsiListener = _cs2GsiListener;
            var path = await Task.Run(() => CaptureDiagnosticBundle.Create(replayBuffer, cs2GsiListener));
            ExplorerService.Open(path, selectFile: true);
        }
        catch (Exception error)
        {
            AppLog.Error("Capture diagnostic bundle export failed", error);
            await ShowMessageAsync("Export Bundle failed", "ClypDat could not create the diagnostic bundle. Please try again after recording resumes.");
        }
    }

    private void ToggleCs2CardButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.Cs2CardExpanded = !ViewModel.Cs2CardExpanded;
    }

    private void ToggleCs2AllKillsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.Cs2AllKillsExpanded = !ViewModel.Cs2AllKillsExpanded;
    }

    internal async void ScanMedalButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.ScanForMedalClipsAsync();
    }

    internal async void ImportMedalButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        await EnsureLibraryFolderAsync();
        await ViewModel.ImportSelectedMedalClipsAsync();
    }

    internal void ToggleMedalImportSelection_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleMedalImportSelection();
    }

    internal async void ScanSteelSeriesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.ScanForSteelSeriesClipsAsync();
    }

    internal async void ImportSteelSeriesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        await EnsureLibraryFolderAsync();
        await ViewModel.ImportSelectedSteelSeriesClipsAsync();
    }

    internal void ToggleSteelSeriesImportSelection_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleSteelSeriesImportSelection();
    }

    internal async void BrowseCustomGameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select game executable",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Executable") { Patterns = new[] { "*.exe" } }
            }
        });

        var file = files.FirstOrDefault();
        if (file?.Path.LocalPath is not { Length: > 0 } path) return;

        ViewModel.NewCustomGameExecutable = path;
        ViewModel.NewCustomGameDisplayName = Path.GetFileNameWithoutExtension(path);
        ViewModel.AddCustomGame();
    }

    internal async void AddGameFolderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Select game folder", AllowMultiple = false });
        if (folders.FirstOrDefault()?.Path.LocalPath is { Length: > 0 } path) ViewModel.AddGameDiscoveryFolder(path);
    }
    internal void RemoveGameFolderButton_OnClick(object? sender, RoutedEventArgs e) { if (sender is Button { DataContext: string path }) ViewModel?.RemoveGameDiscoveryFolder(path); }
    internal async void ScanGameFoldersButton_OnClick(object? sender, RoutedEventArgs e) { if (ViewModel is not null) await ViewModel.ScanGameFoldersAsync(); }
    internal void CancelGameFolderScanButton_OnClick(object? sender, RoutedEventArgs e) => ViewModel?.CancelGameFolderScan();
    internal void AddDiscoveredGameButton_OnClick(object? sender, RoutedEventArgs e) { if (sender is Button { DataContext: DiscoveredGameRowViewModel row }) ViewModel?.AddDiscoveredGame(row); }
    internal void IgnoreDiscoveredGameButton_OnClick(object? sender, RoutedEventArgs e) { if (sender is Button { DataContext: DiscoveredGameRowViewModel row }) ViewModel?.IgnoreDiscoveredGame(row); }

    internal void AddGameFromProcessButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.AddGameFromProcess();
    }

    internal void RemoveGameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GameBackendRowViewModel row } && ViewModel is not null)
        {
            ViewModel.RemoveGame(row);
            // The detector holds its own copy of the ignore list, so without
            // pushing the update it keeps detecting the game just removed -
            // and re-adds it on the next tick.
            _gameDetector.ApplyUserIgnoredExecutables(ViewModel.Settings.IgnoredGameExecutables);
            UpdateDetectedGame();
        }
    }

    private void UpdateAutoClipStates()
    {
        if (ViewModel is null) return;
        foreach (var autoClipGame in ViewModel.AutoClipGames) UpdateAutoClipSettingsSnapshot(autoClipGame.Id);
        UpdateCs2AutoClipState();
        UpdateDotaAutoClipState();
        UpdateLeagueAutoClipState();
        UpdateDetectorPackAutoClipStates();
        ApplySavedRecordingSettings();
    }

    private bool IsActiveAutoClipGame(string gameId)
    {
        if (ViewModel is null) return false;
        var detection = ViewModel.ActiveGameDetection;
        return string.Equals(gameId, AutoClipCatalog.MatchGame(detection.DetectionKey, detection.ExeName, detection.DisplayName), StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateDetectorPackAutoClipStates()
    {
        if (ViewModel is null) return;
        foreach (var definition in AutoClipCatalog.Active.Where(item => item.UsesDetector))
        {
            if (ViewModel.FindAutoClipGame(definition.Id) is not { } game) continue;
            // A built-in detector is one the app already carries; a downloadable
            // pack has nothing behind it until the assets ship.
            if (definition.UsesDetectorPack)
            {
                game.StatusText = !ViewModel.AutoClippingEnabled || !game.IsEnabled
                    ? "Not Installed"
                    : "Not Installed — detector assets required";
                continue;
            }

            var active = IsActiveAutoClipGame(definition.Id);
            var enabled = ViewModel.AutoClippingEnabled && game.IsEnabled && active && _replayBuffer?.IsRecording == true;
            game.StatusText = !ViewModel.AutoClippingEnabled || !game.IsEnabled ? "Disabled" : active
                ? enabled ? "Watching" : "Calibrating — replay starting"
                : "Waiting for Game";
            _ = UpdateDetectorPolicyAsync(definition.Id, enabled);
        }
    }

    private async Task UpdateDetectorPolicyAsync(string gameId, bool enabled)
    {
        enabled &= !NoticeBoardService.IsBlocked("pause-auto-clipping") && !NoticeBoardService.IsBlocked("disable-game-detector", gameId);
        if (ViewModel is null || _replayBuffer is not IReplayCaptureWorkerControl worker) return;
        var settings = GetAutoClipSettingsSnapshot(gameId);
        var events = settings.Events.Where(item => item.Value).Select(item => item.Key).OrderBy(item => item, StringComparer.Ordinal).ToArray();
        var identity = $"{enabled}:{string.Join(',', events)}";
        if (_detectorPolicyIdentity.TryGetValue(gameId, out var previous) && string.Equals(identity, previous, StringComparison.Ordinal)) return;
        try
        {
            await worker.UpdateAutoClipPolicyAsync(enabled ? gameId : null, enabled, events);
            _detectorPolicyIdentity[gameId] = identity;
        }
        catch (Exception error)
        {
            AppLog.Error($"Auto-clip detector policy update failed for '{gameId}'", error);
            if (ViewModel.FindAutoClipGame(gameId) is { } game)
                game.StatusText = "Failed — detector could not start";
        }
    }

    private void UpdateAutoClipSettingsSnapshot(string gameId)
    {
        if (ViewModel is null || !ViewModel.Settings.AutoClipping.Games.TryGetValue(gameId, out var source)) return;
        _autoClipSettingsSnapshots[gameId] = new AutoClipGameSettings
        {
            // Includes the master switch: the listeners also run for Discord
            // match details alone, and must not clip while auto-clip is off.
            Enabled = source.Enabled && ViewModel.AutoClippingEnabled,
            DeathmatchClipping = source.DeathmatchClipping,
            ListenerPort = source.ListenerPort,
            Events = new Dictionary<string, bool>(source.Events, StringComparer.OrdinalIgnoreCase)
        };
    }

    private AutoClipGameSettings GetAutoClipSettingsSnapshot(string gameId) =>
        _autoClipSettingsSnapshots.TryGetValue(gameId, out var snapshot) ? snapshot : new AutoClipGameSettings { Enabled = false };

    private void UpdateCs2AutoClipState()
    {
        if (ViewModel is null) return;
        var game = ViewModel.FindAutoClipGame("cs2");
        if (game is null) return;

        var clipping = ViewModel.AutoClippingEnabled && game.IsEnabled;
        if ((!clipping && !ViewModel.WantsGameMatchPresence && !ViewModel.WantsCs2MatchStats) || !IsActiveAutoClipGame("cs2"))
        {
            if (_cs2GsiListener is not null)
            {
                _cs2GsiListener.AutoClipPending -= Cs2GsiListener_OnAutoClipPending;
                _cs2GsiListener.AutoClipReady -= Cs2GsiListener_OnAutoClipReady;
                _cs2GsiListener.Stop();
            }

            game.StatusText = !clipping ? "Disabled" : "Waiting for Game";
            return;
        }

        if (_cs2GsiListener is null)
        {
            _cs2GsiListener = new Cs2GsiListener(() => GetAutoClipSettingsSnapshot("cs2"));
            _cs2GsiListener.MatchPresence.Changed += MatchPresence_OnChanged;
            _cs2GsiListener.MatchCompleted += Cs2GsiListener_OnMatchCompleted;
        }
        _cs2GsiListener.ReportMatchPresence = ViewModel.WantsGameMatchPresence;
        if (_cs2GsiListener.IsListening)
        {
            if (!clipping) game.StatusText = "Disabled";
            return;
        }

        var port = ViewModel.Settings.AutoClipping.Games["cs2"].ListenerPort;
        var cs2Token = GsiAuth.EnsureToken(ViewModel.Settings, ViewModel.SaveSettings);
        if (!_cs2GsiListener.Start(port, cs2Token))
        {
            game.StatusText = $"Listener couldn't start on port {port} - it may already be in use.";
            return;
        }

        _cs2GsiListener.AutoClipPending += Cs2GsiListener_OnAutoClipPending;
        _cs2GsiListener.AutoClipReady += Cs2GsiListener_OnAutoClipReady;
        var deployed = Cs2GsiDeployer.TryDeploy(port, cs2Token, out var statusMessage);
        _cs2GsiListener.SetConfigurationDeploymentResult(deployed);
        game.StatusText = clipping ? statusMessage : "Disabled";
    }

    private void UpdateDotaAutoClipState()
    {
        if (ViewModel is null) return;
        var game = ViewModel.FindAutoClipGame("dota2"); if (game is null) return;
        var clipping = ViewModel.AutoClippingEnabled && game.IsEnabled;
        if ((!clipping && !ViewModel.WantsGameMatchPresence) || !IsActiveAutoClipGame("dota2"))
        {
            if (_dotaGsiListener is not null) { _dotaGsiListener.AutoClipPending -= AutoClip_OnPending; _dotaGsiListener.AutoClipReady -= AutoClip_OnReady; _dotaGsiListener.Stop(); }
            game.StatusText = !clipping ? "Disabled" : "Waiting for Game"; return;
        }
        if (_dotaGsiListener is null)
        {
            _dotaGsiListener = new DotaGsiListener(() => GetAutoClipSettingsSnapshot("dota2"));
            _dotaGsiListener.MatchPresence.Changed += MatchPresence_OnChanged;
        }
        _dotaGsiListener.ReportMatchPresence = ViewModel.WantsGameMatchPresence;
        if (!_dotaGsiListener.IsListening)
        {
            var port = ViewModel.Settings.AutoClipping.Games["dota2"].ListenerPort;
            if (!_dotaGsiListener.Start(port, GsiAuth.EnsureToken(ViewModel.Settings, ViewModel.SaveSettings))) { game.StatusText = $"Listener couldn't start on port {port}."; return; }
            _dotaGsiListener.AutoClipPending += AutoClip_OnPending; _dotaGsiListener.AutoClipReady += AutoClip_OnReady;
        }
        DotaGsiDeployer.TryDeploy(ViewModel.Settings.AutoClipping.Games["dota2"].ListenerPort, GsiAuth.EnsureToken(ViewModel.Settings, ViewModel.SaveSettings), out var status);
        game.StatusText = clipping ? status : "Disabled";
    }

    private void UpdateLeagueAutoClipState()
    {
        if (ViewModel is null) return;
        var game = ViewModel.FindAutoClipGame("league"); if (game is null) return;
        var clipping = ViewModel.AutoClippingEnabled && game.IsEnabled;
        if ((!clipping && !ViewModel.WantsGameMatchPresence) || !IsActiveAutoClipGame("league"))
        {
            _leagueAutoClipListener?.Stop();
            game.StatusText = !clipping ? "Disabled" : "Waiting for Game"; return;
        }
        if (_leagueAutoClipListener is null)
        {
            _leagueAutoClipListener = new LeagueAutoClipListener(() => GetAutoClipSettingsSnapshot("league"));
            _leagueAutoClipListener.MatchPresence.Changed += MatchPresence_OnChanged;
        }
        _leagueAutoClipListener.ReportMatchPresence = ViewModel.WantsGameMatchPresence;
        _leagueAutoClipListener.AutoClipPending -= AutoClip_OnPending; _leagueAutoClipListener.AutoClipReady -= AutoClip_OnReady;
        _leagueAutoClipListener.AutoClipPending += AutoClip_OnPending; _leagueAutoClipListener.AutoClipReady += AutoClip_OnReady;
        _leagueAutoClipListener.Start(); game.StatusText = clipping ? "Waiting for a live League match" : "Disabled";
    }

    // Listener threads publish; presence is owned by the UI thread.
    private void MatchPresence_OnChanged(object? sender, GameMatchPresence? presence) =>
        Dispatcher.UIThread.Post(() => ViewModel?.SetGameMatchPresence(presence));

    private void Cs2GsiListener_OnAutoClipPending(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() => ShowAutoClipPendingNotification(message));
    }

    private void Cs2GsiListener_OnAutoClipReady(object? sender, Cs2AutoClipRequest request)
    {
        if (sender is not Cs2GsiListener listener) return;
        Dispatcher.UIThread.Post(() => _ = SaveCs2AutoClipAsync(listener, request));
    }

    private async Task SaveCs2AutoClipAsync(Cs2GsiListener listener, Cs2AutoClipRequest request)
    {
        listener.MarkSaveRequested();
        try
        {
            var saved = await SaveReplayClipAsync(request.Title, new ReplayClipWindow(request.StartUtc, request.EndUtc), "Counter-Strike 2", request.EventType, request.Events);
            listener.MarkSaveCompleted(saved);
        }
        catch (Exception error)
        {
            AppLog.Error("CS2 auto-clip save pipeline failed", error);
            listener.MarkSaveCompleted(false);
            ShowAutoClipFailedNotification();
        }
    }

    private void AutoClip_OnPending(object? sender, string message) => Dispatcher.UIThread.Post(() => ShowAutoClipPendingNotification(message));

    // Everything except CS2 lands here, so this is where the minimum clip length
    // is applied - see AutoClipWindowPolicy for why CS2 keeps its own window.
    private void AutoClip_OnReady(object? sender, AutoClipRequest request)
    {
        var (startUtc, endUtc) = AutoClipWindowPolicy.ForRequest(request,
            _replayBuffer?.Duration ?? AutoClipWindowPolicy.MinimumLength);
        var clampToHistory = request.GameId == "helldivers2" && request.EventId.Equals("killstreak", StringComparison.Ordinal);
        Dispatcher.UIThread.Post(() => _ = SaveReplayClipAsync(request.Title, new ReplayClipWindow(startUtc, endUtc), request.GameName, request.EventType, request.Events, clampToHistory));
    }

    internal void SetupDotaAutoClipButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var port = ViewModel.Settings.AutoClipping.Games["dota2"].ListenerPort;
        DotaGsiDeployer.TryDeploy(port, GsiAuth.EnsureToken(ViewModel.Settings, ViewModel.SaveSettings), out var status);
        if (ViewModel.FindAutoClipGame("dota2") is { } game) game.StatusText = status;
    }

    internal void AutoClipGroupToggleButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AutoClipGroupViewModel group }) group.Toggle();
    }

    // The row-wide expand buttons sit behind their rows and inherit the same
    // DataContext, so each one only has to ask its own view model to open.
    internal void AutoClipGameExpandButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AutoClipGameViewModel game }) game.ToggleExpanded();
    }

    internal void AutoClipGroupExpandButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AutoClipGroupViewModel group }) group.ToggleExpanded();
    }

    internal async Task CheckUpdatesAsync()
    {
        await RefreshUpdateAvailabilityAsync(UpdatePresentationPolicy.ForUserAction());
    }

    internal void OpenGitHubButton_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/ClypLabs/ClypDat") { UseShellExecute = true });
        }
        catch (Exception error)
        {
            AppLog.Error("Open GitHub failed", error);
        }
    }

    // Shown inside ClypDat rather than handed to whatever the system opens a
    // .md file with - often nothing, or a code editor showing raw Markdown.
    internal async void OpenLicensesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-LICENSES.md");
        string markdown;
        try
        {
            markdown = await File.ReadAllTextAsync(path);
        }
        catch (Exception error)
        {
            AppLog.Error("Open licences failed", error);
            await ShowMessageAsync("Licences unavailable", "The licence notices could not be read from ClypDat's install folder. Reinstalling ClypDat restores them.");
            return;
        }

        var (window, body) = CreateChromelessDialog("Open source licences", centerTitle: false);
        window.Width = 760;
        if (body is StackPanel stack)
        {
            stack.Margin = new Thickness(0);
            stack.Spacing = 0;
        }
        body.Children.Add(new ScrollViewer
        {
            // Tall enough to read comfortably, short enough that the dialog
            // never runs off a 1080p screen.
            MaxHeight = Math.Max(320, Math.Min(620, Bounds.Height - 180)),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(28, 22, 22, 22),
            Content = LicenceDocumentView.Build(markdown)
        });
        var close = new Button
        {
            Classes = { "primaryButton" },
            Content = "Close",
            MinWidth = 104,
            Height = 36,
            Padding = new Thickness(16, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        close.Click += (_, _) => window.Close(true);
        body.Children.Add(new Border
        {
            BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(28, 14, 28, 18),
            Child = close
        });

        try
        {
            await ShowModalDialogAsync<bool>(window);
        }
        catch (Exception error)
        {
            AppLog.Error("Failed to show licences dialog", error);
        }
    }

    internal void LicenseLinkText_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TextBlock { Tag: string url } || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            AppLog.Error($"Open license link failed: {url}", error);
        }
    }

    private void EditorPathButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        ExplorerService.Open(ViewModel.SelectedVideoPath, selectFile: true);
    }

    internal void HotkeyCaptureButton_OnClick(object? sender, RoutedEventArgs e)
    {
        EndHotkeyCapture();
        if (ViewModel is null) return;
        _hotkeyCaptureCustomGame = sender is Control { DataContext: CustomGameTabViewModel tab } ? tab : null;
        _hotkeyCaptureFullSession = sender is Control { Tag: string tag }
            && string.Equals(tag, "FullSession", StringComparison.Ordinal);
        ViewModel.IsCapturingFullSessionHotkey = _hotkeyCaptureFullSession;
        ViewModel.IsCapturingHotkey = true;

        // The key handlers live on this window, but a Flyout hosts its content
        // in its own popup top level - keystrokes there never route through
        // here, so capture started from the Replay Buffer flyout silently
        // received nothing. Worse, IsCapturingHotkey stayed true after the
        // flyout was dismissed, and the capture branch swallows every key it
        // sees, which is what left the save hotkey dead afterwards. Attach the
        // same handlers to whichever top level the button actually belongs to.
        var buttonTopLevel = sender is Control control ? TopLevel.GetTopLevel(control) : null;
        if (buttonTopLevel is not null && !ReferenceEquals(buttonTopLevel, this))
        {
            _hotkeyCaptureTopLevel = buttonTopLevel;
            buttonTopLevel.AddHandler(KeyDownEvent, MainWindow_OnKeyDown, RoutingStrategies.Tunnel);
            buttonTopLevel.AddHandler(KeyUpEvent, MainWindow_OnKeyUp, RoutingStrategies.Tunnel);
            // Clicks inside the flyout don't reach this window either, so the
            // cancel-on-click-away handler has to live on the popup too.
            buttonTopLevel.AddHandler(PointerPressedEvent, HotkeyCapture_OnAnyPointerPressed, RoutingStrategies.Tunnel);
        }
        else
        {
            Focus();
        }

        // Backstop: dismissing the flyout (or just walking away) must never
        // leave capture armed, because while it is armed every keystroke in
        // the app is swallowed.
        _hotkeyCaptureTimeout ??= new DispatcherTimer();
        _hotkeyCaptureTimeout.Interval = TimeSpan.FromSeconds(6);
        _hotkeyCaptureTimeout.Stop();
        _hotkeyCaptureTimeout.Tick -= HotkeyCaptureTimeout_OnTick;
        _hotkeyCaptureTimeout.Tick += HotkeyCaptureTimeout_OnTick;
        _hotkeyCaptureTimeout.Start();
    }

    private void HotkeyCaptureTimeout_OnTick(object? sender, EventArgs e)
    {
        AppLog.Debug("Hotkey capture timed out without a key press - cancelling.");
        EndHotkeyCapture();
    }

    // Clicking anywhere else abandons capture, leaving the existing hotkey
    // untouched. Safe against the click that starts capture: Click fires after
    // PointerPressed, so capture isn't armed yet when that press is seen.
    private void HotkeyCapture_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.IsCapturingHotkey != true) return;
        AppLog.Debug("Hotkey capture cancelled - clicked away.");
        EndHotkeyCapture();
    }

    // Detaches the popup handlers and disarms capture. Safe to call when
    // capture was never started.
    private void EndHotkeyCapture()
    {
        _hotkeyCaptureTimeout?.Stop();
        if (_hotkeyCaptureTopLevel is not null)
        {
            _hotkeyCaptureTopLevel.RemoveHandler(KeyDownEvent, MainWindow_OnKeyDown);
            _hotkeyCaptureTopLevel.RemoveHandler(KeyUpEvent, MainWindow_OnKeyUp);
            _hotkeyCaptureTopLevel.RemoveHandler(PointerPressedEvent, HotkeyCapture_OnAnyPointerPressed);
            _hotkeyCaptureTopLevel = null;
        }

        _capturedHotkeyKeys.Clear();
        _hotkeyCaptureCustomGame = null;
        _hotkeyCaptureFullSession = false;
        if (ViewModel is not null)
        {
            ViewModel.IsCapturingHotkey = false;
            ViewModel.IsCapturingFullSessionHotkey = false;
        }
    }

    internal void AddSelectedProcessButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.AddSelectedProcessExclusion();
    }

    internal async void RefreshProcessesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RefreshOpenProcessesAsync();
        }
    }

    internal void RemoveExcludedProcessButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string processName })
        {
            ViewModel?.RemoveExcludedProcess(processName);
        }
    }

    internal void AddSelectedChatProcessButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.AddSelectedChatProcess();
    }

    internal void RemoveChatAudioAppButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string appName })
        {
            ViewModel?.RemoveChatAudioApp(appName);
        }
    }

    // Both settings sections share these. The dedicated-track rows sit on
    // different data contexts - the global list on MainWindowViewModel, a game
    // profile's list on its CustomGameTabViewModel - so the row's own context
    // decides which volume is being reset.
    internal void ResetGameAudioVolumeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        switch ((sender as Control)?.DataContext)
        {
            case CustomGameTabViewModel tab: tab.GameAudioVolumePercent = AudioTrackProcessViewModel.DefaultVolumePercent; break;
            case MainWindowViewModel vm: vm.GameAudioVolumePercent = AudioTrackProcessViewModel.DefaultVolumePercent; break;
        }
    }

    internal void ResetMicrophoneVolumeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        switch ((sender as Control)?.DataContext)
        {
            case CustomGameTabViewModel tab: tab.MicrophoneVolumePercent = AudioTrackProcessViewModel.DefaultVolumePercent; break;
            case MainWindowViewModel vm: vm.MicrophoneVolumePercent = AudioTrackProcessViewModel.DefaultVolumePercent; break;
        }
    }

    // App rows carry their own view model either way, and it already persists
    // itself through the callback it was constructed with.
    internal void ResetAppVolumeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AudioTrackProcessViewModel row }) row.ResetVolume();
    }

    internal void AddSelectedMicrophoneButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.AddSelectedMicrophone();
    }

    internal void RemoveMicrophoneButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var device = (sender as Button)?.DataContext switch
        {
            MicrophoneTrackRow row => row.Device,
            AudioDeviceOption option => option,
            _ => null
        };
        if (device is not null) ViewModel?.RemoveMicrophone(device.Id);
    }

    // ---- Custom Game Settings -------------------------------------------

    internal void AddCustomGameComboBox_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || ViewModel is null) return;
        if (combo.SelectedItem is not GameBackendRowViewModel row) return;

        // Cleared before adding: AddCustomGame rebuilds the candidate list this
        // ComboBox is bound to, and leaving a selection pointing at a row that
        // is about to be removed leaves the box showing a game that is no
        // longer addable.
        combo.SelectedItem = null;
        ViewModel.AddCustomGame(row.ExecutableName, row.DisplayName);
    }

    internal void CustomGameTab_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CustomGameTabViewModel tab } && ViewModel is not null)
        {
            ViewModel.SelectedCustomGameTab = tab;
        }
    }

    internal void AddCustomGameSettingButton_OnClick(object? sender, RoutedEventArgs e)
    {
        // The button's own MenuFlyout does the work; this exists so the flyout
        // opens on a plain left click rather than only on right click.
        if (sender is Button button) button.Flyout?.ShowAt(button);
    }

    internal void AddCustomGameGroupMenuItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string group }) SetCustomGameGroup(group, true);
    }

    internal void RemoveCustomGameGroupButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string group }) SetCustomGameGroup(group, false);
    }

    internal void FixCustomGameQualityWarningButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SelectedCustomGameTab?.FixQualityWarning();
    }

    internal void AcknowledgeCustomGameQualityWarningButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SelectedCustomGameTab?.AcknowledgeQualityWarning();
    }

    internal void HideCustomGameQualityWarningButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SelectedCustomGameTab?.HideQualityWarning();
    }

    private void SetCustomGameGroup(string group, bool enabled)
    {
        var tab = ViewModel?.SelectedCustomGameTab;
        if (tab is null) return;

        switch (group)
        {
            case "RecordingMode": tab.HasRecordingMode = enabled; break;
            case "Quality": tab.HasQuality = enabled; break;
            case "Replay": tab.HasReplay = enabled; break;
            case "Audio": tab.HasAudio = enabled; break;
            case "Overlays": tab.HasOverlays = enabled; break;
        }
    }

    internal async void DeleteCustomGameButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var tab = ViewModel?.SelectedCustomGameTab;
        if (tab is null || ViewModel is null) return;

        var confirmed = await ShowModalDialogAsync<bool>(CreateDialog(
            "Delete custom settings?",
            $"{tab.DisplayName} goes back to your normal recording settings. Clips you have already saved are not affected.",
            true,
            "Delete",
            destructive: true));
        if (!confirmed) return;

        ViewModel.RemoveCustomGame(tab.DetectionKey);
    }

    internal void ToggleMicTestButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleMicTest();
    }


    private void MainWindow_OnKeyDown(object? sender, KeyEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel?.IsCapturingHotkey == true)
        {
            if (e.Key == Key.Escape)
            {
                EndHotkeyCapture();
                e.Handled = true;
                return;
            }

            _capturedHotkeyKeys.Add(HotkeyCombo.NormalizeKey(e.Key.ToString()));
            e.Handled = true;
            return;
        }

        if (ViewModel?.IsOnboardingVisible == true)
        {
            if (e.Key == Key.Escape) e.Handled = true;
            return;
        }

        if (MatchRadarChart.TryHandleNavigation(e)) return;

        if (e.Key == Key.Escape && ViewModel is not null && !IsTypingInTextInput(e.Source))
        {
            if (ViewModel.IsVideoFullscreen)
            {
                ExitVideoFullscreen();
                e.Handled = true;
                return;
            }

            if (ViewModel.IsHelpVisible)
            {
                if (_viewHistoryIndex > 0) BackNavButton_OnClick(this, new RoutedEventArgs());
                else ViewModel.CloseHelp(restoreEditor: false);
                e.Handled = true;
                return;
            }

            if (ViewModel.IsSharedClipsVisible)
            {
                if (_viewHistoryIndex > 0) BackNavButton_OnClick(this, new RoutedEventArgs());
                else ViewModel.CloseSharedClips();
                e.Handled = true;
                return;
            }

            if (ViewModel.IsSettingsVisible)
            {
                ViewModel.CloseSettings();
                e.Handled = true;
                return;
            }

            if (ViewModel.IsEditorVisible)
            {
                ViewModel.SaveSelectedClipEditState();
                StopEditorPlayback(stopMode: PlaybackStopMode.Background);
                ViewModel.CloseEditor();
                e.Handled = true;
                return;
            }
        }

        if (ViewModel?.IsHelpVisible == true || ViewModel?.IsSharedClipsVisible == true) return;

        // Space is reserved app-wide for play/pause and must never activate
        // whatever control currently has keyboard focus instead (a Settings
        // toggle, "Refresh", whatever was last clicked) - swallow it here
        // unconditionally, before the Editor-only guard below decides whether
        // it actually does anything.
        if (e.Key == Key.Space && ViewModel is not null && !IsTypingInTextInput(e.Source))
        {
            e.Handled = true;
        }

        if (!IsTypingInTextInput(e.Source) && HandleTimedEffectKey(e)) return;

        if (ViewModel is null ||
            !ViewModel.IsEditorVisible ||
            !ViewModel.Settings.EnableEditorKeyboardShortcuts ||
            IsTypingInTextInput(e.Source))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                ApplyKeyboardSeek(-1);
                e.Handled = true;
                break;
            case Key.Right:
                ApplyKeyboardSeek(1);
                e.Handled = true;
                break;
            case Key.Space:
                PlayPauseButton_OnClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }

    // Arrow-key seeking used to issue a full settling seek per key event, each
    // waiting up to 900ms for confirmation and serialized behind the last -
    // so HOLDING an arrow, which is how anyone actually scans through a clip,
    // queued up a backlog that took seconds to drain and made the key feel
    // stuck. Held repeats now take the same instant no-wait path as a drag
    // (SeekPreview), and a single real seek settles the transport once the key
    // stops repeating - identical in shape to press-drag-release.
    private void ApplyKeyboardSeek(int seconds)
    {
        if (ViewModel is null) return;
        _endedAtTrimBoundary = false;
        if (!_keyboardSeekActive) _keyboardSeekWasPlaying = ViewModel.IsPlaying;
        _keyboardSeekActive = true;
        ViewModel.SeekBySeconds(seconds);
        ResetPlayheadClockAfterSeek(ViewModel.CurrentTime);
        UpdateTimelineChrome();
        _playback?.SeekPreview(ViewModel.CurrentTime);
        _keyboardSeekSettleTimer.Stop();
        _keyboardSeekSettleTimer.Start();
    }

    private void KeyboardSeekSettle()
    {
        _keyboardSeekSettleTimer.Stop();
        if (!_keyboardSeekActive || ViewModel is null) return;
        _keyboardSeekActive = false;
        _ = ApplyTimelineSeekAsync(ViewModel.CurrentTime, _keyboardSeekWasPlaying);
    }

    private void MainWindow_OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (ViewModel?.IsCapturingHotkey == true)
        {
            if (_capturedHotkeyKeys.Count == 0) return;

            var hotkey = HotkeyCombo.Normalize(_capturedHotkeyKeys);
            if (!string.IsNullOrWhiteSpace(hotkey))
            {
                if (_hotkeyCaptureCustomGame is { } customGame)
                {
                    if (_hotkeyCaptureFullSession) customGame.SetFullSessionHotkey(hotkey);
                    else customGame.SetSaveReplayHotkey(hotkey);
                }
                else
                {
                    if (_hotkeyCaptureFullSession)
                    {
                        ViewModel.SetFullSessionHotkey(hotkey);
                        if (_replayBuffer is IReplayCaptureWorkerControl worker)
                            _ = worker.UpdateFullSessionHotkeyAsync(ViewModel.EffectiveFullSessionHotkey);
                    }
                    else
                    {
                        ViewModel.SetHotkey(hotkey);
                        if (_replayBuffer is IReplayCaptureWorkerControl worker)
                            _ = worker.UpdateHotkeyAsync(ViewModel.EffectiveSaveReplayHotkey);
                    }
                }
                AppLog.Info($"{(_hotkeyCaptureFullSession ? "Full session" : "Save")} hotkey set to {hotkey}.");
            }

            // Detaches the popup handlers too - SetHotkey only clears the flag.
            EndHotkeyCapture();
            e.Handled = true;
            return;
        }

        // Avalonia's Button activates Space on KeyUp, not KeyDown - suppressing
        // Space only in MainWindow_OnKeyDown (which already does the actual
        // play/pause) wasn't enough, since the focused Button's own KeyUp
        // handling still ran afterward and fired its own Click too (whatever
        // was last clicked - Export, a transport button - "opened" again).
        // Swallowing Space here on Tunnel, same as KeyDown, closes that gap.
        // Unconditional (not gated to Editor) for the same reason as the
        // KeyDown swallow - Space must never activate whatever control has
        // focus anywhere in the app, not just in the Editor.
        if (e.Key == Key.Space && ViewModel is not null && !IsTypingInTextInput(e.Source))
        {
            e.Handled = true;
        }
    }

    private async void PlayPauseButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null || ViewModel.IsSelectedSpotifyProcessing) return;
        // A failed open's poster answers play with another attempt.
        if (_editorLoadError is not null)
        {
            RetryEditorLoad();
            return;
        }
        // An open still bringing the clip up decides when it plays; a toggle
        // here would only supersede its start and leave the poster up.
        if (ViewModel.IsEditorVideoLoading) return;
        if (_playback is null)
        {
            // Goes through QueueEditorPlayback rather than calling
            // StartEditorPlaybackAsync directly: the session construction and
            // the video load now happen there, ahead of the dispatcher hop, so
            // this is the only entry point that sets all of that up.
            QueueEditorPlayback();
            return;
        }

        if (ViewModel.IsPlaying)
        {
            // ViewModel.CurrentTime while playing is SmoothPlaybackPosition() -
            // a software stopwatch projection kept smooth for the UI, not
            // reconciled against libvlc's actual decode position on every
            // tick. It can drift from the real position by more than
            // PlayFrom's 150ms needsSeek threshold over a longer playback
            // stretch, which was turning an ordinary pause-then-resume into
            // an unwanted real seek - the ~1s "snap" the video visibly does
            // before landing. PauseEditorPlayback keeps the smoothed estimate
            // only while libvlc agrees within its time grid (_pauseHoldPosition),
            // and a held resume unpauses from libvlc's own position, so resume
            // stays a plain unpause either way.
            //
            // Position is read AFTER Pause() (not before) - VideoPlayer.SetPause(true)
            // doesn't land instantly, so a snapshot taken beforehand is a moment
            // behind wherever the video actually freezes. Resuming from that stale,
            // earlier snapshot was rewinding to a spot already played and replaying
            // it forward - visible as a brief "rewind and repeat" on every unpause.
            PauseEditorPlayback();
            return;
        }

        var startTime = ViewModel.CurrentTime;
        // Sitting ON the trim-out point has nothing left to play, so Play means
        // "play the trimmed clip again" - the same thing it means after the
        // guard auto-stopped there. This is not conditional on _playback.IsEnded
        // any more: dragging the trim-end handle parks the playhead exactly on
        // TrimEnd without the media ever ending, and pressing Play there used to
        // run on past the trim point instead. Bounded above as well, so a seek
        // deliberately placed beyond TrimEnd still previews forward from there.
        var trimStop = ParkableTime(ViewModel.TrimEnd);
        if (_endedAtTrimBoundary ||
            (ViewModel.TrimEnd > TimeSpan.Zero
             && startTime >= trimStop - TrimBoundaryTolerance
             && startTime <= ViewModel.TrimEnd + TrimBoundaryTolerance))
        {
            startTime = ViewModel.TrimStart;
            ViewModel.CurrentTime = startTime;
        }

        _endedAtTrimBoundary = false;
        var resumeHeld = _pauseHoldPosition == startTime;
        _pauseHoldPosition = null;
        if (_playback.IsSeeking)
        {
            // A seek owns VLC transport until it settles. Replace its paused
            // request with a serialized resume seek rather than letting
            // PlayFrom race it with a separate Stop/Play sequence.
            _ = ApplyTimelineSeekAsync(startTime, resumePlayback: true);
            return;
        }
        // A held pause is a plain unpause: libvlc is already on that frame.
        _playback.PlayFrom(resumeHeld ? _playback.Position : startTime);
        StartPlayheadClock(startTime);
        ViewModel.IsPlaying = true;
        _playbackTimer.Start();
    }

    private void PauseEditorPlayback()
    {
        if (ViewModel is null || !ViewModel.IsPlaying || _playback is null) return;
        _editorSeekResumeIntent = false;
        _editorSeekCts?.Cancel();
        var shown = SmoothPlaybackPosition();
        _playback.Pause();
        // A larger gap is a real stall, not libvlc's time grid; trust libvlc.
        var actual = _playback.Position;
        var held = (shown - actual).Duration() <= PauseHoldTolerance;
        var pauseTime = held ? shown : actual;
        _pauseHoldPosition = held ? shown : null;
        ViewModel.CurrentTime = pauseTime;
        SetPlayheadBase(pauseTime);
        ViewModel.IsPlaying = false;
        _playbackTimer.Stop();
    }

    private void RestartButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null) return;
        _endedAtTrimBoundary = false;
        ViewModel.RestartPlayback();
        if (_playback is not null)
        {
            _ = ApplyTimelineSeekAsync(ViewModel.CurrentTime, ViewModel.IsPlaying);
        }
    }

    private void StepBackButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null) return;
        _endedAtTrimBoundary = false;
        var wasPlaying = ViewModel.IsPlaying;
        ViewModel.SeekBySeconds(-5);
        _ = ApplyTimelineSeekAsync(ViewModel.CurrentTime, wasPlaying);
    }

    private void StepForwardButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null) return;
        _endedAtTrimBoundary = false;
        var wasPlaying = ViewModel.IsPlaying;
        ViewModel.SeekBySeconds(5);
        _ = ApplyTimelineSeekAsync(ViewModel.CurrentTime, wasPlaying);
    }

    private void EndButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RecordFullscreenActivity();
        if (ViewModel is null) return;
        var wasPlaying = ViewModel.IsPlaying;
        _endedAtTrimBoundary = true;
        ViewModel.CurrentTime = ViewModel.TrimEnd > TimeSpan.Zero ? ViewModel.TrimEnd : ViewModel.Duration;
        _ = ApplyTimelineSeekAsync(ViewModel.CurrentTime, wasPlaying);
    }

    private void TimelineSurface_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        if (TryOpenVideoLaneMenu(e)) return;
        _timelineDragMode = TimelineDragMode.Playhead;
        // Scrubbing the surface genuinely does mean "go where I clicked".
        _trimDragGrabOffsetMs = 0;
        _timelineWasPlayingBeforeDrag = ViewModel.IsPlaying;
        _timelineGesture = new TimelineGesture(_timelineDragMode, _timelineWasPlayingBeforeDrag, ++_timelineGestureGeneration);
        _endedAtTrimBoundary = false;
        BeginTimelineGesture(e);
        UpdateTimelineFromPointer(e, TimelineDragMode.Playhead);
        e.Pointer.Capture(TimelineSurface);
        e.Handled = true;
    }

    private void TrimStartHandle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        _timelineDragMode = TimelineDragMode.TrimStart;
        _trimDragGrabOffsetMs = TrimGrabOffsetMs(e, ViewModel.TrimStart);
        _timelineWasPlayingBeforeDrag = ViewModel.IsPlaying;
        _timelineGesture = new TimelineGesture(_timelineDragMode, _timelineWasPlayingBeforeDrag, ++_timelineGestureGeneration);
        _endedAtTrimBoundary = false;
        BeginTimelineGesture(e, pauseNow: true);
        UpdateTimelineFromPointer(e, TimelineDragMode.TrimStart);
        e.Pointer.Capture(TimelineSurface);
        e.Handled = true;
    }

    private void TrimEndHandle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        _timelineDragMode = TimelineDragMode.TrimEnd;
        _trimDragGrabOffsetMs = TrimGrabOffsetMs(e, ViewModel.TrimEnd);
        _timelineWasPlayingBeforeDrag = ViewModel.IsPlaying;
        _timelineGesture = new TimelineGesture(_timelineDragMode, _timelineWasPlayingBeforeDrag, ++_timelineGestureGeneration);
        _endedAtTrimBoundary = false;
        BeginTimelineGesture(e, pauseNow: true);
        UpdateTimelineFromPointer(e, TimelineDragMode.TrimEnd);
        e.Pointer.Capture(TimelineSurface);
        e.Handled = true;
    }

    // How far the pointer has to travel before a press counts as a drag rather
    // than a click. Playback keeps running until it does.
    private const double TimelineDragThreshold = 4;
    private Point _timelineGestureOrigin;
    private bool _timelineGesturePaused;

    // Records where a timeline gesture started WITHOUT pausing. Pausing on
    // press meant every click froze both halves of playback before anything had
    // even moved, and the seek that followed then had to restart them - the
    // stop-and-restart the whole gesture is supposed to feel free of. Scrubbing
    // still needs the pause (SeekPreview drives the picture by hand and audio
    // would run on underneath it), so it is taken on the first real movement
    // instead, in PromoteTimelineGestureToDrag.
    // pauseNow: grabbing a TRIM HANDLE is always an edit, never a "seek here and
    // keep playing" - and it parks the playhead on the boundary it is moving. If
    // playback keeps running through that, SyncPlaybackPosition overwrites the
    // playhead on the very next tick and it drifts off the handle immediately,
    // which reads as the seeker being misaligned with the trim marker after a
    // click that never moved anything. The timeline SURFACE is the opposite
    // case: a plain click there is a seek, and stopping playback for it is the
    // thing that made seeking feel like a stop and a restart.
    private void BeginTimelineGesture(PointerEventArgs e, bool pauseNow = false)
    {
        _timelineGestureOrigin = e.GetPosition(TimelineSurface);
        _timelineGesturePaused = false;
        if (pauseNow) PauseForTimelineGesture();
    }

    private void PauseForTimelineGesture()
    {
        if (_timelineGesturePaused) return;
        _timelineGesturePaused = true;
        if (!_timelineWasPlayingBeforeDrag || ViewModel is null) return;
        _playback?.Pause();
        ViewModel.IsPlaying = false;
        _playbackTimer.Stop();
    }

    private void PromoteTimelineGestureToDrag(PointerEventArgs e)
    {
        if (_timelineGesturePaused) return;
        var travelled = e.GetPosition(TimelineSurface) - _timelineGestureOrigin;
        if (Math.Abs(travelled.X) < TimelineDragThreshold && Math.Abs(travelled.Y) < TimelineDragThreshold) return;

        PauseForTimelineGesture();
    }

    private void TimelineSurface_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_timelineDragMode == TimelineDragMode.None || ViewModel is null) return;
        PromoteTimelineGestureToDrag(e);
        UpdateTimelineFromPointer(e, _timelineDragMode);

        // Live-preview the actual frame while dragging instead of leaving the
        // video dead until release. Silent throughout - SeekPreview does no
        // audio work at all - and PointerReleased below issues the real,
        // resume-aware seek once the user lets go.
        _endedAtTrimBoundary = false;
        _playback?.SeekPreview(ViewModel.CurrentTime);
    }

    // A drag can end without a PointerReleased ever arriving - alt-tab, a
    // window losing activation, the pointer device going away. Without this the
    // gesture stayed "active" forever, and _timelineDragMode being stuck at
    // anything but None permanently disables the position updates in
    // SyncPlaybackPosition: the playhead simply stops following playback for
    // the rest of the session.
    private void TimelineSurface_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_timelineDragMode == TimelineDragMode.None) return;
        var gesture = _timelineGesture;
        _timelineGesture = null;
        var wasPlaying = gesture?.WasPlaying ?? _timelineWasPlayingBeforeDrag;
        var mode = gesture?.Mode ?? _timelineDragMode;
        _timelineDragMode = TimelineDragMode.None;
        _timelineWasPlayingBeforeDrag = false;
        _timelineGesturePaused = false;
        if (ViewModel is null) return;
        _ = SettleTrimHandleSeekAsync(mode, wasPlaying);
    }

    // Moving the trim-out point ends the preview on it, the same as playback
    // reaching it: the playhead is parked on TrimEnd, so resuming would run
    // straight past the new boundary. Paused there, Play restarts at TrimStart.
    // The in-flight resume intent is cleared too - TimelineSeekResumePolicy ORs
    // it in, and it is still set from the seek that last started playback.
    private async Task SettleTrimHandleSeekAsync(TimelineDragMode mode, bool wasPlaying)
    {
        if (ViewModel is null) return;
        if (mode != TimelineDragMode.TrimEnd)
        {
            await ApplyTimelineSeekAsync(ViewModel.CurrentTime, wasPlaying);
            return;
        }
        _editorSeekResumeIntent = false;
        var trimEnd = ViewModel.TrimEnd;
        await ApplyTimelineSeekAsync(trimEnd, resumePlayback: false);
        // A later seek (a click elsewhere mid-settle) supersedes this one.
        if (ViewModel is not null && !ViewModel.IsPlaying && ViewModel.TrimEnd == trimEnd
            && (ViewModel.CurrentTime - ParkableTime(trimEnd)).Duration() <= TrimBoundaryTolerance)
            _endedAtTrimBoundary = true;
    }

    private async void TimelineSurface_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_timelineDragMode == TimelineDragMode.None) return;
        var gesture = _timelineGesture;
        _timelineGesture = null;
        var mode = gesture?.Mode ?? _timelineDragMode;
        var wasPlaying = gesture?.WasPlaying ?? _timelineWasPlayingBeforeDrag;
        UpdateTimelineFromPointer(e, _timelineDragMode);

        // Drag mode/capture must clear BEFORE the seek await below, not after -
        // otherwise the gesture is still "active" for the whole async seek
        // (TimelineSurface_OnPointerMoved keeps acting on it, and the pointer is
        // still captured), so any mouse movement during that window keeps
        // dragging the seeker with no button held. Seeking right at/near a
        // clip's end is the slow case that made this window wide enough to hit.
        _timelineDragMode = TimelineDragMode.None;
        _timelineWasPlayingBeforeDrag = false;
        _timelineGesturePaused = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (mode == TimelineDragMode.Playhead && ViewModel is not null)
        {
            await ApplyTimelineSeekAsync(ViewModel.CurrentTime, wasPlaying);
        }
        else if (ViewModel is not null)
        {
            await SettleTrimHandleSeekAsync(mode, wasPlaying);
            ViewModel.SaveSelectedClipEditState();
            if (mode == TimelineDragMode.TrimStart) ViewModel.RegenerateThumbnailAtTrimStart();
            // Warm the audio chunk cache at both trim markers - the very next
            // actions after placing a handle are usually jumping to it
            // (Restart plays from TrimStart, End jumps near TrimEnd), and on
            // a network drive the extraction round-trip is what a user would
            // otherwise hear as a silent beat after that jump.
            _playback?.PrefetchAudioAt(ViewModel.TrimStart);
            if (ViewModel.TrimEnd > TimeSpan.Zero) _playback?.PrefetchAudioAt(ViewModel.TrimEnd);
        }
    }

    private void TrackVolume_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Slider { DataContext: TrackLaneViewModel track })
        {
            track.ShowVolumePercent = true;
            UpdateVolumeBadgePosition((Slider)sender, track);
            e.Handled = false;
        }
    }

    private void TrackVolume_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Slider { DataContext: TrackLaneViewModel track })
        {
            track.ShowVolumePercent = false;
            ViewModel?.SaveSelectedClipEditState();
            e.Pointer.Capture(null);
            e.Handled = false;
        }
    }

    private void VolumeSlider_OnPointerPressedAny(object? sender, PointerPressedEventArgs e)
    {
        var slider = (e.Source as Visual)?.FindAncestorOfType<Slider>();
        if (slider?.DataContext is not TrackLaneViewModel track || !track.IsAudio) return;
        track.ShowVolumePercent = true;
        UpdateVolumeBadgePosition(slider, track);
    }

    private void VolumeSlider_OnPointerReleasedAny(object? sender, PointerReleasedEventArgs e)
    {
        var slider = (e.Source as Visual)?.FindAncestorOfType<Slider>();
        if (slider?.DataContext is not TrackLaneViewModel track || !track.IsAudio) return;
        track.ShowVolumePercent = false;
        ViewModel?.SaveSelectedClipEditState();
    }

    private void TrackVolume_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is Slider { DataContext: TrackLaneViewModel track } slider && track.ShowVolumePercent)
        {
            UpdateVolumeBadgePosition(slider, track);
        }
    }

    private void TrackVolume_OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Slider.ValueProperty || sender is not Slider { DataContext: TrackLaneViewModel track } slider) return;
        track.VolumePercent = Math.Clamp(slider.Value, 0, 150);
        UpdateVolumeBadgePosition(slider, track);
        _playback?.SetTrackVolume(track.StreamIndex, track.EffectiveVolumePercent);
    }

    private void TrackMuteToggle_OnPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: TrackLaneViewModel track }) return;
        track.IsMuted = !track.IsMuted;
        _playback?.SetTrackVolume(track.StreamIndex, track.EffectiveVolumePercent);
        ViewModel?.SaveSelectedClipEditState();
        e.Handled = true;
    }

    // Same toggle-and-remember pattern as TrackMuteToggle_OnPointerPressed,
    // for the master volume icon (present in both the regular editor and
    // fullscreen playbars - same handler, same ViewModel property, either
    // one it's clicked from).
    private void MasterVolumeMuteToggle_OnPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.IsMasterMuted = !ViewModel.IsMasterMuted;
        e.Handled = true;
    }

    private void TrackVolumeReset_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TrackLaneViewModel track }) return;
        track.VolumePercent = 100;
        _playback?.SetTrackVolume(track.StreamIndex, track.EffectiveVolumePercent);
        ViewModel?.SaveSelectedClipEditState();
    }

    private void MasterVolumeReset_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.MasterVolumePercent = 100;
    }

    private static void UpdateVolumeBadgePosition(Slider slider, TrackLaneViewModel track, double? pointerX = null)
    {
        var width = Math.Max(1, slider.Bounds.Width);
        var thumbX = pointerX ?? width * Math.Clamp(track.VolumePercent / 150d, 0, 1);
        var badgeX = thumbX > width - 48 ? thumbX - 48 : thumbX + 10;
        track.VolumeBadgeX = Math.Clamp(badgeX, 0, Math.Max(1, width - 38));
    }

    private async void ExportButton_OnClick(object? sender, RoutedEventArgs e)
    {
        await ExportCurrentClipAsync();
    }

    private async void SaveTrimButton_OnClick(object? sender, RoutedEventArgs e)
    {
        PauseEditorPlayback();
        await SaveTrimToOriginalAsync();
    }

    private async void EditorDeleteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        var path = ViewModel.SelectedVideoPath;
        var clip = ViewModel.AllClips.FirstOrDefault(card => string.Equals(card.Path, path, StringComparison.OrdinalIgnoreCase));
        if (clip is null) return;

        PauseEditorPlayback();
        var confirmed = await ConfirmDeleteAsync(new[] { clip });
        if (!confirmed) return;

        try
        {
            // Tear the playback session down BEFORE deleting, not after. The comment
            // that used to be here said as much, but CloseEditor only flips ViewModel
            // flags - it never touched the session. Two things followed from that:
            //
            //   The audio kept playing. Editor sound is not libvlc (the media is opened
            //   ":no-audio" and the player is muted); it comes from a NAudio WasapiOut
            //   fed by ChunkedAudioReaders serving PCM out of an in-memory cache, so
            //   deleting the file could not stop it. Nothing called Stop().
            //
            //   The delete failed. libvlc still held the file open without
            //   FILE_SHARE_DELETE, so File.Delete hit a sharing violation, retried for
            //   about a second, and threw "Delete failed" while the clip stayed put.
            //
            // StopEditorPlayback first (it detaches EditorVideoView.MediaPlayer), then
            // UnloadMedia to actually release the file. Synchronous, not Background:
            // Background hands the stop to a worker with no ordering, which would race
            // the delete below. The brief UI stall is fine here - a modal just closed.
            _clipHoverPreview.Stop("clip deleted");
            StopEditorPlayback(stopMode: PlaybackStopMode.Synchronous);
            _playback?.UnloadMedia();
            ViewModel.CloseEditor(refreshLibraryCard: false);
            await ViewModel.DeleteClipAsync(clip);
        }
        catch (Exception error)
        {
            await ShowMessageAsync("Delete failed", error.Message);
        }
    }

    private async Task SaveTrimToOriginalAsync()
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        using var fileOperation = SpotifyProcessingPaths.TryRead(ViewModel.SelectedVideoPath);
        if (fileOperation is null) return;
        var sourcePath = ViewModel.SelectedVideoPath;

        var trimEnd = ViewModel.TrimEnd > ViewModel.TrimStart ? ViewModel.TrimEnd : ViewModel.Duration;
        var hasTrim = ViewModel.TrimStart > TimeSpan.FromMilliseconds(50) || trimEnd < ViewModel.Duration - TimeSpan.FromMilliseconds(50);
        if (!hasTrim)
        {
            await ShowMessageAsync("Nothing to trim", "Drag the trim handles on the timeline first, then Save Trim.");
            return;
        }

        var dialog = CreateDialog(
            "Save trim?",
            "This replaces the original clip with just the trimmed range. This can't be undone.",
            showCancel: true,
            confirmLabel: "Save Trim",
            destructive: false,
            content: BuildTrimSummary());
        if (!await ShowModalDialogAsync<bool>(dialog)) return;

        var tempPath = Path.Combine(Path.GetTempPath(), $"clypdat-save-trim-{Guid.NewGuid():N}{Path.GetExtension(sourcePath)}");
        // Stage input before video replacement. This is intentionally before
        // ffmpeg: bad/corrupt existing history must leave every original file
        // alone, and a cancelled encode has nothing to install.
        using var stagedInput = ClipOverlayTrim.StageInput(ViewModel.Settings.LibraryFolder,
            ClipInfoSidecar.Load(ViewModel.Settings.LibraryFolder, sourcePath)?.OverlayManifest,
            ViewModel.TrimStart.TotalSeconds, trimEnd.TotalSeconds, ViewModel.ClipSpeed, CancellationToken.None);

        using var shutdownGuard = ShutdownGuard.Begin("Saving trim");
        ViewModel.IsExporting = true;
        var progressCts = new CancellationTokenSource();
        var (progressWindow, progressBar, statusText, percentText, etaText) = CreateProgressDialog("Saving trim", "Saving trim...", () => progressCts.Cancel());
        var progressDialogTask = ShowModalDialogAsync<bool>(progressWindow);
        try
        {
            ViewModel.SaveSelectedClipEditState();
            var editPath = ClipEditSidecar.SidecarPath(ViewModel.Settings.LibraryFolder, sourcePath);
            var savedEdit = ClipEditSidecar.Load(ViewModel.Settings.LibraryFolder, sourcePath) ?? throw new InvalidDataException("Cannot read clip edits before Save Trim.");
            var stagedEdit = ClipEditSidecar.SerializeValidated(ClipEditSidecar.RebaseAfterTrim(savedEdit));
            var exportDuration = ViewModel.ExportDuration;
            var encodeClock = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<double>(fraction =>
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = Math.Clamp(fraction * 100, 0, 100);
                percentText.Text = $"{progressBar.Value:0}%";
                if (fraction > 0.03)
                {
                    var remaining = TimeSpan.FromMilliseconds(encodeClock.ElapsedMilliseconds * (1 - fraction) / fraction);
                    etaText.Text = $"Estimated: {FormatEta(remaining)}";
                    etaText.IsVisible = true;
                }
            });
            // Keep Spotify as an editable layer; Save Trim only rewrites source media.
            var result = await RunProcessWithProgressAsync("ffmpeg", ViewModel.BuildTrimArguments(tempPath), exportDuration, progress, progressCts.Token);
            if (result.ExitCode != 0 && !progressCts.IsCancellationRequested)
            {
                // Same hardware-then-CPU fallback as Export.
                AppLog.Info($"Save Trim: {ExportEncoderProbe.Family ?? "hardware"} encode failed, retrying with CPU encoder. ffmpeg said: {result.Error}");
                progressBar.IsIndeterminate = true;
                statusText.Text = "Saving trim (CPU encoder)...";
                percentText.Text = string.Empty;
                etaText.IsVisible = false;
                encodeClock.Restart();
                result = await RunProcessWithProgressAsync("ffmpeg", ViewModel.BuildTrimArguments(tempPath, useHardwareEncoder: false), exportDuration, progress, progressCts.Token);
            }
            progressWindow.Close();
            if (progressCts.IsCancellationRequested) return;
            if (result.ExitCode != 0)
            {
                await ShowMessageAsync("Save Trim failed", string.IsNullOrWhiteSpace(result.Error) ? "ffmpeg failed." : result.Error);
                return;
            }

            // Release EditorVideoView's hold on the source file before replacing
            // it - libvlc keeps an open handle on the currently loaded clip,
            // which would otherwise make the File.Move calls below fail with a
            // sharing violation. Synchronous variant: the moves right after need
            // the handle actually gone, not just releasing eventually.
            StopEditorPlayback();

            var createdUtc = File.GetCreationTimeUtc(sourcePath);
            var backupPath = sourcePath + ".clypdat-trim-backup";
            FileCleanup.TryDelete(backupPath);
            File.Move(sourcePath, backupPath);
            try
            {
                File.Move(tempPath, sourcePath);
                var stagedEditPath = editPath + ".trim.tmp";
                try { File.WriteAllBytes(stagedEditPath, stagedEdit); File.Move(stagedEditPath, editPath, true); }
                finally { FileCleanup.TryDelete(stagedEditPath); }
            }
            catch
            {
                // Restore the original instead of leaving the clip missing.
                File.Move(backupPath, sourcePath, true);
                throw;
            }
            File.SetCreationTimeUtc(sourcePath, createdUtc);
            FileCleanup.TryDelete(backupPath);
            stagedInput?.Install();

            SpotifyTimelineSidecar.Copy(ViewModel.Settings.LibraryFolder, sourcePath, sourcePath, ViewModel.TrimStart.TotalSeconds, ViewModel.TrimEnd.TotalSeconds, ViewModel.ClipSpeed);

            // Recording-paused sidecars from older builds describe the untrimmed
            // timeline. Nothing reads them any more; drop them with the trim.
            FileCleanup.TryDelete(LibraryLayout.SidecarPath(ViewModel.Settings.LibraryFolder, sourcePath, ".paused.json"));
            FileCleanup.TryDelete(LibraryLayout.LegacySidecarPath(sourcePath, ".paused.json"));
            FileCleanup.TryDelete(LibraryLayout.LegacyAdjacentPausedPath(sourcePath));
            var trimStartSeconds = ViewModel.TrimStart.TotalSeconds;
            var trimEndSeconds = ViewModel.TrimEnd.TotalSeconds;
            var trimmedInfo = ClipInfoSidecar.Load(ViewModel.Settings.LibraryFolder, sourcePath) ?? new ClipInfo(null, null);
            var rebasedMarkers = trimmedInfo.AutoClipMarkers?
                .Where(marker => marker.OffsetSeconds >= trimStartSeconds && marker.OffsetSeconds <= trimEndSeconds)
                .Select(marker => marker with { OffsetSeconds = marker.OffsetSeconds - trimStartSeconds })
                .ToArray();
            // The capture window moves with the trim, so match stats still
            // know exactly which part of the game this clip shows.
            trimmedInfo = ClipCaptureWindow.Rebase(trimmedInfo, trimStartSeconds, trimEndSeconds, ViewModel.Duration.TotalSeconds);
            ClipInfoSidecar.Save(ViewModel.Settings.LibraryFolder, sourcePath, trimmedInfo with { IsTrimmed = true, AutoClipMarkers = rebasedMarkers });

            await ViewModel.FinalizeSavedTrimAsync(sourcePath);
            QueueEditorPlayback();
        }
        catch (OperationCanceledException) when (progressCts.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (progressWindow.IsVisible) progressWindow.Close();
            await ShowMessageAsync("Save Trim failed", error.Message);
        }
        finally
        {
            if (progressWindow.IsVisible) progressWindow.Close();
            await progressDialogTask;
            progressCts.Dispose();
            FileCleanup.TryDelete(tempPath);
            ViewModel.IsExporting = false;
        }
    }

    private async Task ExportCurrentClipAsync()
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        using var fileOperation = SpotifyProcessingPaths.TryRead(ViewModel.SelectedVideoPath);
        if (fileOperation is null) return;
        PauseEditorPlayback();
        var libraryRoot = string.IsNullOrWhiteSpace(ViewModel.Settings.LibraryFolder)
            ? DefaultLibraryFolder()
            : ViewModel.Settings.LibraryFolder;
        LibraryLayout.EnsureRoots(libraryRoot);

        var sourceInfo = ClipInfoSidecar.Load(libraryRoot, ViewModel.SelectedVideoPath);
        var exportWindow = sourceInfo is null ? new ClipInfo(null, null)
            : ClipCaptureWindow.Rebase(sourceInfo, ViewModel.TrimStart.TotalSeconds, ViewModel.TrimEnd.TotalSeconds, ViewModel.Duration.TotalSeconds);
        var game = ResolveExportGame(ViewModel.SelectedVideoPath, sourceInfo);
        var exportFolder = Path.Combine(LibraryLayout.ClipsRoot(libraryRoot), ClipFileNaming.BuildBaseName(game));
        Directory.CreateDirectory(exportFolder);
        var suggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(exportFolder);
        // The clip's actual recording date (matches "Created:" in the editor's
        // top bar), not whenever Export happened to be clicked - using
        // DateTime.Now here produced filenames with today's date tacked onto
        // an already date-stamped title, e.g. "Marvel Rivals - Jul-11-2026 -
        // 22-54-55 - Jul-17-2026 - 05-20-02.mp4".
        var exportTimestamp = ViewModel.SelectedCreatedAtLocal > default(DateTime) ? ViewModel.SelectedCreatedAtLocal : DateTime.Now;
        // EditorTitle defaults to the clip's filename stem, which already ends
        // in the date/time this naming scheme appended when the clip was saved -
        // running that through BuildFileName unchanged appends a SECOND
        // timestamp ("Fortnite - Jul-14-2026 - 01-17-03 - Jul-14-2026 -
        // 01-17-03.mp4"). Strip the existing suffix off first; the scheme adds
        // the (correct, recording-date) one back.
        var exportTitle = ClipFileNaming.StripTimestampSuffix(ViewModel.EditorTitle);
        var suggestedFileName = ClipFileNaming.BuildFileName(
            exportTitle,
            exportTimestamp,
            ".mp4",
            ViewModel.Settings.ClipFileNameScheme,
            ViewModel.Settings.CustomClipFileNameTemplate,
            game);

        // The shell picker is a top-level native window. Keep the editor's
        // own top-level hover bar down for its whole lifetime; otherwise it
        // stays above the picker because it is not a child of this window.
        IStorageFile? file;
        using (CoverEditorSurface("export file picker"))
        {
            file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export clip",
                SuggestedFileName = suggestedFileName,
                SuggestedStartLocation = suggestedStartLocation,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("MP4 video") { Patterns = new[] { "*.mp4" } }
                }
            });
        }
        if (file?.Path.LocalPath is not { Length: > 0 } outputPath) return;
        if (string.IsNullOrWhiteSpace(Path.GetExtension(outputPath)))
        {
            outputPath = Path.ChangeExtension(outputPath, ".mp4");
        }

        using var shutdownGuard = ShutdownGuard.Begin("Exporting clip");
        ViewModel.IsExporting = true;
        var progressCts = new CancellationTokenSource();
        var (progressWindow, progressBar, statusText, percentText, etaText) = CreateProgressDialog("Exporting clip", "Exporting clip...", () => progressCts.Cancel());
        var progressDialogTask = ShowModalDialogAsync<bool>(progressWindow);
        try
        {
            _playback?.Pause();
            ViewModel.IsPlaying = false;
            var exportDuration = ViewModel.ExportDuration;
            var encodeClock = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<double>(fraction =>
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = Math.Clamp(fraction * 100, 0, 100);
                percentText.Text = $"{progressBar.Value:0}%";
                // Simple elapsed/fraction extrapolation; below a few percent
                // one early sample would wildly overshoot, so hold off.
                if (fraction > 0.03)
                {
                    var remaining = TimeSpan.FromMilliseconds(encodeClock.ElapsedMilliseconds * (1 - fraction) / fraction);
                    etaText.Text = $"Estimated: {FormatEta(remaining)}";
                    etaText.IsVisible = true;
                }
            });
            // Rendering the overlays runs before the encode starts, and a
            // camera track is a frame-by-frame job - long enough that the bar
            // sitting unexplained would read as a hang.
            statusText.Text = "Preparing overlays...";
            var exportFrame = ViewModel.ExportFrameSize();
            using var overlayRender = await ViewModel.PrepareOverlayRenderAsync(exportFrame.Width, exportFrame.Height, progressCts.Token);
            statusText.Text = "Exporting clip...";
            var result = await RunProcessWithProgressAsync("ffmpeg", ViewModel.BuildExportArguments(outputPath, overlays: overlayRender), exportDuration, progress, progressCts.Token);
            if (result.ExitCode != 0 && !progressCts.IsCancellationRequested)
            {
                // The detected hardware encoder still failed on this particular
                // clip (a codec its silicon does not implement, most likely) -
                // redo the whole encode on the CPU instead of surfacing an error.
                AppLog.Info($"Export: {ExportEncoderProbe.Family ?? "hardware"} encode failed, retrying with CPU encoder. ffmpeg said: {result.Error}");
                progressBar.IsIndeterminate = true;
                statusText.Text = "Exporting clip (CPU encoder)...";
                percentText.Text = string.Empty;
                etaText.IsVisible = false;
                encodeClock.Restart();
                result = await RunProcessWithProgressAsync("ffmpeg", ViewModel.BuildExportArguments(outputPath, useHardwareEncoder: false, overlays: overlayRender), exportDuration, progress, progressCts.Token);
            }
            progressWindow.Close();
            if (progressCts.IsCancellationRequested)
            {
                FileCleanup.TryDelete(outputPath);
            }
            else if (result.ExitCode != 0)
            {
                await ShowMessageAsync("Export failed", string.IsNullOrWhiteSpace(result.Error) ? "ffmpeg failed." : result.Error);
            }
            else
            {
                // FileTitle stays the game (not exportTitle) so the tile's top
                // label survives a rename - previously exportTitle went into
                // FileTitle directly, so typing a custom title in the editor
                // silently overwrote the game association on the exported
                // card. CustomTitle only gets exportTitle when it's actually
                // different from the game (the user typed something), so an
                // untouched title falls back to ClipFromLabel's "Exported clip
                // from" text instead of showing the game name twice.
                var isCustomTitle = !string.Equals(exportTitle, game, StringComparison.OrdinalIgnoreCase);
                ClipInfoSidecar.Save(libraryRoot, outputPath, new ClipInfo(
                    GameDisplayName: game,
                    AutoClipEventType: null,
                    FileTitle: game,
                    CapturedAt: exportTimestamp,
                    CustomTitle: isCustomTitle ? exportTitle : null,
                    IsExport: true));
                SpotifyTimelineSidecar.Copy(ViewModel.Settings.LibraryFolder, ViewModel.SelectedVideoPath, outputPath, ViewModel.TrimStart.TotalSeconds, ViewModel.TrimEnd.TotalSeconds, ViewModel.ClipSpeed);
                var outputInfo = ClipInfoSidecar.Load(ViewModel.Settings.LibraryFolder, outputPath);
                if (sourceInfo is not null && outputInfo is not null) ClipInfoSidecar.Save(ViewModel.Settings.LibraryFolder, outputPath, outputInfo with {
                    SpotifyTrack = sourceInfo.SpotifyTrack, SpotifyArtist = sourceInfo.SpotifyArtist, SpotifyAlbum = sourceInfo.SpotifyAlbum,
                    SpotifyDurationMs = sourceInfo.SpotifyDurationMs, SpotifyOverlayBurned = sourceInfo.SpotifyOverlayBurned || overlayRender?.Spotify is not null,
                    // Burned overlays are part of the picture now. Marking them
                    // flattened stops the editor drawing a second, movable copy
                    // over pixels that cannot move - and the manifest is left
                    // without assets, because those paths point at the SOURCE
                    // clip's segments and deleting this export must never take
                    // them with it.
                    OverlayManifest = ClipOverlayManifest.Flatten(outputInfo.OverlayManifest,
                        overlayRender?.Camera is not null, overlayRender?.Keyboard is not null),
                    SpotifyArtPath = SpotifyTimelineSidecar.Load(ViewModel.Settings.LibraryFolder, outputPath)?.Samples.FirstOrDefault(item => item.ArtPath is not null)?.ArtPath ?? SpotifyCoverArtStore.Existing(libraryRoot, outputPath),
                    // The exported range's place in the game, for match stats.
                    CaptureStartUtc = exportWindow.CaptureStartUtc, CaptureEndUtc = exportWindow.CaptureEndUtc,
                    CaptureSegments = exportWindow.CaptureSegments, CaptureMediaDurationSeconds = exportWindow.CaptureMediaDurationSeconds,
                    CaptureTimingVerified = exportWindow.CaptureTimingVerified,
                    MatchSessionId = sourceInfo.MatchSessionId, MatchSessionStartUtc = sourceInfo.MatchSessionStartUtc });
                if (IsPathWithinLibrary(outputPath, libraryRoot)) await ViewModel.AddOrUpdateLibraryClipAsync(outputPath);
                ExplorerService.Open(outputPath, selectFile: true);
            }
        }
        catch (OperationCanceledException) when (progressCts.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (progressWindow.IsVisible) progressWindow.Close();
            await ShowMessageAsync("Export failed", error.Message);
        }
        finally
        {
            if (progressWindow.IsVisible) progressWindow.Close();
            await progressDialogTask;
            progressCts.Dispose();
            ViewModel.IsExporting = false;
            // A save is a large allocation burst with a definite end - decoded
            // frames, chunk buffers, the progress dialog's own bitmaps - so it
            // is a known-good moment to hand the memory back rather than waiting
            // out the idle timer for something already dead.
            MemoryTrimmer.RequestTrim("clip saved");
        }
    }

    // ShareDialog is a genuinely separate top-level Window, not an in-window
    // overlay - the Editor's video is a native VLC child window that always
    // paints over Avalonia-rendered siblings regardless of z-order
    // ("airspace", see EditorHoverControls' own comments on this), so an
    // embedded overlay Border rendered behind it while a clip is open,
    // dimming everything except the one thing it was supposed to sit on top
    // of. A separate window sized/positioned to exactly cover this one
    // (done in ShareDialog itself) sits above that airspace the same way the
    // floating hover bar already does.
    private async void ShareButton_OnClick(object? sender, RoutedEventArgs e)
    {
        await ShareCurrentClipAsync();
    }

    private void EditorInfoSidebarButton_OnClick(object? sender, RoutedEventArgs e) =>
        ViewModel?.OpenEditorSidebar(EditorSidebarSection.Info);

    private void EditorEffectsSidebarButton_OnClick(object? sender, RoutedEventArgs e) =>
        ViewModel?.OpenEditorSidebar(EditorSidebarSection.Effects);

    private void EditorOverlaysSidebarButton_OnClick(object? sender, RoutedEventArgs e) =>
        ViewModel?.OpenEditorSidebar(EditorSidebarSection.Overlays);

    private void EditorExportSidebarButton_OnClick(object? sender, RoutedEventArgs e) =>
        ViewModel?.OpenEditorSidebar(EditorSidebarSection.Export);

    private async void EditorShareSidebarButton_OnClick(object? sender, RoutedEventArgs e) =>
        await ShareCurrentClipAsync();

    private void ResetClipEffectsButton_OnClick(object? sender, RoutedEventArgs e) =>
        ViewModel?.ResetClipEffects();

    // Effects are previewed by libvlc itself, not by anything Avalonia draws:
    // the picture is a native child window that paints over every sibling
    // regardless of z-order (see ClickableVideoView), so a crop mask laid on top
    // of it would simply not be visible.
    private void ApplyEditorEffectPreview()
    {
        ApplyEditorSpeedPreview();
        QueueEditorCropPreview(flush: true);
    }

    private void ApplyEditorSpeedPreview()
    {
        if (_playback is not { } playback || ViewModel is not { } viewModel) return;
        var outcome = playback.SetPlaybackRate(viewModel.ClipSpeed);
        if (outcome == PlaybackRateChangeOutcome.Rejected)
        {
            viewModel.ClipSpeed = playback.PlaybackRate;
            return;
        }
        if (viewModel.IsPlaying && outcome == PlaybackRateChangeOutcome.Applied)
            RebasePlayheadClock(viewModel.CurrentTime);
    }

    public async Task UpdateVideoOverlaySettingsAsync()
    {
        if (ViewModel is null || _replayBuffer is not IReplayCaptureWorkerControl worker) return;
        try
        {
            // The key sets go with it: the worker is a separate process with no
            // view of app settings, so a custom selection has to arrive already
            // resolved to caps or it reaches the worker as nothing at all.
            var settings = CustomGameSettingsResolver.ResolveOverlays(ViewModel.Settings,
                    ViewModel.IsEffectiveDesktopCapture ? null :
                    string.IsNullOrWhiteSpace(ViewModel.ActiveGameDetection.DetectionKey)
                        ? ViewModel.ActiveGameDetection.ExeName : ViewModel.ActiveGameDetection.DetectionKey)
                .ToCaptureSettings(ViewModel.Settings.CustomKeyboardLayouts);
            await worker.UpdateVideoOverlaySettingsAsync(settings);
            _sentOverlayRecordingMode = settings.RecordingMode;
            if (OverlayRecordingModeRestart.Required(ViewModel.IsReplayRecording, _replayTransitioning, _activeOverlayRecordingMode, settings.RecordingMode))
            {
                AppLog.Info($"Overlay recording mode changed to {settings.RecordingMode}; restarting replay to apply it.");
                ScheduleReplayRestart();
            }
        }
        catch (Exception error)
        {
            AppLog.Info($"Video overlay update failed: {error.Message}");
        }
    }

    // Shows what a crop will KEEP by dimming what it will cut, rather than
    // actually cropping the picture: cropping the preview outright answers "what
    // will the output look like" but destroys the only thing the position
    // sliders need to be usable - you cannot aim a crop window at something you
    // can no longer see.
    //
    // The guide is handed to libvlc as an image to composite, NOT drawn in a
    // window above the video. An overlay window was the first attempt and it
    // flickered badly, in a very specific way: its opaque outline sat perfectly
    // still while the translucent shading blinked on and off. That is per-pixel
    // alpha with nothing stable to blend against - libvlc presents through a
    // flip-model swapchain, which bypasses DWM's redirection for that region.
    // No amount of z-order guarding touches it; only drawing inside the picture
    // does. See CropMaskImage.
    private void QueueEditorCropPreview(bool flush = false)
    {
        if (_playback is not { } playback) return;
        if (ViewModel is not { } viewModel || !viewModel.IsClipCropActive ||
            viewModel.ActiveCropRect is not { } crop)
        {
            _cropPreviewGeneration++;
            _pendingCropPreview = null;
            _cropPreviewTimer.Stop();
            playback.SetCropMaskImage(null);
            return;
        }

        _pendingCropPreview = new CropPreviewRequest(
            ++_cropPreviewGeneration,
            crop,
            viewModel.SelectedSourceWidth,
            viewModel.SelectedSourceHeight,
            ((Application.Current?.Resources["AccentBrush"] as ISolidColorBrush)?.Color) ?? Color.Parse("#38D996"));
        if (_cropPreviewRenderInFlight) return;

        var elapsed = _cropPreviewThrottle.Elapsed;
        if (flush || !_cropPreviewThrottle.IsRunning || elapsed >= CropPreviewMinimumInterval)
        {
            StartPendingCropPreview();
            return;
        }

        _cropPreviewTimer.Interval = CropPreviewMinimumInterval - elapsed;
        _cropPreviewTimer.Start();
    }

    private void StartPendingCropPreview()
    {
        if (_cropPreviewRenderInFlight || _pendingCropPreview is not { } request) return;
        _pendingCropPreview = null;
        _cropPreviewTimer.Stop();
        _cropPreviewRenderInFlight = true;
        _cropPreviewThrottle.Restart();
        _ = RenderAndApplyCropPreviewAsync(request);
    }

    private async Task RenderAndApplyCropPreviewAsync(CropPreviewRequest request)
    {
        var renderClock = Stopwatch.StartNew();
        var path = await Task.Run(() => CropMaskImage.TryWrite(
            EditorCropMaskDirectory, request.Crop, request.SourceWidth, request.SourceHeight, request.OutlineColor)).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _cropPreviewRenderInFlight = false;
            // Only the latest geometry may land - an aspect click that lands
            // after a newer one must not flash the stale shape.
            if (request.Generation == _cropPreviewGeneration &&
                _playback is { } playback && ViewModel is { IsClipCropActive: true })
            {
                playback.SetCropMaskImage(path);
                _ = Task.Run(() => CropMaskImage.Prune(EditorCropMaskDirectory, path));
                AppLog.Debug($"Editor crop preview: renderMs={renderClock.ElapsedMilliseconds}.");
            }

            if (_pendingCropPreview is not null) StartPendingCropPreview();
        });
    }

    private void ResetEditorCropPreview()
    {
        _cropPreviewGeneration++;
        _pendingCropPreview = null;
        _cropPreviewTimer.Stop();
        _playback?.SetCropMaskImage(null);
        _ = Task.Run(() => CropMaskImage.Prune(EditorCropMaskDirectory, keepPath: null, maximumFiles: 0));
    }

    private static string EditorCropMaskDirectory =>
        Path.Combine(Path.GetTempPath(), "ClypDat", "crop-mask");

    private readonly record struct CropPreviewRequest(
        int Generation,
        ClipRenderFilters.CropRect Crop,
        int SourceWidth,
        int SourceHeight,
        Color OutlineColor);

    /// <param name="getLink">Start Get link as soon as the dialog opens - the library tiles' link button.</param>
    private async Task ShareCurrentClipAsync(bool getLink = false)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        using var fileOperation = SpotifyProcessingPaths.TryRead(ViewModel.SelectedVideoPath);
        if (fileOperation is null) return;
        _playback?.Pause();
        ViewModel.IsPlaying = false;
        var dialog = new ShareDialog(this, ViewModel) { GetLinkOnOpen = getLink };
        using (CoverEditorSurface("share", dialog))
        {
            await dialog.ShowWithBackdropAsync(this);
        }
    }

    internal static string ResolveExportGame(string sourcePath, ClipInfo? sourceInfo)
    {
        if (!string.IsNullOrWhiteSpace(sourceInfo?.GameDisplayName) && !MedalImportService.IsStructuralFolderName(sourceInfo.GameDisplayName))
        {
            return sourceInfo.GameDisplayName;
        }

        var parent = Path.GetFileName(Path.GetDirectoryName(sourcePath));
        return string.IsNullOrWhiteSpace(parent) ||
               MedalImportService.IsStructuralFolderName(parent) ||
               string.Equals(parent, "Clips", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(parent, "VODs", StringComparison.OrdinalIgnoreCase)
            ? "Unknown Game"
            : parent;
    }

    private static bool IsPathWithinLibrary(string path, string libraryRoot)
    {
        var relative = Path.GetRelativePath(libraryRoot, path);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    // Takes the clips themselves rather than a caller-written summary string,
    // so every delete in the app asks the same question the same way and the
    // count in the title, in the body and on the button cannot disagree.
    private async Task<bool> ConfirmDeleteAsync(IReadOnlyList<ClipCardViewModel> clips)
    {
        var vods = clips.Count(clip => clip.IsVod);
        var noun = vods == 0 ? "clip" : vods == clips.Count ? "VOD" : "item";
        var what = clips.Count == 1 ? noun : $"{clips.Count} {noun}s";
        var dialog = CreateDialog($"Delete {what}?", string.Empty, true, $"Delete {what}", content: BuildDeleteSummary(clips));
        return await ShowModalDialogAsync<bool>(dialog);
    }

    // The three things a delete confirm owes the user, and nothing else: which
    // clips (their thumbnails - the names are mostly the same "Clip from
    // <date>"), how much disk comes back, and that there is no getting them
    // back. It used to be a bare "3 clips" over a line about "file(s)".
    private static Control BuildDeleteSummary(IReadOnlyList<ClipCardViewModel> clips)
    {
        static Border Thumbnail(ClipCardViewModel? clip, double width, string? overflow = null)
        {
            var content = new Panel();
            if (clip?.PreviewImage is { } image)
            {
                content.Children.Add(new Image { Source = image, Stretch = clip.PreviewImageStretch });
            }
            if (overflow is not null)
            {
                content.Children.Add(new TextBlock
                {
                    Text = overflow,
                    Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
                    FontSize = 13,
                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            return new Border
            {
                Width = width,
                Height = Math.Round(width * 9d / 16d),
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Background = AppThemeService.Brush("Surface_16202A", "#16202A"),
                Child = content
            };
        }

        var size = FormatFileSize(clips.Sum(clip => clip.TotalSizeBytes));
        Control summary;
        if (clips.Count == 1)
        {
            var clip = clips[0];
            var facts = new[] { clip.TileTopLabel, clip.DurationLabel, size }.Where(fact => !string.IsNullOrWhiteSpace(fact));
            var text = new StackPanel
            {
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = clip.TileMainLabel,
                        Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                        FontSize = 14,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = string.Join(" • ", facts),
                        Foreground = AppThemeService.Brush("Text_8C98A7", "#8C98A7"),
                        FontSize = 12,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
                    }
                }
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
            // A thumbnail that has not been decoded is left out rather than
            // asked for: the library owns which previews are in memory.
            if (clip.PreviewImage is not null) row.Children.Add(Thumbnail(clip, 112));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            summary = row;
        }
        else
        {
            // Four fit the card. Past that - or when some were never decoded
            // because they are scrolled out of the library - the last tile
            // counts the rest instead.
            var decoded = clips.Where(clip => clip.PreviewImage is not null).ToList();
            var shown = decoded.Take(decoded.Count == clips.Count && clips.Count <= 4 ? 4 : 3).ToList();
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var clip in shown) strip.Children.Add(Thumbnail(clip, 76));
            if (shown.Count > 0 && shown.Count < clips.Count) strip.Children.Add(Thumbnail(null, 76, $"+{clips.Count - shown.Count}"));

            var stack = new StackPanel { Spacing = 12 };
            if (strip.Children.Count > 0) stack.Children.Add(strip);
            stack.Children.Add(new TextBlock
            {
                Text = $"Frees {size}",
                Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                FontSize = 14,
                FontWeight = Avalonia.Media.FontWeight.SemiBold
            });
            summary = stack;
        }

        return new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new Border
                {
                    Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
                    BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
                    BorderThickness = new Avalonia.Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Avalonia.Thickness(14),
                    Child = summary
                },
                // File.Delete, not the shell: nothing goes to the Recycle Bin,
                // which is the one thing here a user could reasonably assume
                // otherwise.
                new TextBlock
                {
                    Text = "Deleted from disk, not moved to the Recycle Bin. This can't be undone.",
                    Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
                    FontSize = 13,
                    LineHeight = 19,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                }
            }
        };
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        // Background events (a clip save failing while ClypDat sits in the tray
        // during a game) land here with no window to own the dialog, and Show
        // would only throw. Their own toast has already told the user.
        if (!IsVisible)
        {
            AppLog.Info($"Message dialog skipped while hidden: {title}: {message}");
            return;
        }
        var dialog = CreateDialog(title, message, false);
        DialogCloseQuitPolicy.MarkMessageBox(dialog);
        try
        {
            await ShowModalDialogAsync<bool>(dialog);
        }
        catch (Exception error)
        {
            // ShowDialog throws "Cannot show window with non-visible owner"
            // if the owner isn't in a state Avalonia considers valid at this
            // exact moment (e.g. mid cold-boot transition) - same failure mode
            // ShowEditorHoverControls already guards against. Losing the
            // dialog is better than an unhandled/unobserved exception escaping
            // from here with a half-created native window behind it.
            AppLog.Error($"Failed to show message dialog: {title}", error);
        }
    }

    private async Task<string?> PromptRenameAsync(string currentTitle, string heading = "Rename clip", string watermark = "Clip title")
    {
        var (window, body) = CreateChromelessDialog(heading);

        var textBox = new TextBox
        {
            Text = currentTitle,
            PlaceholderText = watermark
        };

        var rename = new Button
        {
            Content = "Rename",
            Width = 100,
            Height = 34,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "primaryButton" }
        };
        var cancel = new Button { Content = "Cancel", Width = 100, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };

        rename.Click += (_, _) => window.Close(textBox.Text);
        cancel.Click += (_, _) => window.Close(null);
        textBox.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == Key.Enter) window.Close(textBox.Text);
            else if (keyArgs.Key == Key.Escape) window.Close(null);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, rename }
        };

        body.Children.Add(new TextBlock
        {
            Text = heading,
            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
            FontWeight = Avalonia.Media.FontWeight.Bold,
            FontSize = 18
        });
        body.Children.Add(textBox);
        body.Children.Add(buttons);

        window.Opened += (_, _) =>
        {
            textBox.Focus();
            textBox.SelectAll();
        };

        return await ShowModalDialogAsync<string?>(window);
    }

    // App-owned dialogs are displayed over a separate transparent window so
    // the whole owner (including native video surfaces) darkens consistently.
    // ShowDialog uses the backdrop as the owner, making the card modal without
    // allowing clicks to leak through the scrim.
    //
    // Everything after the cover is taken sits inside the try. Show throws
    // "Cannot show window with non-visible owner" while ClypDat is in the tray,
    // and when the backdrop's Show ran before the try, that throw skipped the
    // release and the editor hover bar never came back for the session.
    private async Task<T> ShowModalDialogAsync<T>(Window dialog)
    {
        var cover = CoverEditorSurface(dialog.Title is { Length: > 0 } title ? $"dialog '{title}'" : "dialog", dialog);
        ShareBackdropWindow? backdrop = null;
        try
        {
            backdrop = new ShareBackdropWindow(this);
            backdrop.Show(this);
            return await dialog.ShowDialog<T>(backdrop);
        }
        finally
        {
            backdrop?.Close();
            cover.Dispose();
        }
    }

    private async Task RunStartupDialogsAsync()
    {
        if (ViewModel is not null && !ViewModel.Settings.HasSeenOnboarding)
        {
            ViewModel.StartOnboarding();
            await ViewModel.OnboardingCompletion;
        }

        if (StartupPlaybackWarning is { } playbackWarning)
        {
            StartupPlaybackWarning = null;
            await ShowMessageAsync("Playback warning", playbackWarning);
        }

        await ShowAudioOnlyClipPromptAsync();
        await CheckForUpdatesAsync();
        await ShowStartupNoticesAsync();
    }

    private void StartStartupDialogsAfterUserActivation()
    {
        if (_startupDialogsStarted || !_startupInitialized) return;
        _startupDialogsStarted = true;
        _ = RunStartupDialogsAsync();
    }

    private async Task ShowAudioOnlyClipPromptAsync()
    {
        if (ViewModel is null || ViewModel.Settings.IgnoreAudioOnlyClipPrompt) return;

        // This task begins in the ViewModel constructor, before MainWindow
        // opens. Awaiting it avoids race where restore flag has not been set
        // yet and only first visible cache row gets inspected.
        await ViewModel.InitialLibraryLoadTask;
        if (ViewModel is null || ViewModel.Settings.IgnoreAudioOnlyClipPrompt) return;
        var clips = ViewModel.GetAudioOnlyClips();
        if (clips.Count == 0) return;

        var window = new Window
        {
            Width = 540,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Avalonia.Media.Brushes.Transparent,
            WindowDecorations = WindowDecorations.None,
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = -1,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent }
        };
        var card = new Border
        {
            Background = AppThemeService.Brush("Surface_111920", "#111920"),
            BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true
        };
        var layout = new DockPanel { LastChildFill = true };
        card.Child = layout;
        window.Opened += (_, _) => WindowTransparencyFallback.ApplyIfNeeded(window, card.Background, brush => card.Background = brush, "audio-only-clips");
        var header = new Grid { Height = 56, ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Background = AppThemeService.Brush("Surface_0C1319", "#0C1319") };
        var title = new TextBlock
        {
            Text = "AUDIO-ONLY CLIPS",
            Foreground = AppThemeService.Brush("Text_D8E4F2", "#D8E4F2"),
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetColumnSpan(title, 3);
        header.Children.Add(title);
        var close = new Button { Classes = { "dialogClose" }, Content = "✕", Width = 52, Height = 56, FontSize = 14, CornerRadius = new CornerRadius(0, 11, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        Grid.SetColumn(close, 2);
        header.Children.Add(close);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var body = new StackPanel { Margin = new Thickness(28, 24, 28, 28), Spacing = 18 };
        layout.Children.Add(body);
        window.Content = card;

        body.Children.Add(new TextBlock
        {
            Text = $"Found {clips.Count} audio-only MP4 {(clips.Count == 1 ? "clip" : "clips")}",
            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
            FontSize = 16,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock
        {
            Text = "These files have audio but no video, so they cannot have thumbnails or timeline previews. ClypDat will skip visual generation for them.",
            Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new Border
        {
            Background = AppThemeService.Brush("Surface_15222D", "#15222D"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12),
            Child = new TextBlock { Text = "Delete permanently removes source files. Don't ask again keeps files and suppresses this notice.", Foreground = AppThemeService.Brush("Text_93A6B8", "#93A6B8"), FontSize = 12, TextWrapping = TextWrapping.Wrap }
        });

        var delete = new Button { Content = "Delete", Width = 100, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Classes = { "deleteButton" } };
        var ignore = new Button { Content = "Don't ask again", Width = 140, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        var later = new Button { Content = "Remind me later", Width = 154, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        string? choice = null;
        delete.Click += (_, _) => { choice = "delete"; window.Close(); };
        ignore.Click += (_, _) => { choice = "ignore"; window.Close(); };
        later.Click += (_, _) => { choice = "later"; window.Close(); };
        close.Click += (_, _) => window.Close();
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { delete, ignore, later }
        });

        var backdrop = new ShareBackdropWindow(this);
        EventHandler dismiss = (_, _) => window.Close();
        backdrop.DismissRequested += dismiss;
        backdrop.Show(this);
        try
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler? closedHandler = null;
            closedHandler = (_, _) => closed.TrySetResult();
            window.Closed += closedHandler;
            try
            {
                window.Show(backdrop);
                await closed.Task;
            }
            finally
            {
                window.Closed -= closedHandler;
            }
        }
        finally
        {
            backdrop.DismissRequested -= dismiss;
            backdrop.Close();
        }
        if (ViewModel is null) return;
        if (choice == "ignore")
        {
            ViewModel.Settings.IgnoreAudioOnlyClipPrompt = true;
            ViewModel.SaveSettings();
            return;
        }
        if (choice != "delete") return;

        foreach (var clip in clips)
        {
            try
            {
                await ViewModel.DeleteClipAsync(clip);
            }
            catch (Exception error)
            {
                AppLog.Error($"Failed to delete audio-only clip: {clip.Path}", error);
            }
        }
    }

    internal void ShowWalkthroughButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.StartOnboarding();
    }

    private void OnboardingBackButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.OnboardingBack();
    }

    private void OnboardingNextButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.OnboardingNext();
    }

    private async void AvailableUpdateButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.IsNightlyChannel == true)
        {
            ShowNightlyDialog();
            return;
        }
        if (_availableUpdate is null || _updateDialogOpen) return;
        if (NoticeBoardService.IsBlocked("block-update-version", _availableUpdate.LatestVersion.ToString(3)))
        {
            SetAvailableUpdate(null);
            return;
        }
        await ShowUpdateDialogAsync(CreateUpdateDialog(_availableUpdate));
    }

    private void AddExcludedProcessOnboardingButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (this.FindControl<TextBox>("OnboardingExcludedProcessTextBox") is not { } textBox) return;
        ViewModel.AddExcludedProcess(textBox.Text ?? string.Empty);
        textBox.Text = string.Empty;
    }

    /// <summary>
    /// What the splash's own check found, handed over so the first startup check
    /// does not repeat it. Consumed once.
    /// </summary>
    public AppUpdateInfo? PendingStartupUpdate { get; set; }
    public string? StartupPlaybackWarning { get; set; }

    /// <summary>
    /// Exits for real so a downloaded installer can take over. The installer
    /// Wait-Process-es on this PID before it swaps any files, and since
    /// close-to-tray shipped, closing windows no longer ends the process - so
    /// this has to go out the same way the tray's Quit item does.
    /// </summary>
    public Task ExitForUpdateAsync() => QuitAsync("update");

    /// <summary>
    /// Covers the window's contents while the startup loader is in front of it.
    /// Raised before the window is ever shown; only the loader lifts it.
    /// </summary>
    public void RaiseStartupCurtain() => StartupCurtain.IsVisible = true;

    public async Task LiftStartupCurtainAsync()
    {
        try
        {
            for (var opacity = 1d; opacity > 0; opacity -= 0.1)
            {
                StartupCurtain.Opacity = opacity;
                await Task.Delay(TimeSpan.FromMilliseconds(16));
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Startup: curtain fade failed.", error);
        }
        finally
        {
            // Whatever happened to the fade, the window must not stay blank.
            StartupCurtain.IsVisible = false;
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        await RefreshUpdateAvailabilityAsync(UpdatePresentationPolicy.ForAutomaticCheck());
    }

    private async Task RefreshUpdateAvailabilityAsync(UpdateCheckPresentation presentation)
    {
        if (ViewModel is null || _updateDialogOpen) return;
        if (ViewModel.IsNightlyChannel)
        {
            await RefreshNightlyAsync(presentation);
            return;
        }
        AppUpdateInfo? update;
        if (PendingStartupUpdate is { } fromSplash)
        {
            PendingStartupUpdate = null;
            update = fromSplash;
        }
        else
        {
            try
            {
                update = await AppUpdateService.CheckAsync();
            }
            catch (Exception error)
            {
                AppLog.Error("Update check failed", error);
                if (presentation == UpdateCheckPresentation.Dialog)
                    await ShowMessageAsync("Update check failed", $"{error.Message}\n\nIf it keeps failing, status.clypdat.xyz shows whether ClypDat's servers are down.");
                return;
            }
        }

        if (update is null)
        {
            SetAvailableUpdate(null);
            if (presentation == UpdateCheckPresentation.Dialog && LocalBuildMode.Enabled)
            {
                // "Up to date" would be wrong: releases are simply not looked for.
                await ShowMessageAsync("Updates are off for this build", "This is a locally published development build, so ClypDat does not install releases over it. Publish it again to update it.");
                return;
            }
            if (presentation == UpdateCheckPresentation.Dialog)
            {
                var (whatsNew, fixes) = await AppUpdateService.GetCurrentVersionNotesAsync();
                await ShowUpdateDialogAsync(CreateUpToDateDialog(whatsNew, fixes));
            }
            return;
        }
        if (presentation == UpdateCheckPresentation.BadgeOnly &&
            string.Equals(ViewModel.Settings.IgnoredUpdateVersion, update.TagName, StringComparison.OrdinalIgnoreCase))
        {
            SetAvailableUpdate(null);
            return;
        }

        SetAvailableUpdate(update);
        if (presentation == UpdateCheckPresentation.Dialog)
            await ShowUpdateDialogAsync(CreateUpdateDialog(update));
    }

    private async Task RefreshNightlyAsync(UpdateCheckPresentation presentation, bool fromHeader = false)
    {
        if (ViewModel is null) return;
        try
        {
            if (NightlyBuild.ReadyCommit is not null) ViewModel.HasAvailableUpdate = true;
            var automatic = presentation == UpdateCheckPresentation.BadgeOnly;
            // The header button already shows what a check found, so only a
            // check from Settings opens the dialog.
            var showDialog = !automatic && !fromHeader;
            if (automatic && DateTime.UtcNow - _nightlyCheckedUtc < NightlyBuild.CheckEvery) return;
            _nightlyCheckedUtc = DateTime.UtcNow;
            var update = await NightlyBuild.CheckAsync();
            if (update is null)
            {
                if (!automatic)
                    await ShowMessageAsync("Nightly is up to date", "This is the newest Nightly. ClypDat looks again every 10 minutes.");
                return;
            }
            NightlyBuild.LastFound = update;
            if (string.Equals(update.Commit, NightlyBuild.ReadyCommit, StringComparison.OrdinalIgnoreCase))
            {
                ViewModel.HasAvailableUpdate = true;
                if (showDialog) ShowNightlyDialog();
                return;
            }
            if (NightlyBuild.IsRunning)
            {
                if (showDialog) ShowNightlyDialog();
                return;
            }
            if ((automatic || fromHeader) && ViewModel.NightlyAutoBuild)
            {
                NightlyBuild.Start(update.Commit);
                return;
            }
            ViewModel.HasAvailableUpdate = true;
            if (showDialog) ShowNightlyDialog();
        }
        finally
        {
            UpdateNightlyHeaderButton();
        }
    }

    private bool _nightlyHeaderChecking;

    private async Task CheckNightlyFromHeaderAsync()
    {
        if (_nightlyHeaderChecking) return;
        _nightlyHeaderChecking = true;
        UpdateNightlyHeaderButton();
        try { await RefreshNightlyAsync(UpdateCheckPresentation.Dialog, fromHeader: true); }
        catch (Exception error) { AppLog.Error("Nightly: header check failed", error); }
        finally
        {
            _nightlyHeaderChecking = false;
            UpdateNightlyHeaderButton();
        }
    }

    private void UpdateNightlyHeaderButton()
    {
        if (ViewModel is null) return;
        var running = NightlyBuild.IsRunning;
        var report = NightlyBuild.Last;
        NightlyHeaderButton.IsVisible = ViewModel.IsNightlyChannel || running;
        var state = running ? NightlyButtonState.Building
            : NightlyBuild.ReadyCommit is not null ? NightlyButtonState.Ready
            : _nightlyHeaderChecking ? NightlyButtonState.Checking
            : ViewModel.HasAvailableUpdate && NightlyBuild.LastFound is not null ? NightlyButtonState.Available
            : NightlyButtonState.Idle;
        NightlyHeaderButton.Update(state, report is { Running: true } ? NightlyDialog.Progress(report) : 0);
    }

    private void OnNightlyChanged(NightlyReport report)
    {
        UpdateNightlyHeaderButton();
        if (ViewModel is null || report.Running || !report.Finished || report.Error is not null) return;
        if (NightlyBuild.ReadyCommit is null) return;
        if (_nightlyInstallWhenDone)
        {
            _nightlyInstallWhenDone = false;
            _ = RestartIntoNightlyAsync();
            return;
        }
        ViewModel.HasAvailableUpdate = true;
        UpdateNightlyHeaderButton();
    }

    internal void ShowNightlyDialog()
    {
        if (_nightlyDialog is not null)
        {
            _nightlyDialog.Activate();
            return;
        }
        var mode = NightlyBuild.IsRunning || NightlyBuild.Last is { Error: not null } ? NightlyDialogMode.Progress
            : NightlyBuild.ReadyCommit is not null ? NightlyDialogMode.Ready
            : NightlyBuild.LastFound is not null ? NightlyDialogMode.Available
            : NightlyDialogMode.Progress;
        OpenNightlyDialog(mode);
    }

    private NightlyDialog OpenNightlyDialog(NightlyDialogMode mode)
    {
        var dialog = new NightlyDialog(mode, StartNightlyAsync, RestartIntoNightlyAsync);
        _nightlyDialog = dialog;
        dialog.Closed += (_, _) => _nightlyDialog = null;
        dialog.Show(this);
        return dialog;
    }

    internal async Task ChangeUpdateChannelAsync(bool nightly)
    {
        if (ViewModel is null) return;
        if (nightly)
        {
            _nightlyDialog?.Close();
            var dialog = new NightlyDialog(NightlyDialogMode.Intro, StartNightlyAsync, RestartIntoNightlyAsync);
            _nightlyDialog = dialog;
            dialog.Closed += (_, _) => _nightlyDialog = null;
            await dialog.ShowDialog(this);
            if (!dialog.StartedBuild) ViewModel.RefreshUpdateChannel();
            return;
        }

        NightlyBuild.Cancel();
        _nightlyInstallWhenDone = false;
        ViewModel.SetUpdateChannel(false);
        ViewModel.HasAvailableUpdate = false;
        UpdateNightlyHeaderButton();
        if (NightlyBuild.IsNightlyBuild) await RefreshUpdateAvailabilityAsync(UpdateCheckPresentation.Dialog);
    }

    private Task StartNightlyAsync()
    {
        if (ViewModel is null) return Task.CompletedTask;
        ViewModel.SetUpdateChannel(true);
        SetAvailableUpdate(null);
        _nightlyInstallWhenDone = !NightlyBuild.IsNightlyBuild;
        NightlyBuild.Start();
        UpdateNightlyHeaderButton();
        return Task.CompletedTask;
    }

    private async Task RestartIntoNightlyAsync()
    {
        try
        {
            if (NightlyBuild.InstallReady())
            {
                await ExitForUpdateAsync();
                return;
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Nightly: starting the install failed", error);
        }
        await ShowMessageAsync("Couldn't install Nightly", "The finished build or its install script is missing. Build it again from Settings › About.");
    }

    private void SetAvailableUpdate(AppUpdateInfo? update)
    {
        _availableUpdate = update;
        if (ViewModel is not null) ViewModel.HasAvailableUpdate = update is not null;
    }

    // Update windows are owned by a tinted, click-to-dismiss scrim. Showing the
    // card normally (rather than ShowDialog) keeps the scrim visible above the
    // owner while still preventing interaction with it.
    private async Task ShowUpdateDialogAsync(Window dialog)
    {
        if (_updateDialogOpen) return;

        _updateDialogOpen = true;
        var backdrop = new ShareBackdropWindow(this, allowOwnerMove: true);
        EventHandler dismiss = (_, _) => dialog.Close();
        EventHandler<PixelPointEventArgs> ownerPositionChanged = (_, _) => CenterUpdateDialogOverOwner(dialog);
        EventHandler<SizeChangedEventArgs> ownerSizeChanged = (_, _) => CenterUpdateDialogOverOwner(dialog);
        EventHandler<SizeChangedEventArgs> dialogSizeChanged = (_, _) => CenterUpdateDialogOverOwner(dialog);
        EventHandler dialogOpened = (_, _) => CenterUpdateDialogOverOwner(dialog);
        backdrop.DismissRequested += dismiss;
        PositionChanged += ownerPositionChanged;
        SizeChanged += ownerSizeChanged;
        dialog.SizeChanged += dialogSizeChanged;
        dialog.Opened += dialogOpened;
        try
        {
            backdrop.Show(this);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler? closedHandler = null;
            closedHandler = (_, _) => closed.TrySetResult();
            dialog.Closed += closedHandler;
            try
            {
                dialog.Show(backdrop);
                await closed.Task;
            }
            finally
            {
                dialog.Closed -= closedHandler;
            }
        }
        finally
        {
            dialog.Opened -= dialogOpened;
            dialog.SizeChanged -= dialogSizeChanged;
            SizeChanged -= ownerSizeChanged;
            PositionChanged -= ownerPositionChanged;
            backdrop.DismissRequested -= dismiss;
            backdrop.Close();
            _updateDialogOpen = false;
        }
    }

    // This dialog is intentionally shown normally over an owned scrim, rather
    // than with ShowDialog. Keep that pair centered as the real owner moves,
    // resizes, or lays out a different amount of release-note content.
    private void CenterUpdateDialogOverOwner(Window dialog)
    {
        try
        {
            var ownerHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (ownerHandle == IntPtr.Zero || !GetWindowRect(ownerHandle, out var ownerBounds)) return;

            var dialogHandle = dialog.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var scale = dialog.RenderScaling > 0 ? dialog.RenderScaling : 1;
            var width = dialog.Bounds.Width * scale;
            var height = dialog.Bounds.Height * scale;
            if (dialogHandle != IntPtr.Zero && GetWindowRect(dialogHandle, out var dialogBounds))
            {
                width = dialogBounds.Right - dialogBounds.Left;
                height = dialogBounds.Bottom - dialogBounds.Top;
            }
            if (width <= 0 || height <= 0) return;

            dialog.Position = new PixelPoint(
                ownerBounds.Left + (int)Math.Round(((ownerBounds.Right - ownerBounds.Left) - width) / 2),
                ownerBounds.Top + (int)Math.Round(((ownerBounds.Bottom - ownerBounds.Top) - height) / 2));

            // HWND_TOP keeps this owned card over ClypDat's other owned
            // windows. It stays in the normal band, unlike global Topmost.
            if (dialogHandle != IntPtr.Zero)
                SetWindowPos(dialogHandle, HwndTop, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }
        catch (Exception error)
        {
            AppLog.Error("Update dialog recenter failed (recovered)", error);
        }
    }

    private static Border CreateRoundedDialogShell(Control content) => new()
    {
        Background = AppThemeService.Brush("Surface_111920", "#111920"),
        BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
        BorderThickness = new Avalonia.Thickness(1),
        CornerRadius = new Avalonia.CornerRadius(12),
        ClipToBounds = true,
        Child = content
    };

    private Window CreateUpdateDialog(AppUpdateInfo update)
    {
        var window = new Window
        {
            Width = 760,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 720,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Avalonia.Media.Brushes.Transparent,
            WindowDecorations = WindowDecorations.None,
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = -1,
            TransparencyLevelHint = new[] { Avalonia.Controls.WindowTransparencyLevel.Transparent }
        };

        var titleBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Height = 48
        };
        var titleIcon = new Image { Source = AppThemeService.CurrentLogo(large: false), Width = 16, Height = 16, Margin = new Avalonia.Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        // 2px down: TextBlock's cap height sits visually higher than the icon's
        // optical center at this size, reading as misaligned despite both being
        // VerticalAlignment=Center.
        var titleText = new TextBlock { Text = "Update available", Foreground = AppThemeService.Brush("Text_B9C6D4", "#B9C6D4"), FontSize = 12, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Avalonia.Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Children = { titleIcon, titleText } };
        Grid.SetColumn(titleLeft, 0);
        CancellationTokenSource? downloadCts = null;
        // The corner close every popup shares (dialogClose, as in
        // CreateChromelessDialog) rather than the main window's red caption
        // button: it is a dialog, not a window chrome row. Sized to this
        // dialog's 48px title bar.
        var closeButton = new Button { Classes = { "dialogClose" }, Content = "✕", Width = 52, Height = 48, Margin = new Avalonia.Thickness(0), FontSize = 12, VerticalAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new Avalonia.CornerRadius(0, 11, 0, 0) };
        // downloadCts is null until Update Now starts one - X used to just
        // close the window while DownloadAndRestartAsync kept running
        // undisturbed in the background (nothing was ever cancelling it), so
        // closing out of the dialog mid-download still silently installed
        // the update anyway. Cancelling here unwinds the download loop
        // (DownloadAndRestartAsync already threads the token through every
        // read/write) before it launches the verified installer.
        closeButton.Click += (_, _) =>
        {
            downloadCts?.Cancel();
            window.Close();
        };
        // Closed, not Closing: Alt+F4 here is turned into an app quit and the
        // close is cancelled, which must not abort a download in progress.
        window.Closed += (_, _) => downloadCts?.Cancel();
        Grid.SetColumn(closeButton, 2);
        titleBar.Children.Add(titleLeft);
        titleBar.Children.Add(closeButton);
        var roundedTitleBar = new Border
        {
            Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
            CornerRadius = new Avalonia.CornerRadius(11, 11, 0, 0),
            Child = titleBar
        };

        var statusText = new TextBlock
        {
            Text = string.Empty,
            Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
            FontSize = 12,
            IsVisible = false
        };
        var etaText = new TextBlock
        {
            Text = string.Empty,
            Foreground = AppThemeService.Brush("Text_5C6D7E", "#5C6D7E"),
            FontSize = 12,
            IsVisible = false
        };
        var progressBar = new ProgressBar { IsVisible = false, Minimum = 0, Maximum = 100, CornerRadius = new Avalonia.CornerRadius(3), Height = 6 };

        var updateButton = new Button { Name = "UpdateNowButton", Content = "Update Now", Width = 120, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Classes = { "primaryButton" } };
        var laterButton = new Button { Content = "Remind Me Later", Width = 140, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        var ignoreButton = new Button { Content = "Skip This Version", HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };

        laterButton.Click += (_, _) => window.Close();
        ignoreButton.Click += (_, _) =>
        {
            if (ViewModel is not null)
            {
                ViewModel.Settings.IgnoredUpdateVersion = update.TagName;
                ViewModel.SaveSettings();
            }
            SetAvailableUpdate(null);
            window.Close();
        };
        updateButton.Click += async (_, _) =>
        {
            updateButton.IsEnabled = false;
            laterButton.IsEnabled = false;
            ignoreButton.IsEnabled = false;
            statusText.IsVisible = true;
            progressBar.IsVisible = true;
            downloadCts = new CancellationTokenSource();
            var downloadClock = Stopwatch.StartNew();
            // Same elapsed/fraction extrapolation ExportCurrentClipAsync's own
            // progress handler uses - below a few percent one early sample
            // would wildly overshoot, so hold off showing anything yet.
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                statusText.Text = value.Status;
                progressBar.IsIndeterminate = value.Percentage is null;
                var speed = FormatDownloadSpeed(value.BytesPerSecond);
                if (value.Percentage is not null)
                {
                    progressBar.Value = value.Percentage.Value * 100;
                    if (value.Percentage.Value > 0.03)
                    {
                        var remaining = TimeSpan.FromMilliseconds(downloadClock.ElapsedMilliseconds * (1 - value.Percentage.Value) / value.Percentage.Value);
                        etaText.Text = speed.Length > 0
                            ? $"Estimated: {FormatEta(remaining)} · {speed}"
                            : $"Estimated: {FormatEta(remaining)}";
                        etaText.IsVisible = true;
                    }
                    else if (speed.Length > 0)
                    {
                        etaText.Text = speed;
                        etaText.IsVisible = true;
                    }
                    else
                    {
                        etaText.IsVisible = false;
                    }
                }
                else
                {
                    etaText.IsVisible = false;
                }
            });

            try
            {
                await AppUpdateService.DownloadAndRestartAsync(update, progress, downloadCts.Token);
                window.Close();
                // The update helper Wait-Process-es for THIS process to exit
                // before swapping files and relaunching - and since close-to-
                // tray shipped, closing windows no longer exits the process,
                // so the helper waited forever and the app never restarted.
                // Exit for real, exactly like the tray's own Quit item.
                await ExitForUpdateAsync();
            }
            catch (OperationCanceledException)
            {
                // User hit X mid-download (see closeButton.Click) - the window
                // is already closing, nothing left to clean up or report.
            }
            catch (Exception error)
            {
                AppLog.Error("Update install failed", error);
                await ShowMessageAsync("Update failed", $"ClypDat could not install the update.\n\n{error.Message}");
                updateButton.IsEnabled = true;
                laterButton.IsEnabled = true;
                ignoreButton.IsEnabled = true;
                statusText.IsVisible = false;
                progressBar.IsVisible = false;
                etaText.IsVisible = false;
            }
        };

        var notesGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
        var whatsNewColumn = BuildNotesColumn("What's New", update.WhatsNew, "#13C8B5");
        var fixesColumn = BuildNotesColumn("Fixes", update.Fixes, "#E0A94A");
        Grid.SetColumn(whatsNewColumn, 0);
        Grid.SetColumn(fixesColumn, 2);
        notesGrid.Children.Add(whatsNewColumn);
        notesGrid.Children.Add(fixesColumn);

        var hero = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 20, 22, 16),
            Spacing = 6,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{FormatVersion(update.CurrentVersion)}  →  {FormatVersion(update.LatestVersion)}",
                            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                            FontWeight = Avalonia.Media.FontWeight.Bold,
                            FontSize = 20
                        },
                        new Border
                        {
                            Background = AppThemeService.Brush("Semantic_1C3A36", "#1C3A36"),
                            CornerRadius = new Avalonia.CornerRadius(5),
                            Padding = new Avalonia.Thickness(7, 2),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock
                            {
                                Text = "AVAILABLE",
                                Foreground = AppThemeService.Brush("Semantic_13C8B5", "#13C8B5"),
                                FontSize = 10,
                                FontWeight = Avalonia.Media.FontWeight.Bold
                            }
                        }
                    }
                },
                new TextBlock
                {
                    Text = "Ready to download. Your clips and settings stay in place.",
                    Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
                    FontSize = 13
                }
            }
        };

        var body = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 0, 22, 16),
            Children = { notesGrid }
        };

        // Status/progress/buttons live in a fixed footer, never inside the
        // scrollable notes columns - previously a long release-notes list
        // pushed Update Now/Later/Skip below the fold entirely.
        var footer = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 0, 22, 20),
            Spacing = 10,
            Children =
            {
                statusText,
                etaText,
                progressBar,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { ignoreButton, laterButton, updateButton }
                }
            }
        };

        var content = new DockPanel
        {
            Children =
            {
                roundedTitleBar,
                footer,
                hero,
                body
            }
        };
        DockPanel.SetDock(roundedTitleBar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(hero, Dock.Top);
        var shell = CreateRoundedDialogShell(content);
        window.Content = shell;
        window.Opened += (_, _) => WindowTransparencyFallback.ApplyIfNeeded(window, shell.Background, brush => shell.Background = brush, "rounded-dialog");

        return window;
    }

    private static string FormatVersion(Version version) => $"{version.Major}.{version.Minor}.{version.Build}";

    // Shared by CreateUpdateDialog and CreateUpToDateDialog: one scrollable
    // column ("What's New" / "Fixes"), each independently scrollable (not one
    // shared scroll over everything - a long What's New list used to push
    // Fixes, and the buttons, off screen together). Accent color distinguishes
    // the two at a glance; an empty list still renders the column with a quiet
    // placeholder instead of collapsing it, so the two-box layout stays a
    // two-box layout even on a release that only touched one side.
    private const int NotesColumnAreaHeight = 320;
    private static Border BuildNotesColumn(string title, IReadOnlyList<string> notes, string accentHex)
    {
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Avalonia.Thickness(14, 12, 14, 8),
            Children =
            {
                new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new Avalonia.CornerRadius(4),
                    Background = Avalonia.Media.Brush.Parse(accentHex),
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = title,
                    Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                    FontWeight = Avalonia.Media.FontWeight.Bold,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = notes.Count.ToString(),
                    Foreground = AppThemeService.Brush("Text_5C6D7E", "#5C6D7E"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsVisible = notes.Count > 0
                }
            }
        };

        var list = new StackPanel { Spacing = 9, Margin = new Avalonia.Thickness(14, 0, 12, 14) };
        if (notes.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "Nothing here this update.",
                Foreground = AppThemeService.Brush("Text_5C6D7E", "#5C6D7E"),
                FontSize = 12,
                FontStyle = Avalonia.Media.FontStyle.Italic
            });
        }
        foreach (var note in notes)
        {
            list.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new Border
                    {
                        Width = 4,
                        Height = 4,
                        CornerRadius = new Avalonia.CornerRadius(2),
                        Background = Avalonia.Media.Brush.Parse(accentHex),
                        Margin = new Avalonia.Thickness(0, 7, 0, 0),
                        VerticalAlignment = VerticalAlignment.Top
                    },
                    BuildReleaseNoteText(note)
                }
            });
        }

        DockPanel.SetDock(header, Dock.Top);
        return new Border
        {
            Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
            BorderBrush = AppThemeService.Brush("Surface_1E2A34", "#1E2A34"),
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(8),
            Child = new DockPanel
            {
                Children =
                {
                    header,
                    new ScrollViewer { Content = list, MaxHeight = NotesColumnAreaHeight }
                }
            }
        };
    }

    private static TextBlock BuildReleaseNoteText(string note)
    {
        var textBlock = new TextBlock
        {
            Foreground = AppThemeService.Brush("Text_C4D2E0", "#C4D2E0"),
            FontSize = 13,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            // A horizontal StackPanel measures children with unbounded width,
            // so TextWrapping needs an explicit width. The fixed window leaves
            // 260px after column, margin, bullet, spacing and scrollbar space.
            Width = 260
        };
        ReleaseNotesMarkdownRenderer.Apply(textBlock, note);
        return textBlock;
    }

    // "You're up to date" dialog - shares CreateUpdateDialog's chrome/notes-
    // column styling instead of the plain generic ShowMessageAsync box, and
    // shows what the currently installed version actually shipped (via
    // AppUpdateService.GetCurrentVersionNotesAsync) instead of just a bare
    // version number.
    private Window CreateUpToDateDialog(IReadOnlyList<string> whatsNew, IReadOnlyList<string> fixes, bool changelog = false)
    {
        var window = new Window
        {
            Width = 760,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 720,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Avalonia.Media.Brushes.Transparent,
            WindowDecorations = WindowDecorations.None,
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = -1,
            TransparencyLevelHint = new[] { Avalonia.Controls.WindowTransparencyLevel.Transparent }
        };

        var titleBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Height = 48
        };
        var titleIcon = new Image { Source = AppThemeService.CurrentLogo(large: false), Width = 16, Height = 16, Margin = new Avalonia.Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock { Text = changelog ? "Changelog" : "You're up to date", Foreground = AppThemeService.Brush("Text_B9C6D4", "#B9C6D4"), FontSize = 12, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Avalonia.Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Children = { titleIcon, titleText } };
        Grid.SetColumn(titleLeft, 0);
        var closeButton = new Button { Classes = { "dialogClose" }, Content = "✕", Width = 52, Height = 48, Margin = new Avalonia.Thickness(0), FontSize = 12, VerticalAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new Avalonia.CornerRadius(0, 11, 0, 0) };
        closeButton.Click += (_, _) => window.Close();
        Grid.SetColumn(closeButton, 2);
        titleBar.Children.Add(titleLeft);
        titleBar.Children.Add(closeButton);
        var roundedTitleBar = new Border
        {
            Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
            CornerRadius = new Avalonia.CornerRadius(11, 11, 0, 0),
            Child = titleBar
        };

        var notesGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
        var whatsNewColumn = BuildNotesColumn("What's New", whatsNew, "#13C8B5");
        var fixesColumn = BuildNotesColumn("Fixes", fixes, "#E0A94A");
        Grid.SetColumn(whatsNewColumn, 0);
        Grid.SetColumn(fixesColumn, 2);
        notesGrid.Children.Add(whatsNewColumn);
        notesGrid.Children.Add(fixesColumn);
        if (changelog && whatsNew.Count == 0 && fixes.Count == 0)
        {
            notesGrid.Children.Clear();
            notesGrid.ColumnDefinitions = new ColumnDefinitions("*");
            var releases = new Button { Content = "Open GitHub releases", HorizontalAlignment = HorizontalAlignment.Left };
            releases.Click += (_, _) => OpenSupportUrl("https://github.com/ClypLabs/ClypDat/releases");
            notesGrid.Children.Add(new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 12),
                Children =
                {
                    new TextBlock { Text = "Release notes unavailable", Foreground = AppThemeService.Brush("TextStrongBrush", "#EDF4FB") },
                    releases
                }
            });
        }


        var hero = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 20, 22, 16),
            Spacing = 6,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"ClypDat {FormatVersion(AppUpdateService.CurrentVersion)}",
                            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
                            FontWeight = Avalonia.Media.FontWeight.Bold,
                            FontSize = 20
                        },
                        new Border
                        {
                            IsVisible = !changelog,
                            Background = AppThemeService.Brush("Surface_1C3345", "#1C3345"),
                            CornerRadius = new Avalonia.CornerRadius(5),
                            Padding = new Avalonia.Thickness(7, 2),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock
                            {
                                Text = "LATEST",
                                Foreground = AppThemeService.Brush("Semantic_5AA9E0", "#5AA9E0"),
                                FontSize = 10,
                                FontWeight = Avalonia.Media.FontWeight.Bold
                            }
                        }
                    }
                },
                new TextBlock
                {
                    Text = changelog ? "Release notes for your installed version." : "You're running the latest version. Here's what it brought:",
                    Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
                    FontSize = 13
                }
            }
        };

        var body = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 0, 22, 16),
            Children = { notesGrid }
        };

        var footer = new StackPanel
        {
            Margin = new Avalonia.Thickness(22, 0, 22, 20),
            Children =
            {
                new Button
                {
                    Content = "Got it",
                    Width = 120,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Classes = { "primaryButton" }
                }
            }
        };
        ((Button)footer.Children[0]).Click += (_, _) => window.Close();

        var content = new DockPanel
        {
            Children =
            {
                roundedTitleBar,
                footer,
                hero,
                body
            }
        };
        DockPanel.SetDock(roundedTitleBar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(hero, Dock.Top);
        var shell = CreateRoundedDialogShell(content);
        window.Content = shell;
        window.Opened += (_, _) => WindowTransparencyFallback.ApplyIfNeeded(window, shell.Background, brush => shell.Background = brush, "rounded-dialog");

        return window;
    }

    private void QueueEditorPlayback(System.Diagnostics.Stopwatch? requestedOpenClock = null)
    {
        var openClock = requestedOpenClock ?? System.Diagnostics.Stopwatch.StartNew();
        if (ViewModel is { } model && SpotifyProcessingPaths.IsProcessing(model.SelectedVideoPath)) return;
        _playbackStartCts?.Cancel();
        _playbackStartCts?.Dispose();
        var cts = new CancellationTokenSource();
        _playbackStartCts = cts;

        // UpdateTimelineChrome only otherwise runs from a resize handler or from
        // deep inside StartEditorPlaybackAsync (after the video's first decoded
        // frame, plus its own 200ms settle delay) - opening a new clip already
        // sets fresh Duration/TrimStart/TrimEnd/CurrentTime on the ViewModel
        // synchronously (see OpenMedia), but without this the trim handles/
        // seeker stayed at the PREVIOUS clip's pixel positions on screen until
        // one of those later triggers finally caught up, which read as a
        // stuck/laggy timeline. Snap it to the new clip's values immediately.
        UpdateTimelineChrome();

        // Background priority deliberately deprioritized the actual video decode
        // start until after the editor panel had already finished rendering -
        // meant to keep the open transition feeling snappy, but it meant nothing
        // even started loading the clip until the (now-empty) editor was already
        // on screen. Default runs it as soon as pending input/layout work is
        // done instead of waiting for a full render pass, so decode starts
        // essentially in parallel with the panel appearing instead of after it.
        //
        // The file work is kicked off HERE, before that hop, rather than inside
        // it. LoadVideoAsync is a Task.Run, so starting it costs this thread
        // nothing - but it used to sit behind the whole dispatcher queue, which
        // meant libvlc did not begin opening the file until the editor panel's
        // layout had already been serviced. Now the two overlap.
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        _editorLoadError = null;
        // OpenMedia raises the loading flag, but one still up from an earlier
        // open (the editor closed mid-load, say) raises no change, so this
        // open's spinner delay is started over here.
        RestartEditorLoadingIndicator();
        SyncEditorLoadingOverlay();
        // Before anything else, and on every entry point: the audio chunk wait
        // used to begin only once the video had loaded.
        PrefetchEditorOpeningAudio(ViewModel);
        _ = WatchEditorOpenAsync(ViewModel, ViewModel.SelectedVideoPath, openClock, cts.Token);
        var claimedWarmup = _claimedEditorHoverWarmup;
        _claimedEditorHoverWarmup = null;
        if (claimedWarmup is not null)
        {
            _adoptingEditorHoverWarmup = claimedWarmup;
            QueueClaimedEditorHoverWarmup(claimedWarmup, cts, openClock);
            return;
        }
        QueueColdEditorPlayback(cts, openClock);
    }

    // An open with nothing warmed to adopt - and the fallback, on the same
    // start token, when a claimed hover warm-up falls through underneath it.
    private void QueueColdEditorPlayback(CancellationTokenSource cts, System.Diagnostics.Stopwatch openClock)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath) || cts.IsCancellationRequested) return;
        StopEditorPlayback(cancelQueuedStart: false, stopMode: PlaybackStopMode.Skip);

        // After that stop, not before: it releases any scope a previous open left
        // behind, and this open needs its own. Dispose is idempotent, so the explicit
        // dispose here is harmless if the stop already did it.
        _editorForegroundScope?.Dispose();
        _editorForegroundScope = EditorForegroundWork.Begin();
        // Captured rather than read back from the field, which a newer open may replace.
        var foregroundScope = _editorForegroundScope;
        _ = ReleaseEditorForegroundScopeAfterAsync(foregroundScope, TimeSpan.FromSeconds(12));
        // Reused across editor opens instead of constructing a fresh
        // PlaybackSession every time - PlaybackSession's constructor spins up a
        // whole new LibVLC engine + MediaPlayer, which was the bulk of the
        // "video stays black for a moment" delay on every single clip open.
        // LoadVideoAsync() already fully tears down and replaces the previous
        // Media internally, so the same instance is safe to reuse.
        // Constructed OFF the UI thread. PlaybackSession's constructor runs
        // Core.Initialize() and new LibVLC(), which loads libvlc and scans its
        // whole plugin directory - cold, that is seconds of blocking work, and
        // it used to run right here on the UI thread. PlaybackSession.WarmUp()
        // normally pre-pays it, but that is deliberately deferred 45s past
        // launch to stay out of the way of logon IO, so any clip opened inside
        // that window paid the full cost with the app frozen: measured at 10.9s
        // of an unresponsive UI between the click and the editor appearing,
        // caught by RuntimeHealthWatchdog as
        //   "UI thread stalled: no response for 5s" ... "recovered after 10.9s".
        // Off-thread, a cold open still waits on libvlc, but the window keeps
        // painting and the editor shows its loading state instead of hanging.
        var sessionTask = GetEditorPlaybackSessionAfterPendingStopAsync(cts.Token, openClock);
        // Read off the view model here, not inside the continuation - by the
        // time that runs the selection may already have moved on.
        var videoPath = ViewModel.SelectedVideoPath;
        var videoCodec = ViewModel.SelectedVideoCodec;
        // Whether a buffer is armed decides how much of the machine the
        // decoder may take - see PlaybackSession.ResolveDecodeThreads.
        var replayArmed = ViewModel.IsReplayRecording;
        var videoLoad = sessionTask.ContinueWith(
            task =>
            {
                AppLog.Debug($"Editor open trace: video load picked up at {openClock.ElapsedMilliseconds}ms.");
                return task.Result.LoadVideoAsync(videoPath, videoCodec, replayArmed, cts.Token);
            },
            cts.Token,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default).Unwrap();

        Dispatcher.UIThread.Post(
            async () =>
            {
                if (cts.IsCancellationRequested) return;
                PlaybackSession session;
                try
                {
                    session = await sessionTask;
                }
                catch (Exception error)
                {
                    AppLog.Error("Editor playback engine failed to start", error);
                    if (!cts.IsCancellationRequested) ShowEditorLoadError("The video player couldn't start.", error.Message);
                    return;
                }

                if (cts.IsCancellationRequested) return;
                await StartEditorPlaybackAsync(session, videoLoad, videoCodec, cts.Token, openClock, foregroundScope);
                if (!cts.IsCancellationRequested && _spotifyPlaybackRestore is { } restore &&
                    string.Equals(restore.Path, ViewModel?.SelectedVideoPath, StringComparison.OrdinalIgnoreCase))
                {
                    _spotifyPlaybackRestore = null;
                    await ApplyTimelineSeekAsync(restore.Position, restore.Resume);
                }
            },
            DispatcherPriority.Default);
    }

    private void QueueClaimedEditorHoverWarmup(EditorHoverWarmup warmup, CancellationTokenSource cts, System.Diagnostics.Stopwatch openClock)
    {
        if (ViewModel is null) return;
        _editorForegroundScope?.Dispose();
        _editorForegroundScope = EditorForegroundWork.Begin();
        var foregroundScope = _editorForegroundScope;
        _ = ReleaseEditorForegroundScopeAfterAsync(foregroundScope, TimeSpan.FromSeconds(12));

        Dispatcher.UIThread.Post(
            async () =>
            {
                if (cts.IsCancellationRequested) return;
                var openCold = false;
                var adoptionClock = Stopwatch.StartNew();
                string? adoptionFailure = warmup.Failed ? "warm-up-failed" : null;
                try
                {
                    var session = await warmup.SessionReady.Task.WaitAsync(RemainingEditorOpenTime(openClock), cts.Token);
                    if (cts.IsCancellationRequested) return;
                    using var adoptionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, warmup.Cancellation.Token);
                    var canAdopt = !warmup.Failed && await warmup.Readiness.CanAdoptAsync(warmup.VideoLoaded.Task,
                        () => warmup.PlayerAttached && !warmup.Cancellation.IsCancellationRequested,
                        () => session.VideoPlayer.VoutCount > 0 && session.Composition?.HasPresentedPicture == true,
                        adoptionCancellation.Token, Min(EditorHoverAdoptionTimeout, RemainingEditorOpenTime(openClock)),
                        reason => adoptionFailure = reason);
                    AppLog.Debug($"[DEBUG-editor-open-latency] warm-up adoption: {Path.GetFileName(warmup.Path)} result={canAdopt}, clickWaitMs={openClock.ElapsedMilliseconds}, readinessWaitMs={adoptionClock.ElapsedMilliseconds}, warmupMs={warmup.Clock.ElapsedMilliseconds}, reason={adoptionFailure ?? "ready"}.");
                    if (canAdopt)
                    {
                        await StartEditorPlaybackAsync(session, warmup.VideoLoaded.Task, warmup.Codec, cts.Token, openClock, foregroundScope, warmup);
                    }
                    else if (!cts.IsCancellationRequested)
                    {
                        AppLog.Info($"Editor hover warm-up had no presented frame; opening cold: {Path.GetFileName(warmup.Path)}.");
                        openCold = true;
                    }
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                {
                    // The warm-up was torn down under the click - its hover
                    // ended in the same instant, or a stop overtook it - but the
                    // open itself still stands. Nothing else would lift the poster.
                    adoptionFailure = "warm-up-cancelled";
                    AppLog.Info($"Editor hover warm-up cancelled before adoption; opening cold: {Path.GetFileName(warmup.Path)}.");
                    openCold = true;
                }
                catch (OperationCanceledException)
                {
                }
                catch (TimeoutException)
                {
                    adoptionFailure = "session-ready-timeout";
                    openCold = !cts.IsCancellationRequested;
                }
                catch (Exception error)
                {
                    adoptionFailure = "adoption-error";
                    AppLog.Error("Editor hover warm-up could not be adopted; opening cold", error);
                    openCold = !cts.IsCancellationRequested;
                }
                finally
                {
                    if (openCold) CancelEditorHoverWarmup(warmup);
                    if (ReferenceEquals(_adoptingEditorHoverWarmup, warmup)) _adoptingEditorHoverWarmup = null;
                }
                if (openCold)
                {
                    var stopClock = Stopwatch.StartNew();
                    await AwaitEditorHoverStopAsync();
                    var stopWaitMs = stopClock.ElapsedMilliseconds;
                    var frameClock = Stopwatch.StartNew();
                    if (warmup.FramePreparation is { } framePreparation) await framePreparation;
                    AppLog.Debug($"[DEBUG-editor-open-latency] warm-up cold fallback: {Path.GetFileName(warmup.Path)} reason={adoptionFailure ?? "unknown"}, clickWaitMs={openClock.ElapsedMilliseconds}, stopWaitMs={stopWaitMs}, frameWaitMs={frameClock.ElapsedMilliseconds}, warmupMs={warmup.Clock.ElapsedMilliseconds}.");
                    if (!cts.IsCancellationRequested) QueueColdEditorPlayback(cts, openClock);
                }
            },
            DispatcherPriority.Default);
    }

    // An attaching warm-up is worth waiting for (logged adoptions: p95 ~0.4s,
    // slowest 2s), but a stuck one must not hold the click for the whole open
    // budget and leave the cold fallback with no time of its own.
    private static readonly TimeSpan EditorHoverAdoptionTimeout = TimeSpan.FromSeconds(2.5);

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static TimeSpan RemainingEditorOpenTime(System.Diagnostics.Stopwatch clock)
    {
        var remaining = EditorOpenStallTimeout - clock.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private async Task StartEditorPlaybackAsync(
        PlaybackSession playback,
        Task videoLoad,
        string videoCodec,
        CancellationToken cancellationToken,
        System.Diagnostics.Stopwatch openClock,
        IDisposable? foregroundScope = null,
        EditorHoverWarmup? hoverWarmup = null)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(ViewModel.SelectedVideoPath)) return;
        if (cancellationToken.IsCancellationRequested) return;
        var openingViewModel = ViewModel;
        var openingPath = openingViewModel.SelectedVideoPath;
        var openingPosition = openingViewModel.CurrentTime;
        var openingVolume = openingViewModel.EffectiveMasterVolumePercent;
        var audioTracks = openingViewModel.TimelineTracks
            .Where(track => track.IsAudio)
            .Select(track => new AudioPreviewTrack(track.StreamIndex, track.EffectiveVolumePercent))
            .ToArray();

        using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var observationToken = observation.Token;
        try
        {
            await videoLoad.WaitAsync(cancellationToken);
            AppLog.Debug($"Editor open trace: video load done at {openClock.ElapsedMilliseconds}ms.");
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(ViewModel, openingViewModel) || !string.Equals(ViewModel.SelectedVideoPath, openingPath, StringComparison.OrdinalIgnoreCase)) return;
            if (hoverWarmup?.Failed == true && _playbackStartCts is { } retry && retry.Token == cancellationToken)
            {
                CancelEditorHoverWarmup(hoverWarmup);
                _adoptingEditorHoverWarmup = null;
                QueueColdEditorPlayback(retry, openClock);
                return;
            }
            playback.SetMasterVolume(openingVolume);
            _playback = playback;
            var openingComposition = playback.Composition;
            playback.PublishSceneAsync = async (position, current, token) =>
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                        !current() || _playback != playback || playback.Composition != openingComposition) return false;
                    return UpdateNativeComposition(openingViewModel, position);
                });
            playback.NextRenderAsync = async token =>
            {
                var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => RequestAnimationFrame(_ => rendered.TrySetResult()));
                await rendered.Task.WaitAsync(token).ConfigureAwait(false);
            };
                AppLog.Info($"Editor open: {ViewModel.SelectedVideoPath}");
            if (hoverWarmup?.PlayerAttached != true)
            {
                EditorVideoView.MediaPlayer = playback.VideoPlayer;
                EditorVideoView.WatchMediaPlayer(playback.VideoPlayer);
            }
            if (cancellationToken.IsCancellationRequested) return;

            ViewModel.IsEditorVideoLoading = true;
            // Reveal only a complete scene presented by this output generation.
            var videoReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstFrameClock = System.Diagnostics.Stopwatch.StartNew();
            // First presentation no longer lifts the poster: the start sequence
            // reveals the view just before the video plays (see
            // EditorSeekCoordinator.StartAsync), so the clip goes from poster
            // straight to moving video with its audio behind it. This only
            // feeds the stall watchdog now.
            void ConfirmVideoReady(string source)
            {
                if (!videoReady.TrySetResult()) return;
                AppLog.Debug($"Editor {source} ready at {openClock.ElapsedMilliseconds}ms.");
            }
            var firstPictureBudget = playback.IsNetworkSource ? RemainingEditorOpenTime(openClock)
                : TimeSpan.FromSeconds(Math.Min(5, RemainingEditorOpenTime(openClock).TotalSeconds));
            var cropMaskReapplied = 0;
            void OnVout(object? _, MediaPlayerVoutEventArgs args)
            {
                if (args.Count == 0 || Interlocked.Exchange(ref cropMaskReapplied, 1) != 0) return;
                playback.VideoPlayer.Vout -= OnVout;
                // Vout comes up before the first presentation. Restart the
                // logo filter in that interval so a saved crop guide belongs
                // to the first visible frame, not the one after it.
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cancellationToken.IsCancellationRequested) playback.ReapplyCropMaskImage();
                });
            }
            playback.VideoPlayer.Vout += OnVout;
            using var eventCleanup = cancellationToken.Register(() => playback.VideoPlayer.Vout -= OnVout);
            async Task ObserveFirstPresentationAsync()
            {
                try
                {
                    if (await PresentationWaiter.WaitAsync(
                        () => openingComposition?.HasPresentedPicture == true,
                        () => ReferenceEquals(playback.Composition, openingComposition), observationToken,
                        firstPictureBudget))
                    {
                        AppLog.Debug($"Editor first presentation: prepareMs={firstFrameClock.ElapsedMilliseconds}, clickMs={openClock.ElapsedMilliseconds}.");
                        ConfirmVideoReady("native presentation");
                    }
                }
                catch (OperationCanceledException) { }
                finally { playback.VideoPlayer.Vout -= OnVout; }
            }
            _ = ObserveFirstPresentationAsync();
            _ = RevealEditorVideoIfStalledAsync(videoReady.Task, playback, openingComposition, openingViewModel, openingPath, observationToken, firstPictureBudget);

            // A claimed hover player already rendered a frame through this
            // exact HWND, then paused. Reveal it immediately; PlayFrom below
            // resumes from the same nearby position without a new vout start.
            var resumeWarmFrame = hoverWarmup?.FirstFrameReady == true && playback.VideoPlayer.VoutCount > 0 &&
                ReferenceEquals(playback.Composition, openingComposition) && openingComposition?.HasPresentedPicture == true;
            if (resumeWarmFrame)
            {
                // The paused warm frame can be a few milliseconds beyond the
                // trim boundary. Resuming there avoids turning the handoff
                // into a fresh keyframe seek just to rewind that tiny amount.
                ViewModel.CurrentTime = playback.Position;
                // Start the saved crop-guide render before the reveal. It
                // races first presentation rather than visibly trailing an
                // otherwise instant warm handoff.
                ApplyEditorEffectPreview();
                ConfirmVideoReady("hover frame");
            }
            // Start generating the restored guide alongside first-frame decode,
            // rather than after coordinated transport commits.
            if (!resumeWarmFrame) ApplyEditorEffectPreview();
            var startPosition = resumeWarmFrame ? playback.Position : openingPosition;
            var audioSetup = LoadEditorAudioAsync(playback, openingPath, videoCodec, audioTracks, cancellationToken, foregroundScope, startPosition);
            RequestAnimationFrame(_ =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                UpdateTimelineChrome();
                AppLog.Debug($"Editor layout/timeline ready: clickMs={openClock.ElapsedMilliseconds}.");
            });
            var startup = await playback.StartCoordinatedAsync(startPosition, cancellationToken, audioSetup, resumeWarmFrame,
                token => RevealOpeningVideoAsync(playback, openingComposition, openingViewModel, openingPath, openClock, cancellationToken, token),
                RemainingEditorOpenTime(openClock));
            AppLog.Debug($"Editor synchronized audio/video ready: clickMs={openClock.ElapsedMilliseconds}, outcome={startup.Outcome}.");
            // A newer open owns the poster from here.
            if (!IsCurrentEditorOpen(playback, openingComposition, openingViewModel, openingPath, cancellationToken)) return;
            switch (startup.Outcome)
            {
                case EditorPlaybackStartOutcome.Superseded:
                    // A seek or a pause took the transport over from this
                    // start. It owns playback now; only the poster is left.
                    if (openingComposition?.HasPresentedPicture == true) openingViewModel.IsEditorVideoLoading = false;
                    else ShowEditorLoadError("Playback was interrupted before this clip loaded.");
                    return;
                case EditorPlaybackStartOutcome.Failed:
                    if (hoverWarmup is not null && _playbackStartCts is { } startupRetry && startupRetry.Token == cancellationToken &&
                        RemainingEditorOpenTime(openClock) > TimeSpan.Zero)
                    {
                        AppLog.Info($"Editor hover adoption failed ({startup.Failure}); reloading once: {Path.GetFileName(openingPath)}.");
                        CancelEditorHoverWarmup(hoverWarmup);
                        _adoptingEditorHoverWarmup = null;
                        QueueColdEditorPlayback(startupRetry, openClock);
                        return;
                    }
                    var networkTimeout = playback.IsNetworkSource && startup.Failure is
                        EditorPlaybackStartFailure.DeadlineExceeded or EditorPlaybackStartFailure.PauseTimeout;
                    ShowEditorLoadError(networkTimeout ? "This network clip took too long to load." : "This clip couldn't be played.",
                        networkTimeout ? "Check the network drive connection, then try again." : "Try again. If the clip still won't open, send a diagnostics report.");
                    return;
                case EditorPlaybackStartOutcome.RevealedPaused:
                    // On screen, but the video never started moving: leave it
                    // paused on its first frame rather than claim it plays.
                    UpdateNativeComposition(openingViewModel, startup.Landed);
                    ViewModel.CurrentTime = startup.Landed;
                    ViewModel.IsPlaying = false;
                    UpdateTimelineChrome();
                    return;
            }
            // StartCoordinatedAsync ends its seek generation. Submit the
            // selected clip's scene immediately afterwards, before any screen
            // placement or visibility gate can park its overlay window.
            UpdateNativeComposition(openingViewModel, startup.Anchor);
            ViewModel.CurrentTime = startup.Anchor;
            StartPlayheadClock(startup.Anchor);
            _endedAtTrimBoundary = false;
            ViewModel.IsPlaying = true;
            _playbackTimer.Start();

            if (playback.Duration > TimeSpan.Zero && IsPlausibleDuration(playback.Duration, ViewModel.Duration))
            {
                ViewModel.SetDuration(playback.Duration);
            }
            UpdateTimelineChrome();


        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Being superseded by a newer QueueEditorPlayback (the user
            // opening another clip, or the same one again, before this load
            // settled - routine right after cold boot while the library is
            // still hydrating) is not a failure and must not surface an error
            // for it.
        }
        catch (OperationCanceledException)
        {
            // The load was cancelled underneath an open that still stands: a
            // claimed hover warm-up torn down in the same instant, or a
            // Spotify overlay mux that started on this file. Nothing else will
            // lift the poster, so retry a warm-up cold once, or say so.
            if (hoverWarmup is not null && _playbackStartCts is { } cts && cts.Token == cancellationToken)
            {
                AppLog.Info($"Editor warm video load cancelled under the open; opening cold: {Path.GetFileName(openingPath)}.");
                QueueColdEditorPlayback(cts, openClock);
            }
            else if (IsCurrentEditorOpenPath(openingViewModel, openingPath, cancellationToken))
            {
                ShowEditorLoadError(SpotifyProcessingPaths.IsProcessing(openingPath)
                    ? "Adding the Spotify overlay to this clip…"
                    : "This clip couldn't be loaded.");
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Editor playback failed", error);
            // Asked before the stop, which cancels this open's own token.
            var stillCurrent = IsCurrentEditorOpenPath(openingViewModel, openingPath, cancellationToken);
            if (stillCurrent && hoverWarmup is not null && _playbackStartCts is { } recovery &&
                recovery.Token == cancellationToken && RemainingEditorOpenTime(openClock) > TimeSpan.Zero)
            {
                CancelEditorHoverWarmup(hoverWarmup);
                _adoptingEditorHoverWarmup = null;
                QueueColdEditorPlayback(recovery, openClock);
            }
            else if (stillCurrent)
            {
                StopEditorPlayback();
                ShowEditorLoadError("This clip couldn't be played.", error.Message);
            }
        }
        finally { observation.Cancel(); }
    }

    private bool IsCurrentEditorOpenPath(MainWindowViewModel openingViewModel, string openingPath, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && ReferenceEquals(ViewModel, openingViewModel) &&
        string.Equals(openingViewModel.SelectedVideoPath, openingPath, StringComparison.OrdinalIgnoreCase);

    private bool IsCurrentEditorOpen(PlaybackSession playback, NativeVideoOutput? composition,
        MainWindowViewModel openingViewModel, string openingPath, CancellationToken cancellationToken) =>
        IsCurrentEditorOpenPath(openingViewModel, openingPath, cancellationToken) &&
        ReferenceEquals(_playback, playback) && ReferenceEquals(playback.Composition, composition);

    // The coordinator's reveal step (EditorSeekCoordinator.StartAsync): lift
    // the poster so the native view is on screen, showing the landed frame,
    // before the video is unpaused. The layout pass and the frame wait make
    // sure the view has actually moved into place - unpausing first played the
    // clip's opening frames while it was still parked offscreen.
    private async Task<bool> RevealOpeningVideoAsync(PlaybackSession playback, NativeVideoOutput? composition,
        MainWindowViewModel openingViewModel, string openingPath, System.Diagnostics.Stopwatch openClock,
        CancellationToken openToken, CancellationToken token)
    {
        var revealed = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || !IsCurrentEditorOpen(playback, composition, openingViewModel, openingPath, openToken)) return false;
            openingViewModel.IsEditorVideoLoading = false;
            UpdateLayout();
            return true;
        });
        if (!revealed) return false;

        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => RequestAnimationFrame(_ => rendered.TrySetResult()));
        try
        {
            // Bounded: a window hidden to the tray stops rendering, and the
            // clip should still start.
            await rendered.Task.WaitAsync(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        var placement = await Dispatcher.UIThread.InvokeAsync(() =>
            $"view={(EditorVideoView.Margin == default ? "on-screen" : "parked")}, size={EditorVideoView.Bounds.Width:0}x{EditorVideoView.Bounds.Height:0}");
        AppLog.Debug($"Editor video revealed at {openClock.ElapsedMilliseconds}ms: {placement}.");
        return !openToken.IsCancellationRequested;
    }

    private async Task RevealEditorVideoIfStalledAsync(Task videoReady, PlaybackSession playback,
        NativeVideoOutput? composition, MainWindowViewModel openingViewModel, string openingPath,
        CancellationToken cancellationToken, TimeSpan firstPictureBudget)
    {
        try
        {
            await videoReady.WaitAsync(firstPictureBudget, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (TimeoutException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_playback, playback) ||
                    !ReferenceEquals(playback.Composition, composition) || !ReferenceEquals(ViewModel, openingViewModel) ||
                    !string.Equals(ViewModel?.SelectedVideoPath, openingPath, StringComparison.OrdinalIgnoreCase) ||
                    !openingViewModel.IsEditorVideoLoading || _editorLoadError is not null) return;
                // Presented after all: the start sequence owns the reveal.
                if (composition?.HasPresentedPicture == true) return;
                playback.Pause();
                openingViewModel.IsPlaying = false;
                var status = composition is null ? "none" : DescribeCompositionStatus(composition);
                AppLog.Error($"Editor compositor did not present first picture: path={openingPath}, loading={openingViewModel.IsEditorVideoLoading}, {status}.");
                ShowEditorLoadError(playback.IsNetworkSource ? "This network clip took too long to load." : "This clip's first frame didn't render.",
                    playback.IsNetworkSource ? "Check the network drive connection, then try again." : "If it keeps happening, send the editor log from this attempt.");
            });
        }
    }

    private static string DescribeCompositionStatus(NativeVideoOutput composition)
    {
        try
        {
            var status = composition.ReadStatus();
            return $"nativeStatus=version:{status.Version},generation:{status.Generation},revision:{status.Revision},decoded:{status.DecodedPicture},presented:{status.PresentedPicture},attached:{status.Attached},failed:{status.Failed}";
        }
        catch (Exception error)
        {
            return $"nativeStatus=unavailable,error:{error.Message}";
        }
    }

    private async Task LoadEditorAudioAsync(
        PlaybackSession playback,
        string videoPath,
        string videoCodec,
        IReadOnlyList<AudioPreviewTrack> audioTracks,
        CancellationToken cancellationToken,
        IDisposable? foregroundScope = null,
        TimeSpan start = default)
    {
        try
        {
            await playback.LoadAudioAsync(videoPath, audioTracks, ViewModel?.Duration ?? TimeSpan.Zero, cancellationToken, start);
            if (cancellationToken.IsCancellationRequested || _playback != playback) return;
            // Warm the chunk cache at the clip's saved trim markers too -
            // jumping straight to a previously-set trim point is a common
            // first action after opening a clip.
            if (ViewModel is { } viewModel)
            {
                if (viewModel.TrimStart > TimeSpan.Zero) playback.PrefetchAudioAt(viewModel.TrimStart);
                if (viewModel.TrimEnd > TimeSpan.Zero && viewModel.TrimEnd < viewModel.Duration) playback.PrefetchAudioAt(viewModel.TrimEnd);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            AppLog.Error("Editor audio preview failed", error);
            await Dispatcher.UIThread.InvokeAsync(() => ShowMessageAsync("Audio preview unavailable", error.Message));
        }
        finally
        {
            // Released here rather than at the first video frame: sound comes up after
            // the picture, and the chunk extractions behind it are exactly the work that
            // was losing the race to library hydration.
            foregroundScope?.Dispose();
            if (PlaybackSession.IsH264(videoCodec)) _ = H264HardwareDecodeProbe.QualifyWhenIdle(videoPath);
        }
    }

    // Backstop for the paths that end an open without reaching either the audio load or
    // StopEditorPlayback. Nothing should normally hit this; if the debug line below shows
    // up in a log, a release path has been missed and background library work would have
    // stayed parked for this long.
    private static async Task ReleaseEditorForegroundScopeAfterAsync(IDisposable? scope, TimeSpan delay)
    {
        if (scope is null) return;
        await Task.Delay(delay).ConfigureAwait(false);
        if (!EditorForegroundWork.IsActive) return;
        AppLog.Debug($"Editor foreground scope released by its {delay.TotalSeconds:0}s backstop.");
        scope.Dispose();
    }

    // How this call should deal with the (reused) PlaybackSession itself, as
    // opposed to the view/timer teardown every path does regardless.
    private enum PlaybackStopMode
    {
        // Blocks until libvlc has finished unwinding. Only correct where
        // nothing else is about to touch the session on another thread.
        Synchronous,
        // Fire-and-forget on a worker. For editor CLOSE, where the stop's cost
        // shouldn't freeze the UI and nothing follows it.
        Background,
        // Leave the session alone entirely - the caller is about to run
        // LoadVideoAsync, which stops it itself as the first thing in its own
        // background body, correctly ordered ahead of the media swap.
        Skip
    }

    private async Task AwaitEditorHoverStopAsync()
    {
        var stop = _editorHoverStopTask;
        if (stop is not null) await stop.ConfigureAwait(false);
    }

    private async Task<PlaybackSession> GetEditorPlaybackSessionAfterPendingStopAsync(CancellationToken cancellationToken, Stopwatch openClock)
    {
        var stopClock = Stopwatch.StartNew();
        await AwaitEditorHoverStopAsync();
        AppLog.Debug($"[DEBUG-editor-open-latency] cold path stop wait: clickMs={openClock.ElapsedMilliseconds}, waitMs={stopClock.ElapsedMilliseconds}.");
        cancellationToken.ThrowIfCancellationRequested();
        if (_playback is not null)
        {
            AppLog.Debug($"[DEBUG-editor-open-latency] cold path session ready: clickMs={openClock.ElapsedMilliseconds}, waitMs=0, source=reused.");
            return _playback;
        }

        AppLog.Debug($"Editor open trace: shared engine requested at {openClock.ElapsedMilliseconds}ms.");
        var sessionClock = Stopwatch.StartNew();
        var session = await _playbackSessionOwner.GetAsync().WaitAsync(cancellationToken);
        AppLog.Debug($"[DEBUG-editor-open-latency] cold path session ready: clickMs={openClock.ElapsedMilliseconds}, waitMs={sessionClock.ElapsedMilliseconds}.");
        AppLog.Debug($"Editor open trace: shared engine ready at {openClock.ElapsedMilliseconds}ms.");
        return session;
    }

    private void QueueEditorBackgroundStop(PlaybackSession session)
    {
        if (_editorHoverStopTask is { IsCompleted: false }) return;

        var stop = Task.Run(session.Stop);
        _editorHoverStopTask = stop;
        _ = stop.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_editorHoverStopTask, stop)) _editorHoverStopTask = null;
        }), TaskScheduler.Default);
    }

    private void StopEditorPlayback(bool cancelQueuedStart = true, PlaybackStopMode stopMode = PlaybackStopMode.Synchronous)
    {
        if (ViewModel?.IsVideoFullscreen == true) ExitVideoFullscreen(settleSeek: false);
        FinishSeekRailScrub(settle: false);
        if (cancelQueuedStart)
        {
            CancelEditorHoverWarmup();
            CancelEditorHoverWarmup(_claimedEditorHoverWarmup);
            _claimedEditorHoverWarmup = null;
            CancelEditorHoverWarmup(_adoptingEditorHoverWarmup);
            _adoptingEditorHoverWarmup = null;
        }
        // Unconditional: every route out of an open - close, navigate, delete, error, or
        // being superseded by another open - comes through here, and none of them should
        // leave background library work parked. QueueEditorPlayback starts a fresh scope
        // immediately after its own call to this.
        _editorForegroundScope?.Dispose();
        _editorForegroundScope = null;

        if (cancelQueuedStart)
        {
            _playbackStartCts?.Cancel();
            _playbackStartCts?.Dispose();
            _playbackStartCts = null;
        }
        _editorSeekCts?.Cancel();
        _editorSeekCts?.Dispose();
        _editorSeekCts = null;
        _playbackTimer.Stop();
        _playheadClock.Stop();
        // A pending arrow-key settle must not fire a seek into a session that
        // is being torn down or swapped to another clip.
        _keyboardSeekSettleTimer.Stop();
        _keyboardSeekActive = false;
        _editorSeekInFlight = false;
        _endedAtTrimBoundary = false;
        _pauseHoldPosition = null;
        ResetEditorCropPreview();
        // Stop and detach the view instead of disposing - the session (and its
        // underlying LibVLC engine) stays alive and gets reused on the next
        // editor open instead of being torn down and rebuilt from scratch.
        // VideoPlayer.Stop() is a genuinely blocking libvlc call (real time
        // spent tearing down decode/output threads once a clip's actually
        // been playing) - fine to eat synchronously when a LoadVideo() is
        // about to run right after on this same thread anyway (it stops
        // internally too either way), but doing it synchronously on editor
        // close just freezes the UI thread for however long libvlc takes to
        // unwind, well after the editor should already look closed.
        //
        // Skip exists because backgrounding it is NOT safe on the open path:
        // LoadVideoAsync stops the same session on its own worker, so a
        // fire-and-forget stop raced it with no ordering at all - free to land
        // after the new Media was set, after the view had been re-attached, or
        // in the middle of vout creation, tearing the video output down and
        // leaving it rebuilt at a default size (rendering the clip upscaled and
        // soft rather than at its real resolution).
        if (stopMode == PlaybackStopMode.Background)
        {
            var playback = _playback;
            if (playback is not null) QueueEditorBackgroundStop(playback);
        }
        else if (stopMode == PlaybackStopMode.Synchronous)
        {
            _editorHoverStopTask?.GetAwaiter().GetResult();
            _playback?.Stop();
        }
        EditorVideoView.WatchMediaPlayer(null);
        // An asynchronous stop still owns its vout. Keep the player bound to
        // this parked view until it finishes so libvlc never falls back to a
        // parentless Direct3D window. Destructive synchronous paths detach.
        if (stopMode == PlaybackStopMode.Synchronous) EditorVideoView.MediaPlayer = null;
        HideEditorHoverControls(immediate: true);
        if (ViewModel is not null)
        {
            ViewModel.IsPlaying = false;
        }
    }

    // The PlaybackSession is now reused across editor opens instead of rebuilt
    // per-clip (see StartEditorPlaybackAsync) - LibVLC's VideoPlayer.Length can
    // briefly still report the PREVIOUS clip's duration for a moment after
    // LoadVideo() while it's still parsing the new file's metadata. Since this
    // runs unconditionally every playback-timer tick, a stale multi-minute/hour
    // reading (e.g. right after closing a long Full Session recording and
    // opening a short clip) could get written over the already-correct
    // ffprobe-sourced duration. Reject anything wildly different from what's
    // already known instead of blindly trusting every VLC read.
    private static bool IsPlausibleDuration(TimeSpan candidate, TimeSpan known)
    {
        if (known <= TimeSpan.Zero) return true;
        return Math.Abs((candidate - known).TotalSeconds) < 5;
    }

    // Keeps the hover bar glued to the video area during window drags/resizes.
    // Each call is independently guarded: they run in plain event handlers
    // (not a DispatcherTimer tick), so nothing recovers a throw for us.
    private void TrackEditorOverlaysToWindow()
    {
        PositionChanged += (_, _) => RepositionEditorHoverControlsSafe();
        EditorVideoView.LayoutUpdated += (_, _) =>
        {
            RepositionEditorHoverControlsSafe();
            // Covers window resize AND the fullscreen reparent (both change
            // EditorVideoView's rendered height, which the pan-range math
            // depends on) without needing separate handlers for each.
            try
            {
                UpdateVideoTransform();
            }
            catch (Exception error)
            {
                AppLog.Error("Video transform update failed (recovered)", error);
            }
        };
    }

    private void RepositionEditorHoverControlsSafe(bool force = false)
    {
        if (IsEditorSurfaceCovered)
        {
            HideEditorHoverControls(immediate: true);
            return;
        }
        if (_editorHoverControlsWindow is not { IsVisible: true } hoverBar) return;
        try
        {
            RepositionEditorHoverControls(hoverBar, force);
        }
        catch (Exception error)
        {
            AppLog.Error("Hover bar reposition failed (recovered)", error);
        }
    }

    // The video hover bar is an owned window rather than an in-tree overlay -
    // LibVLCSharp's VideoView is a native (non-Avalonia) hwnd on Windows that
    // always paints over Avalonia-rendered siblings regardless of z-order, so a
    // plain in-tree Avalonia overlay would never actually show above the video.
    // An owned Window (Owner = this, no Topmost) sits above it correctly while
    // staying scoped to ClypDat and hidden/minimized together with its owner.
    // PointerEntered/PointerMoved/PointerExited on EditorVideoHost never fire
    // while the cursor is actually over the video - LibVLCSharp's VideoView is
    // a native child hwnd occupying that whole area, and Windows routes plain
    // mouse-move input straight to that hwnd instead of through Avalonia's
    // input pipeline (mouse WHEEL routes differently, which is why zoom-via-
    // scroll on this same host already worked). Polling the real cursor
    // position against the video's on-screen rect sidesteps that entirely.
    private void SetupEditorHoverControls()
    {
        // 120ms was a visible beat of lag either way - the bar took that long
        // to start coming up after the pointer reached the picture, and that
        // long to go away after it left. This is a cursor-rect test and a
        // couple of bounds calls, cheap enough to run at roughly frame rate so
        // both edges feel immediate. The slide-in animation itself is
        // unchanged; it just starts without the wait.
        _hoverControlsHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        // Guarded: an exception escaping a DispatcherTimer tick kills the
        // subscription, and this touches things that can legitimately throw
        // mid-transition - PointToScreen on a visual that's momentarily
        // detached (the fullscreen reparent), or RenderScaling on a window
        // being torn down. One throw and the bar would never appear again for
        // the rest of the session, which matches it "randomly" going away and
        // staying away.
        _hoverControlsHideTimer.Tick += (_, _) =>
        {
            try
            {
                PollEditorHoverControls();
            }
            catch (Exception error)
            {
                AppLog.Error("Editor hover bar poll failed (recovered)", error);
            }
        };
        _hoverControlsHideTimer.Start();
    }

    // Only logged on an actual show/hide transition - the poll runs ~8x a
    // second and would otherwise bury the log.
    private string _hoverControlsLastState = string.Empty;
    private long _hoverAttempt;
    private DateTime _hoverFailureLastUtc = DateTime.MinValue;
    private int _hoverFailureRepeats;
    private string _hoverGeometryLast = string.Empty;
    private DateTime _hoverGeometryLastUtc = DateTime.MinValue;

    private void LogHoverFailure(string reason)
    {
        var now = DateTime.UtcNow;
        _hoverFailureRepeats++;
        if (now - _hoverFailureLastUtc < TimeSpan.FromSeconds(5)) return;
        AppLog.Error($"Editor hover attempt={_hoverAttempt}: {reason}; repeats={_hoverFailureRepeats}; {DescribeNativeWindow(_editorHoverControlsWindow)}");
        _hoverFailureLastUtc = now;
        _hoverFailureRepeats = 0;
    }

    private void LogHoverControlsState(string state)
    {
        if (_hoverControlsLastState == state) return;
        _hoverControlsLastState = state;
        AppLog.Debug($"Editor hover bar: {state}.");
    }

    // One rule: the pointer is over the video (or over the bar itself), or the
    // bar goes. The point of the bar is keeping the editor clear of controls
    // except while you're actually on the picture, so the zone is the picture
    // and nothing else.
    private void PollEditorHoverControls()
    {
        // Only while ClypDat itself is on screen: during a quit or tray hide,
        // dialogs are hidden on purpose and their covers are still wanted.
        if (IsVisible)
        {
            foreach (var reason in _editorSurfaceCovers.ReleaseOrphaned(EditorSurfaceOrphanedCoverAge))
            {
                AppLog.Info($"Editor surface cover '{reason}' outlived its window; released so the hover bar can return.");
            }
        }

        RecoverStalledHoverControlsAnimation();

        if (ViewModel?.IsVideoFullscreen == true)
        {
            PollFullscreenControls();
            return;
        }

        // IsVisible is the main window's own. Closing ClypDat hides it to the
        // tray rather than exiting, and Avalonia refuses outright to show a
        // window whose owner isn't visible ("Cannot show window with
        // non-visible owner"). Without this the poll threw on that every
        // 120ms for as long as the app sat in the tray, and the recovery path
        // - drop the window, build a fresh one - just produced a new window to
        // fail on, so the bar never came back after a restore.
        var blockedReason = HoverBarEligibility.BlockedReason(ViewModel is not null, IsVisible,
            ViewModel?.IsEditorVisible == true, ViewModel?.IsVideoFullscreen == true,
            _playback is not null, ViewModel?.IsEditorVideoLoading == true, IsEditorSurfaceCovered);
        if (blockedReason is not null)
        {
            if (blockedReason == "covered") blockedReason += $" by {_editorSurfaceCovers.Describe(withAge: false)}";
            LogHoverControlsState($"blocked ({blockedReason})");
            HideEditorHoverControls(immediate: true);
            return;
        }

        // Mid-resize: stay down until the layout stops moving.
        if (DateTime.UtcNow < _hoverControlsSuppressedUntilUtc)
        {
            LogHoverControlsState("blocked (resize suppression)");
            HideEditorHoverControls(immediate: true);
            return;
        }

        // Windows can hide an owned window itself - owner minimized, owner
        // losing foreground, the focus blips an interactive resize causes -
        // and none of that runs through our Hide(), so Avalonia's IsVisible
        // stays stuck true while the real window is gone. ShowEditorHoverControls
        // only calls Show() again when IsVisible reads false, so that stale
        // true meant the bar was never re-shown for the rest of the session.
        // Believe the OS over our own flag and resync, so the next tick does a
        // genuine Show() instead of the "already visible, just nudge the
        // transform" path forever.
        if (_editorHoverControlsWindow is { IsVisible: true } trackedBar)
        {
            var trackedHandle = NativeHandleOf(trackedBar);
            if (trackedHandle != IntPtr.Zero && !IsWindowVisible(trackedHandle))
            {
                AppLog.Debug("Editor hover bar: native window was hidden by the OS - resyncing so it can be reshown.");
                StopHoverControlsAnimation();
                _hoverControlsSlidingOut = false;
                trackedBar.Hide();
                _hoverControlsLastState = string.Empty;
            }
        }

        if (!GetCursorPos(out var cursor))
        {
            // ERROR_ACCESS_DENIED: the input desktop is the lock screen, UAC or
            // sign-out. Expected there, and nothing to hover anyway.
            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (error != 5) LogHoverFailure($"GetCursorPos failed: error={error}");
            return;
        }

        // EditorVideoHost, not EditorVideoView: the view carries the zoom
        // ScaleTransform (so its own PointToScreen moves and can extend well
        // outside the visible area once zoomed) and gets reparented into
        // FullscreenVideoHost and back. The host is the stable, untransformed
        // rectangle the video is actually shown in.
        if (EditorVideoHost.Bounds.Width <= 0 || EditorVideoHost.Bounds.Height <= 0)
        {
            // Logged because this path leaves the bar in whatever state it was
            // already in - if it ever gets stuck here, the log says so instead
            // of the bar just silently never coming back.
            LogHoverControlsState("waiting for video bounds");
            return;
        }

        var videoTopLeft = EditorVideoHost.PointToScreen(new Point(0, 0));
        var videoBottomRight = EditorVideoHost.PointToScreen(new Point(EditorVideoHost.Bounds.Width, EditorVideoHost.Bounds.Height));
        var overVideo = cursor.X >= videoTopLeft.X && cursor.X < videoBottomRight.X
                        && cursor.Y >= videoTopLeft.Y && cursor.Y < videoBottomRight.Y;

        // The bar is its own top-level window hanging at the video's bottom
        // edge, and can extend a pixel past the pane it belongs to, so it's
        // checked separately rather than assumed to be inside the zone.
        //
        // Asked of Windows rather than worked out from Position/Width/scaling.
        // Whatever window is under the cursor is the authority on whether the
        // pointer is on the bar - the arithmetic version could disagree with
        // what the user is actually pointing at (it read Avalonia's cached
        // geometry and re-derived DIP/physical scaling), and disagreeing for a
        // single tick while someone is clicking a control is what made the bar
        // drop out from under the click.
        var barHandle = NativeHandleOf(_editorHoverControlsWindow);
        var overBar = barHandle != IntPtr.Zero
                      && _editorHoverControlsWindow is { IsVisible: true }
                      && GetAncestor(WindowFromPoint(cursor), GaRoot) == barHandle;

        if (overVideo || overBar || _seekRailScrubActive)
        {
            _hoverControlsActiveUntilUtc = DateTime.UtcNow + HoverControlsGrace;
            if (_editorHoverControlsWindow is not { IsVisible: true } && _hoverControlsLastState != "eligible")
            {
                _hoverAttempt++;
                LogHoverControlsState("eligible");
                var hit = WindowFromPoint(cursor);
                AppLog.Debug($"Editor hover attempt={_hoverAttempt}: cursor={cursor.X},{cursor.Y}; video={videoTopLeft.X},{videoTopLeft.Y}-{videoBottomRight.X},{videoBottomRight.Y}; hitChain={DescribeHitAncestry(hit)}; hitRoot={GetAncestor(hit, GaRoot):X}; main={NativeHandleOf(this):X}; overVideo={overVideo}; overBar={overBar}; suppressedUntil={_hoverControlsSuppressedUntilUtc:O}.");
            }
            ShowEditorHoverControls();
        }
        else if (DateTime.UtcNow >= _hoverControlsActiveUntilUtc)
        {
            if (_editorHoverControlsWindow is { IsVisible: true } && !_hoverControlsSlidingOut)
            {
                LogHoverControlsState($"sliding out (cursor={cursor.X},{cursor.Y} video={videoTopLeft.X},{videoTopLeft.Y}-{videoBottomRight.X},{videoBottomRight.Y})");
            }
            // Animated both ways. The short grace filters stray poll ticks;
            // once it expires, the exit begins immediately rather than
            // skipping the slide.
            HideEditorHoverControls(immediate: false);
        }
    }

    // Called from every path that changes the video pane's rect out from
    // under the bar - a window resize today, and safe to call from anywhere
    // else that has the same effect.
    private void SuspendHoverControlsForResize()
    {
        _hoverControlsSuppressedUntilUtc = DateTime.UtcNow + HoverControlsResizeSettle;
        if (_editorHoverControlsWindow is { IsVisible: true })
        {
            LogHoverControlsState("suspended for resize");
            HideEditorHoverControls(immediate: true);
        }
    }

    private void ShowEditorHoverControls()
    {
        if (IsEditorSurfaceCovered)
        {
            HideEditorHoverControls(immediate: true);
            return;
        }
        // Cancels an in-flight slide-out: moving back over the video during
        // exit brings the bar straight back rather than letting it
        // finish leaving and then reappear. StartHoverControlsAnimation owns
        // that reversal; stopping here first would restart the same slide on
        // every hover poll and defeat its frame-synced guard.
        _hoverControlsSlidingOut = false;

        var window = EnsureEditorHoverControlsWindow();
        if (NativeHandleOf(window) != IntPtr.Zero && !MakeWindowNonActivating(window, out var preShowStyleError))
            LogHoverFailure($"WS_EX_NOACTIVATE missing before Show: error={preShowStyleError}");
        // Every tick, not just on the hidden->shown transition - see
        // RepositionEditorHoverControls, which no-ops unless the video pane
        // has actually moved or resized, so this costs nothing while the bar
        // just sits there but keeps it glued to the video during a resize.
        RepositionEditorHoverControls(window);
        if (!window.IsVisible)
        {
            SetHoverControlsOffset(HoverControlsHiddenOffset);
            try
            {
                AppLog.Debug($"Editor hover attempt={_hoverAttempt}: Show(owner={NativeHandleOf(this):X}, pre={DescribeNativeWindow(window)}).");
                window.Show(this);
            }
            catch (Exception error)
            {
                // A Window that has been closed (rather than hidden) throws
                // here and can never be shown again - one of those and the bar
                // would be gone for the rest of the session. Drop the dead
                // reference so a fresh one gets built.
                //
                // Backing off matters as much as the rebuild: whatever made
                // Show fail is usually still true a tick later, and retrying
                // at 8/sec turned one real problem into thousands of log
                // lines. A second between attempts still recovers promptly.
                LogHoverFailure($"Show failed ({error.GetType().Name}: {error.Message}); rebuilding");
                _editorHoverControlsWindow = null;
                StopHoverControlsAnimation();
                try
                {
                    window.Close();
                }
                catch (Exception closeError)
                {
                    AppLog.Debug($"Editor hover bar: closing the failed window threw ({closeError.Message}).");
                }
                _hoverControlsTranslate = null;
                _hoverControlsLastState = string.Empty;
                _hoverControlsSuppressedUntilUtc = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                return;
            }

            // Deliberately no ApplyCaptureExclusion here: capture exclusion
            // is for HUD-style clip notifications, not editor UI. This bar
            // and the playback-paused layer must remain in app captures.

            // Everything RepositionEditorHoverControls assigned above went to
            // a window that had no native hwnd yet. Re-apply now that Show has
            // made one, bypassing the skip-if-unchanged check (which would
            // otherwise see Avalonia's already-correct Position and do
            // nothing), so the bar is guaranteed to be where the video is.
            RepositionEditorHoverControls(window, force: true);
            if (_hoverControlsPerPixelOverlay is { } mirror && !mirror.TryShowAndRefresh())
                UseVisibleHoverFallback("mirror show failed");
            else if (_hoverControlsPerPixelOverlay is { IsReady: true })
                WindowTransparencyFallback.ApplyInputSurfaceIfNeeded(window);
            if (!MakeWindowNonActivating(window, out var postShowStyleError))
                LogHoverFailure($"WS_EX_NOACTIVATE missing after Show: error={postShowStyleError}");
            LogHoverControlsState($"sliding in (attempt={_hoverAttempt}, {DescribeNativeWindow(window)})");
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_editorHoverControlsWindow, window) || !window.IsVisible) return;
                StartHoverControlsAnimation(0);
            }, DispatcherPriority.Loaded);
            var attempt = _hoverAttempt;
            var settledTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            settledTimer.Tick += (_, _) =>
            {
                settledTimer.Stop();
                if (ReferenceEquals(_editorHoverControlsWindow, window))
                    AppLog.Debug($"Editor hover attempt={attempt}: settled offset={_hoverControlsOffset:0.##}; mirror={_hoverControlsPerPixelOverlay?.IsReady}; {DescribeNativeWindow(window)}");
            };
            settledTimer.Start();
        }
        else
        {
            StartHoverControlsAnimation(0);
        }
    }

    // What the OS says about the window, for the log - Avalonia's own
    // IsVisible/Position can't distinguish "shown where we asked" from "shown
    // somewhere else" or "not actually shown at all".
    private static string DescribeNativeWindow(Window? window)
    {
        var handle = NativeHandleOf(window);
        if (handle == IntPtr.Zero) return "no native handle";
        var visible = IsWindowVisible(handle);
        var owner = GetWindow(handle, GwOwner);
        var root = GetAncestor(handle, GaRoot);
        var previous = GetWindow(handle, GwHwndPrev);
        var style = GetWindowLongPtr(handle, GwlStyle);
        var exStyle = GetWindowLongPtr(handle, GwlExStyle);
        var dpi = GetDpiForWindow(handle);
        return GetWindowRect(handle, out var rect)
            ? $"hwnd={handle:X}, owner={owner:X}, root={root:X}, previous={previous:X}, native={visible}, avalonia={window?.IsVisible}, rect={rect.Left},{rect.Top}-{rect.Right},{rect.Bottom}, dpi={dpi}, style={style:X}, ex={exStyle:X}"
            : $"hwnd={handle:X}, owner={owner:X}, root={root:X}, native={visible}, rect=unavailable, dpi={dpi}, style={style:X}, ex={exStyle:X}";
    }

    private static string DescribeHitAncestry(IntPtr hit)
    {
        var chain = new List<string>();
        for (var current = hit; current != IntPtr.Zero && chain.Count < 8; current = GetParent(current))
            chain.Add($"{current:X}");
        return string.Join(">", chain);
    }

    // immediate: true for leaving the editor or entering fullscreen (the bar
    // has no business animating out of a view that's already gone); false for
    // the pointer moving off the video or fullscreen idle, which slides it away.
    private void HideEditorHoverControls(bool immediate)
    {
        if (_editorHoverControlsWindow is not { IsVisible: true } window)
        {
            _hoverControlsSlidingOut = false;
            return;
        }

        if (immediate)
        {
            StopHoverControlsAnimation();
            _hoverControlsSlidingOut = false;
            _hoverControlsPerPixelOverlay?.Hide();
            window.Hide();
            return;
        }

        if (_hoverControlsSlidingOut) return;
        _hoverControlsSlidingOut = true;
        StartHoverControlsAnimation(HoverControlsHiddenOffset, () =>
        {
            if (!_hoverControlsSlidingOut) return;
            _hoverControlsSlidingOut = false;
            _hoverControlsPerPixelOverlay?.Hide();
            _editorHoverControlsWindow?.Hide();
            LogHoverControlsState("hidden");
        });
    }

    private void StartHoverControlsAnimation(double targetOffset, Action? completed = null)
    {
        // PollEditorHoverControls runs at roughly frame rate while the cursor
        // stays on the video. Restarting the same animation on every poll
        // made the bar repeatedly ease only through its first few pixels,
        // which looked like low frame rate even on a fast display.
        if (_hoverControlsAnimationRunning && Math.Abs(_hoverControlsAnimationTargetOffset - targetOffset) < 0.01)
        {
            return;
        }

        StopHoverControlsAnimation();
        _hoverControlsAnimationStartOffset = _hoverControlsOffset;
        _hoverControlsAnimationTargetOffset = targetOffset;
        _hoverControlsAnimationComplete = completed;
        if (Math.Abs(_hoverControlsAnimationStartOffset - targetOffset) < 0.01)
        {
            SetHoverControlsOffset(targetOffset);
            _hoverControlsAnimationComplete?.Invoke();
            _hoverControlsAnimationComplete = null;
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            SetHoverControlsOffset(targetOffset);
            _hoverControlsAnimationComplete?.Invoke();
            _hoverControlsAnimationComplete = null;
            return;
        }

        _hoverControlsAnimationRunning = true;
        _hoverControlsAnimationStartedUtc = DateTime.UtcNow;
        var animationId = ++_hoverControlsAnimationId;
        var duration = HoverControlsAnimationDuration;
        TimeSpan? startTime = null;

        void Step(TimeSpan frameTime)
        {
            if (animationId != _hoverControlsAnimationId) return;
            startTime ??= frameTime;
            var progress = Math.Clamp((frameTime - startTime.Value).TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
            var eased = _hoverControlsFullscreen ? progress * progress * (3 - 2 * progress) : 1 - Math.Pow(1 - progress, 3);
            SetHoverControlsOffset(_hoverControlsAnimationStartOffset + (_hoverControlsAnimationTargetOffset - _hoverControlsAnimationStartOffset) * eased);
            if (progress < 1)
            {
                topLevel.RequestAnimationFrame(Step);
                return;
            }

            var completed = _hoverControlsAnimationComplete;
            StopHoverControlsAnimation();
            completed?.Invoke();
        }

        topLevel.RequestAnimationFrame(Step);
    }

    // The slide steps off RequestAnimationFrame. If frames stop arriving
    // mid-slide, the animation stays "running" with the bar parked below its
    // clip - visible to every check, invisible on screen - and the same-target
    // guard above turns each re-show into a no-op. Finish it by hand instead.
    private void RecoverStalledHoverControlsAnimation()
    {
        if (!_hoverControlsAnimationRunning) return;
        if (DateTime.UtcNow - _hoverControlsAnimationStartedUtc < HoverControlsAnimationDuration + HoverControlsAnimationStallGrace) return;
        AppLog.Debug($"Editor hover bar: slide to {_hoverControlsAnimationTargetOffset:0} stalled; finishing it directly.");
        var target = _hoverControlsAnimationTargetOffset;
        var completed = _hoverControlsAnimationComplete;
        StopHoverControlsAnimation();
        SetHoverControlsOffset(target);
        completed?.Invoke();
    }

    private void StopHoverControlsAnimation()
    {
        _hoverControlsAnimationId++;
        _hoverControlsAnimationRunning = false;
        _hoverControlsAnimationComplete = null;
    }

    private void SetHoverControlsOffset(double offset)
    {
        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        offset = Math.Clamp(offset, 0, HoverControlsHiddenOffset);
        _hoverControlsOffset = _hoverControlsFullscreen ? offset : Math.Round(offset * scaling) / scaling;
        if (_hoverControlsTranslate is null) return;
        _hoverControlsTranslate.Y = _hoverControlsFullscreen
            ? Math.Round(_hoverControlsOffset * _fullscreenControlsSlideDistance * scaling) / scaling
            : _hoverControlsOffset;
        if (_hoverControlsBackdrop is { } backdrop)
            backdrop.Opacity = _hoverControlsFullscreen ? 1 - _hoverControlsOffset : 1;
        if (_editorHoverControlsWindow?.IsVisible == true && _hoverControlsPerPixelOverlay is { IsReady: true } mirror && !mirror.Refresh())
            UseVisibleHoverFallback("mirror refresh failed");
    }

    // Sizes and places the bar against the video pane as it currently is.
    // Safe to call on every poll tick: it works out the target geometry and
    // returns without touching the native window unless something actually
    // moved. That's what keeps the bar matched to the video through window
    // resizes, maximise/restore, a display-scale change or the pan slider
    // appearing - the LayoutUpdated hook alone missed cases where the video
    // pane's rect changed without EditorVideoView itself re-laying out.
    private void RepositionEditorHoverControls(Window bar, bool force = false)
    {
        if (ViewModel?.IsVideoFullscreen == true)
        {
            RepositionFullscreenControls(bar, force);
            return;
        }
        // Same reasoning as PollEditorHoverControls - position against the
        // untransformed host, not the zoom-transformed/reparented view.
        if (EditorVideoHost.Bounds.Width <= 0 || EditorVideoHost.Bounds.Height <= 0) return;
        var topLeft = EditorVideoHost.PointToScreen(new Point(0, 0));
        var width = Math.Max(1, EditorVideoHost.Bounds.Width);
        // 38 DIPs for controls, 16 for the thumb strip, and 8 transparent DIPs above it.
        const double barHeight = HoverControlsSlideDistance;
        var bottomOnScreen = EditorVideoHost.PointToScreen(new Point(0, EditorVideoHost.Bounds.Height));
        // The OWNER's scaling, not the bar's. Position is in physical pixels
        // while Height is in DIPs, so converting between them needs the real
        // scale factor of the display this is on - and a Window that has not
        // been shown yet reports RenderScaling 1.0 regardless. On a 200%
        // display that put the bar half its own height too low on the very
        // first show, hanging past the bottom of the video pane.
        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        var fullHeight = HoverBarGeometry.PixelSize(barHeight, scaling);
        var fullWidth = HoverBarGeometry.PixelSize(width, scaling);
        var position = new PixelPoint(topLeft.X, bottomOnScreen.Y - fullHeight);
        var handle = NativeHandleOf(bar);

        // The skip-if-unchanged check reads the REAL window rect, not
        // bar.Position. This method runs before Show() while the window is
        // still hidden, and Avalonia's Position just echoes back whatever was
        // last assigned to it - so once a hidden-window assignment failed to
        // reach the OS, "already in the right place, nothing to do" was true
        // forever while the actual window sat at a stale spot (its pre-resize
        // rect, or wherever Windows defaulted it on Show). That is the bar
        // reading as shown by every state check and still not being where the
        // user is looking.
        if (!force && handle != IntPtr.Zero)
        {
            if (GetWindowRect(handle, out var nativeRect))
            {
                if (HoverBarGeometry.MatchesNative(nativeRect.Left, nativeRect.Top, nativeRect.Right, nativeRect.Bottom,
                    position.X, position.Y, fullWidth, fullHeight))
                    return;
                var repair = $"{nativeRect.Left},{nativeRect.Top}-{nativeRect.Right},{nativeRect.Bottom} to {position.X},{position.Y} {fullWidth}x{fullHeight}";
                if (_hoverGeometryLast != repair || DateTime.UtcNow - _hoverGeometryLastUtc >= TimeSpan.FromSeconds(5))
                {
                    AppLog.Debug($"Editor hover attempt={_hoverAttempt}: native geometry repair from {repair}.");
                    _hoverGeometryLast = repair;
                    _hoverGeometryLastUtc = DateTime.UtcNow;
                }
            }
            else LogHoverFailure($"GetWindowRect failed: error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }

        bar.Width = width;
        bar.Height = barHeight;
        bar.Position = position;

        // Drive the move through Win32 too, so it lands whether or not
        // Avalonia decides to flush a Position set on a hidden window - and
        // take the top of the owner's z-band in the same call (NOACTIVATE, so
        // it never steals focus) so the native video child hwnd can't end up
        // painting over the bar after a resize or alt-tab reorders things.
        if (handle != IntPtr.Zero)
        {
            if (!SetWindowPos(handle, HwndTop, position.X, position.Y, fullWidth, fullHeight, SwpNoActivate | SwpNoOwnerZOrder))
                LogHoverFailure($"SetWindowPos failed: error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            if (bar.IsVisible && _hoverControlsPerPixelOverlay is { IsReady: true } mirror && !mirror.Refresh())
                UseVisibleHoverFallback("mirror update failed after reposition");
        }
    }

    // Contents of the floating hover bar - the editor's only playback controls.
    // It carries the scrub strip and the elapsed/duration readout on top of the
    // transport and volume groups.
    private Control BuildPlaybackBarLayout(bool fullscreen = false)
    {
        IBrush PlaybackBrush(string key, string hex) => fullscreen
            ? AppThemeService.Brush(key, hex)
            : new SolidColorBrush(Color.Parse(hex));

        PathIcon Icon(string data, double size = 16) => new()
        {
            Width = size,
            Height = size,
            Foreground = PlaybackBrush("Text_C8D6E6", "#C8D6E6"),
            Data = Geometry.Parse(data),
        };

        Button TransportButton(string data, EventHandler<RoutedEventArgs> onClick)
        {
            var button = new Button { Classes = { "transportButton", "flatControl" }, Content = Icon(data) };
            button.Click += onClick;
            return button;
        }

        var playIcon = Icon("M8 5v14l11-7z", 16);
        playIcon.Foreground = PlaybackBrush("Text_DDE8F6", "#DDE8F6");
        playIcon.Bind(IsVisibleProperty, new Binding("!IsPlaying"));
        var pauseIcon = Icon("M6 19h4V5H6v14zm8-14v14h4V5h-4z", 16);
        pauseIcon.Foreground = PlaybackBrush("Text_DDE8F6", "#DDE8F6");
        pauseIcon.Bind(IsVisibleProperty, new Binding("IsPlaying"));
        var playPauseButton = new Button { Classes = { "playButton", "flatControl" }, Content = new Grid { Children = { playIcon, pauseIcon } } };
        playPauseButton.Click += PlayPauseButton_OnClick;

        var muteIcon = new PathIcon { Width = 15, Height = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        muteIcon.Bind(PathIcon.ForegroundProperty, new Binding("IsMasterMuted")
        {
            Converter = BoolToMuteBrushConverter.Instance,
            ConverterParameter = fullscreen,
        });
        muteIcon.Bind(PathIcon.DataProperty, new Binding("EffectiveMasterVolumePercent") { Converter = VolumeLevelToIconConverter.Instance });
        var muteToggle = new Border
        {
            Classes = { "muteToggle", "flatControl" },
            Width = 26,
            Height = 26,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = muteIcon,
        };
        muteToggle.PointerPressed += MasterVolumeMuteToggle_OnPointerPressed;

        var volumeSlider = new Slider
        {
            Classes = { "volumeSlider" },
            Minimum = 0,
            Maximum = 150,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Width = 80,
            VerticalAlignment = VerticalAlignment.Center,
            // The Slider template's track isn't vertically centred within the
            // control's own bounds, so VerticalAlignment.Center still leaves
            // the rail sitting low against the icons beside it. Nudged up to
            // line the rail up with them - this is on top of whatever the row
            // itself is offset by, since it corrects the template, not the row.
            //
            // Centred content moves by HALF the margin, so these values step
            // in 2s.
            Margin = new Thickness(0, -1, 0, 0),
        };
        volumeSlider.Bind(Slider.ValueProperty, new Binding("MasterVolumePercent") { Mode = BindingMode.TwoWay });
        volumeSlider.Bind(OpacityProperty, new Binding("IsMasterMuted") { Converter = BoolToOpacityConverter.Instance });

        // Bumped a point and lightened from the original #5C6D7E/#8C98A7 -
        // both read as too dim/small against the bar's dark scrim, especially
        // over a bright part of the video underneath.
        var timeText = new TextBlock { Foreground = PlaybackBrush("Text_EDF4FB", "#EDF4FB"), FontSize = 14, FontWeight = FontWeight.Bold, FontFamily = "Consolas", VerticalAlignment = VerticalAlignment.Center };
        timeText.Bind(TextBlock.TextProperty, new Binding("CurrentTimeLabel"));
        var slashText = new TextBlock { Text = " / ", Foreground = PlaybackBrush("Text_8C98A7", "#8C98A7"), FontSize = 14, FontFamily = "Consolas", VerticalAlignment = VerticalAlignment.Center };
        var durationText = new TextBlock { Foreground = PlaybackBrush("Text_B7C4D2", "#B7C4D2"), FontSize = 14, FontFamily = "Consolas", VerticalAlignment = VerticalAlignment.Center };
        durationText.Bind(TextBlock.TextProperty, new Binding("DurationLabel"));

        // Nothing but the five transport buttons, so the row is symmetric about
        // Play/Pause and centring the group centres that button. The time
        // readout used to live on the end here, which made the run right-heavy
        // and left Play sitting off to the left of centre - it sits with the
        // volume group now instead.
        var transportGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // Steps in 2s - centred content shifts by half the margin.
            Margin = new Thickness(0, -4, 0, 0),
            Children =
            {
                TransportButton("M6 6h2v12H6zm3.5 6l8.5 6V6z", RestartButton_OnClick),
                TransportButton("M16 5v14L5 12Z", StepBackButton_OnClick),
                playPauseButton,
                TransportButton("M8 5v14l11-7z", StepForwardButton_OnClick),
                TransportButton("M6 18l8.5-6L6 6v12zM16 6v12h2V6h-2z", EndButton_OnClick),
            },
        };

        // Percentage and Reset mirror the fullscreen bar exactly - the two bars
        // control the same master volume, so having the readout in one and a
        // bare slider in the other made the same action feel like two features.
        // Reset is disabled rather than hidden at 100%, matching that bar's
        // reasoning: collapsing it would shuffle everything beside it.
        var volumePercentText = new TextBlock
        {
            Foreground = PlaybackBrush("Text_C8D6E6", "#C8D6E6"),
            FontSize = 12,
            Width = 30,
            // Steps in 2s for the same reason as volumeSlider's margin above -
            // centred content shifts by half the margin.
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        volumePercentText.Bind(TextBlock.TextProperty, new Binding("MasterVolumePercent") { StringFormat = "{0:0}%" });

        var volumeResetButton = new Button
        {
            Classes = { "linkButton" },
            Content = "Reset",
            FontSize = 11,
            Padding = new Thickness(6, 1),
            // Steps in 2s, same half-margin rule as the rail and percentage.
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        volumeResetButton.Bind(IsEnabledProperty, new Binding("IsMasterVolumeNonDefault"));
        volumeResetButton.Click += MasterVolumeReset_OnClick;

        // The volume run is lifted as a unit rather than element by element, so
        // the mute tile, rail and percentage keep the alignment they already
        // have relative to each other (their own margins still apply on top of
        // this). The time readout beside it is deliberately left where it is.
        // Half-margin rule as elsewhere in this bar: -8 raises it 4px.
        var volumeControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -4, 0, 0),
            Children = { muteToggle, volumeSlider, volumePercentText, volumeResetButton },
        };

        var timeGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Children = { timeText, slashText, durationText },
        };
        var volumeGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                timeGroup,
                volumeControls,
            },
        };

        var fullscreenButton = TransportButton(fullscreen
            ? "M5,16h3v3h2v-5H5V16z M8,8H5v2h5V5H8V8z M14,19h2v-3h3v-2h-5V19z M16,8V5h-2v5h5V8H16z"
            : "M7,14H5v5h5v-2H7V14z M5,10h2V7h3V5H5V10z M17,17h-3v2h5v-5h-2V17z M14,5v2h3v3h2V5H14z", FullscreenButton_OnClick);
        fullscreenButton.HorizontalAlignment = HorizontalAlignment.Right;

        // The 16-DIP hit strip contains the entire thumb. The editor's rail
        // spans the video; fullscreen leaves room for its thumb at both ends.
        var progressBar = new SeekRailControl
        {
            Height = 16,
            RailThickness = 4,
            RailCornerRadius = fullscreen ? 4 : 0,
            ThumbDiameter = 16,
            InsetForThumb = fullscreen,
            VerticalAlignment = VerticalAlignment.Center,
            TrackBrush = PlaybackBrush("Text_33FFFFFF", "#33FFFFFF"),
            PlayedBrush = AppThemeService.Brush("AccentBrush", "#5864E8"),
            IsHitTestVisible = false,
        };
        progressBar.Bind(SeekRailControl.DurationProperty, new Binding("Duration"));
        progressBar.Bind(SeekRailControl.PositionProperty, new Binding("CurrentTime"));
        progressBar.Bind(SeekRailControl.TrimStartPercentProperty, new Binding("TrimStartPercentValue"));
        progressBar.Bind(SeekRailControl.TrimEndPercentProperty, new Binding("TrimEndPercentValue"));

        var progressStrip = new Border
        {
            Height = 16,
            // Alpha zero can lose native mouse input on transparent windows.
            // One alpha step keeps the whole hit strip usable above the scrim.
            Background = fullscreen ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = progressBar,
        };
        progressStrip.PointerPressed += FullscreenProgressBar_OnPointerPressed;
        progressStrip.PointerMoved += FullscreenProgressBar_OnPointerMoved;
        progressStrip.PointerReleased += FullscreenProgressBar_OnPointerReleased;
        progressStrip.PointerCaptureLost += FullscreenProgressBar_OnPointerCaptureLost;

        if (fullscreen)
        {
            volumeGroup.Children.Clear();
            return new FullscreenPlaybackBar(progressStrip, transportGroup, timeGroup, volumeControls, fullscreenButton);
        }

        // One cell with all three groups stacked in it, each aligned to its own
        // edge, rather than three columns. In a three-column split the centre
        // column is only centred between the other two, so the transport row
        // sat visibly off-centre by however much the volume group outweighs
        // the lone fullscreen button. Overlapping them in a single cell centres
        // the transport on the bar itself; at any width the video pane actually
        // gets there is far more room than the three groups need.
        // Keep the button hit targets below the thumb's full 16-DIP strip.
        var layout = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        layout.Children.Add(volumeGroup);
        layout.Children.Add(transportGroup);
        layout.Children.Add(fullscreenButton);

        var barContent = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            // The transparent top border reserves this space inside the backdrop.
            Margin = new Thickness(0, -HoverControlsRailInset, 0, 0),
        };
        Grid.SetRow(progressStrip, 0);
        Grid.SetRow(layout, 1);
        barContent.Children.Add(progressStrip);
        barContent.Children.Add(layout);
        return barContent;
    }

    private Border BuildPlaybackControlsBackdrop(bool fullscreen, TranslateTransform translate)
    {
        var backdrop = new Border { RenderTransform = translate };
        ApplyPlaybackControlsBackdrop(backdrop, fullscreen);
        return backdrop;
    }

    // One place for the bar's fullscreen/hoverbar styling: creating the window
    // and switching an existing one between modes both go through here.
    private void ApplyPlaybackControlsBackdrop(Border backdrop, bool fullscreen)
    {
        backdrop.Background = HoverControlsBackdropBrush(fullscreen);
        backdrop.Margin = new Thickness(0, fullscreen ? 0 : HoverControlsTopInset, 0, 0);
        backdrop.CornerRadius = new CornerRadius(fullscreen ? 12 : 0);
        backdrop.BorderBrush = HoverControlsBorderBrush(fullscreen);
        backdrop.BorderThickness = fullscreen ? new Thickness(1) : new Thickness(0, HoverControlsRailInset, 0, 0);
        backdrop.BackgroundSizing = fullscreen ? BackgroundSizing.CenterBorder : BackgroundSizing.InnerBorderEdge;
        backdrop.Child = BuildPlaybackBarLayout(fullscreen);
    }

    private Window EnsureEditorHoverControlsWindow()
    {
        var fullscreen = ViewModel?.IsVideoFullscreen == true;
        if (_editorHoverControlsWindow is not null)
        {
            if (_hoverControlsFullscreen != fullscreen && _hoverControlsBackdrop is { } existing)
            {
                HideEditorHoverControls(immediate: true);
                _hoverControlsFullscreen = fullscreen;
                _editorHoverControlsWindow.RequestedThemeVariant = fullscreen ? ThemeVariant.Default : ThemeVariant.Dark;
                _editorHoverControlsWindow.Classes.Set("hoverPlayback", !fullscreen);
                _editorHoverControlsWindow.Classes.Set("fullscreenPlayback", fullscreen);
                ApplyPlaybackControlsBackdrop(existing, fullscreen);
                existing.Height = double.NaN;
                existing.VerticalAlignment = VerticalAlignment.Stretch;
                SetHoverControlsOffset(HoverControlsHiddenOffset);
            }
            return _editorHoverControlsWindow;
        }
        _hoverControlsFullscreen = fullscreen;
        _hoverControlsVisibleFallback = false;

        var translate = new TranslateTransform { Y = fullscreen ? 0 : HoverControlsSlideDistance };
        var backdrop = BuildPlaybackControlsBackdrop(fullscreen, translate);
        _hoverControlsBackdrop = backdrop;
        _hoverControlsTranslate = translate;

        var root = new Border
        {
            Background = Brushes.Transparent,
            ClipToBounds = true,
            Child = backdrop
        };
        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            RequestedThemeVariant = fullscreen ? ThemeVariant.Default : ThemeVariant.Dark,
            Classes = { fullscreen ? "fullscreenPlayback" : "hoverPlayback" },
            ShowInTaskbar = false,
            CanResize = false,
            ShowActivated = false,
            Topmost = false,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            DataContext = DataContext,
            Content = root,
        };
        window.AddHandler(PointerPressedEvent, PlaybackControls_OnPointerPressed, RoutingStrategies.Tunnel, true);
        window.AddHandler(PointerReleasedEvent, PlaybackControls_OnPointerReleased, RoutingStrategies.Tunnel, true);
        window.AddHandler(PointerCaptureLostEvent, PlaybackControls_OnPointerCaptureLost, RoutingStrategies.Bubble, true);
        window.AddHandler(KeyDownEvent, MainWindow_OnKeyDown, RoutingStrategies.Tunnel);
        window.AddHandler(KeyUpEvent, MainWindow_OnKeyUp, RoutingStrategies.Tunnel);
        window.Opened += (_, _) =>
        {
            OverlayTransparencyDiagnostics.Log(window, "hover-bar");
            if (WindowsPlatformProfile.IsServer() && !_hoverControlsVisibleFallback)
            {
                _hoverControlsPerPixelOverlay?.Dispose();
                _hoverControlsPerPixelOverlay = new ServerPerPixelOverlay(window, root);
            }
            else if (!WindowsPlatformProfile.IsServer())
            {
                WindowTransparencyFallback.ApplyIfNeeded(window, backdrop.Background, b => backdrop.Background = b, "hover-bar");
            }
        };
        window.Closed += (_, _) =>
        {
            _hoverControlsPerPixelOverlay?.Dispose();
            _hoverControlsPerPixelOverlay = null;
            _hoverControlsTranslate = null;
            _hoverControlsBackdrop = null;
            // A closed Window can never be shown again. Forget it so the next
            // poll builds a fresh one, rather than throwing on Show and
            // backing off first.
            if (ReferenceEquals(_editorHoverControlsWindow, window))
            {
                StopHoverControlsAnimation();
                _hoverControlsSlidingOut = false;
                _editorHoverControlsWindow = null;
                _hoverControlsLastState = string.Empty;
            }
        };
        _editorHoverControlsWindow = window;
        return window;
    }

    private IBrush HoverControlsBackdropBrush(bool fullscreen)
    {
        if (!fullscreen) return new SolidColorBrush(Color.Parse(_hoverControlsVisibleFallback ? "#000000" : "#8C000000"));
        return _hoverControlsVisibleFallback
            ? AppThemeService.Brush("Surface_0B0F14", "#0B0F14")
            : AppThemeService.Brush("Surface_D90B1016", "#D90B1016");
    }

    private static IBrush HoverControlsBorderBrush(bool fullscreen) =>
        fullscreen ? AppThemeService.Brush("Text_26FFFFFF", "#26FFFFFF") : Brushes.Transparent;

    private void UpdateHoverControlsTheme()
    {
        if (_hoverControlsBackdrop is not { } backdrop) return;
        if (_editorHoverControlsWindow is { } window)
            window.RequestedThemeVariant = _hoverControlsFullscreen ? ThemeVariant.Default : ThemeVariant.Dark;
        backdrop.Background = HoverControlsBackdropBrush(_hoverControlsFullscreen);
        backdrop.BorderBrush = HoverControlsBorderBrush(_hoverControlsFullscreen);
        if (_editorHoverControlsWindow?.IsVisible == true && _hoverControlsPerPixelOverlay is { IsReady: true } mirror)
        {
            if (!mirror.Refresh()) UseVisibleHoverFallback("theme change mirror refresh failed");
        }
    }

    private void UseVisibleHoverFallback(string reason)
    {
        if (_editorHoverControlsWindow is not { } window || _hoverControlsBackdrop is not { } backdrop) return;
        LogHoverFailure(reason);
        _hoverControlsVisibleFallback = true;
        _hoverControlsPerPixelOverlay?.Dispose();
        _hoverControlsPerPixelOverlay = null;
        WindowTransparencyFallback.ApplyIfNeeded(window, backdrop.Background,
            brush => backdrop.Background = brush, "hover-bar mirror fallback");
    }

    private void EditorVideoView_OnVideoClicked(object? sender, EventArgs e)
    {
        if (ViewModel is not null) { ViewModel.IsSpotifyOverlaySelected = false; ViewModel.DeselectCapturedOverlays(); }
        PlayPauseButton_OnClick(this, new RoutedEventArgs());
    }

    private void SpotifyOverlayDeselect_OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is not { } deselect || _spotifyGesture is not null || _capturedGesture is not null) return;
        if (!deselect.IsSpotifyOverlaySelected && !deselect.IsCameraOverlaySelected && !deselect.IsPeripheralOverlaySelected) return;
        var visual = e.Source as Visual;
        if (visual?.FindAncestorOfType<Border>() == SpotifyOverlayEffectsCard ||
            visual?.GetVisualAncestors().OfType<Border>().Any(border => border == SpotifyOverlayEffectsCard) == true ||
            (e.Source as Control)?.DataContext is TrackLaneViewModel { IsOverlay: true }) return;
        ViewModel.IsSpotifyOverlaySelected = false;
        ViewModel.DeselectCapturedOverlays();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly struct CursorPoint
    {
        public readonly int X;
        public readonly int Y;
    }

    // Ground truth for the owned overlay windows. Avalonia's Window.IsVisible
    // and Window.Position are its OWN bookkeeping - they report back what we
    // last assigned, whether or not the native window ever agreed. Every
    // "the bar is showing per every state check but isn't on screen" symptom
    // comes from trusting those two over what the OS actually did, so the
    // hover-bar paths below check and drive the real hwnd instead.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect rect);

    // Minimised counts as visible to IsWindowVisible, and a minimised window's
    // rect is parked off every monitor - so anything picking a monitor from a
    // window rect has to ask this too. See ScreenForOverlay.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(CursorPoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private const uint GaRoot = 2;
    private const uint GwHwndPrev = 3;
    private const uint GwOwner = 4;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const long WsExNoActivate = 0x08000000L;
    private const long WsExTransparent = 0x00000020L;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    private const uint WdaNone = 0x00000000;
    // Excluded from capture entirely - the window still renders on the physical
    // display, it just isn't composited into anything that asks DWM for the
    // screen. Deliberately NOT the older WDA_MONITOR (0x01), which goes back to
    // Windows 7 but paints the window as a black rectangle in captures instead
    // of omitting it: a black box in the middle of a clip is worse than the
    // overlay simply being there.
    private const uint WdaExcludeFromCapture = 0x00000011;

    // Same call KeePassXC uses to keep its window out of screenshots. Requires
    // Windows 10 2004 (build 19041) - SupportedOSPlatformVersion here is 17763,
    // so on anything older this fails and the overlay captures as it always
    // did. Applied on every show rather than once at construction: the setting
    // is live, and the flag has to be cleared again when it's turned off.
    private static void ApplyCaptureExclusion(Window? window, bool exclude)
    {
        var handle = NativeHandleOf(window);
        if (handle == IntPtr.Zero) return;
        if (!SetWindowDisplayAffinity(handle, exclude ? WdaExcludeFromCapture : WdaNone) && exclude)
        {
            AppLog.Debug($"Overlay capture exclusion unavailable (needs Windows 10 build 19041): error={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}.");
        }
    }

    private static IntPtr NativeHandleOf(Window? window) =>
        window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    // Clicking anything in an overlay would otherwise activate that window,
    // which deactivates the main window - and the main window's Deactivated
    // handler takes the overlays down. The click landed on a bar that was
    // being hidden underneath it, so it read as a flash and the button had to
    // be pressed a second time. WS_EX_NOACTIVATE means clicking never moves
    // activation in the first place; mouse input still routes normally, it
    // just doesn't steal focus.
    private static bool MakeWindowNonActivating(Window window, out int error)
    {
        error = 0;
        var handle = NativeHandleOf(window);
        if (handle == IntPtr.Zero) return false;
        var exStyle = (long)GetWindowLongPtr(handle, GwlExStyle);
        if ((exStyle & WsExNoActivate) != 0) return true;
        SetWindowLongPtr(handle, GwlExStyle, (IntPtr)(exStyle | WsExNoActivate));
        error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        var updated = (long)GetWindowLongPtr(handle, GwlExStyle);
        if ((updated & WsExNoActivate) == 0) return false;
        var positioned = SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged);
        if (!positioned) error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        return positioned;
    }

    // WS_EX_TRANSPARENT on top of the above: the clip overlay's window now
    // stretches from the badge out to the screen edge to give the slide a
    // runway, and most of that strip is empty and fully transparent. Without
    // this it would still hit-test, so for the couple of seconds the overlay is
    // up, clicks landing in that empty strip would hit nothing instead of
    // reaching the window underneath. Purely decorative window, no input to
    // lose by making the whole thing click-through.
    private static void MakeWindowClickThrough(Window window)
    {
        var handle = NativeHandleOf(window);
        if (handle == IntPtr.Zero) return;
        var exStyle = (long)GetWindowLongPtr(handle, GwlExStyle);
        if ((exStyle & WsExTransparent) != 0) return;
        SetWindowLongPtr(handle, GwlExStyle, (IntPtr)(exStyle | WsExTransparent));
    }


    // When the UI started believing in playback that LibVLC has not delivered.
    private long _playbackMismatchSince;

    private bool PlaybackStateMismatched()
    {
        var state = _playback?.VideoPlayer.State;
        if (state is not (VLCState.Paused or VLCState.Stopped))
        {
            _playbackMismatchSince = 0;
            return false;
        }
        var now = Stopwatch.GetTimestamp();
        if (_playbackMismatchSince == 0) _playbackMismatchSince = now;
        if (Stopwatch.GetElapsedTime(_playbackMismatchSince, now) < TimeSpan.FromMilliseconds(500)) return false;
        _playbackMismatchSince = 0;
        return true;
    }

    private void SyncPlaybackPosition()
    {
        if (ViewModel is null || _playback is null) return;
        if (_timelineDragMode != TimelineDragMode.None) return;
        // See ApplyTimelineSeekAsync - the drag guard above is already off while
        // the settling seek runs, and the paused branch below would drag the
        // playhead back to the pre-seek position mid-flight.
        if (_editorSeekInFlight)
        {
            // Target feedback belongs to this seek. Do not run UI stopwatch
            // until native presentation confirms that playback resumed.
            UpdateTimelineChrome();
            return;
        }
        if (_playback.Duration > TimeSpan.Zero && IsPlausibleDuration(_playback.Duration, ViewModel.Duration))
        {
            ViewModel.SetDuration(_playback.Duration);
        }
        if (!ViewModel.IsPlaying) _playbackMismatchSince = 0;
        else if (PlaybackStateMismatched())
        {
            // The button must never claim playback that is not happening, and
            // the paused branch below then keeps the playhead on the real frame.
            AppLog.Info($"Editor playback state mismatch: ui=playing, vlc={_playback.VideoPlayer.State}, position={_playback.Position.TotalSeconds:0.###}s; showing paused.");
            _editorSeekResumeIntent = false;
            ViewModel.IsPlaying = false;
            _playbackTimer.Stop();
        }
        if (ViewModel.IsPlaying)
        {
            ViewModel.CurrentTime = SmoothPlaybackPosition();
            // Rides this tick rather than owning a timer: it throttles itself
            // and does nothing above 1x. See PlaybackSession.MonitorSlowRateStall.
            _playback.MonitorSlowRateStall();
        }
        else
        {
            var position = _playback.Position;
            if (_pauseHoldPosition is { } hold && (position - hold).Duration() <= PauseHoldTolerance) position = hold;
            else _pauseHoldPosition = null;
            ViewModel.CurrentTime = position;
            SetPlayheadBase(ViewModel.CurrentTime);
            _playback.EnsurePausedIfNeeded();
        }
        UpdateTimelineChrome();
        // Only auto-stops at TrimEnd for a play session that started at/before
        // it (see _trimEndGuardArmed) - a session explicitly started past
        // TrimEnd (user seeked there and hit play) is left alone so the
        // footage after the trim-out point can still be previewed.
        // The end of the media is a stop point for every session, and is
        // checked against libvlc's own time as well: the playhead can trail it,
        // and libvlc reaching end-of-media closes its video output - the
        // picture flashed black at the end of a clip.
        var mediaStop = ParkableTime(ViewModel.Duration);
        var stop = _trimEndGuardArmed && ViewModel.TrimEnd > TimeSpan.Zero ? ParkableTime(ViewModel.TrimEnd) : mediaStop;
        var reachedStop = ViewModel.Duration > TimeSpan.Zero &&
            (ViewModel.CurrentTime >= stop || (stop >= mediaStop && _playback.Position >= mediaStop));
        if (reachedStop)
        {
            _playback.Pause();
            _ = _playback.SeekAsync(stop);
            ViewModel.CurrentTime = stop;
            SetPlayheadBase(ViewModel.CurrentTime);
            ViewModel.IsPlaying = false;
            _playbackTimer.Stop();
            _endedAtTrimBoundary = true;
        }
        else if (_playback.IsEnded)
        {
            // LibVLC ends video independently from the WASAPI mixer. Stop the
            // mixer too before leaving the editor in its ended state; otherwise
            // its buffered audio can overlap the next seek/play.
            _playback.Pause();
            ViewModel.IsPlaying = false;
            _playbackTimer.Stop();
            _endedAtTrimBoundary = true;
        }
    }

    // Where along the clip the pointer currently is, ignoring any grab offset.
    private double PointerMilliseconds(PointerEventArgs e)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return 0;
        var width = Math.Max(1, TimelineSurface.Bounds.Width);
        return ViewModel.Duration.TotalMilliseconds * Math.Clamp(e.GetPosition(TimelineSurface).X / width, 0, 1);
    }

    // Captured when a trim handle is grabbed, so the boundary moves WITH the
    // pointer rather than jumping to it - see _trimDragGrabOffsetMs.
    private double TrimGrabOffsetMs(PointerEventArgs e, TimeSpan boundary) =>
        boundary.TotalMilliseconds - PointerMilliseconds(e);

    private void UpdateTimelineFromPointer(PointerEventArgs e, TimelineDragMode mode)
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        var point = e.GetPosition(TimelineSurface);
        var width = Math.Max(1, TimelineSurface.Bounds.Width);
        var time = TimeSpan.FromMilliseconds(ViewModel.Duration.TotalMilliseconds * Math.Clamp(point.X / width, 0, 1));
        // Trim drags carry the grab offset; the playhead does not (clicking the
        // surface means "seek here", so it is always zero for that mode).
        var trimTime = TimeSpan.FromMilliseconds(Math.Clamp(
            PointerMilliseconds(e) + _trimDragGrabOffsetMs, 0, ViewModel.Duration.TotalMilliseconds));
        switch (mode)
        {
            case TimelineDragMode.TrimStart:
                ViewModel.TrimStart = trimTime;
                ViewModel.CurrentTime = ViewModel.TrimStart;
                ResetPlayheadClockAfterSeek(ViewModel.CurrentTime);
                break;
            case TimelineDragMode.TrimEnd:
                ViewModel.TrimEnd = trimTime;
                ViewModel.CurrentTime = ViewModel.TrimEnd;
                ResetPlayheadClockAfterSeek(ViewModel.CurrentTime);
                break;
            case TimelineDragMode.Playhead:
                ViewModel.CurrentTime = time;
                ResetPlayheadClockAfterSeek(time);
                break;
        }

        UpdateTimelineChrome();
    }

    private async Task ApplyTimelineSeekAsync(TimeSpan time, bool resumePlayback)
    {
        if (ViewModel is null || ViewModel.IsSelectedSpotifyProcessing) return;
        time = ParkableTime(time);
        resumePlayback = TimelineSeekResumePolicy.Resolve(resumePlayback, _editorSeekResumeIntent);
        _editorSeekResumeIntent = resumePlayback;
        // Clicking the same frame again while its seek is still settling must
        // join that seek, not cancel and restart it. Deliberately a frame-tight
        // window: a click anywhere else is a real, different seek.
        if (_editorSeekInFlight && _editorSeekCts is { IsCancellationRequested: false } &&
            _editorSeekTargetResume == resumePlayback &&
            Math.Abs((_editorSeekTarget - time).TotalMilliseconds) <= 20)
        {
            ViewModel.CurrentTime = time;
            SetPlayheadBase(time);
            return;
        }
        _editorSeekCts?.Cancel();
        _editorSeekCts?.Dispose();
        var seekCts = new CancellationTokenSource();
        _editorSeekCts = seekCts;
        _editorSeekTarget = time;
        _editorSeekTargetResume = resumePlayback;
        _endedAtTrimBoundary = false;
        _pauseHoldPosition = null;
        ViewModel.CurrentTime = time;
        // Render requested position immediately, then hold it until native
        // presentation and transport resume agree.
        SetPlayheadBase(time);
        // Start the chunk for the landing point extracting before the video
        // seek, not after it - a cold chunk reads as silence (see
        // ChunkedAudioReader.Read), which would look exactly like the audio
        // lagging the picture in even though both were released together.
        // Accepted transport targets own audio preparation.
        var seekResult = PlaybackSeekResult.Failed;
        // Playback is committed (picture landed, video unpaused, audio
        // anchored) well before the seek completes: completion waits for
        // libvlc's time to move, which it reports on a ~250ms grid. Holding
        // the playhead until then froze it and then snapped it to that grid,
        // and it suspended SyncPlaybackPosition's end-of-range stop - near the
        // end of a clip libvlc reached end-of-file first, tore its decoder
        // down, and the picture went grey until the next click.
        var committedPlaying = false;
        var settled = false;
        Action<TimeSpan>? committed = resumePlayback
            ? landed => Dispatcher.UIThread.Post(() =>
            {
                if (settled || _editorSeekCts != seekCts || ViewModel is null) return;
                committedPlaying = true;
                _editorSeekInFlight = false;
                _editorSeekResumeIntent = true;
                StartPlayheadClock(landed);
                ViewModel.IsPlaying = true;
                _playbackTimer.Start();
            })
            : null;
        if (_playback is not null)
        {
            try
            {
                // TimelineSurface_OnPointerReleased deliberately clears
                // _timelineDragMode BEFORE awaiting this, so the drag can't keep
                // following the pointer during the seek. That also drops
                // SyncPlaybackPosition's drag guard, though, and its paused
                // branch writes CurrentTime straight from _playback.Position -
                // so a 16ms timer tick landing mid-seek would yank the playhead
                // back to where the video hasn't left yet. This flag keeps the
                // timer off the position for the seek's duration without
                // restoring the drag.
                _editorSeekInFlight = true;
                seekResult = await _playback.SeekAsync(time, resumePlayback, seekCts.Token, committed);
            }
            catch (OperationCanceledException)
            {
                settled = true;
                return;
            }
            finally
            {
                if (_editorSeekCts == seekCts)
                {
                    _editorSeekInFlight = false;
                }
            }
        }
        settled = true;
        if (_editorSeekCts != seekCts) return;
        if (resumePlayback && seekResult.Resumed)
        {
            // Already running from the commit; re-anchoring to libvlc's
            // coarse time here is what made the playhead snap.
            if (!committedPlaying)
            {
                _editorSeekResumeIntent = true;
                StartPlayheadClock(_playback?.Position ?? time);
                ViewModel.IsPlaying = true;
                _playbackTimer.Start();
            }
        }
        else
        {
            _editorSeekResumeIntent = false;
            SetPlayheadBase(_playback?.Position ?? time);
            ViewModel.IsPlaying = false;
            _playbackTimer.Stop();
        }
        UpdateTimelineChrome();
    }

    private void UpdateTimelineChrome()
    {
        if (ViewModel is null || ViewModel.Duration <= TimeSpan.Zero) return;
        var width = Math.Max(1, TimelineSurface.Bounds.Width);
        var height = Math.Max(1, TimelineSurface.Bounds.Height);
        var start = ViewModel.TrimStart.TotalMilliseconds / ViewModel.Duration.TotalMilliseconds * width;
        var end = ViewModel.TrimEnd.TotalMilliseconds / ViewModel.Duration.TotalMilliseconds * width;
        var playhead = ViewModel.CurrentTime.TotalMilliseconds / ViewModel.Duration.TotalMilliseconds * width;

        // The lanes now have intentional fixed heights (video 42, audio 56),
        // not UniformGrid's equal split. Read the actual video lane height so
        // trim rails stop exactly at the filmstrip instead of bleeding into
        // the first audio track.
        var videoLaneHeight = ViewModel.TimelineTracks.FirstOrDefault(track => track.IsVideo)?.LaneHeight ?? 0;
        TimelineMarkers.Width = width;
        TimelineMarkers.Height = videoLaneHeight;
        TimelineMarkers.Duration = ViewModel.Duration;
        TimelineMarkers.VideoTrackHeight = videoLaneHeight;
        TimelineMarkers.Markers = ViewModel.SelectedAutoClipMarkers;
        PositionTimedEffectTrack(videoLaneHeight);

        // Width of the visible pill, which is NOT the handle Border's own width -
        // that is deliberately wider and transparent to make the handle easier to
        // grab (see the XAML). All the placement below works in terms of the pill,
        // then shifts the Border by the padding either side of it so the pill still
        // lands exactly on the trim boundary. Must match Border.trimBar's Width.
        const double barWidth = 11;
        var hitPadding = Math.Max(0, (TrimEndHandle.Width - barWidth) / 2);

        // CENTERED on the boundary, like the playhead - not offset to the
        // excluded side of it, which is what the old "bracket hugging the range
        // from outside" placement did. The lanes shade [0, start] and
        // [end, width] (TimelineLaneControl.DrawTrimShade), so an outside-hugging
        // start rail sat entirely to the LEFT of where the shading actually
        // ends, and the end rail entirely to the right: each read as sitting
        // beside its own boundary rather than on it, by its full width.
        // The zoom ScrollViewer clips anything outside the timeline content.
        // Keep the visible pill inside at the two extreme boundaries; all
        // interior positions remain centred exactly on their trim time.
        var maxBarLeft = Math.Max(0, width - barWidth);
        var startLeft = Math.Clamp(start - barWidth / 2, 0, maxBarLeft);
        Canvas.SetLeft(TrimStartHandle, startLeft - hitPadding);
        Canvas.SetTop(TrimStartHandle, 0);
        TrimStartHandle.Height = videoLaneHeight;

        var endLeft = Math.Clamp(end - barWidth / 2, 0, maxBarLeft);
        Canvas.SetLeft(TrimEndHandle, endLeft - hitPadding);
        Canvas.SetTop(TrimEndHandle, 0);
        TrimEndHandle.Height = videoLaneHeight;

        // Clamp the POSITION, then centre both parts on it - exactly like the
        // trim pills above. Clamping the line's own left edge into
        // [0, width - lineWidth] while the cap was placed unclamped pulled the
        // two apart at both extremes: at time 0 the clamp shoved the line half
        // its width to the right while the cap stayed put, so the marker came
        // apart into a triangle and a line that no longer met. They are one
        // object and have to be positioned as one.
        var playheadCenter = Math.Clamp(playhead, 0, width);
        Canvas.SetLeft(TimelinePlayhead, playheadCenter - TimelinePlayhead.Width / 2);
        // Extend beyond both edges so fractional layout never leaves the
        // playhead visibly short of the final audio lane.
        TimelinePlayhead.Height = height + 16;
        Canvas.SetTop(TimelinePlayhead, -8);
        Canvas.SetLeft(PlayheadCap, playheadCenter - 8);
        Canvas.SetTop(PlayheadCap, -12);
        KeepTimelinePlayheadVisible(playheadCenter);
    }

    private void TimelineMarker_OnActivated(object? sender, TimelineMarkerActivatedEventArgs e)
    {
        if (ViewModel is null) return;
        var resume = ViewModel.IsPlaying;
        _ = ApplyTimelineSeekAsync(TimeSpan.FromSeconds(e.Marker.OffsetSeconds), resume);
    }

    private void KeepTimelinePlayheadVisible(double playheadCenter)
    {
        if (_timelineZoom <= TimelineMinimumZoom) return;
        // The user just put the viewport somewhere. Dragging it back to the
        // playhead is what made a zoom look like it had picked its own spot.
        if (DateTime.UtcNow.Ticks < _timelineViewportHeldUntilTicks) return;
        var viewportWidth = TimelineViewportWidth();
        if (viewportWidth <= 0) return;

        var offset = TimelineScrollViewer.Offset.X;
        var padding = Math.Min(80, viewportWidth * 0.15);
        var target = offset;
        if (playheadCenter < offset + padding) target = playheadCenter - padding;
        else if (playheadCenter > offset + viewportWidth - padding) target = playheadCenter - viewportWidth + padding;
        target = Math.Clamp(target, 0, Math.Max(0, TimelineContent.Bounds.Width - viewportWidth));
        if (Math.Abs(target - offset) > 0.5)
            TimelineScrollViewer.Offset = new Vector(target, TimelineScrollViewer.Offset.Y);
    }

    private void StartPlayheadClock(TimeSpan time)
    {
        _playheadBaseTime = time < TimeSpan.Zero ? TimeSpan.Zero : time;
        _trimEndGuardArmed = ViewModel is null
            || ViewModel.TrimEnd <= TimeSpan.Zero
            || _playheadBaseTime <= ViewModel.TrimEnd + TrimBoundaryTolerance;
        _playheadClock.Restart();
    }

    private void SetPlayheadBase(TimeSpan time)
    {
        _playheadBaseTime = time < TimeSpan.Zero ? TimeSpan.Zero : time;
        _playheadClock.Reset();
    }

    // Rate changes preserve the current media position but start a new elapsed
    // interval. Unlike StartPlayheadClock, this must not change trim-boundary
    // intent for the active play session.
    private void RebasePlayheadClock(TimeSpan time)
    {
        _playheadBaseTime = time < TimeSpan.Zero ? TimeSpan.Zero : time;
        _playheadClock.Restart();
    }

    private TimeSpan SmoothPlaybackPosition()
    {
        if (ViewModel is null) return _playheadBaseTime;
        var position = _playheadBaseTime + TimeSpan.FromTicks(
            (long)(_playheadClock.Elapsed.Ticks * ViewModel.ClipSpeed));
        if (ViewModel.Duration > TimeSpan.Zero && position > ViewModel.Duration) return ViewModel.Duration;
        return position;
    }

    // Called from App.axaml.cs right after DataContext is assigned but before the
    // window is shown - applying saved bounds on the Opened event (after the
    // window already rendered once at its XAML-default size) caused a visible
    // flash-then-resize on every launch.
    internal void ApplySavedWindowBounds()
    {
        if (ViewModel is null) return;
        var settings = ViewModel.Settings;
        if (settings.WindowWidth >= MinWidth && settings.WindowHeight >= MinHeight)
        {
            Width = settings.WindowWidth;
            Height = settings.WindowHeight;
        }

        if (settings.WindowX is double windowX && settings.WindowY is double windowY)
        {
            Position = new PixelPoint((int)windowX, (int)windowY);
        }

        if (settings.IsWindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowBounds()
    {
        if (ViewModel is null) return;
        var settings = ViewModel.Settings;
        if (ViewModel.IsVideoFullscreen)
        {
            settings.IsWindowMaximized = _preFullscreenWindowState == WindowState.Maximized;
            return;
        }
        settings.IsWindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            settings.WindowX = Position.X;
            settings.WindowY = Position.Y;
            settings.WindowWidth = Bounds.Width;
            settings.WindowHeight = Bounds.Height;
        }
    }

    private enum TimelineDragMode
    {
        None,
        Playhead,
        TrimStart,
        TrimEnd
    }

    private readonly record struct TimelineGesture(TimelineDragMode Mode, bool WasPlaying, long Generation);

    private static async Task<ProcessResult> RunProcessAsync(string fileName, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(FfmpegPathResolver.Resolve(fileName))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = FfmpegPathResolver.WorkingDirectory,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null) return new ProcessResult(-1, string.Empty, "Failed to start process.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await outputTask, await errorTask);
    }

    // Same as RunProcessAsync, but built for ffmpeg specifically - reads stdout
    // line by line instead of buffering it all, watching for the "-progress
    // pipe:1" key=value lines BuildExportArguments already asks ffmpeg to emit
    // (one "out_time_us=<microseconds>" per encoded chunk) to report real
    // percentage progress back to the caller instead of an indefinite spinner.
    internal static async Task<ProcessResult> RunProcessWithProgressAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan totalDuration,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        bool background = false)
    {
        var startInfo = new ProcessStartInfo(FfmpegPathResolver.Resolve(fileName))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = FfmpegPathResolver.WorkingDirectory,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null) return new ProcessResult(-1, string.Empty, "Failed to start process.");

        // Share encodes run while the user may well be mid-game with the
        // replay buffer recording, so they yield rather than compete. Export
        // and Save Trim are deliberate foreground actions the user is sitting
        // and waiting on, so they keep normal priority.
        if (background)
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* already exited, or the OS refused - not worth failing the encode over */ }
        }

        var errorTask = process.StandardError.ReadToEndAsync();
        var outputBuilder = new System.Text.StringBuilder();

        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(cancellationToken)) is not null)
            {
                outputBuilder.AppendLine(line);
                if (progress is not null && totalDuration > TimeSpan.Zero && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan("out_time_us=".Length), out var microseconds))
                {
                    progress.Report(Math.Clamp(microseconds / 1000.0 / totalDuration.TotalMilliseconds, 0, 1));
                }
            }

            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            await process.WaitForExitAsync();
            await errorTask;
            return new ProcessResult(-1, outputBuilder.ToString(), "Cancelled.");
        }

        return new ProcessResult(process.ExitCode, outputBuilder.ToString(), await errorTask);
    }

    private static (Window Window, ProgressBar Bar, TextBlock Status, TextBlock Percent, TextBlock Eta) CreateProgressDialog(string titleBarLabel, string heading, Action onCancel)
    {
        var (window, body) = CreateChromelessDialog(titleBarLabel);

        var statusText = new TextBlock { Text = heading, Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"), FontSize = 13 };
        // Fixed-width slot for the live percentage so its digit count changing
        // (4% -> 45% -> 100%) can never shift the divider/ETA sitting after it.
        var percentText = new TextBlock { Text = string.Empty, Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"), FontSize = 13, Width = 38, Margin = new Avalonia.Thickness(5, 0, 0, 0) };
        var etaText = new TextBlock { Text = string.Empty, Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"), FontSize = 13, IsVisible = false };
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 6,
            CornerRadius = new Avalonia.CornerRadius(3),
            IsIndeterminate = true
        };
        var cancelButton = new Button { Content = "Cancel", Width = 100, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        cancelButton.Click += (_, _) =>
        {
            cancelButton.IsEnabled = false;
            statusText.Text = "Cancelling...";
            onCancel();
        };

        body.Children.Add(new TextBlock
        {
            Text = titleBarLabel,
            Foreground = AppThemeService.Brush("Text_EDF4FB", "#EDF4FB"),
            FontWeight = Avalonia.Media.FontWeight.Bold,
            FontSize = 18
        });
        // Status and ETA share one line ("Exporting clip... 45% | Estimated:
        // 12s") - the divider tracks the ETA's own visibility so it only shows
        // once there's an estimate to divide from.
        var divider = new Border { Width = 1, Height = 14, Background = Avalonia.Media.Brush.Parse("#26FFFFFF"), Margin = new Avalonia.Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center };
        divider.Bind(IsVisibleProperty, etaText.GetObservable(IsVisibleProperty));

        body.Children.Add(progressBar);
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { statusText, percentText, divider, etaText }
        });
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancelButton } });

        return (window, progressBar, statusText, percentText, etaText);
    }

    internal static string FormatEta(TimeSpan remaining)
    {
        if (remaining.TotalSeconds < 1) return "less than a second";
        return remaining.TotalSeconds < 60
            ? $"{remaining.TotalSeconds:0}s"
            : $"{(int)remaining.TotalMinutes}m {remaining.Seconds:00}s";
    }

    internal static string FormatDownloadSpeed(double? bytesPerSecond)
    {
        if (bytesPerSecond is not { } rate || rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate)) return string.Empty;
        return $"{rate / 1024d / 1024d:0.0} MB/s";
    }

    // Shared chrome for every small utility popup (confirm/message/rename) -
    // a plain Window here used the OS's own title bar (minimize/maximize/close,
    // usually light-themed on Windows), which looked jarring against the rest
    // of the app's own dark, chromeless windows (see CreateUpdateDialog). This
    // gives every popup the same opaque rounded card and centered chrome as
    // the Share popup - no native title bar, movement, or square corners.
    private static (Window Window, Panel Body) CreateChromelessDialog(string titleBarLabel, bool centerTitle = true)
    {
        var window = new Window
        {
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Avalonia.Media.Brushes.Transparent,
            WindowDecorations = WindowDecorations.None,
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = -1,
            TransparencyLevelHint = new[] { Avalonia.Controls.WindowTransparencyLevel.Transparent }
        };

        var titleBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Height = 56
        };
        // Centred: the shouty all-caps banner the progress and share dialogs
        // still use. Left: a normal window title, which is what a confirm gets
        // now that it no longer repeats the same string as a body heading
        // directly underneath.
        var titleText = new TextBlock
        {
            Text = centerTitle ? titleBarLabel.ToUpperInvariant() : titleBarLabel,
            Foreground = AppThemeService.Brush("Text_D8E4F2", "#D8E4F2"),
            FontSize = centerTitle ? 17 : 15,
            FontWeight = centerTitle ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.SemiBold,
            HorizontalAlignment = centerTitle ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = centerTitle ? new Avalonia.Thickness(-2, 0, 0, 0) : new Avalonia.Thickness(20, 0, 0, 0),
            IsHitTestVisible = false
        };
        if (centerTitle) Grid.SetColumnSpan(titleText, 3);
        titleBar.Children.Add(titleText);

        var closeButton = new Button
        {
            Classes = { "dialogClose" },
            Content = "✕",
            Width = 52,
            Height = 56,
            Margin = new Avalonia.Thickness(0),
            FontSize = 12,
            CornerRadius = new CornerRadius(0, 11, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        closeButton.Click += (_, _) => window.Close();
        Grid.SetColumn(closeButton, 2);
        titleBar.Children.Add(closeButton);

        var body = new StackPanel { Margin = new Avalonia.Thickness(28, 24, 28, 28), Spacing = 24 };

        var header = new Border
        {
            Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            Child = titleBar
        };
        var layout = new DockPanel { LastChildFill = true, Children = { header, body } };
        var shell = new Border
        {
            Background = AppThemeService.Brush("Surface_111920", "#111920"),
            BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = layout
        };
        window.Content = shell;
        DockPanel.SetDock(header, Dock.Top);

        window.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == Key.Escape) window.Close();
        };

        return (window, body);
    }

    private static Window CreateDialog(string title, string message, bool showCancel, string confirmLabel = "Delete", bool destructive = true, Control? content = null)
    {
        var (window, body) = CreateChromelessDialog(title, centerTitle: false);
        // The heading used to be repeated here at 18px directly under the
        // title bar's copy of the same string, so every confirm read
        // "SAVE TRIM?" above "Save trim?". The title bar keeps it.
        if (body is StackPanel stack) stack.Spacing = 16;

        var ok = new Button
        {
            Content = showCancel ? confirmLabel : "OK",
            // MinWidth, not Width: "Save Trim" and "Replace file" were both
            // being squeezed into the 100px a fixed width gave them.
            MinWidth = 104,
            Height = 36,
            Padding = new Avalonia.Thickness(16, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (showCancel && destructive)
        {
            ok.Background = AppThemeService.Brush("Semantic_D95B62", "#D95B62");
            ok.Foreground = Avalonia.Media.Brush.Parse("#FFFFFF");
        }
        else
        {
            ok.Classes.Add("primaryButton");
        }
        ok.Click += (_, _) => window.Close(true);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Avalonia.Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };

        if (showCancel)
        {
            var cancel = new Button { Content = "Cancel", MinWidth = 104, Height = 36, Padding = new Avalonia.Thickness(16, 0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
            cancel.Click += (_, _) => window.Close(false);
            buttons.Children.Add(cancel);
        }

        buttons.Children.Add(ok);

        // A dialog whose content says everything (the delete confirm) passes no
        // message; an empty TextBlock would still claim a row and its spacing.
        if (!string.IsNullOrEmpty(message))
        {
            body.Children.Add(new TextBlock
            {
                Text = message,
                Foreground = AppThemeService.Brush("Text_8EA1B6", "#8EA1B6"),
                FontSize = 13,
                LineHeight = 19,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
        }
        if (content is not null) body.Children.Add(content);
        body.Children.Add(buttons);

        return window;
    }

    // What the confirm actually costs, so "this can't be undone" is not the
    // only thing the user has to go on.
    //
    // Sizes are estimates and say so: Save Trim re-encodes at a quality target
    // (see BuildTrimArguments), so the only honest prediction is the source
    // scaled by how much of it survives.
    private Control? BuildTrimSummary()
    {
        if (ViewModel is not { } vm) return null;

        var rows = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("58,*"),
            RowSpacing = 6,
            ColumnSpacing = 12
        };

        void AddRow(string label, string value)
        {
            var index = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            var name = new TextBlock
            {
                Text = label,
                Foreground = AppThemeService.Brush("Text_6B7C8C", "#6B7C8C"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(name, index);
            rows.Children.Add(name);

            var text = new TextBlock
            {
                Text = value,
                Foreground = AppThemeService.Brush("Text_D2DEEC", "#D2DEEC"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(text, index);
            Grid.SetColumn(text, 1);
            rows.Children.Add(text);
        }

        AddRow("Length", $"{vm.DurationLabel}  \u2192  {vm.ExportLengthLabel}");
        if (vm.HasTrimSizeEstimate)
        {
            AddRow("Size", $"{FormatEstimatedSize(vm.SelectedSizeBytes)}  \u2192  ~{FormatEstimatedSize(vm.TrimEstimatedBytes)}");
        }

        var stack = new StackPanel { Spacing = 12 };

        // Freed space leads. It was the last and faintest line, which is
        // backwards - it is the number the question "how much do I save?" is
        // actually asking for, and the before/after pairs below are the
        // working behind it.
        if (vm.HasTrimSizeEstimate && vm.TrimSavedBytes > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"Frees ~{FormatEstimatedSize(vm.TrimSavedBytes)}",
                Foreground = AppThemeService.Brush("AccentBrush", "#5864E8"),
                FontSize = 16,
                FontWeight = Avalonia.Media.FontWeight.SemiBold
            });
            stack.Children.Add(new Border
            {
                Height = 1,
                Background = AppThemeService.Brush("Surface_232F3A", "#232F3A")
            });
        }

        stack.Children.Add(rows);

        return new Border
        {
            Background = AppThemeService.Brush("Surface_0C1319", "#0C1319"),
            BorderBrush = AppThemeService.Brush("Surface_232F3A", "#232F3A"),
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Avalonia.Thickness(16, 14),
            Child = stack
        };
    }

    // FormatFileSize's 0.## is right for a real file on disk. These are
    // predictions, and "145.16 MB -> about 35.53 MB" claims a precision the
    // re-encode cannot deliver, so anything over ten units rounds to whole.
    private static string FormatEstimatedSize(long bytes)
    {
        double value = bytes;
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var text = value >= 10 || unit == 0 ? value.ToString("0") : value.ToString("0.#");
        return $"{text} {units[unit]}";
    }

    private static bool IsTypingInTextInput(object? source)
    {
        return source is TextBox;
    }

    private void ApplyCaptureBounds()
    {
        if (ViewModel is null) return;
        if (ViewModel.IsDesktopCapture)
        {
            var monitor = DesktopMonitorService.Resolve(ViewModel.Settings.ReplayDesktopMonitorDeviceName);
            ViewModel.ReplayCaptureX = monitor.X;
            ViewModel.ReplayCaptureY = monitor.Y;
            ViewModel.ReplayCaptureWidth = monitor.Width;
            ViewModel.ReplayCaptureHeight = monitor.Height;
            return;
        }

        var primary = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (primary is null) return;
        ViewModel.ReplayCaptureX = primary.Bounds.X;
        ViewModel.ReplayCaptureY = primary.Bounds.Y;
        ViewModel.ReplayCaptureWidth = primary.Bounds.Width;
        ViewModel.ReplayCaptureHeight = primary.Bounds.Height;
    }

    private void ResetPlayheadClockAfterSeek(TimeSpan time)
    {
        if (ViewModel?.IsPlaying == true)
        {
            StartPlayheadClock(time);
        }
        else
        {
            SetPlayheadBase(time);
        }
    }

    internal sealed record ProcessResult(int ExitCode, string Output, string Error);
}
