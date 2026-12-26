using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClypDat.App.Controls;
using ClypDat.App.Converters;
using ClypDat.App.Services;
using ClypDat.Capture.Abstractions;
using ClypDat.Core.Settings;

using System.Text.Json;

namespace ClypDat.App.ViewModels;

public enum EditorSidebarSection
{
    Info,
    Effects,
    Overlays,
    Export,
    Stats
}


internal readonly record struct LibraryStartupDateMarker(string Text, int FirstVisibleIndex, int Count);

public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly SteamGameLibrary _steamGames = SteamGameLibrary.Shared;
    private const int CurrentThumbnailStartFrameVersion = 1;
    private const int CurrentThumbnailCacheCleanupVersion = 1;
    private readonly MediaProbeService _mediaProbe = new();
    // One probe per clip at a time, shared by clicks, the library sweep, the
    // folder watcher and post-save processing - see ClipMetadataHydrator.
    private readonly ClipMetadataHydrator _clipMetadata;
    private readonly ClipOpenFlow _clipOpenFlow;
    // Shared rather than a second instance: constructing one starts a cache prune.
    internal MediaProbeService MediaProbe => _mediaProbe;
    private readonly LibraryCacheStore _libraryCache = new();
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _libraryHydrationCts;
    private CancellationTokenSource? _waveformCts;
    private CancellationTokenSource? _thumbnailRegenCts;
    private CancellationTokenSource? _filmstripCts;
    private int _filmstripRequestVersion;
    private CancellationTokenSource? _backgroundFilmstripCts;
    private CancellationTokenSource? _backgroundWaveformCts;
    // Which clip the live _waveformCts belongs to. Without it, the re-entrant
    // OpenMedia calls (see isSameClipRebuild there) cancelled a decode that was
    // most of the way through for the SAME clip and started it over, so the
    // waveform restarted from empty every time hydration caught up with the
    // open clip.
    private string _waveformLoadPath = string.Empty;
    // Size and mtime of the file the lanes' CURRENT peaks were decoded from.
    // Save Trim replaces a clip with a shorter one at the same path while the
    // editor stays open on it, and the rebuild that follows carries the painted
    // peaks over rather than blanking them (see OpenMedia's carriedPeaks) - so
    // without this the timeline kept drawing the pre-trim waveform, full length,
    // against a clip that no longer had that audio in it, for the rest of the
    // editor session.
    private (long SizeBytes, long WriteTicks) _timelinePeaksSource;
    // Start paused until first detector result arrives, so startup cannot
    // briefly launch ffmpeg before a foreground game is known.
    private bool _gameIsActive = true;
    // Set when a hydration pass was skipped because a game was running, so it
    // can be picked up once the game exits - see HydrateLibraryClipsAsync.
    private bool _libraryHydrationDeferredForGame;
    private FileSystemWatcher? _libraryWatcher;
    private DispatcherTimer? _libraryFolderRetryTimer;
    private readonly DispatcherTimer _libraryRefreshDebounce;
    // Typing in the font box resolves per keystroke; persisting waits for a pause.
    private readonly DispatcherTimer _appFontFamilySave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private string? _appFontFamilyDraft;
    private readonly DispatcherTimer _clipNotReadyMessageTimer;
    private readonly DispatcherTimer _libraryCacheWriteTimer;
    private readonly DispatcherTimer _relativeDateRefreshTimer;
    private CancellationTokenSource? _cachedLibraryRestoreCts;
    private readonly TaskCompletionSource _libraryReadyForReveal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isRestoringCachedLibrary;
    private bool _isInitialLibraryLoadComplete;
    private IReadOnlyList<CachedClipState> _startupLibraryStates = Array.Empty<CachedClipState>();
    private IReadOnlyList<LibraryStartupDateMarker> _startupLibraryDateMarkers = Array.Empty<LibraryStartupDateMarker>();
    private int _startupLibraryIndexVersion;
    private int _startupVisibleClipCount;
    private int _loadedVisibleLibraryTileCount;
    private int _loadedStartupClipCount;
    private double _startupCardChromeHeight = 112;
    private double _startupCardSurfaceTopInset = 20;
    private double _startupCardSurfaceChromeHeight = 86;
    private double _libraryReservedContentHeight;
    private bool _libraryCacheDirty;
    private (long Total, long Free) _driveStats;
    // See WasRecentlySelfAdded - suppresses the redundant full-library
    // refresh the folder watcher used to trigger for a clip
    // AddOrUpdateLibraryClipAsync had already added directly.
    private readonly Dictionary<string, DateTime> _recentlySelfAddedPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SelfAddedSuppressWindow = TimeSpan.FromSeconds(5);
    // Paths that changed since the debounce last fired - see ScheduleLibraryRefresh
    // for why the suppression check now happens against THIS set at debounce-fire
    // time instead of at the moment each watcher event arrives.
    private readonly HashSet<string> _pendingLibraryChangePaths = new(StringComparer.OrdinalIgnoreCase);
    private int _libraryRefreshDebounceRetries;
    // Set by MainWindow around a replay save's mux/remux - a save can run
    // well past the debounce's own 650ms (the destination file often exists,
    // and fires the watcher's Created event, from near the start of a mux
    // that then keeps running for seconds more), so the debounce firing
    // before AddOrUpdateLibraryClipAsync's own self-add mark has landed
    // isn't necessarily an external change yet. See the debounce Tick
    // handler below.
    public bool IsSavingReplayClip { get; set; }
    private readonly SemaphoreSlim _libraryLayoutMigrationLock = new(1, 1);
    // Guards RefreshLibraryAsync's snapshot-diff-apply sequence - two
    // overlapping calls (there are 7 call sites, several timer/event-driven)
    // could otherwise both snapshot AllClips before either applies its diff,
    // both classify the same new file as "added", and both insert their own
    // card for it.
    private readonly SemaphoreSlim _libraryRefreshLock = new(1, 1);
    private readonly AudioDeviceService _audioDevices = new();
    private readonly DefaultMicrophoneWatcher _defaultMicrophoneWatcher;
    private bool _isReplayRecording;
    private bool _isFirstRunOnboarding;
    private bool _isEditorVisible;
    private EditorSidebarSection _activeEditorSidebarSection = EditorSidebarSection.Info;
    private bool _isSettingsVisible;
    private bool _hasAvailableUpdate;
    private string _selectedSettingsSection = "General";
    private bool _wasEditorVisibleBeforeSettings;
    private bool _isCapturingHotkey;
    private int _audioDeviceSnapshotApplyDepth;
    private AudioDeviceOption? _selectedChatAudioDevice;
    private AudioDeviceOption? _selectedMicrophoneDevice;
    private ProcessOption? _selectedChatProcess;
    private ProcessOption? _selectedProcessExclusion;
    private ReplayDurationPreset? _selectedReplayDurationPreset;
    // Persisted, not inferred: see AppSettings.ReplayQualityCustom.
    private bool CustomReplayQualitySelected
    {
        get => Settings.ReplayQualityCustom;
        set => Settings.ReplayQualityCustom = value;
    }
    private bool _replayBitrateFollowsRecommendation;
    private int _selectedReplayFrameRate;
    private ReplayQualityPreset? _selectedReplayQualityPreset;
    private ReplayEncoderModeOption? _selectedReplayEncoderMode;
    private bool _replayNvencAvailable;
    private string _selectedReplayCaptureSource = "Game";
    private DesktopMonitorOption? _selectedDesktopMonitor;
    private string _newCustomGameExecutable = string.Empty;
    private string _gameSearchText = string.Empty;
    private string _autoClipSearchText = string.Empty;
    private string _newCustomGameDisplayName = string.Empty;
    private int _activeReplayMaxHeight;
    private int _activeReplayFrameRate;
    private string _activeReplayEncoderSignature = string.Empty;
    private bool _replayQualityRestartRequired;
    private string _startupRegistrationError = string.Empty;
    private ReplayStorageHealth _replayStorageHealth = ReplayStorageHealth.Unknown;
    private string _activeReplayEncoder = string.Empty;
    private string _activeReplayAdapter = string.Empty;
    private string _activeReplayFrameTimingMode = ReplayFrameTimingPolicy.Constant;
    private int _activeReplayTargetFrameRate;
    private double _activeReplaySourceFrameRate;
    private string _activeReplaySourceName = "Source";
    private double _activeReplayOutputFrameRate;
    private double _activeReplayUniqueGameFrameRate;
    private ReplayCaptureStartupPhase _activeReplayStartupPhase;
    private bool _activeReplayCapturePaused;
    private string _selectedClipOverlayPosition = "Top Right";
    private string _selectedClipOverlayVolume = "High";
    private string _selectedClipFileNameScheme = ClipFileNaming.StandardScheme;
    private string _customClipFileNameTemplate = string.Empty;
    private string _clipFileNamePreview = string.Empty;
    private string _clipFileNameTemplateError = string.Empty;
    private bool _isRenamingAllClips;
    private string _renameAllClipsStatus = string.Empty;
    private ExportCodecOption? _selectedExportCodec;
    private string _recorderStatus = "Replay Off";
    private string _activeGame = "No game detected";
    private GameDetection _activeGameDetection = GameDetection.None;
    private string _selectedVideoName = "No video selected";
    private string _selectedVideoPath = string.Empty;
    private string _selectedVideoCodec = string.Empty;
    private bool _replayAv1ProbeCompleted;
    private string? _replayAv1Family;
    private string _selectedThumbnailPath = string.Empty;
    private Avalonia.Media.Imaging.Bitmap? _selectedThumbnail;
    private string? _selectedThumbnailVideoPath;
    private bool _isEditorVideoLoading;
    private bool _isHydratingLibrary;
    private int _hydrationTotal;
    private int _hydrationCompleted;
    private string _hydrationPhaseLabel = "Loading clip info";
    private string _hydrationEtaText = string.Empty;
    // _hydrationClock restarts at the beginning of EACH phase (see
    // RunHydrationPassAsync) so the ETA's rate always reflects whichever
    // pass is actually running right now, same idea as the export/save-trim
    // dialogs' own ETA. _hydrationOverallCompleted/Total track progress
    // across ALL three passes separately from HydrationCompleted/
    // HydrationTotal (which reset per-phase for the displayed fraction) -
    // the ETA projects the current phase's rate across however many items
    // are left in the WHOLE job, not just the current phase.
    private readonly System.Diagnostics.Stopwatch _hydrationClock = new();
    private int _hydrationOverallCompleted;
    private int _hydrationOverallTotal;
    private string _clipNotReadyMessage = string.Empty;
    private double _masterVolumePercent;
    private bool _isMasterMuted;
    private double _videoZoom = 1.0;
    private double _videoPanY;
    private string _selectedMetadata = string.Empty;
    private string _selectedCreated = "Created: No clip loaded";
    private string _selectedQuality = "Video Quality: Unknown";
    private string _selectedSize = "Size: 0 B";
    private long _selectedSizeBytes;
    private long _selectedSourceSizeBytes;
    private string _selectedCaptureBackend = string.Empty;
    private string _editorTitle = string.Empty;
    private string _editorDescription = string.Empty;
    private TimeSpan _currentTime = TimeSpan.Zero;
    private TimeSpan _duration = TimeSpan.Zero;
    private TimeSpan _trimStart = TimeSpan.Zero;
    private TimeSpan _trimEnd = TimeSpan.Zero;
    private double _clipSpeed = 1.0;
    private string _clipCropMode = ClipRenderFilters.NoCrop;
    // Set while ApplyClipEditState is pushing a sidecar back into the view model,
    // so restoring a clip's saved effects does not immediately write the same
    // values back out again (and, worse, write them against whichever clip
    // SelectedVideoPath happens to point at mid-load).
    private bool _suppressClipEditSave;
    private bool _isPlaying;
    private bool _isExporting;
    private double _cardWidth = 368;
    private double _cardImageHeight = 207;
    private int _cardColumns = 3;
    private LibraryCardLayout? _pendingLibraryLayout;
    private bool _isOnboardingVisible;
    private string _onboardingStep = "Replay Buffer";
    private string? _selectedOnboardingCaptureMode;
    private TaskCompletionSource? _onboardingCompletion;

    public MainWindowViewModel()
    {
        Settings = AppSettingsStore.Load();
        NightlyBuild.ChannelIsNightly = IsNightlyChannel;
        NoticeBoardService.PolicyChanged += (_, _) => Dispatcher.UIThread.Post(ApplyRemotePolicy);
        ApplyRemotePolicy();
        _xboxActivity.Changed += XboxActivityChanged;
        _spotify.Changed += SpotifyChanged;
        _spotify.Sampled += _spotifyHistory.Sample;
        SpotifyProcessingPaths.Changed += SpotifyProcessingChanged;
        _clypDatAccount.Changed += ClypDatAccountChanged;
        _clypDatAccount.LiveActivityNeeded = () => ClypDatXboxActivityNeeded;
        if (Settings.XboxActivityEnabled) _ = _xboxActivity.TryRestoreAsync();
        // The user's own Spotify app, if they set one up; sign-in has no other.
        _spotify.ClientId = SpotifyNowPlayingService.NormaliseClientId(Settings.SpotifyClientId);
        if (Settings.SpotifyEnabled) _ = _spotify.TryRestoreAsync();
        _ = _clypDatAccount.TryRestoreAsync();
        Settings.CustomThemes ??= new();
        Settings.RecentThemeColors ??= new();
        // Each picker owns one of the editor's two colours and writes straight
        // into it. Nothing sits between the spectrum and the value Apply saves.
        BasePicker = new ThemeColorPickerViewModel(_themeEditorBaseColor, hex => { _themeEditorBasePick = hex; ThemeEditorBaseColor = hex; FitAccent(); PreviewThemeEditor(); });
        AccentPicker = new ThemeColorPickerViewModel(_themeEditorAccentColor, hex => { _themeEditorAccentPick = hex; FitAccent(); PreviewThemeEditor(); });
        UpdateGround();
        Settings.ThemePreset = ResolveThemeSelection(Settings.ThemePreset);
        Settings.ProcessPriority = ProcessPriorityService.Normalize(Settings.ProcessPriority);
        if (Settings.LastSettingsSection is "Import from Medal" or "Import from SteelSeries")
        {
            _selectedSettingsSection = "Import Clips";
            Settings.LastSettingsSection = "Import Clips";
        }
        else if (Settings.LastSettingsSection == "Connected Accounts")
        {
            // Renamed once it held the clip link plan as well as the linked accounts.
            _selectedSettingsSection = "Account";
            Settings.LastSettingsSection = "Account";
        }
        else if (!string.IsNullOrWhiteSpace(Settings.LastSettingsSection)) _selectedSettingsSection = Settings.LastSettingsSection;
        // Curated game-icons.json entries (delisted store names, curated
        // Steam app IDs like the CS:GO fix) only reach a running app through
        // this - RequestMissingGameIcons only pulls it in as a side effect of
        // a game actually missing an icon, which could be never for someone
        // whose library is already fully resolved. Kicking it off here too
        // means every launch picks up curated-list edits on its own, not
        // just launches that happen to hit a missing icon. EnsureLoadedAsync
        // (not ForceRefreshAsync) still respects its own once-a-day window,
        // so this is cheap on every launch after the first that day.
        _ = Task.Run(async () =>
        {
            try { await RemoteGameIconsService.EnsureLoadedAsync(CaptureBackgroundWorkGate.CaptureCancellation); }
            catch (OperationCanceledException) { }
        });
        CaptureBackgroundWorkGate.StateChanged += CaptureBackgroundWorkGate_OnStateChanged;
        InitializeMatchStats();
        MedalImportRows.CollectionChanged += MedalImportRows_OnCollectionChanged;
        SteelSeriesImportRows.CollectionChanged += SteelSeriesImportRows_OnCollectionChanged;
        MigrateLegacyMedalImportHistory();
        AllClips = new ObservableCollection<ClipCardViewModel>();
        TimelineTracks = new ObservableCollection<TrackLaneViewModel>();
        ChatAudioDevices = new ObservableCollection<AudioDeviceOption>();
        MicrophoneDevices = new ObservableCollection<AudioDeviceOption>();
        OpenProcesses = new ObservableCollection<ProcessOption>();
        GameCandidateProcesses = new ObservableCollection<ProcessOption>();
        GameCandidateProcesses.CollectionChanged += (_, _) => OnPropertyChanged(nameof(GameCandidatePlaceholder));
        ReplayDurationPresets = new ObservableCollection<ReplayDurationPreset>(DurationPresets);
        ReplayResolutions = new ObservableCollection<ResolutionOption>
        {
            new("Low (480p)", 480),
            new("Medium (720p)", 720),
            new("Full HD (1080p)", 1080),
            new("QHD 2K (1440p)", 1440),
            new("UHD 4K (2160p)", 2160)
        };
        ReplayQualityPresets = new ObservableCollection<ReplayQualityPreset>(QualityPresets);
        ReplayEncoderPresetModes = new ObservableCollection<string> { "Automatic", "Manual" };
        ReplayEncoderPresets = new ObservableCollection<string> { "P1", "P2", "P3", "P4", "P5" };
        ReplayAudioBitrates = new ObservableCollection<ReplayAudioBitrateOption>
        {
            new("Codec default", 0), new("64 kb/s", 64), new("96 kb/s", 96), new("128 kb/s", 128),
            new("160 kb/s", 160), new("192 kb/s", 192), new("256 kb/s", 256), new("320 kb/s", 320)
        };
        ReplayEncoderModes = new ObservableCollection<ReplayEncoderModeOption>
        {
            new("GPU", "Hardware encoding. Recommended for most systems."),
            new("CPU", "Software H.264 encoding. Uses more CPU and may reduce game performance.")
        };
        ReplayFrameRates = new ObservableCollection<int>(ReplayFrameRatePolicy.Selectable);
        ReplayFrameTimingModes = new ObservableCollection<ReplayFrameTimingOption>
        {
            new("CFR (Recommended)", ReplayFrameTimingPolicy.Constant,
                "Recommended: Keeps an exact replay timeline by repeating the latest frame during source gaps."),
            new("VFR (Advanced)", ReplayFrameTimingPolicy.Variable,
                "Advanced: Preserves active-source timing and pads only source gaps.")
        };
        ReplayBitrateOptions = new ObservableCollection<string>
        {
            "3M", "5M", "7M", "10M", "15M", "20M",
            "25M", "30M", "50M", "70M", "100M"
        };
        ReplayVideoCodecs = new ObservableCollection<ReplayVideoCodecOption>
        {
            new("H.264", "H.264", "Widest playback compatibility. Default codec."),
            new("AV1", "AV1", "Requires a supported hardware AV1 encoder.", isEnabled: false)
        };
        ReplayAudioCodecs = new ObservableCollection<ReplayVideoCodecOption>
        {
            new("AAC", RecordingAudioCodec.Aac, "Plays on older devices and editors. Default codec."),
            new("Opus", RecordingAudioCodec.Opus, "Best quality for its size."),
            new("Vorbis", RecordingAudioCodec.Vorbis, "Clips and sessions save as MKV.")
        };
        ExportCodecs = new ObservableCollection<ExportCodecOption>
        {
            // No H.265: the option was still being offered after the feature
            // behind it went away. A saved "H.265" setting falls back to H.264
            // below, and the encoder argument mappings are deliberately left in
            // place so nothing breaks on the way through.
            new("H.264", "h264_nvenc", "libx264"),
            new("AV1", "av1_nvenc", "libaom-av1")
        };
        ReplayCaptureSources = new ObservableCollection<string> { "Game Capture", "Desktop Capture" };
        DesktopMonitors = new ObservableCollection<DesktopMonitorOption>();
        ClipOverlayPositions = new ObservableCollection<string>
        {
            "Top Left", "Top Right", "Center Left", "Center Right", "Bottom Left", "Bottom Right"
        };
        ClipOverlayVolumes = new ObservableCollection<string> { "Low", "Medium", "High" };
        RecordingStatusOverlayPositions = new ObservableCollection<string> { "Top Left", "Top Right", "Bottom Left", "Bottom Right" };
        _selectedRecordingStatusOverlayPosition = RecordingStatusOverlayPositions.FirstOrDefault(position =>
            string.Equals(position, Settings.RecordingStatusOverlayPosition, StringComparison.OrdinalIgnoreCase)) ?? "Top Left";
        ProcessPriorityOptions = new ObservableCollection<ProcessPriorityOption>(ProcessPriorityService.Options);
        ClipFileNameSchemes = new ObservableCollection<FileNameSchemeOption>
        {
            new("Standard", ClipFileNaming.StandardScheme),
            new("Readable", ClipFileNaming.ReadableScheme),
            new("Custom", ClipFileNaming.CustomScheme)
        };
        _selectedClipOverlayPosition = ClipOverlayPositions.FirstOrDefault(position => string.Equals(position, Settings.ClipOverlayPosition, StringComparison.OrdinalIgnoreCase)) ?? "Top Right";
        _selectedSpotifyOverlayPosition = ClipOverlayPositions.FirstOrDefault(position =>
            string.Equals(position, Settings.SpotifyOverlayPosition, StringComparison.OrdinalIgnoreCase)) ?? "Bottom Left";
        _selectedClipOverlayVolume = ClipOverlayVolumes.FirstOrDefault(volume => string.Equals(volume, Settings.ClipOverlayVolume, StringComparison.OrdinalIgnoreCase)) ?? "High";
        _selectedClipFileNameScheme = ClipFileNameSchemes.FirstOrDefault(item => string.Equals(item.Value, Settings.ClipFileNameScheme, StringComparison.OrdinalIgnoreCase))?.Value ?? ClipFileNaming.StandardScheme;
        _customClipFileNameTemplate = Settings.CustomClipFileNameTemplate;
        _masterVolumePercent = Settings.EditorMasterVolume;
        UpdateClipFileNamePreview();
        ExcludedProcesses = new ObservableCollection<string>(Settings.GameAudioExcludedProcesses);
        ChatAudioApps = new ObservableCollection<string>(Settings.ChatAudioProcessNames);
        ActiveAudioProcesses = new ObservableCollection<AudioTrackProcessViewModel>();
        SelectedMicrophones = new ObservableCollection<AudioDeviceOption>();
        SelectedMicrophones.CollectionChanged += (_, _) => RebuildMicrophoneRows();
        GameCaptureRows = new ObservableCollection<GameBackendRowViewModel>();
        foreach (var folder in Settings.GameDiscoveryFolders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase)) GameDiscoveryFolders.Add(folder);
        EnsureAutoClipSettings();
        AutoClipGames = new ObservableCollection<AutoClipGameViewModel>(AutoClipCatalog.Active
            .OrderBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)
            .Select(definition =>
            new AutoClipGameViewModel(definition, Settings.AutoClipping.Games[definition.Id], SaveSettings)));
        ApplyRemotePolicy();
        _steamGames.Changed += SteamClassificationChanged;
        _ = _steamGames.Snapshot;
        RebuildGameCaptureRows();
        RebuildCustomGameTabs();
        SyncIgnoredGameExecutableRows();
        // Snapshotted here, on the UI thread; the sweep itself runs in the background.
        var portraitGames = Settings.GameCaptureOverrides.Select(game => (game.ExecutableName, game.DisplayName))
            .Concat(Settings.CustomGameSettings.Select(pair => (pair.Key, pair.Value.DisplayName)))
            .ToList();
        _ = Task.Run(() => GamePortraitService.RefreshCachedAsync(portraitGames));
        // Three synchronous MMDeviceEnumerator COM enumerations. At cold boot
        // the Windows Audio service and USB/Bluetooth drivers are often still
        // coming up and this can block for seconds. Keep both enumeration and
        // device-name resolution off Avalonia's UI thread; only the finished
        // lists are applied back on the dispatcher.
        _defaultMicrophoneWatcher = new DefaultMicrophoneWatcher(DefaultMicrophoneWatcher_OnChanged);
        _ = RefreshAudioDevicesAsync();
        SelectedReplayDurationPreset = ReplayDurationPresets.FirstOrDefault(preset => preset.Seconds == Settings.ReplayDurationSeconds) ??
                                       ReplayDurationPresets.First(preset => preset.Seconds == 60);
        Settings.ReplayFrameRateMode = ReplayFrameTimingPolicy.Normalize(Settings.ReplayFrameRateMode);
        if (!ReplayResolutions.Any(option => option.Height == Settings.ReplayMaxHeight))
        {
            ReplayResolutions.Add(new ResolutionOption($"Custom ({Settings.ReplayMaxHeight}p)", Settings.ReplayMaxHeight));
        }
        Settings.ReplayFrameRate = ReplayFrameRatePolicy.NormalizePersisted(Settings.ReplayFrameRate);
        if (!ReplayBitrateOptions.Contains($"{Settings.ReplayBitrateMbps}M", StringComparer.Ordinal))
        {
            ReplayBitrateOptions.Add($"{Settings.ReplayBitrateMbps}M");
        }
        _selectedReplayFrameRate = Settings.ReplayFrameRate;
        _replayBitrateFollowsRecommendation = Settings.ReplayBitrateMbps == GetReplayBitrateRecommendation().AutomaticMbps;
        _selectedReplayEncoderMode = ReplayEncoderModes.FirstOrDefault(mode => string.Equals(mode.Value, Settings.ReplayEncoderMode, StringComparison.OrdinalIgnoreCase))
                                     ?? ReplayEncoderModes.First(mode => mode.Value == "GPU");
        _selectedReplayQualityPreset = ReplayQualityPresets.FirstOrDefault(preset => preset.Matches(Settings.ReplayMaxHeight, Settings.ReplayFrameRate, Settings.ReplayBitrateMbps));
        CustomReplayQualitySelected = Settings.ReplayQualityCustom || _selectedReplayQualityPreset is null;
        _activeReplayMaxHeight = Settings.ReplayMaxHeight;
        _activeReplayFrameRate = Settings.ReplayFrameRate;
        _activeReplayEncoderSignature = EncoderSignature;
        SelectedExportCodec = ExportCodecs.FirstOrDefault(codec => string.Equals(codec.Label, Settings.ExportVideoCodec, StringComparison.OrdinalIgnoreCase)) ??
                              ExportCodecs.First(codec => codec.Label == "H.264");
        _selectedReplayCaptureSource = string.Equals(Settings.ReplayCaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase)
            ? "Desktop Capture"
            : "Game Capture";
        _ = Task.Run(() => ExportEncoderProbe.Av1Family).ContinueWith(result =>
            Dispatcher.UIThread.Post(() => ApplyReplayAv1ProbeResult(result.IsCompletedSuccessfully ? result.Result : null)),
            TaskScheduler.Default);
        _ = Task.Run(() => ExportEncoderProbe.Family).ContinueWith(result =>
            Dispatcher.UIThread.Post(() =>
            {
                _replayNvencAvailable = result.IsCompletedSuccessfully && string.Equals(result.Result, "nvenc", StringComparison.OrdinalIgnoreCase);
                OnPropertyChanged(nameof(IsReplayNvencAvailable));
                OnPropertyChanged(nameof(CpuEncoderHardwareWarningVisible));
            }),
            TaskScheduler.Default);
        RefreshDesktopMonitors();
        _appFontFamilySave.Tick += (_, _) => FlushAppFontFamilySave();
        _libraryRefreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _libraryRefreshDebounce.Tick += async (_, _) =>
        {
            _libraryRefreshDebounce.Stop();
            // Re-check suppression HERE, against whatever's still pending, not
            // back when each watcher event first arrived - a newly-saved
            // clip's own self-add mark (AddOrUpdateLibraryClipAsync) only
            // lands once its remux finishes, but the file (and so the
            // watcher's Created/Changed event) exists on disk well before
            // that, often before the mark does. Checking immediately at event
            // time raced that mark and lost often enough to trigger a full
            // RefreshLibraryAsync right on top of the incremental add - the
            // library-wide hydration fraction (e.g. "1/28") that briefly
            // flashed for what was really just one new clip. 650ms is enough
            // slack for even a slow remux's mark to have landed by the time
            // this actually fires; if every pending path turns out to have
            // been self-added by now, there's nothing left to refresh for.
            var pending = _pendingLibraryChangePaths.ToArray();
            if (pending.Length > 0 && pending.All(WasRecentlySelfAdded))
            {
                _pendingLibraryChangePaths.Clear();
                _libraryRefreshDebounceRetries = 0;
                return;
            }

            // A replay save's own remux can still be running well past 650ms
            // (its self-add mark only lands once the mux finishes, but the
            // destination file - and the watcher event for it - shows up on
            // disk from near the mux's start) - that's not yet evidence of
            // an external change, so keep waiting on the SAME pending set
            // instead of refreshing the whole library out from under a save
            // that's still in flight. Capped so a save that somehow never
            // clears the flag can't wait forever.
            if (IsSavingReplayClip && ++_libraryRefreshDebounceRetries < 60)
            {
                ScheduleLibraryRefresh();
                return;
            }

            _pendingLibraryChangePaths.Clear();
            _libraryRefreshDebounceRetries = 0;
            await RefreshLibraryAsync();
        };
        _clipMetadata = new ClipMetadataHydrator((path, foreground, bypassCache) => _mediaProbe.ProbeMetadataDetailedAsync(path, foreground, bypassCache));
        _clipOpenFlow = new ClipOpenFlow(_clipMetadata);
        _mediaProbe.LibraryRoot = () => Settings.LibraryFolder;
        _clipNotReadyMessageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _clipNotReadyMessageTimer.Tick += (_, _) =>
        {
            _clipNotReadyMessageTimer.Stop();
            ClipNotReadyMessage = string.Empty;
        };
        _libraryCacheWriteTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _libraryCacheWriteTimer.Tick += (_, _) => WriteLibraryCacheIfDirty();
        _relativeDateRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _relativeDateRefreshTimer.Tick += (_, _) =>
        {
            foreach (var clip in AllClips) clip.RefreshRelativeDateLabel();
        };
        _relativeDateRefreshTimer.Start();
        InitialLibraryLoadTask = StartInitialLibraryLoadAsync();
    }

    public AppSettings Settings { get; }
    public IReadOnlyList<ThemeOption> ThemeOptions => AppThemeService.Options;
    public IReadOnlyList<ThemeOption> LightThemeOptions => AppThemeService.LightOptions;
    // Snapshots, not the live lists. These are plain Lists - no change
    // notification of their own - so the ItemsControls only update when the
    // property raises. Handing back the same List instance every time defeats
    // that: the binding compares the new value to the old, finds the identical
    // reference, and skips the update. Applying a theme wrote it to settings and
    // left the card showing nothing, which read as Apply not saving.
    public IReadOnlyList<CustomThemeSettings> CustomThemes => Settings.CustomThemes.ToArray();
    public bool IsCustomThemesEmpty => Settings.CustomThemes.Count == 0;
    public IReadOnlyList<string> RecentThemeColors => Settings.RecentThemeColors.ToArray();
    public bool HasRecentThemeColors => Settings.RecentThemeColors.Count > 0;
    private CustomThemeSettings? _editingTheme;
    private string _themeEditorName = string.Empty;
    private string _themeEditorBaseColor = "#0D1116";
    private string _themeEditorAccentColor = "#5864E8";
    private string _themeEditorError = string.Empty;
    public bool IsThemeEditorOpen => _editingTheme is not null;
    // Whether the theme in the editor is the one currently applied, which is
    // what tells the user Apply did something.
    public bool IsThemeEditorSaved => _editingTheme is not null && Settings.CustomThemes.Contains(_editingTheme) &&
        string.Equals(Settings.ThemePreset, CustomThemeLibrary.Selection(_editingTheme), StringComparison.OrdinalIgnoreCase);
    public string ThemeEditorName { get => _themeEditorName; set => SetProperty(ref _themeEditorName, value); }
    public string ThemeEditorBaseColor { get => _themeEditorBaseColor; private set => SetProperty(ref _themeEditorBaseColor, value); }
    public string ThemeEditorAccentColor { get => _themeEditorAccentColor; private set => SetProperty(ref _themeEditorAccentColor, value); }
    public string ThemeEditorError { get => _themeEditorError; private set => SetProperty(ref _themeEditorError, value); }
    // The base colour as picked, which is what a theme saves; the theme paints
    // a ground derived from it (AppThemeService.CustomGround).
    private string _themeEditorBasePick = "#0D1116";
    // Whether the theme is a light one. Not a switch: it follows the ground,
    // and is light when black text reads better on it than white.
    public bool ThemeEditorLightMode => Color.TryParse(_themeEditorBasePick, out var pick) && AppThemeService.CustomLight(AppThemeService.CustomGround(pick, _themeEditorBaseSaturation / 100.0));

    // The saturation slider, as a whole percentage. Previewed live like the
    // colours, and saved with the theme.
    private double _themeEditorBaseSaturation = 100;
    public double ThemeEditorBaseSaturation
    {
        get => _themeEditorBaseSaturation;
        set
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(Math.Round(value), 0, 100) : 100;
            if (!SetProperty(ref _themeEditorBaseSaturation, clamped)) return;
            OnPropertyChanged(nameof(ThemeEditorBaseSaturationText));
            FitAccent();
            PreviewThemeEditor();
        }
    }
    public string ThemeEditorBaseSaturationText => $"{_themeEditorBaseSaturation:0}%";

    // The accent as picked, which is what a theme saves. Moving the base can
    // change how it is painted; moving it back finds the pick again rather
    // than the colour it was fitted to on the way.
    private string _themeEditorAccentPick = "#5864E8";

    /// <summary>
    /// The accent a custom theme paints on its ground: the pick when it reads
    /// on it, otherwise lifted or deepened until it does. The picker keeps the
    /// pick and says when the painted accent differs.
    /// </summary>
    private void FitAccent()
    {
        UpdateGround();
        if (!Color.TryParse(ThemeEditorBaseColor, out var baseColor) || !Color.TryParse(_themeEditorAccentPick, out var pick)) return;
        var ground = AppThemeService.CustomGround(baseColor, _themeEditorBaseSaturation / 100.0);
        var painted = AppThemeService.CustomAccent(pick, ground);
        ThemeEditorAccentColor = $"#{painted.R:X2}{painted.G:X2}{painted.B:X2}";
        AccentPicker.Note = painted == pick ? string.Empty : $"Painted as {ThemeEditorAccentColor} so it stands out on the base.";
        ThemeEditorAccentContrast = $"Contrast on the base: {AppThemeService.ContrastRatio(painted, ground):0.0}:1";
    }

    // How well the painted accent reads on the ground.
    private string _themeEditorAccentContrast = string.Empty;
    public string ThemeEditorAccentContrast { get => _themeEditorAccentContrast; private set => SetProperty(ref _themeEditorAccentContrast, value); }

    // The shades follow the ground, recomputed only when it moves.
    private (Color Ground, bool Light)? _editorGround;
    private void UpdateGround()
    {
        if (!Color.TryParse(ThemeEditorBaseColor, out var baseColor)) return;
        var ground = AppThemeService.CustomGround(baseColor, _themeEditorBaseSaturation / 100.0);
        var key = (ground, AppThemeService.CustomLight(ground));
        if (_editorGround == key) return;
        _editorGround = key;
        var surfaces = AppThemeService.CustomSurfaces(key.Item1, key.Item2);
        ThemeEditorShades = ShadeNames.Select((name, i) => new ThemeShade(name, surfaces[i])).ToArray();
    }

    // The surfaces a base turns into, darkest first: the base is the window,
    // and the panels and cards stacked on it each a step further from it. Without
    // them the base swatch reads as wrong against the card it sits on.
    private static readonly string[] ShadeNames = { "WINDOW", "PANEL", "CARD", "RAISED" };
    private IReadOnlyList<ThemeShade> _themeEditorShades = Array.Empty<ThemeShade>();
    public IReadOnlyList<ThemeShade> ThemeEditorShades { get => _themeEditorShades; private set => SetProperty(ref _themeEditorShades, value); }

    // One picker per colour, each writing straight into the theme it is editing.
    public ThemeColorPickerViewModel BasePicker { get; }
    public ThemeColorPickerViewModel AccentPicker { get; }


    // A custom theme carries its own accent, and AppThemeService.Apply ignores
    // the Windows accent entirely while one is selected. The toggle is inert in
    // that state, so it says so rather than sitting there looking live.
    public bool IsCustomThemeSelected => CustomThemeLibrary.IsCustomSelection(Settings.ThemePreset);

    // The saved rows are a third selector onto the same setting as the two
    // preset grids, so switching between custom themes is one click on the row
    // rather than a trip through the editor.
    public CustomThemeSettings? SelectedCustomTheme
    {
        get => Settings.CustomThemes.FirstOrDefault(theme =>
            string.Equals(CustomThemeLibrary.Selection(theme), Settings.ThemePreset, StringComparison.OrdinalIgnoreCase));
        set
        {
            // Null arrives when the row list is rebuilt or a preset grid takes
            // the selection, never from the user clearing a row.
            if (value is null) return;
            SelectedThemePreset = CustomThemeLibrary.Selection(value);
            OnPropertyChanged();
        }
    }

    public string? SelectedThemePreset
    {
        get => Settings.ThemePreset;
        set
        {
            // The dark and light swatch grids are two ListBoxes bound to this one
            // property, so whichever grid does not hold the selected preset finds
            // no matching item and pushes null back. Normalizing that to "System"
            // would silently overwrite the user's choice - and persist it, which
            // is what made themes look like they were not saving across restarts.
            if (string.IsNullOrEmpty(value)) return;
            var preset = ResolveThemeSelection(value);
            if (string.Equals(Settings.ThemePreset, preset, StringComparison.OrdinalIgnoreCase)) return;
            Settings.ThemePreset = preset;
            // Picking a preset re-answers the accent question with it: System is
            // ClypDat following Windows, so it takes the Windows accent, while a
            // named preset ships an accent of its own that the Windows one would
            // otherwise override. Still a plain setting - the toggle below can be
            // flipped back either way afterwards.
            Settings.UseSystemAccent = !CustomThemeLibrary.IsCustomSelection(preset) && AppThemeService.IsSystem(preset);
            SaveSettings();
            ApplyTheme();
            OnPropertyChanged();
            OnPropertyChanged(nameof(UseSystemAccentColor));
            OnPropertyChanged(nameof(SelectedCustomTheme));
            OnPropertyChanged(nameof(IsThemeEditorSaved));
            OnPropertyChanged(nameof(IsCustomThemeSelected));
        }
    }

    public bool UseSystemAccentColor
    {
        get => Settings.UseSystemAccent;
        set
        {
            if (Settings.UseSystemAccent == value) return;
            Settings.UseSystemAccent = value;
            SaveSettings();
            ApplyTheme();
            OnPropertyChanged();
        }
    }

    private string ResolveThemeSelection(string? selection)
    {
        if (CustomThemeLibrary.IsCustomSelection(selection) && Settings.CustomThemes.Any(theme =>
                string.Equals(CustomThemeLibrary.Selection(theme), selection, StringComparison.OrdinalIgnoreCase))) return selection!;
        return AppThemeService.Normalize(selection);
    }

    private void ApplyTheme() =>
        (Application.Current as ClypDat.App.App)?.ApplyTheme(Settings.ThemePreset, Settings.UseSystemAccent,
            Settings.CustomThemes.FirstOrDefault(theme => string.Equals(CustomThemeLibrary.Selection(theme), Settings.ThemePreset, StringComparison.OrdinalIgnoreCase)));

    public void NewCustomTheme()
    {
        var selected = Settings.CustomThemes.FirstOrDefault(theme => string.Equals(CustomThemeLibrary.Selection(theme), Settings.ThemePreset, StringComparison.OrdinalIgnoreCase));
        var baseColor = selected?.BaseColor ?? CurrentThemeColor("AppBgBrush", "#0D1116");
        var accent = selected?.AccentColor ?? CurrentThemeColor("AccentBrush", AppThemeService.PresetAccent(Settings.ThemePreset).ToString());
        _editingTheme = new CustomThemeSettings { Name = CustomThemeLibrary.UniqueName("Custom theme", Settings.CustomThemes), BaseColor = baseColor, AccentColor = accent,
            LightMode = selected?.LightMode ?? false, BaseSaturation = selected?.BaseSaturation ?? 1 };
        LoadThemeEditor(_editingTheme);
    }

    private static string CurrentThemeColor(string resourceKey, string fallback)
    {
        // Theme tokens live in merged dictionaries. Read through the theme
        // service so new themes inherit currently rendered colours, not the
        // source literals from Tokens.axaml.
        var color = AppThemeService.ThemeColor(resourceKey, fallback);
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    public void EditCustomTheme(CustomThemeSettings theme) { _editingTheme = theme; LoadThemeEditor(theme); }
    public void DuplicateCustomTheme(CustomThemeSettings theme)
    {
        _editingTheme = new CustomThemeSettings { Name = CustomThemeLibrary.UniqueName(theme.Name, Settings.CustomThemes), BaseColor = theme.BaseColor, AccentColor = theme.AccentColor, LightMode = theme.LightMode, BaseSaturation = theme.BaseSaturation };
        LoadThemeEditor(_editingTheme);
    }
    public bool DeleteCustomTheme(CustomThemeSettings theme)
    {
        if (!Settings.CustomThemes.Remove(theme)) return false;
        if (string.Equals(Settings.ThemePreset, CustomThemeLibrary.Selection(theme), StringComparison.OrdinalIgnoreCase)) Settings.ThemePreset = "System";
        SaveSettings(); ApplyTheme(); OnPropertyChanged(nameof(CustomThemes)); OnPropertyChanged(nameof(IsCustomThemesEmpty)); OnPropertyChanged(nameof(SelectedCustomTheme)); OnPropertyChanged(nameof(IsCustomThemeSelected)); return true;
    }
    /// <summary>
    /// Saves the theme being edited and selects it, leaving the editor open.
    /// Apply used to close the editor as well, which - with the colour it saved
    /// being the wrong one - looked like the picker vanishing and taking the
    /// user's work with it. Saving and closing are separate now: CloseCustomTheme
    /// keeps what was applied, CancelCustomTheme drops back to the previous theme.
    /// </summary>
    public bool ApplyCustomTheme()
    {
        if (_editingTheme is null) return false;
        if (!CustomThemeLibrary.TryNormalizeName(ThemeEditorName, Settings.CustomThemes, _editingTheme.Id, out var name, out var error) ||
            !CustomThemeLibrary.IsColor(_themeEditorBasePick) || !CustomThemeLibrary.IsColor(_themeEditorAccentPick))
        { ThemeEditorError = error ?? "Colours must use #RRGGBB."; return false; }
        _editingTheme.Name = name; _editingTheme.BaseColor = _themeEditorBasePick.ToUpperInvariant(); _editingTheme.AccentColor = _themeEditorAccentPick.ToUpperInvariant(); _editingTheme.LightMode = ThemeEditorLightMode; _editingTheme.BaseSaturation = _themeEditorBaseSaturation / 100.0;
        if (!Settings.CustomThemes.Contains(_editingTheme)) Settings.CustomThemes.Add(_editingTheme);
        Settings.ThemePreset = CustomThemeLibrary.Selection(_editingTheme); Settings.UseSystemAccent = false;
        CustomThemeLibrary.AddRecent(Settings, _editingTheme.BaseColor, _editingTheme.AccentColor);
        ThemeEditorError = string.Empty; SaveSettings(); ApplyTheme();
        OnPropertyChanged(nameof(CustomThemes)); OnPropertyChanged(nameof(IsCustomThemesEmpty)); OnPropertyChanged(nameof(RecentThemeColors)); OnPropertyChanged(nameof(HasRecentThemeColors)); OnPropertyChanged(nameof(IsThemeEditorSaved)); OnPropertyChanged(nameof(SelectedThemePreset)); OnPropertyChanged(nameof(SelectedCustomTheme)); OnPropertyChanged(nameof(IsCustomThemeSelected)); return true;
    }

    /// <summary>
    /// Leaves the editor and repaints from what is saved. That is the same thing
    /// whether or not Apply was pressed - applied work is in Settings and
    /// survives, unapplied work was only ever a live preview and does not - so
    /// there is one button rather than a Close and a Cancel that would have to
    /// explain the difference between them.
    /// </summary>
    public void CancelCustomTheme() { _editingTheme = null; ThemeEditorError = string.Empty; ApplyTheme(); OnPropertyChanged(nameof(IsThemeEditorOpen)); OnPropertyChanged(nameof(IsThemeEditorSaved)); }
    private void LoadThemeEditor(CustomThemeSettings theme)
    {
        ThemeEditorName = theme.Name;
        ThemeEditorBaseColor = theme.BaseColor;
        ThemeEditorAccentColor = theme.AccentColor;
        // The field, not the property: loading is not a change and must not preview.
        ThemeEditorError = string.Empty;
        // Load, not Set: seeding the controls with a theme's saved colours is not
        // the user changing one, and must not repaint the app on the way in.
        BasePicker.Load(theme.BaseColor);
        _themeEditorBasePick = theme.BaseColor;
        ThemeEditorBaseColor = theme.BaseColor;
        // The field, not the property: loading is not a change and must not preview.
        SetProperty(ref _themeEditorBaseSaturation, Math.Clamp(Math.Round(theme.BaseSaturation * 100), 0, 100), nameof(ThemeEditorBaseSaturation));
        OnPropertyChanged(nameof(ThemeEditorBaseSaturationText));
        AccentPicker.Load(theme.AccentColor);
        _themeEditorAccentPick = theme.AccentColor;
        FitAccent();
        BasePicker.MarkCurrent();
        AccentPicker.MarkCurrent();
        OnPropertyChanged(nameof(IsThemeEditorOpen));
        OnPropertyChanged(nameof(IsThemeEditorSaved));
        // Deliberately no preview here. Opening the editor is not a change to
        // the theme, and repainting on open made "New theme" look like it had
        // already done something. The picker callbacks are what preview.
    }

    public void UseRecentBaseColor(string color) { if (ThemeColor.TryParseHex(color, out var parsed)) BasePicker.Set(parsed); }
    public void UseRecentAccentColor(string color) { if (ThemeColor.TryParseHex(color, out var parsed)) AccentPicker.Set(parsed); }

    private void PreviewThemeEditor()
    {
        if (_editingTheme is null) return;
        (Application.Current as ClypDat.App.App)?.ApplyTheme(CustomThemeLibrary.Selection(_editingTheme), false,
            new CustomThemeSettings { Id = _editingTheme.Id, Name = ThemeEditorName, BaseColor = _themeEditorBasePick, AccentColor = _themeEditorAccentPick, LightMode = ThemeEditorLightMode, BaseSaturation = _themeEditorBaseSaturation / 100.0 });
    }


    /// <summary>
    /// The font box applies while the user types, but only once what they have
    /// typed names a font that exists.
    /// </summary>
    /// <remarks>
    /// Every keystroke arrives here, including every prefix of a name - "C",
    /// "Co", "Con" on the way to "Consolas". Binding those straight through is
    /// what this used to do, and it saved settings and repainted the window
    /// once per prefix, through families that do not exist. The draft field
    /// holds whatever has been typed so the box is never fought over, while the
    /// font, the settings object and the disk are only touched when the name
    /// resolves.
    /// </remarks>
    public string AppFontFamilyName
    {
        get => _appFontFamilyDraft ?? Settings.FontFamilyName;
        set
        {
            var typed = value ?? string.Empty;
            if (string.Equals(AppFontFamilyName, typed, StringComparison.Ordinal)) return;
            _appFontFamilyDraft = typed;
            OnPropertyChanged();

            var name = string.IsNullOrWhiteSpace(typed) ? "Inter" : typed.Trim();
            if (!ClypDat.App.App.TryResolveFontFamily(name, out _)) return;
            if (string.Equals(Settings.FontFamilyName, name, StringComparison.Ordinal)) return;

            Settings.FontFamilyName = name;
            (Application.Current as ClypDat.App.App)?.ApplyFontFamily(name);
            RaiseSpotifyOverlayPreviewChanged();
            // SaveSettings writes the whole settings file plus a backup, so it
            // waits for a pause in typing rather than running per keystroke.
            _appFontFamilySave.Stop();
            _appFontFamilySave.Start();
        }
    }

    /// <summary>Writes a pending font change now, so leaving the box cannot lose it.</summary>
    public void FlushAppFontFamilySave()
    {
        if (!_appFontFamilySave.IsEnabled) return;
        _appFontFamilySave.Stop();
        SaveSettings();
    }

    public string StartupRegistrationError
    {
        get => _startupRegistrationError;
        private set
        {
            if (!SetProperty(ref _startupRegistrationError, value)) return;
            OnPropertyChanged(nameof(HasStartupRegistrationError));
        }
    }

    public bool HasStartupRegistrationError => !string.IsNullOrWhiteSpace(StartupRegistrationError);
    public Task InitialLibraryLoadTask { get; }
    // Startup loader waits for one usable library frame, not a filesystem scan.
    // RefreshLibraryAsync deliberately continues after this completes.
    public Task LibraryReadyForRevealTask => _libraryReadyForReveal.Task;
    public ObservableCollection<ClipCardViewModel> AllClips { get; }
    public ObservableCollection<LibraryGridRow> LibraryRows { get; } = new();
    internal LibraryGridProjectionResult LibraryProjection { get; private set; } =
        new([], [], 0, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), []);
    public bool IsRestoringLibraryCache => _isRestoringCachedLibrary;
    public bool ShowLibraryLoadingTiles => !IsInitialLibraryLoadComplete || IsRestoringLibraryCache;
    public int LibraryLoadingTileCount => HasStartupLibraryIndex ? _startupVisibleClipCount : 12;
    // Real cards stay transparent until first measured layout pass. Keep
    // overlay covering every slot until reveal.
    public int LoadedVisibleLibraryTileCount => IsInitialLibraryLoadComplete
        ? _loadedVisibleLibraryTileCount
        : 0;
    public double LibraryLoadingRowPitch => StartupLibraryRowPitch;
    public double LibraryLoadingTileTopInset => _startupCardSurfaceTopInset;
    public double LibraryLoadingTileHeight => Math.Max(1, CardImageHeight + _startupCardSurfaceChromeHeight);
    public double LibraryReservedContentHeight
    {
        get => IsGameFilterActive || IsClipTypeFilterActive || !string.IsNullOrWhiteSpace(_librarySearchText)
            ? 0
            : _libraryReservedContentHeight;
        private set => SetProperty(ref _libraryReservedContentHeight, value);
    }
    internal bool HasStartupLibraryIndex => _startupLibraryStates.Count > 0;
    internal int StartupLibraryIndexVersion => _startupLibraryIndexVersion;
    internal IReadOnlyList<LibraryStartupDateMarker> StartupLibraryDateMarkers => _startupLibraryDateMarkers;
    internal double StartupLibraryRowPitch => Math.Max(1, CardImageHeight + _startupCardChromeHeight);
    public bool IsInitialLibraryLoadComplete
    {
        get => _isInitialLibraryLoadComplete;
        private set
        {
            if (!SetProperty(ref _isInitialLibraryLoadComplete, value)) return;
            OnPropertyChanged(nameof(LibraryCardGridOpacity));
            OnPropertyChanged(nameof(LoadedVisibleLibraryTileCount));
            OnPropertyChanged(nameof(LibraryTitle));
            OnPropertyChanged(nameof(ShowLibraryLoadingTiles));
        }
    }
    public double LibraryCardGridOpacity => IsInitialLibraryLoadComplete ? 1 : 0;
    public IReadOnlyList<ClipCardViewModel> GetAudioOnlyClips() => AllClips
        .Where(clip => !clip.Media.HasVideo && clip.Media.Tracks.Count > 0)
        .ToArray();
    public ObservableCollection<TrackLaneViewModel> TimelineTracks { get; private set; }
    public int TimelineTrackCount => Math.Max(1, TimelineTracks.Count);
    // Timeline panel has 12px/10px vertical padding, a 58px header plus 10px
    // gap, a 34px ruler, then fixed lane heights plus separators. The outer
    // editor grid needs this explicit measured child because the real timeline
    // spans both rows underneath the clip-details column.
    public double EditorTimelineHeight => 22 + 68 + 34 +
        TimelineTracks.Sum(track => track.LaneHeight + track.LaneMargin.Bottom);
    public ObservableCollection<AudioDeviceOption> ChatAudioDevices { get; }
    public ObservableCollection<AudioDeviceOption> MicrophoneDevices { get; }
    public ObservableCollection<ProcessOption> OpenProcesses { get; }
    public ObservableCollection<AudioTrackProcessViewModel> ActiveAudioProcesses { get; }
    // "Add a running game" excludes processes already configured by user.
    public ObservableCollection<ProcessOption> GameCandidateProcesses { get; }
    // Static for the same reason QualityPresets is: the per-game Replay Length
    // card offers exactly the lengths the global one does.
    internal static readonly IReadOnlyList<ReplayDurationPreset> DurationPresets = new ReplayDurationPreset[]
    {
        new("30s", 30),
        new("1 Minute", 60),
        new("2 Minutes", 120),
        new("3 Minutes", 180),
        new("4 Minutes", 240),
        new("5 Minutes", 300)
    };

    public ObservableCollection<ReplayDurationPreset> ReplayDurationPresets { get; }
    public ObservableCollection<ResolutionOption> ReplayResolutions { get; }
    private readonly record struct ReplayBitrateRecommendation(int MinimumMbps, int MaximumMbps)
    {
        public int AutomaticMbps => MinimumMbps;
        public string RangeText => MinimumMbps == MaximumMbps
            ? $"{MinimumMbps}M"
            : $"{MinimumMbps}–{MaximumMbps}M";
    }

    public sealed record ReplayQualityPreset(string Label, string Description, string Summary, int Height, int FrameRate, int Bitrate)
    {
        public bool IsCustom => Height < 0;
        public bool Matches(int height, int frameRate, int bitrate) => !IsCustom && Height == height && FrameRate == frameRate && Bitrate == bitrate;
    }

    // Static so the per-game Quality card (CustomGameTabViewModel) matches
    // against the SAME four presets the global card offers. Two lists would
    // drift, and a game silently sitting on "Custom" because its preset table
    // disagreed by one bitrate would be near-impossible to spot.
    internal static readonly IReadOnlyList<ReplayQualityPreset> QualityPresets = new ReplayQualityPreset[]
    {
        new("Low", "Efficient capture for lighter systems", "480p · 30 FPS · 5 Mbps", 480, 30, 5),
        new("Balanced", "Balanced detail and performance", "720p · 60 FPS · 10 Mbps", 720, 60, 10),
        new("High", "Sharper video at higher resource cost", "1080p · 60 FPS · 20 Mbps", 1080, 60, 20),
        new("Custom", "Set each recording option yourself", "Adjust resolution and FPS below; bitrate in Settings", -1, 0, 0)
    };

    public ObservableCollection<ReplayQualityPreset> ReplayQualityPresets { get; }
    public sealed record ReplayEncoderModeOption(string Label, string Description)
    {
        public string Value => Label;
    }

    public ObservableCollection<ReplayEncoderModeOption> ReplayEncoderModes { get; }
    public ObservableCollection<string> ReplayEncoderPresetModes { get; }
    public ObservableCollection<string> ReplayEncoderPresets { get; }
    public sealed record ReplayAudioBitrateOption(string Label, int Value);
    public ObservableCollection<ReplayAudioBitrateOption> ReplayAudioBitrates { get; }
    public ObservableCollection<int> ReplayFrameRates { get; }
    public sealed record ReplayFrameTimingOption(string Label, string Value, string Description);
    public ObservableCollection<ReplayFrameTimingOption> ReplayFrameTimingModes { get; }
    public ObservableCollection<string> ReplayBitrateOptions { get; }
    public ObservableCollection<ReplayVideoCodecOption> ReplayVideoCodecs { get; }
    public ObservableCollection<ReplayVideoCodecOption> ReplayAudioCodecs { get; }
    public ObservableCollection<string> ReplayCaptureSources { get; }
    public ObservableCollection<DesktopMonitorOption> DesktopMonitors { get; }
    public ObservableCollection<ExportCodecOption> ExportCodecs { get; }
    public ObservableCollection<string> ExcludedProcesses { get; }
    public ObservableCollection<string> ChatAudioApps { get; }
    public ObservableCollection<AudioDeviceOption> SelectedMicrophones { get; }
    // SelectedMicrophones as listed in Settings, numbered the way saved clips
    // name their tracks, so which device is "Microphone 2" is never a guess.
    public ObservableCollection<MicrophoneTrackRow> MicrophoneTrackRows { get; } = new();
    // The Add picker's choices: devices not already recording, and never both
    // "Default" and the physical device it currently resolves to.
    public ObservableCollection<AudioDeviceOption> MicrophonesToAdd { get; } = new();
    public ObservableCollection<GameBackendRowViewModel> GameCaptureRows { get; }
    public ObservableCollection<string> GameDiscoveryFolders { get; } = new();
    public ObservableCollection<DiscoveredGameRowViewModel> DiscoveredGameReviews { get; } = new();
    public bool HasDiscoveredGameReviews => DiscoveredGameReviews.Count > 0;
    private CancellationTokenSource? _gameDiscoveryCts;
    private string _gameDiscoveryStatus = string.Empty;
    public string GameDiscoveryStatus { get => _gameDiscoveryStatus; private set => SetProperty(ref _gameDiscoveryStatus, value); }
    public bool IsScanningGameFolders => _gameDiscoveryCts is not null;
    public ObservableCollection<AutoClipGameViewModel> AutoClipGames { get; }
    public ObservableCollection<string> ClipOverlayPositions { get; }
    public ObservableCollection<string> RecordingStatusOverlayPositions { get; }
    public ObservableCollection<string> ClipOverlayVolumes { get; }
    public ObservableCollection<ProcessPriorityOption> ProcessPriorityOptions { get; }
    public ObservableCollection<FileNameSchemeOption> ClipFileNameSchemes { get; }

    // Only the copyleft components are named here: their licences carry source
    // obligations worth surfacing. Permissive (MIT/BSD/Apache) notices are met
    // by THIRD-PARTY-LICENSES.md, which ships with every build and opens from
    // "Full licence text" - it covers everything, including these three.
    public ObservableCollection<ThirdPartyLicenseEntry> ThirdPartyLicenseEntries { get; } = new()
    {
        new("VideoLAN", "https://code.videolan.org/videolan/vlc", "LGPLv2.1", "https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html"),
        // The bundled FFmpeg build enables GPL and version 3 components (x264,
        // x265), so the combined binaries are GPLv3 - see THIRD-PARTY-LICENSES.md.
        new("FFmpeg", "https://ffmpeg.org", "GPLv3", "https://www.gnu.org/licenses/gpl-3.0.html"),
        // Fortnite match stats: OozSharp's replay decoder is a port of
        // powzix/ooz and carries its GPLv3 terms.
        new("OozSharp (port of ooz)", "https://github.com/powzix/ooz", "GPLv3", "https://www.gnu.org/licenses/gpl-3.0.html")
    };

    public int ReplayCaptureX { get; set; }
    public int ReplayCaptureY { get; set; }
    public int ReplayCaptureWidth { get; set; } = 1920;
    public int ReplayCaptureHeight { get; set; } = 1080;

    public string LibraryHeaderDate => AllClips.Count > 0 ? AllClips[0].DateHeaderLabel : "LIBRARY";
    public string LibraryHeaderGame => AllClips.Count > 0 ? "Videos" : "No folder selected";
    // Names whatever is actually on screen: the filtered-to game(s) and/or
    // clip type(s), falling back to "Clips" with nothing filtered. Games come
    // first because that's the coarser cut - "Fortnite - Auto-Clips" reads the
    // way the user got there (picked the game, then narrowed the type).
    public string LibraryTitle
    {
        get
        {
            if (IsRestoringLibraryCache && _startupLibraryStates.Count > 0 && _startupLibraryStates.Count > _loadedStartupClipCount)
            {
                var total = _startupLibraryStates.Count;
                var remaining = Math.Max(0, total - _loadedStartupClipCount);
                return $"Clips ({total:N0}) ({remaining:N0} left to load)";
            }
            if (!IsInitialLibraryLoadComplete) return "Loading library";
            var parts = new List<string>();
            if (_activeGameFilters.Count > 0) parts.Add(string.Join(", ", _activeGameFilters.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)));

            var types = ClipTypeFilterOptions
                .Where(option => _activeClipTypeFilters.Contains(option.Key))
                .Select(option => ClipTypeTitle(option.Key))
                .ToArray();
            if (types.Length > 0) parts.Add(string.Join(", ", types));

            // Count is of what's actually on screen, so it follows the filter
            // rather than always reporting the whole library.
            var shown = AllClips.Count(clip => clip.IsVisibleInLibrary);
            var name = parts.Count == 0 ? "Clips" : string.Join(" - ", parts);
            return $"{name} ({shown})";
        }
    }

    // The filter rows carry a count in their label ("Auto-Clips (3)"), which
    // has no business in a heading.
    private static string ClipTypeTitle(string key) => key switch
    {
        ClipTypeManual => "Manual Clips",
        ClipTypeAutoClip => "Auto-Clips",
        ClipTypeVod => "Full Session / VODs",
        ClipTypeImported => "Imported",
        _ => key
    };
    public string LibraryFolderDisplay => string.IsNullOrWhiteSpace(Settings.LibraryFolder)
        ? "Choose a folder"
        : Settings.LibraryFolder;

    public string LibraryLocationText => $"Location: {LibraryFolderDisplay}";
    private long LibraryUsedBytes => AllClips.Sum(clip => clip.TotalSizeBytes);
    public string LibrarySizeDisplay => FormatBytes(LibraryUsedBytes);

    // Must be a plain field read: bindings can evaluate repeatedly during
    // layout, and Directory.Exists on an SMB path can block for seconds.
    // RefreshLibraryAsync updates this off the UI thread after it verifies
    // the configured root.
    private (long Total, long Free) DriveStats => _driveStats;

    private static (long Total, long Free) ReadDriveStats(string folder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return (0, 0);
            var drive = new DriveInfo(Path.GetPathRoot(folder) ?? folder);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch
        {
            return (0, 0);
        }
    }

    public bool HasDriveStats => DriveStats.Total > 0;
    public string LibraryDriveFreeOfTotalDisplay => HasDriveStats
        ? $"{FormatBytes(DriveStats.Free)} free of {FormatBytes(DriveStats.Total)}"
        : "Unavailable";
    public string LibraryDriveUsedPercentDisplay => HasDriveStats
        ? $"{(int)Math.Round((DriveStats.Total - DriveStats.Free) * 100.0 / DriveStats.Total)}% used"
        : string.Empty;
    public double LibraryDriveUsedFraction => HasDriveStats
        ? Math.Clamp((DriveStats.Total - DriveStats.Free) / (double)DriveStats.Total, 0, 1)
        : 0;

    // ---- Library storage limit ----------------------------------------
    // Optional soft cap on the library's own size. With one set, the sidebar
    // ring fills against it (that's the number the user actually cares about
    // once they've chosen one); with no limit it falls back to showing whole-
    // drive usage so the ring is never just an empty outline.
    private const long BytesPerGb = 1_073_741_824;

    public sealed record StorageLimitOption(string Label, int Gb);

    public IReadOnlyList<StorageLimitOption> LibraryStorageLimitOptions { get; } = new StorageLimitOption[]
    {
        new("No limit", 0),
        new("25 GB", 25),
        new("50 GB", 50),
        new("100 GB", 100),
        new("250 GB", 250),
        new("500 GB", 500),
        new("1 TB", 1024),
        new("Custom", -1)
    };

    private bool _customLibraryStorageLimitSelected;

    public StorageLimitOption SelectedLibraryStorageLimit
    {
        get
        {
            if (IsCustomLibraryStorageLimit) return LibraryStorageLimitOptions[^1];
            return LibraryStorageLimitOptions.FirstOrDefault(option => option.Gb == Settings.LibraryStorageLimitGb) ?? LibraryStorageLimitOptions[0];
        }
        set
        {
            if (value.Gb < 0)
            {
                _customLibraryStorageLimitSelected = true;
                if (Settings.LibraryStorageLimitGb <= 0) Settings.LibraryStorageLimitGb = 100;
            }
            else
            {
                _customLibraryStorageLimitSelected = false;
                Settings.LibraryStorageLimitGb = value.Gb;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomLibraryStorageLimit));
            OnPropertyChanged(nameof(CustomLibraryStorageLimitGb));
            NotifyStorageChrome();
            SaveSettings();
        }
    }

    // Custom is active when explicitly picked, or when a saved value doesn't
    // match any preset (a previous custom number surviving a restart).
    public bool IsCustomLibraryStorageLimit =>
        _customLibraryStorageLimitSelected ||
        (Settings.LibraryStorageLimitGb > 0 && LibraryStorageLimitOptions.All(option => option.Gb != Settings.LibraryStorageLimitGb));

    public string CustomLibraryStorageLimitGb
    {
        get => Settings.LibraryStorageLimitGb > 0 ? Settings.LibraryStorageLimitGb.ToString() : string.Empty;
        set
        {
            if (int.TryParse(value, out var gb))
            {
                Settings.LibraryStorageLimitGb = Math.Clamp(gb, 1, 1_000_000);
                NotifyStorageChrome();
                SaveSettings();
            }

            SyncNumericBox(nameof(CustomLibraryStorageLimitGb), value, Settings.LibraryStorageLimitGb);
        }
    }

    public bool HasLibraryStorageLimit => Settings.LibraryStorageLimitGb > 0;
    private long LibraryStorageLimitBytes => Settings.LibraryStorageLimitGb * BytesPerGb;
    public bool IsOverLibraryStorageLimit => HasLibraryStorageLimit && LibraryUsedBytes > LibraryStorageLimitBytes;

    public double LibraryStorageLimitUsedFraction => HasLibraryStorageLimit
        ? Math.Clamp(LibraryUsedBytes / (double)LibraryStorageLimitBytes, 0, 1)
        : 0;

    // What the sidebar ring actually draws: the limit when there is one,
    // otherwise whole-drive usage.
    public double LibraryStorageRingFraction => HasLibraryStorageLimit ? LibraryStorageLimitUsedFraction : LibraryDriveUsedFraction;

    // Over-limit stays a fixed red - that's a warning, and it would stop
    // reading as one if it followed the user's accent. Under the limit uses
    // the app's accent brush, which itself tracks the Windows accent colour.
    public IBrush LibraryStorageRingBrush => IsOverLibraryStorageLimit
        ? AppThemeService.Brush("Semantic_E5484D", "#E5484D")
        : Application.Current?.Resources["AccentBrush"] as IBrush ?? AppThemeService.Brush("AccentBrush", "#5864E8");

    public string LibraryStorageLimitSummary
    {
        get
        {
            if (!HasLibraryStorageLimit) return $"{FormatBytes(LibraryUsedBytes)} used - No Limit";
            var percent = (int)Math.Round(LibraryUsedBytes * 100.0 / LibraryStorageLimitBytes);
            return $"{FormatBytes(LibraryUsedBytes)} of {LibraryStorageLimitLabel} ({percent}%)";
        }
    }

    // Any limit past 1024 GB reads in TB, not just the round multiples that
    // divide exactly - a custom 1500 GB used to render as "1500 GB", wide
    // enough to run out of the rail it sits in. One decimal, and no trailing
    // ".0" on the round ones.
    private string LibraryStorageLimitLabel
    {
        get
        {
            var gb = Settings.LibraryStorageLimitGb;
            if (gb < 1024) return $"{gb} GB";
            var tb = gb / 1024d;
            return tb % 1 == 0 ? $"{tb:0} TB" : $"{tb:0.#} TB";
        }
    }

    // Shown stacked under the sidebar ring, always - has to fit the 64px
    // rail, so it's just "of <limit>" under the used figure, or "No Limit"
    // when there's none, so the current setting is readable without opening
    // the flyout (the used figure above it stays visible either way).
    public string LibraryStorageLimitShortDisplay => HasLibraryStorageLimit ? $"of {LibraryStorageLimitLabel}" : "No Limit";

    private void NotifyStorageChrome()
    {
        OnPropertyChanged(nameof(HasLibraryStorageLimit));
        OnPropertyChanged(nameof(IsOverLibraryStorageLimit));
        OnPropertyChanged(nameof(LibraryStorageLimitUsedFraction));
        OnPropertyChanged(nameof(LibraryStorageRingFraction));
        OnPropertyChanged(nameof(LibraryStorageRingBrush));
        OnPropertyChanged(nameof(LibraryStorageLimitSummary));
        OnPropertyChanged(nameof(LibraryStorageLimitShortDisplay));
    }
    // The library total still drives the limit and the clip estimate; the
    // storage card splits it by where the clips came from.
    private (long Bytes, int Count) LibraryUsage(Func<ClipCardViewModel, bool> include)
    {
        long bytes = 0;
        var count = 0;
        foreach (var clip in AllClips)
        {
            if (!include(clip)) continue;
            bytes += clip.TotalSizeBytes;
            count++;
        }
        return (bytes, count);
    }

    private (long Bytes, int Count) ClypDatClipUsage => LibraryUsage(clip => !clip.IsExternalImport);
    private (long Bytes, int Count) MedalImportUsage => LibraryUsage(clip => clip.IsMedalImport);
    private (long Bytes, int Count) SteelSeriesImportUsage => LibraryUsage(clip => clip.IsSteelSeriesImport && !clip.IsMedalImport);

    private double FractionOfDrive(long bytes) => HasDriveStats ? Math.Clamp(bytes / (double)DriveStats.Total, 0, 1) : 0;
    public double LibraryUsedFractionOfDrive => FractionOfDrive(ClypDatClipUsage.Bytes);
    public double MedalImportFractionOfDrive => FractionOfDrive(MedalImportUsage.Bytes);
    public double SteelSeriesImportFractionOfDrive => FractionOfDrive(SteelSeriesImportUsage.Bytes);
    public double LibraryOtherUsedFractionOfDrive => HasDriveStats
        ? Math.Clamp((DriveStats.Total - DriveStats.Free - LibraryUsedBytes) / (double)DriveStats.Total, 0, 1)
        : 0;
    public string LibraryClipsUsageDisplay => UsageLine("ClypDat clips", ClypDatClipUsage);
    public bool HasMedalImports => MedalImportUsage.Count > 0;
    public string MedalImportUsageDisplay => UsageLine("Medal imports", MedalImportUsage);
    public bool HasSteelSeriesImports => SteelSeriesImportUsage.Count > 0;
    public string SteelSeriesImportUsageDisplay => UsageLine("SteelSeries imports", SteelSeriesImportUsage);
    private static string UsageLine(string label, (long Bytes, int Count) usage) =>
        $"{label}: {FormatBytes(usage.Bytes)} ({usage.Count} {(usage.Count == 1 ? "clip" : "clips")})";
    public string LibraryOtherUsageDisplay => HasDriveStats
        ? $"Rest of drive: {FormatBytes(Math.Max(0, DriveStats.Total - DriveStats.Free - LibraryUsedBytes))}"
        : string.Empty;
    // Rough "how many more clips could fit" estimate from this library's
    // own average clip size - meaningless with zero clips to average from.
    public string LibraryPossibleClipsDisplay
    {
        get
        {
            if (!HasDriveStats || AllClips.Count == 0) return string.Empty;
            var averageBytes = LibraryUsedBytes / (double)AllClips.Count;
            if (averageBytes <= 0) return string.Empty;
            var possible = (long)(DriveStats.Free / averageBytes);
            return $"Possible number of clips: ~{possible:N0}";
        }
    }

    public string HotkeyDisplay => IsCapturingHotkey && !IsCapturingFullSessionHotkey ? "Press keys..." : EffectiveSaveReplayHotkey;
    public string FullSessionHotkeyDisplay => IsCapturingHotkey && IsCapturingFullSessionHotkey ? "Press keys..." : EffectiveFullSessionHotkey;

    public string EffectiveSaveReplayHotkey
    {
        get
        {
            if (IsEffectiveDesktopCapture) return Settings.SaveReplayHotkey;
            var key = string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey) ? ActiveGameDetection.ExeName : ActiveGameDetection.DetectionKey;
            return CustomGameSettingsResolver.Resolve(Settings, key).SaveReplayHotkey;
        }
    }

    public string EffectiveFullSessionHotkey
    {
        get
        {
            if (IsEffectiveDesktopCapture) return Settings.FullSessionHotkey;
            var key = string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey) ? ActiveGameDetection.ExeName : ActiveGameDetection.DetectionKey;
            return CustomGameSettingsResolver.Resolve(Settings, key).FullSessionHotkey;
        }
    }

    public int SelectedCount => _selectedPaths.Count;
    public bool HasSelection => SelectedCount > 0;
    public bool HasNoSelection => !HasSelection;
    public bool ShowLibraryActions => HasNoSelection && IsLibraryVisible;
    public bool ShowLibraryStatus => IsLibraryVisible;

    // Drives the "Building your library..." banner - HydrateLibraryClipsAsync
    // (one clip's ffprobe/thumbnail at a time, see its ParallelOptions) can
    // take a while on a large or network-drive library, and without this the
    // window otherwise looks idle/frozen while every card's duration is
    // still 0:00 and thumbnails are still filling in.
    public bool IsHydratingLibrary
    {
        get => _isHydratingLibrary;
        private set => SetProperty(ref _isHydratingLibrary, value);
    }

    public int HydrationTotal
    {
        get => _hydrationTotal;
        private set
        {
            if (!SetProperty(ref _hydrationTotal, value)) return;
            OnPropertyChanged(nameof(HydrationProgressText));
            OnPropertyChanged(nameof(HydrationProgressFraction));
        }
    }

    public int HydrationCompleted
    {
        get => _hydrationCompleted;
        private set
        {
            if (!SetProperty(ref _hydrationCompleted, value)) return;
            OnPropertyChanged(nameof(HydrationProgressText));
            OnPropertyChanged(nameof(HydrationProgressFraction));
        }
    }

    // Which of the three hydration passes is currently running (RunHydrationPassAsync) -
    // "Loading clip info" / "Loading thumbnails" / "Loading timelines".
    public string HydrationPhaseLabel
    {
        get => _hydrationPhaseLabel;
        private set
        {
            if (!SetProperty(ref _hydrationPhaseLabel, value)) return;
            OnPropertyChanged(nameof(HydrationProgressText));
        }
    }

    public string HydrationProgressText => $"{HydrationPhaseLabel}... {HydrationCompleted}/{HydrationTotal}";
    public double HydrationProgressFraction => HydrationTotal > 0 ? (double)HydrationCompleted / HydrationTotal : 0;

    // Estimated time left for the WHOLE hydration job (all three passes),
    // not just the current one - UpdateHydrationEta computes the RATE from
    // the current phase alone (HydrationCompleted/_hydrationClock, both
    // reset every phase) and projects it across every item still left in
    // the whole job, so the estimate reacts immediately once a slower/
    // faster phase starts instead of staying dragged toward an earlier
    // phase's very different pace.
    public string HydrationEtaText
    {
        get => _hydrationEtaText;
        private set
        {
            if (!SetProperty(ref _hydrationEtaText, value)) return;
            // HasHydrationEta is computed off this field - without this its
            // own IsVisible binding never re-evaluates past its initial
            // false, so the ETA text stays permanently hidden even once
            // HydrationEtaText itself starts updating.
            OnPropertyChanged(nameof(HasHydrationEta));
        }
    }

    public bool HasHydrationEta => !string.IsNullOrEmpty(HydrationEtaText);

    // Transient message shown when a card is clicked before
    // HydrateLibraryClipsAsync has reached it - see OpenClipAsync. Clears
    // itself after a few seconds via _clipNotReadyMessageTimer.
    public string ClipNotReadyMessage
    {
        get => _clipNotReadyMessage;
        private set
        {
            if (!SetProperty(ref _clipNotReadyMessage, value)) return;
            OnPropertyChanged(nameof(HasClipNotReadyMessage));
        }
    }

    public bool HasClipNotReadyMessage => !string.IsNullOrEmpty(ClipNotReadyMessage);

    // Live state of the background clip-repair sweep, painted onto the affected
    // clip tiles themselves (see ApplyClipRepairProgress). A clip being repaired
    // is unwatchable until it lands, so the tile says so rather than a banner
    // elsewhere on the page.
    private ClipRepairSweep.Progress _clipRepairProgress;
    private DispatcherTimer? _clipRepairTicker;
    public string SelectionSummary
    {
        get
        {
            var selectedSize = AllClips
                .Where(clip => clip.IsSelected)
                .Sum(clip => clip.TotalSizeBytes);
            return $"{SelectedCount} selected - {FormatBytes(selectedSize)}";
        }
    }

    public double CardWidth
    {
        get => _cardWidth;
        private set => SetProperty(ref _cardWidth, value);
    }

    public int CardColumns
    {
        get => _cardColumns;
        private set => SetProperty(ref _cardColumns, value);
    }

    // Replay is armed but capture is held stopped for an unavailable display
    // or session; IsReplayRecording stays true throughout.
    public bool IsReplaySuspended
    {
        get => _isReplaySuspended;
        set
        {
            if (!SetProperty(ref _isReplaySuspended, value)) return;
            OnPropertyChanged(nameof(IsReplayArming));
            OnPropertyChanged(nameof(IsReplayReady));
            RefreshRecordingPresentation();
        }
    }
    private bool _isReplaySuspended;

    public bool IsReplayRecording
    {
        get => _isReplayRecording;
        set
        {
            if (!SetProperty(ref _isReplayRecording, value)) return;
            MemoryTrimmer.Recording = value;
            RecorderStatus = value ? "Replay On" : "Replay Off";
            OnPropertyChanged(nameof(IsReplayArming));
            OnPropertyChanged(nameof(IsReplayReady));
            if (value)
            {
                MarkReplayBufferRestarted();
            }
            else
            {
                ReplayQualityRestartRequired = false;
            }
            UpdateDiscordPresence();
        }
    }

    private CancellationTokenSource? _gameIconSweepCts;
    private bool _gameIconWorkQueued;

    private void CaptureBackgroundWorkGate_OnStateChanged(bool captureActive)
    {
        if (captureActive)
        {
            try { _gameIconSweepCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        if (!_gameIconWorkQueued) return;
        _gameIconWorkQueued = false;
        Dispatcher.UIThread.Post(RequestMissingGameIcons);
    }

    private ReplayCaptureHealth _recordingHealth = ReplayCaptureHealth.Unknown("Native");
    private RecordingPresentation _recordingPresentation = new("Off", "Recording is off.");
    private DispatcherTimer? _recordingFlashTimer;
    private bool _recordingDotBright = true;
    public string RecordingDetail => _recordingPresentation.Detail;
    public string RecordingDotColor => _recordingPresentation.DotColor;
    public bool RecordingDotVisible => _recordingPresentation.DotColor != "Transparent";
    public bool IsRecordingLive => _recordingPresentation.Flash;
    public double RecordingDotOpacity => !_recordingPresentation.Flash || _recordingDotBright ? 1 : 0.15;
    private void RefreshRecordingPresentation()
    {
        _recordingPresentation = RecordingPresentation.Resolve(_recordingHealth, IsReplayRecording, ReplayBufferEnabled,
            _recorderStatus.Contains("Saving Session", StringComparison.Ordinal) || _recorderStatus.Contains("Stopping", StringComparison.Ordinal),
            IsReplaySuspended);
        if (_recordingPresentation.Flash)
        {
            if (_recordingFlashTimer is null)
            {
                _recordingFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _recordingFlashTimer.Tick += (_, _) => { _recordingDotBright = !_recordingDotBright; OnPropertyChanged(nameof(RecordingDotOpacity)); };
            }
            _recordingFlashTimer.Start();
        }
        else { _recordingFlashTimer?.Stop(); _recordingDotBright = true; }
        OnPropertyChanged(nameof(RecorderStatus));
        OnPropertyChanged(nameof(RecordingDetail));
        OnPropertyChanged(nameof(RecordingDotColor));
        OnPropertyChanged(nameof(RecordingDotVisible));
        OnPropertyChanged(nameof(RecordingDotOpacity));
        OnPropertyChanged(nameof(IsRecordingLive));
    }

    public string RecorderStatus
    {
        get => _recordingPresentation.Label;
        set { _recorderStatus = value; RefreshRecordingPresentation(); }
    }

    public string ActiveGame
    {
        get => _activeGame;
        set => SetProperty(ref _activeGame, value);
    }

    public GameDetection ActiveGameDetection
    {
        get => _activeGameDetection;
        set
        {
            if (!SetProperty(ref _activeGameDetection, value)) return;
            // The trimmer needs to know whether a game is actually running
            // before it decides a multi-hundred-millisecond GC pause is
            // affordable - see MemoryTrimmer.GameRunning.
            MemoryTrimmer.GameRunning = value.IsDetected;
            if (value.IsDetected) EnsureGameCaptureRow(value);
            RemoveGameAudioProcessSelections();
            OnPropertyChanged(nameof(IsAutomaticGameCapture));
            OnPropertyChanged(nameof(IsEffectiveDesktopCapture));
            OnPropertyChanged(nameof(EffectiveReplayCaptureSource));
            OnPropertyChanged(nameof(ReplayBufferStateSummary));
            RefreshReplayRowSummaries();
            RefreshRecordingPresentation();
            OnPropertyChanged(nameof(HotkeyDisplay));
            UpdateDiscordPresence();
        }
    }

    // A detected game with no catalog entry and no prior override just gets
    // played fine (detection doesn't require a catalog match), but it never
    // showed up in Game Detection settings unless the user found it and
    // manually added it via "add a running game". Auto-adding it here as a
    // custom override row (same shape AddCustomGame produces) means any game
    // you actually play surfaces there on its own, with a sane default
    // display name, so the per-game backend override is discoverable.
    private void EnsureGameCaptureRow(GameDetection detection)
    {
        var detectionKey = string.IsNullOrWhiteSpace(detection.DetectionKey) ? detection.ExeName : detection.DetectionKey;
        if (string.IsNullOrWhiteSpace(detectionKey)) return;

        var existing = Settings.GameCaptureOverrides.FirstOrDefault(g => string.Equals(g.ExecutableName, detectionKey, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            // ExecutableName is the detection key (e.g. "steam-381210" for a
            // Catalog-origin row), not a real filename - ProcessName is what
            // Game Detection's UI actually shows as the subtitle. Rows saved
            // before this field existed have it empty; backfill it silently
            // from the live detection instead of leaving the row permanently
            // unresolved until the user removes and re-adds it.
            var changed = false;
            if (string.IsNullOrWhiteSpace(existing.ProcessName) && !string.IsNullOrWhiteSpace(detection.ExeName) && !string.Equals(existing.ProcessName, detection.ExeName, StringComparison.OrdinalIgnoreCase))
            {
                existing.ProcessName = detection.ExeName;
                changed = true;
            }
            // Rows migrated from settings written before display names were
            // stored carry Origin "Backend" and an EMPTY name (see
            // AppSettingsStore). Every list in the app filters nameless rows
            // out, so those games were invisible in Game Detection and in the
            // Custom Game Settings picker no matter how often they were played
            // - which read as "only Steam games are detected", because Steam
            // titles resolve to a steam-{appid} key and get a fresh, named row
            // instead of matching one of these. Name it the moment a real
            // detection can.
            if (string.IsNullOrWhiteSpace(existing.DisplayName) && !string.IsNullOrWhiteSpace(detection.DisplayName))
            {
                existing.DisplayName = detection.DisplayName;
                if (string.Equals(existing.Origin, "Backend", StringComparison.OrdinalIgnoreCase))
                {
                    // No longer just a stored backend choice: it is a game the
                    // user plays, and Game Detection should treat it as one.
                    existing.Origin = "UserCustom";
                }

                changed = true;
                AppLog.Info($"Game detection: named legacy row '{existing.ExecutableName}' as '{detection.DisplayName}'.");
            }

            // A name saved before the SteamGameLibrary encoding fix landed can
            // still carry a U+FFFD replacement character baked in permanently
            // (the original bytes are already gone) - if a fresh detection
            // resolves the same game cleanly now, repair the stored name.
            if (existing.DisplayName.Contains('�') && !string.IsNullOrWhiteSpace(detection.DisplayName) && !detection.DisplayName.Contains('�'))
            {
                existing.DisplayName = detection.DisplayName;
                changed = true;
            }
            if (changed)
            {
                SaveSettings();
                RebuildGameCaptureRows();
                RebuildCustomGameCandidates();
            }
            return;
        }
        // Removing a game adds it here. Without this check the very next
        // detection tick auto-added it straight back, which is why Remove
        // looked like it did nothing for a game that was currently running.
        if (Settings.IgnoredGameExecutables.Contains(detectionKey, StringComparer.OrdinalIgnoreCase)) return;

        Settings.GameCaptureOverrides.Add(new GameCaptureOverride
        {
            ExecutableName = detectionKey,
            DisplayName = detection.DisplayName,
            ProcessName = detection.ExeName,
            Origin = detection.MatchSource is GameMatchSource.Catalog or GameMatchSource.Steam or GameMatchSource.Epic or GameMatchSource.BattleNet or GameMatchSource.Riot ? "Catalog" : "UserCustom"
        });
        SaveSettings();
        RebuildGameCaptureRows();
        RebuildCustomGameCandidates();
        GameCatalogChanged?.Invoke(this, EventArgs.Empty);
        AppLog.Info($"Game detection: auto-added {detection.DisplayName} ({detectionKey}) to Game Detection settings.");
    }

    public bool IsEditorVisible
    {
        get => _isEditorVisible;
        private set
        {
            if (!SetProperty(ref _isEditorVisible, value)) return;
            // Opening a clip from anywhere leaves the Shared clips page.
            if (value) IsSharedClipsVisible = false;
            MemoryTrimmer.EditorOpen = value;
            // The idle filmstrip sweep is the heaviest thing the app does to
            // the library disk (up to 11 ffmpeg frame grabs per clip, across
            // the whole library) and it only ever paused for an active game.
            // On a cold start it is still running when the user clicks their
            // first clip, so libvlc's open of that clip queues behind it on
            // the same cold disk - the "editor takes forever to appear" half
            // of this. Editing beats pre-generating strips for clips nobody
            // is looking at; the sweep resumes when the editor closes.
            UpdateDiscordPresence();
            // The waveform sweep is chained ahead of the filmstrip sweep (see
            // StartBackgroundWaveformHydration), so starting it starts both.
            if (value)
            {
                _backgroundFilmstripCts?.Cancel();
                _backgroundWaveformCts?.Cancel();
            }
            else
            {
                StartBackgroundWaveformHydration();
            }
            OnPropertyChanged(nameof(IsLibraryVisible));
            OnPropertyChanged(nameof(IsSettingsVisible));
            OnPropertyChanged(nameof(ShowLibraryActions));
            OnPropertyChanged(nameof(ShowLibraryStatus));
            OnPropertyChanged(nameof(ShowHeaderUpdateButton));
            OnPropertyChanged(nameof(HasSelectedCaptureBackend));
            OnPropertyChanged(nameof(EditorSidebarWidth));
            ApplyPendingLibraryLayout();
            if (value) ApplyEditorStatsDefault();
        }
    }

    public bool IsSettingsVisible
    {
        get => _isSettingsVisible;
        private set
        {
            if (!SetProperty(ref _isSettingsVisible, value)) return;
            // Messages belong to this Settings visit. Opening also dismisses
            // an HTTP response that arrived after the previous visit closed.
            _cs2MatchHistory?.ClearStatus();
            RaiseCs2MatchHistoryChanged();
            // Leaving Settings drops the editor's unapplied preview at once, the
            // same as moving to another section does, so the app is never left
            // painted in colours nobody saved.
            if (!value && IsThemeEditorOpen) CancelCustomTheme();
            UpdateDiscordPresence();
            OnPropertyChanged(nameof(IsLibraryVisible));
            OnPropertyChanged(nameof(ShowLibraryActions));
            OnPropertyChanged(nameof(ShowLibraryStatus));
            OnPropertyChanged(nameof(ShowHeaderUpdateButton));
            ApplyPendingLibraryLayout();
        }
    }

    private bool _isHelpVisible;
    private bool _wasEditorVisibleBeforeHelp;
    public bool IsHelpVisible
    {
        get => _isHelpVisible;
        private set
        {
            if (!SetProperty(ref _isHelpVisible, value)) return;
            OnPropertyChanged(nameof(IsLibraryVisible));
            OnPropertyChanged(nameof(ShowLibraryActions));
            OnPropertyChanged(nameof(ShowLibraryStatus));
            OnPropertyChanged(nameof(ShowHeaderUpdateButton));
        }
    }

    public bool IsLibraryVisible => !IsEditorVisible && !IsSettingsVisible && !IsHelpVisible && !IsSharedClipsVisible;

    public void OpenHelp()
    {
        if (IsHelpVisible) return;
        _wasEditorVisibleBeforeHelp = IsEditorVisible;
        IsHelpVisible = true;
        IsEditorVisible = false;
    }

    public void CloseHelp(bool restoreEditor = true)
    {
        if (!IsHelpVisible) return;
        var reopenEditor = restoreEditor && _wasEditorVisibleBeforeHelp && !string.IsNullOrWhiteSpace(SelectedVideoPath);
        if (reopenEditor) IsEditorVisible = true;
        IsHelpVisible = false;
    }

    // Header update control reopens a known update; it never performs a
    // network check itself.
    public bool HasAvailableUpdate
    {
        get => _hasAvailableUpdate;
        set
        {
            if (!SetProperty(ref _hasAvailableUpdate, value)) return;
            OnPropertyChanged(nameof(ShowHeaderUpdateButton));
        }
    }

    // Nightly has its own header button that shows build progress.
    public bool ShowHeaderUpdateButton => HasAvailableUpdate && !IsNightlyChannel;

    // Dot on the header's Notice Board bell: something new, or a critical notice
    // not yet acknowledged.
    public bool HasUnreadNotices
    {
        get => _hasUnreadNotices;
        set => SetProperty(ref _hasUnreadNotices, value);
    }
    private bool _hasUnreadNotices;

    public double EditorSidebarWidth => 64;

    // Always one section showing - there is no collapsed state. The sidebar
    // column keeps a fixed width whichever section is up, so the video rect never
    // moves, and the owned windows pinned to it (the hover bar, the paused badge)
    // never have to chase a resize.
    public EditorSidebarSection ActiveEditorSidebarSection
    {
        get => _activeEditorSidebarSection;
        private set
        {
            if (!SetProperty(ref _activeEditorSidebarSection, value)) return;
            OnPropertyChanged(nameof(IsEditorInfoSidebarActive));
            OnPropertyChanged(nameof(IsEditorEffectsSidebarActive));
            OnPropertyChanged(nameof(IsEditorOverlaysSidebarActive));
            OnPropertyChanged(nameof(IsEditorExportSidebarActive));
            OnPropertyChanged(nameof(IsEditorStatsSidebarActive));
        }
    }

    public bool IsEditorInfoSidebarActive => ActiveEditorSidebarSection == EditorSidebarSection.Info;
    public bool IsEditorEffectsSidebarActive => ActiveEditorSidebarSection == EditorSidebarSection.Effects;
    public bool IsEditorOverlaysSidebarActive => ActiveEditorSidebarSection == EditorSidebarSection.Overlays;
    public bool IsEditorExportSidebarActive => ActiveEditorSidebarSection == EditorSidebarSection.Export;

    public void OpenEditorSidebar(EditorSidebarSection section)
    {
        _editorStatsSidebarPreference.UserSelected();
        ActiveEditorSidebarSection = section;
    }

    private bool _isVideoFullscreen;

    // True while the video-only fullscreen overlay (MainWindow.axaml) is
    // showing - set by the view via SetVideoFullscreen, not toggled
    // directly from XAML. The overlay reparents the SAME EditorVideoView
    // control into its own host rather than using a second VideoView -
    // hot-swapping MediaPlayer between two native video surfaces proved
    // unreliable (LibVLC never rendered a frame into the new one), and
    // running two live native surfaces at once raced for on-top-ness
    // (native surfaces don't respect Avalonia's managed z-order).
    public bool IsVideoFullscreen
    {
        get => _isVideoFullscreen;
        private set => SetProperty(ref _isVideoFullscreen, value);
    }

    public void SetVideoFullscreen(bool value) => IsVideoFullscreen = value;

    public bool IsEditorVideoAreaVisible => !IsEditorVideoLoading;

    // Editor's master output volume - MainWindow.axaml.cs forwards changes to
    // PlaybackSession.SetMasterVolume via the ViewModel.PropertyChanged
    // subscription already used for a couple of other view-affecting
    // properties, same pattern as Cs2AutoClipEnabled.
    public double MasterVolumePercent
    {
        get => _masterVolumePercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 150);
            if (!SetProperty(ref _masterVolumePercent, clamped)) return;
            Settings.EditorMasterVolume = clamped;
            SaveSettings();
            OnPropertyChanged(nameof(EffectiveMasterVolumePercent));
            OnPropertyChanged(nameof(IsMasterVolumeNonDefault));
        }
    }

    // Drives the master volume reset button (MainWindow.axaml) - same
    // "only show once it's actually off-default" behavior as
    // TrackLaneViewModel.IsVolumeNonDefault.
    public bool IsMasterVolumeNonDefault => Math.Abs(MasterVolumePercent - 100) > 0.01;

    // Independent of MasterVolumePercent so un-muting restores whatever level
    // was set before - same pattern as TrackLaneViewModel.IsMuted. Not
    // persisted (matches per-track mute, which also resets each session);
    // only the volume LEVEL is a saved preference.
    public bool IsMasterMuted
    {
        get => _isMasterMuted;
        set
        {
            if (!SetProperty(ref _isMasterMuted, value)) return;
            OnPropertyChanged(nameof(EffectiveMasterVolumePercent));
        }
    }

    // What PlaybackSession's output should actually use - 0 while muted, the
    // real percent otherwise. Also what the volume icon's tier (mute/low/
    // high) is driven from, so toggling mute updates the icon exactly like
    // dragging the slider to 0 would.
    public double EffectiveMasterVolumePercent => IsMasterMuted ? 0 : MasterVolumePercent;

    // Scroll-to-zoom on the video (both the normal editor and fullscreen -
    // it's the SAME EditorVideoView control reparented between the two, see
    // MainWindow.axaml.cs's FullscreenButton_OnClick). 1.0 = no zoom;
    // clamped so it can never zoom OUT past the frame (no black margin) or
    // in so far the picture is unusable.
    public double VideoZoom
    {
        get => _videoZoom;
        set
        {
            var clamped = Math.Clamp(value, 1.0, 4.0);
            if (!SetProperty(ref _videoZoom, clamped)) return;
            OnPropertyChanged(nameof(IsVideoZoomed));
            // Re-clamping here (not just relying on VideoPanY's own setter)
            // matters when zooming OUT shrinks the valid pan range - without
            // this, a pan set at 3x zoom would stay at its old value at 1.5x,
            // even though the transform math would then be panning past the
            // frame edge.
            VideoPanY = _videoPanY;
        }
    }

    public bool IsVideoZoomed => VideoZoom > 1.0;

    // Normalized -1..1 - MainWindow.axaml.cs's UpdateVideoTransform turns this
    // into an actual pixel offset against the video's current rendered
    // height and zoom level, since that's layout-dependent and not something
    // a plain binding can compute.
    public double VideoPanY
    {
        get => _videoPanY;
        set => SetProperty(ref _videoPanY, Math.Clamp(value, -1, 1));
    }

    // Called on every clip open (OpenMedia) - a fresh clip should always
    // start at the normal, unzoomed view rather than carrying over whatever
    // zoom/pan the previous clip was left at.
    private void ResetVideoZoom()
    {
        VideoZoom = 1.0;
        VideoPanY = 0;
    }

    // AppUpdateService.CurrentVersion is a System.Version, always 4 components -
    // our own <Version> in the csproj is 3-part (e.g. "0.1.1"), so the SDK-
    // generated AssemblyVersion pads a trailing ".0" that ToString() would show.
    public string AppVersionDisplay
    {
        get
        {
            var version = AppUpdateService.CurrentVersion;
            return NightlyBuild.Commit is { } nightly
                ? $"v{version.Major}.{version.Minor}.{version.Build} · Nightly {nightly[..7]}"
                : $"v{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    // ClypDat.App.csproj's SetSourceRevisionId target folds "+<short-hash>" onto
    // AssemblyInformationalVersion at build time (e.g. "0.1.7+a1b2c3d") - a
    // completely separate attribute from AssemblyVersion, which is what
    // AppVersionDisplay/AppUpdateService's update check both read instead,
    // so showing this here doesn't affect update-check behavior at all.
    // Empty whenever git wasn't available at build time (source distributed
    // without .git, git missing from PATH) - the target just leaves the
    // informational version at its plain, hash-less default then.
    private static readonly string CommitHash = ResolveCommitHash();

    private static string ResolveCommitHash()
    {
        var informational = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational)) return string.Empty;

        var plusIndex = informational.IndexOf('+');
        return plusIndex >= 0 && plusIndex + 1 < informational.Length ? informational[(plusIndex + 1)..] : string.Empty;
    }

    public bool HasAppCommit => CommitHash.Length > 0;
    public string AppCommitDisplay => $"({CommitHash})";
    public string AppCommitUrl => $"https://github.com/ClypLabs/ClypDat/commit/{CommitHash}";

    private string? _selectedImportSource;

    public string SelectedSettingsSection
    {
        get => _selectedSettingsSection;
        set
        {
            if (!SetProperty(ref _selectedSettingsSection, value)) return;
            if (!string.Equals(value, "Appearance", StringComparison.Ordinal)) CancelCustomTheme();
            OnPropertyChanged(nameof(IsImportSourcePickerVisible));
            OnPropertyChanged(nameof(IsMedalImportPageVisible));
            OnPropertyChanged(nameof(IsSteelSeriesImportPageVisible));
        }
    }

    public void SelectSettingsSection(string section)
    {
        if (string.Equals(section, "Import Clips", StringComparison.Ordinal)) SelectImportSource(null);
        SelectedSettingsSection = section;
        Settings.LastSettingsSection = section;
        SaveSettings();
    }

    public bool IsImportSourcePickerVisible => SelectedSettingsSection == "Import Clips" && string.IsNullOrWhiteSpace(_selectedImportSource);
    public bool IsMedalImportPageVisible => SelectedSettingsSection == "Import Clips" && string.Equals(_selectedImportSource, "Medal", StringComparison.Ordinal);
    public bool IsSteelSeriesImportPageVisible => SelectedSettingsSection == "Import Clips" && string.Equals(_selectedImportSource, "SteelSeries", StringComparison.Ordinal);

    public void SelectImportSource(string? source)
    {
        if (source is not (null or "Medal" or "SteelSeries")) return;
        if (string.Equals(_selectedImportSource, source, StringComparison.Ordinal)) return;
        _selectedImportSource = source;
        OnPropertyChanged(nameof(IsImportSourcePickerVisible));
        OnPropertyChanged(nameof(IsMedalImportPageVisible));
        OnPropertyChanged(nameof(IsSteelSeriesImportPageVisible));
    }

    public void BackToImportSources() => SelectImportSource(null);

    public bool IsCapturingHotkey
    {
        get => _isCapturingHotkey;
        set
        {
            if (!SetProperty(ref _isCapturingHotkey, value)) return;
            OnPropertyChanged(nameof(HotkeyDisplay));
            OnPropertyChanged(nameof(FullSessionHotkeyDisplay));
        }
    }

    private bool _isCapturingFullSessionHotkey;
    public bool IsCapturingFullSessionHotkey
    {
        get => _isCapturingFullSessionHotkey;
        set
        {
            if (!SetProperty(ref _isCapturingFullSessionHotkey, value)) return;
            OnPropertyChanged(nameof(HotkeyDisplay));
            OnPropertyChanged(nameof(FullSessionHotkeyDisplay));
        }
    }

    // Master switch for the buffer. MainWindow watches this property (see its
    // ViewModel.PropertyChanged handler) and starts/stops the capture to
    // match, so flipping it takes effect immediately rather than at the next
    // game-detection tick.
    public bool ReplayBufferEnabled
    {
        get => Settings.ReplayBufferEnabled;
        set
        {
            if (Settings.ReplayBufferEnabled == value) return;
            Settings.ReplayBufferEnabled = value;
            UpdateDiscordPresence();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayBufferStateSummary));
            RefreshReplayRowSummaries();
            RefreshRecordingPresentation();
            SaveSettings();
        }
    }

    public bool IsDesktopCapture => string.Equals(Settings.ReplayCaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase);

    public bool IsAutomaticGameCapture => IsDesktopCapture && Settings.ReplayAutoSwitchToGameCapture && ActiveGameDetection.IsDetected;

    public bool IsEffectiveDesktopCapture => IsDesktopCapture && !IsAutomaticGameCapture;

    public string EffectiveReplayCaptureSource => IsAutomaticGameCapture
        ? $"Game Capture — automatic: {ActiveGameDetection.DisplayName}"
        : IsDesktopCapture ? "Desktop Capture" : "Game Capture";

    // Row values for the replay flyout. They are deliberately shorter than the
    // strings the old dropdowns showed - a row has one line to say what the
    // buffer is set to, and the chooser behind it carries the detail.
    public string ReplayCaptureSourceSummary => IsAutomaticGameCapture
        ? "Game (automatic)"
        : IsDesktopCapture ? "Desktop" : "Game";

    public string ReplayQualitySummary =>
        $"{Settings.ReplayMaxHeight}p@{Settings.ReplayFrameRate} {Settings.ReplayBitrateMbps}M";

    public string ReplayDurationSummary => SelectedReplayDurationPreset?.Label ?? string.Empty;

    public bool HasDetectedGame => ActiveGameDetection.IsDetected;

    public Bitmap? ActiveGameIcon => ActiveGameDetection.IsDetected
        ? GameIconService.TryLoad(ActiveGameDetection.DisplayName)
        : null;

    public string ReplayStatusTitle => ActiveGameDetection.IsDetected
        ? ActiveGameDetection.DisplayName
        : "Waiting for a game";

    public string ReplayStatusDetail => ActiveGameDetection.IsDetected
        ? IsEffectiveDesktopCapture
            ? SelectedDesktopMonitor?.Label ?? "Recording this display"
            : "Recording this game"
        : "Click for detection options";

    // Every row value is derived, so the rows have to be told when any of the
    // settings underneath them move.
    private void RefreshReplayRowSummaries()
    {
        OnPropertyChanged(nameof(ReplayCaptureSourceSummary));
        OnPropertyChanged(nameof(ReplayQualitySummary));
        OnPropertyChanged(nameof(ReplayDurationSummary));
        OnPropertyChanged(nameof(HasDetectedGame));
        OnPropertyChanged(nameof(ActiveGameIcon));
        OnPropertyChanged(nameof(ReplayStatusTitle));
        OnPropertyChanged(nameof(ReplayStatusDetail));
    }

    public string ReplayBufferStateSummary => ReplayBufferEnabled
        ? IsAutomaticGameCapture
            ? $"Armed - automatically records {ActiveGameDetection.DisplayName}."
            : IsDesktopCapture
            ? $"Armed - records {SelectedDesktopMonitor?.Label ?? "primary display"} in the background."
            : "Armed - records in the background the instant a game is detected."
        : "Off - nothing is being recorded, and clips can't be saved.";

    public string SelectedReplayCaptureSource
    {
        get => _selectedReplayCaptureSource;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !SetProperty(ref _selectedReplayCaptureSource, value)) return;
            Settings.ReplayCaptureSource = string.Equals(value, "Desktop Capture", StringComparison.OrdinalIgnoreCase) ? "Desktop" : "Game";
            NotifyClypDatXboxActivityNeed();
            OnPropertyChanged(nameof(IsDesktopCapture));
            OnPropertyChanged(nameof(IsAutomaticGameCapture));
            OnPropertyChanged(nameof(IsEffectiveDesktopCapture));
            OnPropertyChanged(nameof(EffectiveReplayCaptureSource));
            OnPropertyChanged(nameof(ReplayBufferStateSummary));
            RefreshReplayRowSummaries();
            RefreshRecordingPresentation();
            SaveSettings();
        }
    }

    public DesktopMonitorOption? SelectedDesktopMonitor
    {
        get => _selectedDesktopMonitor;
        set
        {
            if (!SetProperty(ref _selectedDesktopMonitor, value) || value is null) return;
            Settings.ReplayDesktopMonitorDeviceName = value.DeviceName;
            OnPropertyChanged(nameof(ReplayHdrCompatibilityStatus));
            OnPropertyChanged(nameof(ReplayBufferStateSummary));
            RefreshReplayRowSummaries();
            RefreshRecordingPresentation();
            SaveSettings();
        }
    }

    public bool ReplayDesktopCaptureCursor
    {
        get => Settings.ReplayDesktopCaptureCursor;
        set
        {
            if (Settings.ReplayDesktopCaptureCursor == value) return;
            Settings.ReplayDesktopCaptureCursor = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ReplayAutoSwitchToGameCapture
    {
        get => Settings.ReplayAutoSwitchToGameCapture;
        set
        {
            if (Settings.ReplayAutoSwitchToGameCapture == value) return;
            Settings.ReplayAutoSwitchToGameCapture = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAutomaticGameCapture));
            OnPropertyChanged(nameof(IsEffectiveDesktopCapture));
            OnPropertyChanged(nameof(EffectiveReplayCaptureSource));
            OnPropertyChanged(nameof(ReplayBufferStateSummary));
            RefreshReplayRowSummaries();
            RefreshRecordingPresentation();
            SaveSettings();
        }
    }

    public void RefreshDesktopMonitors()
    {
        var monitors = DesktopMonitorService.GetMonitors();
        DesktopMonitors.Clear();
        foreach (var monitor in monitors) DesktopMonitors.Add(monitor);
        var selected = DesktopMonitorService.Resolve(Settings.ReplayDesktopMonitorDeviceName, monitors);
        _selectedDesktopMonitor = selected;
        if (!string.Equals(Settings.ReplayDesktopMonitorDeviceName, selected.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            Settings.ReplayDesktopMonitorDeviceName = selected.DeviceName;
            SaveSettings();
        }
        OnPropertyChanged(nameof(SelectedDesktopMonitor));
        OnPropertyChanged(nameof(ReplayHdrCompatibilityStatus));
        OnPropertyChanged(nameof(ReplayBufferStateSummary));
        RefreshReplayRowSummaries();
        RefreshRecordingPresentation();
    }

    public ReplayDurationPreset? SelectedReplayDurationPreset
    {
        get => _selectedReplayDurationPreset;
        set
        {
            if (!SetProperty(ref _selectedReplayDurationPreset, value) || value is null) return;
            Settings.ReplayDurationSeconds = value.Seconds;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    private ReplayBitrateRecommendation GetReplayBitrateRecommendation()
    {
        var isAv1 = string.Equals(Settings.ReplayVideoCodec, "AV1", StringComparison.OrdinalIgnoreCase);
        return Settings.ReplayMaxHeight switch
        {
            <= 480 => new ReplayBitrateRecommendation(5, 5),
            <= 720 => isAv1 ? new ReplayBitrateRecommendation(7, 7) : new ReplayBitrateRecommendation(10, 10),
            <= 1080 => isAv1 ? new ReplayBitrateRecommendation(7, 10) : new ReplayBitrateRecommendation(20, 20),
            <= 1440 => isAv1 ? new ReplayBitrateRecommendation(10, 20) : new ReplayBitrateRecommendation(25, 25),
            _ => isAv1 ? new ReplayBitrateRecommendation(20, 35) : new ReplayBitrateRecommendation(50, 70)
        };
    }

    public string ReplayBitrateRecommendationText
    {
        get
        {
            var recommendation = GetReplayBitrateRecommendation();
            var codec = IsReplayEncoderCpu ? "H.264" : SelectedReplayVideoCodec.Label;
            return $"Recommended for {codec} at {Settings.ReplayMaxHeight}p: {recommendation.RangeText}";
        }
    }

    public bool ReplayBitrateRecommendationNeedsApply =>
        Settings.ReplayBitrateMbps != GetReplayBitrateRecommendation().AutomaticMbps;

    public string ReplayBitrateRecommendationActionText =>
        $"Use {GetReplayBitrateRecommendation().AutomaticMbps}M";

    public void ApplyReplayBitrateRecommendation()
    {
        var recommendation = GetReplayBitrateRecommendation();
        var changed = Settings.ReplayBitrateMbps != recommendation.AutomaticMbps;
        Settings.ReplayBitrateMbps = recommendation.AutomaticMbps;
        _replayBitrateFollowsRecommendation = true;
        CustomReplayQualitySelected = true;
        _selectedReplayQualityPreset = ReplayQualityPresets[^1];

        if (changed)
        {
            OnPropertyChanged(nameof(SelectedReplayBitrateOption));
            OnPropertyChanged(nameof(SelectedReplayQualityPreset));
            OnPropertyChanged(nameof(IsCustomReplayQuality));
            NotifyReplayQualityWarning();
            UpdateReplayQualityRestartRequired();
        }

        NotifyReplayBitrateRecommendation();
        SaveSettings();
    }

    private void ApplyAutomaticReplayBitrate()
    {
        Settings.ReplayBitrateMbps = GetReplayBitrateRecommendation().AutomaticMbps;
        _replayBitrateFollowsRecommendation = true;
    }

    private void NotifyReplayBitrateRecommendation()
    {
        OnPropertyChanged(nameof(ReplayBitrateRecommendationText));
        OnPropertyChanged(nameof(ReplayBitrateRecommendationNeedsApply));
        OnPropertyChanged(nameof(ReplayBitrateRecommendationActionText));
    }

    public ResolutionOption SelectedReplayResolution
    {
        get => ReplayResolutions.FirstOrDefault(option => option.Height == Settings.ReplayMaxHeight) ?? ReplayResolutions.First(option => option.Height == 1080);
        set
        {
            var followsRecommendation = _replayBitrateFollowsRecommendation;
            Settings.ReplayMaxHeight = value.Height;

            CustomReplayQualitySelected = true;
            _selectedReplayQualityPreset = ReplayQualityPresets[^1];
            if (followsRecommendation)
            {
                ApplyAutomaticReplayBitrate();
                OnPropertyChanged(nameof(SelectedReplayBitrateOption));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedReplayQualityPreset));
            OnPropertyChanged(nameof(IsCustomReplayQuality));
            NotifyReplayBitrateRecommendation();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
            NotifyReplayQualityWarning();
        }
    }

    public int SelectedReplayFrameRate
    {
        get => _selectedReplayFrameRate;
        set
        {
            value = ReplayFrameRatePolicy.NormalizePersisted(value);
            if (!SetProperty(ref _selectedReplayFrameRate, value)) return;
            Settings.ReplayFrameRate = ReplayFrameRatePolicy.NormalizePersisted(value);
            CustomReplayQualitySelected = true;
            _selectedReplayQualityPreset = ReplayQualityPresets[^1];
            SaveSettings();
            UpdateReplayQualityRestartRequired();
            NotifyReplayQualityWarning();
            OnPropertyChanged(nameof(SelectedReplayQualityPreset));
            OnPropertyChanged(nameof(IsCustomReplayQuality));
        }
    }

    public ReplayQualityPreset? SelectedReplayQualityPreset
    {
        get => CustomReplayQualitySelected
            ? ReplayQualityPresets[^1]
            : _selectedReplayQualityPreset ?? ReplayQualityPresets.First(preset => preset.Matches(Settings.ReplayMaxHeight, Settings.ReplayFrameRate, Settings.ReplayBitrateMbps));
        set
        {
            if (value is null) return;
            if (value.IsCustom)
            {
                if (!CustomReplayQualitySelected && Settings.ReplayCustomQuality is { } custom)
                {
                    Settings.ReplayMaxHeight = custom.MaxHeight;
                    Settings.ReplayFrameRate = ReplayFrameRatePolicy.NormalizePersisted(custom.FrameRate);
                    Settings.ReplayBitrateMbps = custom.BitrateMbps;
                    _selectedReplayFrameRate = Settings.ReplayFrameRate;
                    _replayBitrateFollowsRecommendation = custom.BitrateFollowsRecommendation;
                    if (!ReplayResolutions.Any(option => option.Height == custom.MaxHeight))
                        ReplayResolutions.Add(new ResolutionOption($"Custom ({custom.MaxHeight}p)", custom.MaxHeight));
                    if (!ReplayBitrateOptions.Contains($"{custom.BitrateMbps}M")) ReplayBitrateOptions.Add($"{custom.BitrateMbps}M");
                }
                CustomReplayQualitySelected = true;
                _selectedReplayQualityPreset = value;
                OnPropertyChanged(nameof(SelectedReplayResolution));
                OnPropertyChanged(nameof(SelectedReplayFrameRate));
                OnPropertyChanged(nameof(SelectedReplayBitrateOption));
                NotifyReplayBitrateRecommendation();
                UpdateReplayQualityRestartRequired();
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCustomReplayQuality));
                NotifyReplayQualityWarning();
                SaveSettings();
                return;
            }

            if (CustomReplayQualitySelected)
                Settings.ReplayCustomQuality = new(Settings.ReplayMaxHeight, Settings.ReplayFrameRate,
                    Settings.ReplayBitrateMbps, _replayBitrateFollowsRecommendation);
            CustomReplayQualitySelected = false;
            _replayBitrateFollowsRecommendation = false;
            _selectedReplayQualityPreset = value;
            Settings.ReplayMaxHeight = value.Height;
            Settings.ReplayFrameRate = value.FrameRate;
            Settings.ReplayBitrateMbps = value.Bitrate;
            _selectedReplayFrameRate = value.FrameRate;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedReplayResolution));
            OnPropertyChanged(nameof(SelectedReplayFrameRate));
            OnPropertyChanged(nameof(SelectedReplayBitrateOption));
            OnPropertyChanged(nameof(IsCustomReplayQuality));
            NotifyReplayBitrateRecommendation();
            NotifyReplayQualityWarning();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public bool IsCustomReplayQuality => SelectedReplayQualityPreset?.IsCustom == true;

    public ReplayEncoderModeOption SelectedReplayEncoderMode
    {
        get => _selectedReplayEncoderMode ?? ReplayEncoderModes.First(mode => mode.Value == "GPU");
        set
        {
            if (value is null || string.Equals(Settings.ReplayEncoderMode, value.Value, StringComparison.OrdinalIgnoreCase)) return;
            var followsRecommendation = _replayBitrateFollowsRecommendation;
            Settings.ReplayEncoderMode = value.Value;
            _selectedReplayEncoderMode = value;
            if (string.Equals(value.Value, "CPU", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Settings.ReplayVideoCodec, "AV1", StringComparison.OrdinalIgnoreCase))
            {
                Settings.ReplayVideoCodec = "H.264";
                if (followsRecommendation)
                {
                    ApplyAutomaticReplayBitrate();
                    OnPropertyChanged(nameof(SelectedReplayBitrateOption));
                }
                OnPropertyChanged(nameof(SelectedReplayVideoCodec));
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsReplayEncoderCpu));
            OnPropertyChanged(nameof(ReplayVideoCodecStatus));
            OnPropertyChanged(nameof(CpuEncoderHardwareWarningVisible));
            NotifyReplayBitrateRecommendation();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public bool IsReplayEncoderCpu => string.Equals(Settings.ReplayEncoderMode, "CPU", StringComparison.OrdinalIgnoreCase);

    public bool IsReplayNvencAvailable => _replayNvencAvailable;

    public string SelectedReplayEncoderPreset
    {
        get => ReplayEncoderProfilePolicy.Resolve("Manual", Settings.ReplayEncoderPreset);
        set
        {
            var preset = ReplayEncoderProfilePolicy.NormalizePreset(value);
            if (string.Equals(Settings.ReplayEncoderPreset, preset, StringComparison.Ordinal)) return;
            Settings.ReplayEncoderPreset = preset;
            OnPropertyChanged();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public string SelectedReplayEncoderPresetMode
    {
        get => string.Equals(Settings.ReplayEncoderPresetMode, "Manual", StringComparison.OrdinalIgnoreCase) ? "Manual" : "Automatic";
        set
        {
            var mode = string.Equals(value, "Manual", StringComparison.OrdinalIgnoreCase) ? "Manual" : "Automatic";
            if (string.Equals(Settings.ReplayEncoderPresetMode, mode, StringComparison.Ordinal)) return;
            Settings.ReplayEncoderPresetMode = mode;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsReplayEncoderPresetManual));
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public bool IsReplayEncoderPresetManual => string.Equals(Settings.ReplayEncoderPresetMode, "Manual", StringComparison.OrdinalIgnoreCase);

    // The probe runs a small real encode, so this means a hardware encoder is
    // usable, not merely that Windows reports a graphics adapter. Keep CPU-only
    // systems free of a warning that they cannot act on.
    public bool CpuEncoderHardwareWarningVisible =>
        IsReplayEncoderCpu &&
        ExportEncoderProbe.HardwareProbeCompleted &&
        ExportEncoderProbe.Family is not null;

    public string CpuEncoderHardwareWarning =>
        "Hardware video encoding is available. GPU mode reduces CPU use and is recommended unless you are troubleshooting capture.";

    public string ReplayEncoderModeStatus
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_activeReplayEncoder))
            {
                var fallback = string.Equals(_activeReplayEncoder, "libx264", StringComparison.OrdinalIgnoreCase) && !IsReplayEncoderCpu
                    ? " CPU fallback active."
                    : string.Empty;

                // The adapter belongs to the ENCODER, not to capture. AdapterDescription
                // names the D3D11 device used for capture and scaling, which is a GPU even
                // in CPU encode mode - frames are grabbed on the GPU and handed to a
                // software encoder on the CPU. Appending it unconditionally produced
                // "libx264 on AMD Radeon RX 9060 XT", crediting a software encoder to a
                // graphics card it never touches.
                // Name the part that is actually doing the encoding: the GPU for a
                // hardware encoder, the CPU for a software one.
                var suffix = IsHardwareEncoderName(_activeReplayEncoder)
                    ? string.IsNullOrWhiteSpace(_activeReplayAdapter) ? string.Empty : $" on {_activeReplayAdapter}"
                    : string.IsNullOrWhiteSpace(ProcessorName) ? " (software, CPU)" : $" on {ProcessorName}";
                return $"Active encoder: {_activeReplayEncoder}{suffix}.{fallback}";
            }

            return IsReplayEncoderCpu
                ? "CPU mode uses software H.264 encoding and more processor resources."
                : "GPU mode selects the best available hardware encoder automatically, with CPU H.264 fallback.";
        }
    }

    public bool ReplayAdaptiveFrameRateEnabled
    {
        get => Settings.ReplayAdaptiveFrameRateEnabled;
        set
        {
            if (Settings.ReplayAdaptiveFrameRateEnabled == value) return;
            Settings.ReplayAdaptiveFrameRateEnabled = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public ReplayFrameTimingOption SelectedReplayFrameTiming
    {
        get => ReplayFrameTimingModes.FirstOrDefault(mode =>
                   string.Equals(mode.Value, Settings.ReplayFrameRateMode, StringComparison.OrdinalIgnoreCase))
               ?? ReplayFrameTimingModes.First(mode => mode.Value == ReplayFrameTimingPolicy.Constant);
        set
        {
            if (value is null || string.Equals(Settings.ReplayFrameRateMode, value.Value, StringComparison.OrdinalIgnoreCase)) return;
            Settings.ReplayFrameRateMode = value.Value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayFrameTimingDescription));
            OnPropertyChanged(nameof(ReplayFrameTimingMetrics));
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public bool IsReplayArming => _isReplayRecording && !_isReplaySuspended && _activeReplayStartupPhase is
        ReplayCaptureStartupPhase.WaitingForForeground or
        ReplayCaptureStartupPhase.OpeningEncoder or
        ReplayCaptureStartupPhase.Fallback;

    // Suspended replay is armed but holds no video to save.
    public bool IsReplayReady => _isReplayRecording && !_isReplaySuspended && !IsReplayArming;

    public string ReplayFrameTimingDescription => SelectedReplayFrameTiming.Description;

    public string ReplayFrameTimingMetrics => _activeReplayTargetFrameRate <= 0
        ? string.Empty
        : _activeReplayCapturePaused
        ? "Video capture paused."
        : _activeReplayStartupPhase == ReplayCaptureStartupPhase.WaitingForForeground
        ? "Waiting for game foreground before replay frames begin."
        : $"{(string.Equals(_activeReplayFrameTimingMode, ReplayFrameTimingPolicy.Constant, StringComparison.Ordinal) ? "CFR" : "VFR")}: Output {_activeReplayOutputFrameRate:0.0}/{_activeReplayTargetFrameRate} FPS · {_activeReplaySourceName} {_activeReplaySourceFrameRate:0.0} FPS · Fresh {_activeReplayUniqueGameFrameRate:0.0} FPS";

    public ReplayVideoCodecOption SelectedReplayAudioCodec
    {
        get => ReplayAudioCodecs.FirstOrDefault(codec => codec.Value == RecordingAudioCodec.Normalize(Settings.ReplayAudioCodec))
               ?? ReplayAudioCodecs.First(codec => codec.Value == RecordingAudioCodec.Aac);
        set
        {
            if (value is null || string.Equals(Settings.ReplayAudioCodec, value.Value, StringComparison.OrdinalIgnoreCase)) return;
            Settings.ReplayAudioCodec = value.Value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFullSessionVorbisNoticeVisible));
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public ReplayAudioBitrateOption SelectedReplayAudioBitrate
    {
        get => ReplayAudioBitrates.FirstOrDefault(option => option.Value == Settings.ReplayAudioBitrateKbps)
               ?? ReplayAudioBitrates[0];
        set
        {
            if (value is null || Settings.ReplayAudioBitrateKbps == value.Value) return;
            Settings.ReplayAudioBitrateKbps = value.Value;
            OnPropertyChanged();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    public ReplayVideoCodecOption SelectedReplayVideoCodec
    {
        get => ReplayVideoCodecs.FirstOrDefault(codec => string.Equals(codec.Value, Settings.ReplayVideoCodec, StringComparison.OrdinalIgnoreCase))
               ?? ReplayVideoCodecs.First(codec => codec.Value == "H.264");
        set
        {
            if (value is null || string.Equals(Settings.ReplayVideoCodec, value.Value, StringComparison.OrdinalIgnoreCase)) return;
            if (!value.IsEnabled || (string.Equals(value.Value, "AV1", StringComparison.OrdinalIgnoreCase) &&
                                    (IsReplayEncoderCpu || !IsReplayAv1Available)))
            {
                OnPropertyChanged();
                return;
            }
            var followsRecommendation = _replayBitrateFollowsRecommendation;
            Settings.ReplayVideoCodec = value.Value;
            if (followsRecommendation)
            {
                ApplyAutomaticReplayBitrate();
                OnPropertyChanged(nameof(SelectedReplayBitrateOption));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayVideoCodecStatus));
            NotifyReplayBitrateRecommendation();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    // Read once from the registry rather than through WMI, which is slow enough to be
    // felt on a settings page. Falls back to an empty string, in which case the status
    // line just says "(software, CPU)" instead of naming the part.
    private static readonly Lazy<string> LazyProcessorName = new(() =>
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("ProcessorNameString") as string;
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

            // Vendor strings carry (R)/(TM) noise and padded spacing that the GPU
            // description does not, so trim them for a line the two share.
            var cleaned = raw.Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
                             .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
                             .Replace("(tm)", string.Empty, StringComparison.Ordinal);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
            return cleaned;
        }
        catch
        {
            return string.Empty;
        }
    });

    internal static string ProcessorName => LazyProcessorName.Value;

    // Hardware encoders are identified by their FFmpeg backend suffix rather than by
    // guessing from a software list: an unrecognised name is treated as software, so an
    // encoder this build has never heard of is described conservatively instead of being
    // attributed to a GPU that may have nothing to do with it.
    private static readonly string[] HardwareEncoderMarkers =
    {
        "_nvenc",   // NVIDIA
        "_amf",     // AMD
        "_qsv",     // Intel Quick Sync
        "_mf",      // Media Foundation
        "_vaapi",
        "_videotoolbox",
        "_v4l2m2m",
    };

    internal static bool IsHardwareEncoderName(string? encoder)
    {
        if (string.IsNullOrWhiteSpace(encoder)) return false;
        foreach (var marker in HardwareEncoderMarkers)
        {
            if (encoder.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    public bool IsReplayAv1Available => _replayAv1ProbeCompleted && _replayAv1Family is "nvenc" or "amf";

    public string ReplayAv1AvailabilityStatus => !_replayAv1ProbeCompleted
        ? "Checking hardware AV1 support…"
        : IsReplayAv1Available
            ? "Hardware AV1 available."
            : "AV1 recording unavailable on this system. Use H.264.";

    internal void ApplyReplayAv1ProbeResult(string? family)
    {
        _replayAv1Family = family;
        _replayAv1ProbeCompleted = true;
        ReplayVideoCodecs.First(codec => codec.Value == "AV1").IsEnabled = IsReplayAv1Available;
        if ((!IsReplayAv1Available || IsReplayEncoderCpu) && string.Equals(Settings.ReplayVideoCodec, "AV1", StringComparison.OrdinalIgnoreCase))
            SelectedReplayVideoCodec = ReplayVideoCodecs.First(codec => codec.Value == "H.264");

        var profilesChanged = false;
        foreach (var profile in Settings.CustomGameSettings.Values)
        {
            if ((!IsReplayAv1Available || string.Equals(profile.ReplayEncoderMode, "CPU", StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(profile.ReplayVideoCodec, "AV1", StringComparison.OrdinalIgnoreCase))
            {
                profile.ReplayVideoCodec = "H.264";
                profilesChanged = true;
            }
        }
        foreach (var tab in CustomGameTabs) tab.RefreshReplayCodecAvailability(_replayAv1ProbeCompleted);
        if (profilesChanged) SaveSettings();
        OnPropertyChanged(nameof(IsReplayAv1Available));
        OnPropertyChanged(nameof(ReplayAv1AvailabilityStatus));
        OnPropertyChanged(nameof(ReplayVideoCodecStatus));
    }

    public string ReplayVideoCodecStatus
    {
        get
        {
            if (IsReplayEncoderCpu)
                return "CPU mode uses software H.264.";
            if (!IsReplayAv1Available) return ReplayAv1AvailabilityStatus;
            if (string.Equals(Settings.ReplayVideoCodec, "H.264", StringComparison.OrdinalIgnoreCase))
                return "H.264 selected. Hardware encoder chosen automatically.";

            return "Hardware AV1 selected. H.264 fallback remains available.";
        }
    }

    public string SelectedReplayBitrateOption
    {
        get => ReplayBitrateOptions.FirstOrDefault(option => string.Equals(option, $"{Settings.ReplayBitrateMbps}M", StringComparison.Ordinal)) ?? "15M";
        set
        {
            if (!int.TryParse(value.TrimEnd('M'), out var bitrate)) return;
            var clampedBitrate = Math.Clamp(bitrate, 3, 100);
            var recommendation = GetReplayBitrateRecommendation();
            var changed = Settings.ReplayBitrateMbps != clampedBitrate;
            Settings.ReplayBitrateMbps = clampedBitrate;
            _replayBitrateFollowsRecommendation = clampedBitrate == recommendation.AutomaticMbps;
            CustomReplayQualitySelected = true;
            _selectedReplayQualityPreset = ReplayQualityPresets[^1];
            if (changed) OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedReplayQualityPreset));
            OnPropertyChanged(nameof(IsCustomReplayQuality));
            NotifyReplayBitrateRecommendation();
            NotifyReplayQualityWarning();
            SaveSettings();
            UpdateReplayQualityRestartRequired();
        }
    }

    // Keep numeric TextBox bindings in sync after clamping or rejecting input.
    private void SyncNumericBox(string propertyName, string typed, int stored)
    {
        if (string.Equals(typed, stored.ToString(), StringComparison.Ordinal))
        {
            OnPropertyChanged(propertyName);
            return;
        }

        Dispatcher.UIThread.Post(() => OnPropertyChanged(propertyName));
    }

    private void NotifyReplayQualityWarning()
    {
        OnPropertyChanged(nameof(ReplayQualityAboveDefault));
        OnPropertyChanged(nameof(ReplayQualityWarningSummary));
    }

    public bool ReplayQualityAboveDefault =>
        IsCustomReplayQuality &&
        (Settings.ReplayMaxHeight > 1080 || Settings.ReplayFrameRate > 60 || Settings.ReplayBitrateMbps > 20);

    public string ReplayQualityWarningSummary
    {
        get
        {
            var exceeded = new List<string>();
            if (Settings.ReplayMaxHeight > 1080) exceeded.Add($"{Settings.ReplayMaxHeight}p");
            if (Settings.ReplayFrameRate > 60) exceeded.Add($"{Settings.ReplayFrameRate}fps");
            if (Settings.ReplayBitrateMbps > 20) exceeded.Add($"{Settings.ReplayBitrateMbps}Mbps");
            return $"Your selected quality options exceed ClypDat's default: {string.Join(", ", exceeded)}.";
        }
    }

    public string ReplayQualityWarning =>
        "• Going above ClypDat's defaults can use substantially more RAM, especially at higher resolution and frame rate.";

    // One string covering everything the running buffer baked in at start, so
    // the restart notice doesn't need a field per encoder setting.
    private string EncoderSignature =>
        $"{Settings.ReplayVideoCodec}|{Settings.ReplayAudioCodec}|{Settings.ReplayEncoderPresetMode}|{Settings.ReplayEncoderPreset}|{Settings.ReplayAudioBitrateKbps}|{Settings.ReplayEncoderMode}|{Settings.ReplayBitrateMbps}|{Settings.ReplayFrameRateMode}|{Settings.ReplayHdrCompatibilityEnabled}|{string.Join(',', Settings.AdditionalAudioProcesses.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{pair.Key}:{pair.Value}"))}";

    public bool ReplayHdrCompatibilityEnabled
    {
        get => Settings.ReplayHdrCompatibilityEnabled;
        set
        {
            if (Settings.ReplayHdrCompatibilityEnabled == value) return;
            Settings.ReplayHdrCompatibilityEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayHdrCompatibilityStatus));
            UpdateReplayQualityRestartRequired();
        }
    }

    public string ReplayHdrCompatibilityStatus => HdrCompatibilityPresentation.Resolve(
        _recordingHealth.HdrCompatibilityStatus, Settings.ReplayHdrCompatibilityEnabled,
        Settings.ReplayHdrCompatibilityEnabled && _recordingHealth.HdrCompatibilityStatus is
            ClypDat.Capture.Abstractions.ReplayHdrCompatibilityStatus.Unavailable or ClypDat.Capture.Abstractions.ReplayHdrCompatibilityStatus.SdrDisplay
            ? HdrCaptureCompatibility.GetDisplayHdrSupport(IsEffectiveDesktopCapture ? SelectedDesktopMonitor : null) : null);

    private void UpdateReplayQualityRestartRequired()
    {
        ReplayQualityRestartRequired = IsReplayRecording &&
                                        (Settings.ReplayMaxHeight != _activeReplayMaxHeight ||
                                         Settings.ReplayFrameRate != _activeReplayFrameRate ||
                                         EncoderSignature != _activeReplayEncoderSignature);
        // Every quality setter runs through here, so it is the one place the
        // flyout's Quality row needs to be refreshed from.
        RefreshReplayRowSummaries();
    }

    public bool ReplayQualityRestartRequired
    {
        get => _replayQualityRestartRequired;
        private set => SetProperty(ref _replayQualityRestartRequired, value);
    }

    public bool ReplayStorageWarningVisible => _replayStorageHealth.State is ReplayStorageState.Warning or ReplayStorageState.Critical or ReplayStorageState.Inaccessible;
    public string ReplayStorageWarning => _replayStorageHealth.State switch
    {
        ReplayStorageState.Critical => $"Storage critical: {_replayStorageHealth.Reason}",
        ReplayStorageState.Warning => $"Storage warning: {_replayStorageHealth.Reason}",
        ReplayStorageState.Inaccessible => $"Storage unavailable: {_replayStorageHealth.Reason}",
        _ => string.Empty
    };

    public void UpdateReplayStorageHealth(ReplayStorageHealth health)
    {
        _replayStorageHealth = health;
        OnPropertyChanged(nameof(ReplayStorageWarningVisible));
        OnPropertyChanged(nameof(ReplayStorageWarning));
    }

    public void UpdateReplayEncoderHealth(ReplayCaptureHealth health)
    {
        _recordingHealth = health;
        RefreshRecordingPresentation();
        if (!string.IsNullOrWhiteSpace(health.Encoder))
        {
            _activeReplayEncoder = health.Encoder;
            _activeReplayAdapter = health.AdapterDescription;
        }
        _activeReplayFrameTimingMode = ReplayFrameTimingPolicy.Normalize(health.FrameRateMode);
        _activeReplayTargetFrameRate = health.TargetFrameRate;
        _activeReplaySourceName = health.CaptureMode.Contains("Graphics Capture", StringComparison.OrdinalIgnoreCase) ? "WGC" :
            health.CaptureMode.Contains("Duplication", StringComparison.OrdinalIgnoreCase) ? "DXGI" : "Source";
        _activeReplayStartupPhase = health.StartupPhase;
        _activeReplayCapturePaused = health.CapturePaused;
        // Raw rates of one native health window, so all three change together.
        _activeReplayOutputFrameRate = health.OutputFrameRate;
        // What the capture backend delivered, not what pacing acquired.
        _activeReplaySourceFrameRate = health.SourceDeliveredFrameRate > 0 ? health.SourceDeliveredFrameRate : health.InputFrameRate;
        _activeReplayUniqueGameFrameRate = health.UniqueFrameRate;
        OnPropertyChanged(nameof(ReplayEncoderModeStatus));
        OnPropertyChanged(nameof(ReplayFrameTimingMetrics));
        OnPropertyChanged(nameof(IsReplayArming));
        OnPropertyChanged(nameof(IsReplayReady));
        OnPropertyChanged(nameof(ReplayHdrCompatibilityStatus));
    }

    public void ClearReplayEncoderHealth()
    {
        _recordingHealth = ReplayCaptureHealth.Unknown("Native");
        RefreshRecordingPresentation();
        _activeReplayEncoder = string.Empty;
        _activeReplayAdapter = string.Empty;
        _activeReplayTargetFrameRate = 0;
        _activeReplayCapturePaused = false;
        _activeReplaySourceFrameRate = 0;
        _activeReplaySourceName = "Source";
        _activeReplayOutputFrameRate = 0;
        _activeReplayUniqueGameFrameRate = 0;
        _activeReplayStartupPhase = ReplayCaptureStartupPhase.None;
        _activeReplayFrameTimingMode = ReplayFrameTimingPolicy.Normalize(Settings.ReplayFrameRateMode);
        OnPropertyChanged(nameof(ReplayEncoderModeStatus));
        OnPropertyChanged(nameof(ReplayFrameTimingMetrics));
        OnPropertyChanged(nameof(IsReplayArming));
        OnPropertyChanged(nameof(IsReplayReady));
        OnPropertyChanged(nameof(ReplayHdrCompatibilityStatus));
    }

    public void MarkReplayBufferRestarted()
    {
        _activeReplayMaxHeight = Settings.ReplayMaxHeight;
        _activeReplayFrameRate = Settings.ReplayFrameRate;
        _activeReplayEncoderSignature = EncoderSignature;
        ReplayQualityRestartRequired = false;
    }

    public ExportCodecOption? SelectedExportCodec
    {
        get => _selectedExportCodec;
        set
        {
            if (!SetProperty(ref _selectedExportCodec, value) || value is null) return;
            Settings.ExportVideoCodec = value.Label;
            SaveSettings();
        }
    }

    public string SelectedClipOverlayPosition
    {
        get => _selectedClipOverlayPosition;
        set
        {
            if (!SetProperty(ref _selectedClipOverlayPosition, value)) return;
            Settings.ClipOverlayPosition = value;
            SaveSettings();
        }
    }

    public string SelectedClipOverlayVolume
    {
        get => _selectedClipOverlayVolume;
        set
        {
            if (!SetProperty(ref _selectedClipOverlayVolume, value)) return;
            Settings.ClipOverlayVolume = value;
            SaveSettings();
        }
    }

    public string SelectedClipFileNameScheme
    {
        get => _selectedClipFileNameScheme;
        set
        {
            if (!SetProperty(ref _selectedClipFileNameScheme, value)) return;
            Settings.ClipFileNameScheme = value;
            UpdateClipFileNamePreview();
            SaveSettings();
            OnPropertyChanged(nameof(IsCustomClipFileNameScheme));
        }
    }

    public bool IsCustomClipFileNameScheme => string.Equals(SelectedClipFileNameScheme, ClipFileNaming.CustomScheme, StringComparison.OrdinalIgnoreCase);

    public string CustomClipFileNameTemplate
    {
        get => _customClipFileNameTemplate;
        set
        {
            if (!SetProperty(ref _customClipFileNameTemplate, value)) return;
            UpdateClipFileNamePreview();
            if (string.IsNullOrEmpty(ClipFileNameTemplateError))
            {
                Settings.CustomClipFileNameTemplate = value;
                SaveSettings();
            }
        }
    }

    public string ClipFileNamePreview
    {
        get => _clipFileNamePreview;
        private set => SetProperty(ref _clipFileNamePreview, value);
    }

    public string ClipFileNameTemplateError
    {
        get => _clipFileNameTemplateError;
        private set
        {
            if (!SetProperty(ref _clipFileNameTemplateError, value)) return;
            OnPropertyChanged(nameof(HasClipFileNameTemplateError));
            OnPropertyChanged(nameof(CanRenameAllClips));
        }
    }

    public bool HasClipFileNameTemplateError => !string.IsNullOrWhiteSpace(ClipFileNameTemplateError);
    public bool IsRenamingAllClips { get => _isRenamingAllClips; private set { if (SetProperty(ref _isRenamingAllClips, value)) OnPropertyChanged(nameof(CanRenameAllClips)); } }
    public string RenameAllClipsStatus
    {
        get => _renameAllClipsStatus;
        private set
        {
            if (!SetProperty(ref _renameAllClipsStatus, value)) return;
            OnPropertyChanged(nameof(HasRenameAllClipsStatus));
        }
    }
    public bool HasRenameAllClipsStatus => !string.IsNullOrWhiteSpace(RenameAllClipsStatus);
    public bool CanRenameAllClips => !IsRenamingAllClips && !HasClipFileNameTemplateError && !string.IsNullOrWhiteSpace(Settings.LibraryFolder) && Directory.Exists(Settings.LibraryFolder);

    public bool EnableClipOverlay
    {
        get => Settings.EnableClipOverlay;
        set
        {
            if (Settings.EnableClipOverlay == value) return;
            Settings.EnableClipOverlay = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ExcludeOverlaysFromCapture
    {
        get => Settings.ExcludeOverlaysFromCapture;
        set
        {
            if (Settings.ExcludeOverlaysFromCapture == value) return;
            Settings.ExcludeOverlaysFromCapture = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ShowRecordingStatusOverlay
    {
        get => Settings.ShowRecordingStatusOverlay;
        set
        {
            if (Settings.ShowRecordingStatusOverlay == value) return;
            Settings.ShowRecordingStatusOverlay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsRecordingStatusOverlayOff));
            SaveSettings();
        }
    }

    public double RecordingStatusOverlayOpacityPercent
    {
        get => RecordingStatusLayout.OpacityPercent(Settings.RecordingStatusOverlayOpacityPercent);
        set
        {
            var opacity = RecordingStatusLayout.OpacityPercent(value);
            if (Settings.RecordingStatusOverlayOpacityPercent == opacity) return;
            Settings.RecordingStatusOverlayOpacityPercent = opacity;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecordingStatusOverlayOpacityText));
            SaveSettings();
        }
    }
    public bool IsRecordingStatusOverlayOff => !Settings.ShowRecordingStatusOverlay;
    public string RecordingStatusOverlayOpacityText => $"{RecordingStatusOverlayOpacityPercent:0}%";

    private string _selectedRecordingStatusOverlayPosition = "Top Left";
    public string SelectedRecordingStatusOverlayPosition
    {
        get => _selectedRecordingStatusOverlayPosition;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !SetProperty(ref _selectedRecordingStatusOverlayPosition, value)) return;
            Settings.RecordingStatusOverlayPosition = value;
            SaveSettings();
        }
    }

    public bool ShowNewClipsOnGameClose
    {
        get => Settings.ShowNewClipsOnGameClose;
        set
        {
            if (Settings.ShowNewClipsOnGameClose == value) return;
            Settings.ShowNewClipsOnGameClose = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool EnableClipOverlaySound
    {
        get => Settings.EnableClipOverlaySound;
        set
        {
            if (Settings.EnableClipOverlaySound == value) return;
            Settings.EnableClipOverlaySound = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool EnableGameDetectedOverlay
    {
        get => Settings.EnableGameDetectedOverlay;
        set
        {
            if (Settings.EnableGameDetectedOverlay == value) return;
            Settings.EnableGameDetectedOverlay = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool EnableAutoClipPendingOverlay
    {
        get => Settings.EnableAutoClipPendingOverlay;
        set
        {
            if (Settings.EnableAutoClipPendingOverlay == value) return;
            Settings.EnableAutoClipPendingOverlay = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool EnableAutoClipFailedOverlay
    {
        get => Settings.EnableAutoClipFailedOverlay;
        set
        {
            if (Settings.EnableAutoClipFailedOverlay == value) return;
            Settings.EnableAutoClipFailedOverlay = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    private string _cs2GsiStatusText = string.Empty;

    public string Cs2GsiStatusText
    {
        get => _cs2GsiStatusText;
        set => SetProperty(ref _cs2GsiStatusText, value);
    }

    public bool Cs2AutoClipEnabled
    {
        get => Settings.Cs2AutoClip.Enabled;
        set
        {
            if (Settings.Cs2AutoClip.Enabled == value) return;
            Settings.Cs2AutoClip.Enabled = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool AutoClippingEnabled
    {
        get => Settings.AutoClipping.Enabled && !AutoClippingPolicyBlocked;
        set
        {
            if (AutoClippingPolicyBlocked) return;
            if (Settings.AutoClipping.Enabled == value) return;
            Settings.AutoClipping.Enabled = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool AutoClippingPolicyBlocked => NoticeBoardService.IsBlocked("pause-auto-clipping");
    public PolicyPause? AutoClippingPolicyPause => PolicyPauseFor("Auto-clipping", "pause-auto-clipping");

    private static PolicyPause? PolicyPauseFor(string feature, string control, string? target = null)
    {
        var item = NoticeBoardService.ActiveSwitches.FirstOrDefault(item => string.Equals(item.Control, control, StringComparison.Ordinal) &&
            (item.Target is null || string.Equals(item.Target, target, StringComparison.OrdinalIgnoreCase)));
        return item is null ? null : PolicyPause.From(feature, item.Reason, item.ExpiresAt, DateTimeOffset.Now);
    }

    // What ApplyRemotePolicy last applied, so a switch clearing brings its
    // integration back exactly once. Null until the first apply.
    private (bool Spotify, bool Xbox, bool Discord)? _appliedPolicyBlocks;

    // Runs on every notice-board tick (so expiry resumes things on time) and on
    // every new feed revision. Everything here is idempotent; only a change in
    // what is blocked pauses or reconnects anything.
    public void ApplyRemotePolicy()
    {
        var blocks = (
            Spotify: NoticeBoardService.IsBlocked("pause-spotify"),
            Xbox: NoticeBoardService.IsBlocked("pause-xbox-activity"),
            Discord: NoticeBoardService.IsBlocked("pause-discord-presence"));
        var previous = _appliedPolicyBlocks;
        _appliedPolicyBlocks = blocks;
        _spotify.SetPolicyPaused(blocks.Spotify);
        _xboxActivity.SetPolicyPaused(blocks.Xbox);
        _clypDatAccount.SetPolicyPaused(blocks.Xbox);
        DiscordRichPresenceService.SetPolicyPaused(blocks.Discord);
        if (previous is { } before)
        {
            // Same conditions startup restores them under (constructor).
            if (before.Spotify && !blocks.Spotify && Settings.SpotifyEnabled) _ = _spotify.TryRestoreAsync();
            if (before.Xbox && !blocks.Xbox)
            {
                if (Settings.XboxActivityEnabled) _ = _xboxActivity.TryRestoreAsync();
                _ = _clypDatAccount.TryRestoreAsync();
            }
            if (before.Discord != blocks.Discord) ApplyDiscordSettings();
        }
        if (AutoClipGames is not null) foreach (var game in AutoClipGames) game.RefreshPolicy();
        OnPropertyChanged(nameof(AutoClippingEnabled));
        OnPropertyChanged(nameof(AutoClippingPolicyBlocked));
        OnPropertyChanged(nameof(AutoClippingPolicyPause));
        OnPropertyChanged(nameof(SpotifyPolicyBlocked));
        OnPropertyChanged(nameof(SpotifyPolicyPause));
        OnPropertyChanged(nameof(SpotifyConnectEnabled));
        OnPropertyChanged(nameof(SpotifySignInEnabled));
        OnPropertyChanged(nameof(XboxPolicyBlocked));
        OnPropertyChanged(nameof(XboxPolicyPause));
        OnPropertyChanged(nameof(XboxActivityForDesktop));
        OnPropertyChanged(nameof(DiscordPolicyBlocked));
        OnPropertyChanged(nameof(DiscordPolicyPause));
        OnPropertyChanged(nameof(DiscordRichPresenceEnabled));
        UpdateDiscordPresence();
    }

    public string AutoClipSearchText
    {
        get => _autoClipSearchText;
        set
        {
            if (!SetProperty(ref _autoClipSearchText, value)) return;
            foreach (var game in AutoClipGames)
            {
                game.IsSearchMatch = string.IsNullOrWhiteSpace(value) || game.MatchesSearch(value);
                game.SearchQuery = value;
                // A hit buried in a collapsed group would otherwise leave the
                // row highlighted with nothing visible in it.
                game.ApplySearchExpansion(value);
            }
            OnPropertyChanged(nameof(HasAutoClipSearchResults));
        }
    }

    public bool HasAutoClipSearchResults => AutoClipGames.Any(game => game.IsSearchMatch);

    public AutoClipGameViewModel? FindAutoClipGame(string id) => AutoClipGames.FirstOrDefault(game => string.Equals(game.Id, id, StringComparison.OrdinalIgnoreCase));

    private void EnsureAutoClipSettings()
    {
        foreach (var definition in AutoClipCatalog.Active)
        {
            if (!Settings.AutoClipping.Games.TryGetValue(definition.Id, out var game))
            {
                game = new AutoClipGameSettings { Enabled = definition.DefaultEnabled, ListenerPort = definition.DefaultPort };
                Settings.AutoClipping.Games[definition.Id] = game;
            }
            if (game.ListenerPort == 0) game.ListenerPort = definition.DefaultPort;
            if (definition.Id == "helldivers2") AutoClipCatalog.MigrateHelldiversKillstreakSetting(game.Events);
            foreach (var item in definition.Events)
            {
                if (!game.Events.ContainsKey(item.Id)) game.Events[item.Id] = item.DefaultEnabled;
            }
        }
    }

    // Three-state: true only when all five are on, false only when none are,
    // null (indeterminate - rendered as a filled box with a dash) for any
    // partial mix. IsHitTestVisible="False" in the XAML means this is purely
    // a reflected/decorative summary of the five sub-checkboxes below, not
    // itself directly clickable - the setter exists for completeness but
    // isn't reachable from the UI today.
    public bool? Cs2AllKills
    {
        get
        {
            var kills = Settings.Cs2AutoClip;
            var selectedCount = new[] { kills.Kill, kills.TwoKill, kills.ThreeKill, kills.FourKill, kills.Ace }.Count(selected => selected);
            if (selectedCount == 0) return false;
            if (selectedCount == 5) return true;
            return null;
        }
        set
        {
            var apply = value == true;
            Settings.Cs2AutoClip.Kill = apply;
            Settings.Cs2AutoClip.TwoKill = apply;
            Settings.Cs2AutoClip.ThreeKill = apply;
            Settings.Cs2AutoClip.FourKill = apply;
            Settings.Cs2AutoClip.Ace = apply;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Cs2Kill));
            OnPropertyChanged(nameof(Cs2TwoKill));
            OnPropertyChanged(nameof(Cs2ThreeKill));
            OnPropertyChanged(nameof(Cs2FourKill));
            OnPropertyChanged(nameof(Cs2Ace));
            OnPropertyChanged(nameof(Cs2AllKillsChecked));
            OnPropertyChanged(nameof(Cs2AllKillsIndeterminate));
            OnPropertyChanged(nameof(Cs2EventsSummary));
            SaveSettings();
        }
    }

    // Fluent's own indeterminate CheckBox glyph renders as a filled square,
    // not a dash - hand-drawn in XAML instead (checkmark/dash/empty-outline
    // Border+Path elements toggled by these) for a look that's actually a
    // dash, not dependent on the theme's own glyph choice.
    public bool Cs2AllKillsChecked => Cs2AllKills == true;
    public bool Cs2AllKillsIndeterminate => Cs2AllKills is null;

    public bool Cs2Kill
    {
        get => Settings.Cs2AutoClip.Kill;
        set { Settings.Cs2AutoClip.Kill = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2AllKills)); OnPropertyChanged(nameof(Cs2AllKillsChecked)); OnPropertyChanged(nameof(Cs2AllKillsIndeterminate)); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2TwoKill
    {
        get => Settings.Cs2AutoClip.TwoKill;
        set { Settings.Cs2AutoClip.TwoKill = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2AllKills)); OnPropertyChanged(nameof(Cs2AllKillsChecked)); OnPropertyChanged(nameof(Cs2AllKillsIndeterminate)); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2ThreeKill
    {
        get => Settings.Cs2AutoClip.ThreeKill;
        set { Settings.Cs2AutoClip.ThreeKill = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2AllKills)); OnPropertyChanged(nameof(Cs2AllKillsChecked)); OnPropertyChanged(nameof(Cs2AllKillsIndeterminate)); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2FourKill
    {
        get => Settings.Cs2AutoClip.FourKill;
        set { Settings.Cs2AutoClip.FourKill = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2AllKills)); OnPropertyChanged(nameof(Cs2AllKillsChecked)); OnPropertyChanged(nameof(Cs2AllKillsIndeterminate)); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2Ace
    {
        get => Settings.Cs2AutoClip.Ace;
        set { Settings.Cs2AutoClip.Ace = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2AllKills)); OnPropertyChanged(nameof(Cs2AllKillsChecked)); OnPropertyChanged(nameof(Cs2AllKillsIndeterminate)); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2Headshot
    {
        get => Settings.Cs2AutoClip.Headshot;
        set { Settings.Cs2AutoClip.Headshot = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2Death
    {
        get => Settings.Cs2AutoClip.Death;
        set { Settings.Cs2AutoClip.Death = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    public bool Cs2Assist
    {
        get => Settings.Cs2AutoClip.Assist;
        set { Settings.Cs2AutoClip.Assist = value; OnPropertyChanged(); OnPropertyChanged(nameof(Cs2EventsSummary)); SaveSettings(); }
    }

    private bool _cs2CardExpanded;

    public bool Cs2CardExpanded
    {
        get => _cs2CardExpanded;
        set => SetProperty(ref _cs2CardExpanded, value);
    }

    private bool _cs2AllKillsExpanded;

    public bool Cs2AllKillsExpanded
    {
        get => _cs2AllKillsExpanded;
        set => SetProperty(ref _cs2AllKillsExpanded, value);
    }

    public string Cs2EventsSummary
    {
        get
        {
            var clip = Settings.Cs2AutoClip;
            var selected = new[] { clip.Kill, clip.TwoKill, clip.ThreeKill, clip.FourKill, clip.Ace, clip.Headshot, clip.Death, clip.Assist }.Count(value => value);
            return selected switch
            {
                0 => "No events selected",
                8 => "All events selected",
                _ => $"{selected} of 8 events selected"
            };
        }
    }

    public ObservableCollection<MedalImportRowViewModel> MedalImportRows { get; } = new();
    public ObservableCollection<SteelSeriesImportRowViewModel> SteelSeriesImportRows { get; } = new();

    public bool? MedalImportSelectionState
    {
        get
        {
            var selectable = MedalImportRows.Where(row => row.CanImport).ToArray();
            if (selectable.Length == 0 || selectable.All(row => !row.IsSelected)) return false;
            return selectable.All(row => row.IsSelected) ? true : null;
        }
    }

    public bool CanToggleMedalImportSelection => !MedalImportInProgress && MedalImportRows.Any(row => row.CanImport);

    public void ToggleMedalImportSelection()
    {
        var selectAll = MedalImportSelectionState != true;
        foreach (var row in MedalImportRows.Where(row => row.CanImport)) row.IsSelected = selectAll;
        NotifyMedalImportSelectionState();
    }

    private bool _medalScanned;

    public bool MedalScanned
    {
        get => _medalScanned;
        set => SetProperty(ref _medalScanned, value);
    }

    private string _medalScanStatusText = "Not scanned yet - click Scan for Medal Clips to look for clips Medal has recorded locally.";

    public string MedalScanStatusText
    {
        get => _medalScanStatusText;
        set => SetProperty(ref _medalScanStatusText, value);
    }

    private bool _medalImportInProgress;

    public bool MedalImportInProgress
    {
        get => _medalImportInProgress;
        set
        {
            if (!SetProperty(ref _medalImportInProgress, value)) return;
            OnPropertyChanged(nameof(ShowMedalImportStatusText));
            OnPropertyChanged(nameof(CanToggleMedalImportSelection));
        }
    }

    private double _medalImportProgressPercent;

    public double MedalImportProgressPercent
    {
        get => _medalImportProgressPercent;
        set => SetProperty(ref _medalImportProgressPercent, value);
    }

    private string _medalImportStatusText = string.Empty;

    public string MedalImportStatusText
    {
        get => _medalImportStatusText;
        set
        {
            if (!SetProperty(ref _medalImportStatusText, value)) return;
            OnPropertyChanged(nameof(ShowMedalImportStatusText));
        }
    }

    // Empty right after a scan (before any import has run) - showing this row
    // anyway just reserved a blank spacing slot between the scan header and the
    // results list below it.
    public bool ShowMedalImportStatusText => !MedalImportInProgress && !string.IsNullOrWhiteSpace(MedalImportStatusText);

    public bool MedalImportStripEmoji
    {
        get => Settings.MedalImportStripEmoji;
        set { Settings.MedalImportStripEmoji = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool MedalImportCopyNotMove
    {
        get => Settings.MedalImportCopyNotMove;
        set { Settings.MedalImportCopyNotMove = value; OnPropertyChanged(); SaveSettings(); }
    }

    private bool _steelSeriesScanned;
    public bool SteelSeriesScanned { get => _steelSeriesScanned; set => SetProperty(ref _steelSeriesScanned, value); }

    private bool _steelSeriesImportInProgress;
    public bool SteelSeriesImportInProgress
    {
        get => _steelSeriesImportInProgress;
        set
        {
            if (!SetProperty(ref _steelSeriesImportInProgress, value)) return;
            OnPropertyChanged(nameof(CanToggleSteelSeriesImportSelection));
            OnPropertyChanged(nameof(ShowSteelSeriesImportStatusText));
        }
    }

    private double _steelSeriesImportProgressPercent;
    public double SteelSeriesImportProgressPercent { get => _steelSeriesImportProgressPercent; set => SetProperty(ref _steelSeriesImportProgressPercent, value); }

    private string _steelSeriesScanStatusText = "Not scanned yet - click Scan for SteelSeries Clips to look for Moments clips.";
    public string SteelSeriesScanStatusText { get => _steelSeriesScanStatusText; set => SetProperty(ref _steelSeriesScanStatusText, value); }

    private string _steelSeriesImportStatusText = string.Empty;
    public string SteelSeriesImportStatusText
    {
        get => _steelSeriesImportStatusText;
        set
        {
            if (!SetProperty(ref _steelSeriesImportStatusText, value)) return;
            OnPropertyChanged(nameof(ShowSteelSeriesImportStatusText));
        }
    }

    public bool ShowSteelSeriesImportStatusText => !SteelSeriesImportInProgress && !string.IsNullOrWhiteSpace(SteelSeriesImportStatusText);
    public bool SteelSeriesImportCopyNotMove
    {
        get => Settings.SteelSeriesImportCopyNotMove;
        set { if (Settings.SteelSeriesImportCopyNotMove == value) return; Settings.SteelSeriesImportCopyNotMove = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool? SteelSeriesImportSelectionState
    {
        get
        {
            var selectable = SteelSeriesImportRows.Where(row => row.CanImport).ToArray();
            if (selectable.Length == 0 || selectable.All(row => !row.IsSelected)) return false;
            return selectable.All(row => row.IsSelected) ? true : null;
        }
    }

    public bool CanToggleSteelSeriesImportSelection => !SteelSeriesImportInProgress && SteelSeriesImportRows.Any(row => row.CanImport);

    public void ToggleSteelSeriesImportSelection()
    {
        var selectAll = SteelSeriesImportSelectionState != true;
        foreach (var row in SteelSeriesImportRows.Where(row => row.CanImport)) row.IsSelected = selectAll;
        NotifySteelSeriesImportSelectionState();
    }

    public async Task ScanForMedalClipsAsync()
    {
        MedalImportRows.Clear();
        IReadOnlyList<MedalClipRecord> found;
        MedalImportInProgress = true;
        MedalImportProgressPercent = 0;
        MedalImportStatusText = "Finding Medal clip catalogs...";
        IProgress<MedalScanProgress> progress = new Progress<MedalScanProgress>(update =>
        {
            if (!MedalImportInProgress) return;
            MedalImportProgressPercent = Math.Max(MedalImportProgressPercent, Math.Clamp(update.Percent, 0, 100));
            MedalImportStatusText = update.Status;
        });
        try
        {
            found = await Task.Run(() => MedalImportService.ScanForClips(progress));
        }
        catch (Exception error)
        {
            MedalScanStatusText = $"Scan failed: {error.Message}";
            MedalScanned = true;
            MedalImportInProgress = false;
            MedalImportStatusText = string.Empty;
            return;
        }

        try
        {
            var importedKeys = LoadMedalImportHistory();
            var repaired = await RepairMalformedMedalImportsAsync(found, importedKeys, progress);
            AddExistingMedalImportKeys(importedKeys);
            PersistMedalImportHistory(importedKeys);

            var candidates = found
                .GroupBy(MedalImportService.GetImportKey, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();
            var available = candidates
                .Where(record => !IsKnownMedalImport(record, importedKeys))
                .OrderByDescending(record => record.CreatedAtUtc)
                .ToArray();

            foreach (var record in available)
            {
                MedalImportRows.Add(new MedalImportRowViewModel(record, MedalImportStripEmoji));
            }

            var alreadyImported = candidates.Length - available.Length;
            var status = available.Length switch
            {
                0 when alreadyImported > 0 => $"No new Medal clips found ({alreadyImported} already imported).",
                0 => "No Medal clips found.",
                1 => alreadyImported > 0 ? $"1 new Medal clip found ({alreadyImported} already imported)." : "1 new Medal clip found.",
                _ => alreadyImported > 0 ? $"{available.Length} new Medal clips found ({alreadyImported} already imported)." : $"{available.Length} new Medal clips found."
            };
            if (repaired > 0) status += $" Repaired {repaired} malformed imported clip{(repaired == 1 ? "" : "s")}.";
            MedalScanStatusText = status;
            MedalScanned = true;
            progress.Report(new MedalScanProgress(100, "Medal scan complete."));
            MedalImportProgressPercent = 100;
        }
        catch (Exception error)
        {
            AppLog.Error("Medal import: scan processing failed.", error);
            MedalScanStatusText = $"Scan failed: {error.Message}";
            MedalScanned = true;
        }
        finally
        {
            MedalImportInProgress = false;
            MedalImportStatusText = string.Empty;
        }
    }

    public async Task ScanForSteelSeriesClipsAsync()
    {
        SteelSeriesImportRows.Clear();
        SteelSeriesImportInProgress = true;
        SteelSeriesImportProgressPercent = 0;
        SteelSeriesImportStatusText = "Finding SteelSeries Moments clips...";
        IProgress<SteelSeriesScanProgress> progress = new Progress<SteelSeriesScanProgress>(update =>
        {
            if (!SteelSeriesImportInProgress) return;
            SteelSeriesImportProgressPercent = Math.Max(SteelSeriesImportProgressPercent, Math.Clamp(update.Percent, 0, 100));
            SteelSeriesImportStatusText = update.Status;
        });
        try
        {
            var found = await Task.Run(() => SteelSeriesImportService.ScanForClips(progress));
            var backfilled = await Task.Run(() => BackfillSteelSeriesAutoClipMetadata(found));
            if (backfilled > 0) await RefreshLibraryAsync();
            var importedKeys = LoadSteelSeriesImportHistory();
            AddExistingSteelSeriesImportKeys(importedKeys);
            PersistSteelSeriesImportHistory(importedKeys);
            var candidates = found.GroupBy(SteelSeriesImportService.GetImportKey, StringComparer.Ordinal).Select(group => group.First()).ToArray();
            var available = candidates.Where(record => !IsKnownSteelSeriesImport(record, importedKeys)).OrderByDescending(record => record.CapturedAt).ToArray();
            foreach (var record in available) SteelSeriesImportRows.Add(new SteelSeriesImportRowViewModel(record));
            var alreadyImported = candidates.Length - available.Length;
            SteelSeriesScanStatusText = available.Length switch
            {
                0 when alreadyImported > 0 => $"No new SteelSeries clips found ({alreadyImported} already imported).",
                0 => "No SteelSeries clips found.",
                1 when alreadyImported > 0 => $"1 new SteelSeries clip found ({alreadyImported} already imported).",
                1 => "1 new SteelSeries clip found.",
                _ when alreadyImported > 0 => $"{available.Length} new SteelSeries clips found ({alreadyImported} already imported).",
                _ => $"{available.Length} new SteelSeries clips found."
            };
            SteelSeriesScanned = true;
            SteelSeriesImportProgressPercent = 100;
        }
        catch (Exception error)
        {
            AppLog.Error("SteelSeries import: scan processing failed.", error);
            SteelSeriesScanStatusText = $"Scan failed: {error.Message}";
            SteelSeriesScanned = true;
        }
        finally
        {
            SteelSeriesImportInProgress = false;
            SteelSeriesImportStatusText = string.Empty;
        }
    }

    public async Task ImportSelectedSteelSeriesClipsAsync()
    {
        var selected = SteelSeriesImportRows.Where(row => row.IsSelected && row.CanImport).ToList();
        if (selected.Count == 0) return;
        using var shutdownGuard = ShutdownGuard.Begin("Importing SteelSeries clips");
        SteelSeriesImportInProgress = true;
        SteelSeriesImportProgressPercent = 0;
        var imported = 0;
        var failed = 0;
        var importedKeys = LoadSteelSeriesImportHistory();
        try
        {
            for (var i = 0; i < selected.Count; i++)
            {
                var row = selected[i];
                string? destinationPath = null;
                string? stagingPath = null;
                var importKey = SteelSeriesImportService.GetImportKey(row.Record);
                SteelSeriesImportStatusText = $"Validating {i + 1} of {selected.Count}: {row.DisplayTitle}";
                MediaDurationProbeResult probe;
                try { probe = await _mediaProbe.ProbeDurationAsync(row.Record.VideoPath); }
                catch (Exception error)
                {
                    row.SetValidationError("Unreadable or incomplete video; SteelSeries did not finish writing it.");
                    AppLog.Error($"SteelSeries import: unreadable source {row.Record.VideoPath}", error);
                    failed++; SteelSeriesImportProgressPercent = (i + 1) * 100.0 / selected.Count; continue;
                }
                if (probe.Duration <= TimeSpan.Zero)
                {
                    row.SetValidationError("Unreadable or incomplete video; SteelSeries did not finish writing it.");
                    failed++; SteelSeriesImportProgressPercent = (i + 1) * 100.0 / selected.Count; continue;
                }
                row.SetValidatedDuration(probe.Duration);
                SteelSeriesImportStatusText = $"Importing {i + 1} of {selected.Count}: {row.DisplayTitle}";
                try
                {
                    var extension = Path.GetExtension(row.Record.VideoPath).TrimStart('.');
                    var fileName = ClipFileNaming.BuildFileName(row.DisplayTitle, row.CreatedAtLocal, extension, Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, row.GameName);
                    var destinationDir = LibraryLayout.VideoDirectory(Settings.LibraryFolder, row.Duration, row.GameName);
                    Directory.CreateDirectory(destinationDir);
                    destinationPath = ClipFileNaming.BuildUniquePath(destinationDir, fileName);
                    stagingPath = destinationPath + ".clypdat-staging-" + Guid.NewGuid().ToString("N");
                    await Task.Run(() =>
                    {
                        if (SteelSeriesImportCopyNotMove) File.Copy(row.Record.VideoPath, stagingPath, overwrite: false);
                        else File.Move(row.Record.VideoPath, stagingPath);
                        File.SetCreationTimeUtc(stagingPath, row.Record.CapturedAt.UtcDateTime);
                        File.SetLastWriteTimeUtc(stagingPath, row.Record.CapturedAt.UtcDateTime);
                    });
                    var fileTitle = row.Record.HasMeaningfulTitle ? row.DisplayTitle : null;
                    ClipInfoSidecar.Save(Settings.LibraryFolder, destinationPath, new ClipInfo(row.GameName, row.Record.AutoClipEventType, fileTitle, row.Record.CapturedAt, SteelSeriesImportKey: importKey));
                    _recentlySelfAddedPaths[destinationPath] = DateTime.UtcNow;
                    await Task.Run(() => File.Move(stagingPath, destinationPath));
                    stagingPath = null;
                    await AddOrUpdateLibraryClipAsync(destinationPath);
                    importedKeys.Add(importKey);
                    imported++; SteelSeriesImportRows.Remove(row);
                }
                catch (Exception error)
                {
                    AppLog.Error($"SteelSeries import failed for {row.Record.VideoPath}", error);
                    if (stagingPath is not null && File.Exists(stagingPath))
                    {
                        try
                        {
                            if (SteelSeriesImportCopyNotMove) File.Delete(stagingPath);
                            else File.Move(stagingPath, row.Record.VideoPath);
                        }
                        catch (Exception rollbackError)
                        {
                            AppLog.Error($"SteelSeries import rollback failed for {row.Record.VideoPath}", rollbackError);
                        }
                    }
                    if (destinationPath is not null && File.Exists(destinationPath))
                    {
                        try
                        {
                            if (SteelSeriesImportCopyNotMove) File.Delete(destinationPath);
                            else if (!File.Exists(row.Record.VideoPath)) File.Move(destinationPath, row.Record.VideoPath);
                        }
                        catch (Exception rollbackError)
                        {
                            AppLog.Error($"SteelSeries imported file cleanup failed for {destinationPath}", rollbackError);
                        }
                    }
                    if (destinationPath is not null)
                    {
                        ClipInfoSidecar.Delete(Settings.LibraryFolder, destinationPath);
                        var orphan = AllClips.FirstOrDefault(clip => string.Equals(clip.Path, destinationPath, StringComparison.OrdinalIgnoreCase));
                        if (orphan is not null) RemoveClipFromLibraryCore(orphan);
                    }
                    failed++;
                }
                SteelSeriesImportProgressPercent = (i + 1) * 100.0 / selected.Count;
            }
            PersistSteelSeriesImportHistory(importedKeys);
        }
        finally
        {
            SteelSeriesImportInProgress = false;
            SteelSeriesImportStatusText = failed == 0 ? $"Imported {imported} SteelSeries clip{(imported == 1 ? "" : "s")}." : $"Imported {imported}, {failed} failed - see logs.";
            AppLog.Info($"SteelSeries import complete: {imported} imported, {failed} failed.");
        }
    }

    private HashSet<string> LoadSteelSeriesImportHistory()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(Settings.LibraryFolder) && SteelSeriesImportHistoryStore.TryLoad(Settings.LibraryFolder, out var saved)) keys.UnionWith(saved);
        return keys;
    }

    private void PersistSteelSeriesImportHistory(ISet<string> keys)
    {
        if (!string.IsNullOrWhiteSpace(Settings.LibraryFolder)) SteelSeriesImportHistoryStore.TrySave(Settings.LibraryFolder, keys);
    }

    private void AddExistingSteelSeriesImportKeys(ISet<string> keys)
    {
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder)) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Settings.LibraryFolder, "*.*", SearchOption.AllDirectories).Where(MediaProbeService.IsVideoFile))
            {
                var key = ClipInfoSidecar.Load(Settings.LibraryFolder, path)?.SteelSeriesImportKey;
                if (!string.IsNullOrWhiteSpace(key)) keys.Add(key);
            }
        }
        catch (Exception error) { AppLog.Error("SteelSeries import: failed reading existing imported clips.", error); }
    }

    private static bool IsKnownSteelSeriesImport(SteelSeriesClipRecord record, ISet<string> keys) => keys.Contains(SteelSeriesImportService.GetImportKey(record));

    private int BackfillSteelSeriesAutoClipMetadata(IReadOnlyList<SteelSeriesClipRecord> records)
    {
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder) || !Directory.Exists(Settings.LibraryFolder)) return 0;
        var recordsByKey = records
            .GroupBy(SteelSeriesImportService.GetImportKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (recordsByKey.Count == 0) return 0;

        var updated = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Settings.LibraryFolder, "*.*", SearchOption.AllDirectories).Where(MediaProbeService.IsVideoFile))
            {
                var info = ClipInfoSidecar.Load(Settings.LibraryFolder, path);
                if (info is null || string.IsNullOrWhiteSpace(info.SteelSeriesImportKey) || !string.IsNullOrWhiteSpace(info.AutoClipEventType)) continue;
                if (!recordsByKey.TryGetValue(info.SteelSeriesImportKey, out var record)) continue;
                var needsGenericTitleFix = !record.HasMeaningfulTitle && !string.IsNullOrWhiteSpace(info.FileTitle);
                if (string.IsNullOrWhiteSpace(record.AutoClipEventType) && !needsGenericTitleFix) continue;
                ClipInfoSidecar.Save(Settings.LibraryFolder, path, info with
                {
                    AutoClipEventType = record.AutoClipEventType ?? info.AutoClipEventType,
                    FileTitle = needsGenericTitleFix ? null : info.FileTitle
                });
                updated++;
            }
        }
        catch (Exception error) { AppLog.Error("SteelSeries import: failed backfilling auto-clip metadata.", error); }
        return updated;
    }

    private void SteelSeriesImportRows_OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null) foreach (SteelSeriesImportRowViewModel row in e.NewItems) row.PropertyChanged += SteelSeriesImportRow_OnPropertyChanged;
        if (e.OldItems is not null) foreach (SteelSeriesImportRowViewModel row in e.OldItems) row.PropertyChanged -= SteelSeriesImportRow_OnPropertyChanged;
        NotifySteelSeriesImportSelectionState();
    }

    private void SteelSeriesImportRow_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SteelSeriesImportRowViewModel.IsSelected) or nameof(SteelSeriesImportRowViewModel.CanImport)) NotifySteelSeriesImportSelectionState();
    }

    private void NotifySteelSeriesImportSelectionState()
    {
        OnPropertyChanged(nameof(SteelSeriesImportSelectionState));
        OnPropertyChanged(nameof(CanToggleSteelSeriesImportSelection));
    }

    private async Task<int> RepairMalformedMedalImportsAsync(IReadOnlyList<MedalClipRecord> sources, ISet<string> importedKeys, IProgress<MedalScanProgress> progress)
    {
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder) || !Directory.Exists(Settings.LibraryFolder)) return 0;

        var libraryRoot = Settings.LibraryFolder;
        var repaired = 0;
        var libraryVideos = Directory.EnumerateFiles(libraryRoot, "*.*", SearchOption.AllDirectories).Where(MediaProbeService.IsVideoFile).ToArray();
        for (var i = 0; i < libraryVideos.Length; i++)
        {
            var videoPath = libraryVideos[i];
            progress.Report(new MedalScanProgress(55 + 35.0 * (i + 1) / Math.Max(1, libraryVideos.Length), $"Checking library clip {i + 1} of {libraryVideos.Length}..."));
            var info = ClipInfoSidecar.Load(libraryRoot, videoPath);
            if (!NeedsMedalImportRepair(info)) continue;

            MedalClipRecord? source = null;
            try
            {
                var length = new FileInfo(videoPath).Length;
                foreach (var candidate in sources.Where(record => File.Exists(record.VideoPath) && new FileInfo(record.VideoPath).Length == length))
                {
                    if (await FilesMatchAsync(videoPath, candidate.VideoPath))
                    {
                        source = candidate;
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                AppLog.Error($"Medal import repair: failed matching {videoPath}", error);
                continue;
            }

            if (source is null)
            {
                AppLog.Info($"Medal import repair: left unmatched clip unchanged: {videoPath}");
                continue;
            }

            try
            {
                var duration = await _mediaProbe.GetDurationAsync(videoPath);
                if (duration <= TimeSpan.Zero) throw new InvalidOperationException("Could not read the imported clip duration.");

                var title = string.IsNullOrWhiteSpace(info?.FileTitle)
                    || MedalImportService.IsLegacyMisparsedCounterStrike2Name(info.FileTitle)
                    || MedalImportService.IsDescriptiveTitle(info.FileTitle)
                    ? source.Title ?? source.GameFolderName
                    : info.FileTitle;
                var destinationDirectory = LibraryLayout.VideoDirectory(libraryRoot, duration, source.GameFolderName);
                Directory.CreateDirectory(destinationDirectory);
                var fileName = ClipFileNaming.BuildFileName(title, source.CreatedAtUtc.ToLocalTime(), Path.GetExtension(videoPath), Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, source.GameFolderName);
                var destinationPath = ClipFileNaming.BuildUniquePath(destinationDirectory, fileName);
                var oldKey = info!.MedalImportKey;

                File.Move(videoPath, destinationPath);
                LibraryLayout.MoveSidecars(libraryRoot, videoPath, destinationPath);
                File.SetCreationTimeUtc(destinationPath, source.CreatedAtUtc);
                File.SetLastWriteTimeUtc(destinationPath, source.CreatedAtUtc);
                _mediaProbe.MoveCacheFor(videoPath, destinationPath);
                if (Settings.ClipEdits.Remove(ClipEditKey(videoPath), out var edit)) Settings.ClipEdits[ClipEditKey(destinationPath)] = edit;

                var newKey = MedalImportService.GetImportKey(source);
                ClipInfoSidecar.Save(libraryRoot, destinationPath, new ClipInfo(source.GameFolderName, info.AutoClipEventType, title, source.CreatedAtUtc, newKey, SteelSeriesImportKey: info.SteelSeriesImportKey));
                if (!string.IsNullOrWhiteSpace(oldKey)) importedKeys.Remove(oldKey);
                importedKeys.Add(newKey);
                repaired++;
            }
            catch (Exception error)
            {
                AppLog.Error($"Medal import repair: failed repairing {videoPath}", error);
            }
        }

        if (repaired > 0)
        {
            await RefreshLibraryAsync();
        }
        return repaired;
    }

    private static bool NeedsMedalImportRepair(ClipInfo? info) =>
        !string.IsNullOrWhiteSpace(info?.MedalImportKey) &&
        (MedalImportService.IsLegacyMisparsedCounterStrike2Name(info.GameDisplayName) ||
         MedalImportService.IsDescriptiveTitle(info.FileTitle) ||
         info.CapturedAt is { } captured && (captured.Year < 2000 || captured > DateTimeOffset.UtcNow.AddDays(2)));

    private static async Task<bool> FilesMatchAsync(string leftPath, string rightPath)
    {
        await using var left = File.OpenRead(leftPath);
        await using var right = File.OpenRead(rightPath);
        var leftHash = await SHA256.HashDataAsync(left);
        var rightHash = await SHA256.HashDataAsync(right);
        return leftHash.AsSpan().SequenceEqual(rightHash);
    }

    private void MigrateLegacyMedalImportHistory()
    {
        if (Settings.LegacyImportedMedalClipKeys is not { Count: > 0 } ||
            string.IsNullOrWhiteSpace(Settings.LibraryFolder) ||
            !Directory.Exists(Settings.LibraryFolder)) return;

        if (!MedalImportHistoryStore.TryLoad(Settings.LibraryFolder, out var importedKeys)) return;
        importedKeys.UnionWith(Settings.LegacyImportedMedalClipKeys);
        if (!MedalImportHistoryStore.TrySave(Settings.LibraryFolder, importedKeys)) return;

        Settings.LegacyImportedMedalClipKeys = null;
        SaveSettings();
    }

    private HashSet<string> LoadMedalImportHistory()
    {
        var importedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(Settings.LibraryFolder) && Directory.Exists(Settings.LibraryFolder) &&
            MedalImportHistoryStore.TryLoad(Settings.LibraryFolder, out var savedKeys))
        {
            importedKeys.UnionWith(savedKeys);
        }

        if (Settings.LegacyImportedMedalClipKeys is { Count: > 0 }) importedKeys.UnionWith(Settings.LegacyImportedMedalClipKeys);
        return importedKeys;
    }

    private void PersistMedalImportHistory(ISet<string> importedKeys)
    {
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder) || !Directory.Exists(Settings.LibraryFolder)) return;
        if (!MedalImportHistoryStore.TrySave(Settings.LibraryFolder, importedKeys)) return;

        if (Settings.LegacyImportedMedalClipKeys is not { Count: > 0 }) return;
        Settings.LegacyImportedMedalClipKeys = null;
        SaveSettings();
    }

    private void AddExistingMedalImportKeys(ISet<string> importedKeys)
    {
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder)) return;
        var libraryRoot = Settings.LibraryFolder;

        try
        {
            foreach (var path in Directory.EnumerateFiles(libraryRoot, "*.*", SearchOption.AllDirectories).Where(MediaProbeService.IsVideoFile))
            {
                var sidecarKey = ClipInfoSidecar.Load(Settings.LibraryFolder, path)?.MedalImportKey;
                if (!string.IsNullOrWhiteSpace(sidecarKey))
                {
                    importedKeys.Add(sidecarKey);
                    continue;
                }

                var legacyRoot = Path.Combine(libraryRoot, "Imported Clips", "Medal");
                if (!path.StartsWith(legacyRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;

                var info = new FileInfo(path);
                var game = Path.GetFileName(Path.GetDirectoryName(path)) ?? "Medal";
                importedKeys.Add(MedalImportService.GetImportKey(info.CreationTimeUtc, info.Length));
                importedKeys.Add(MedalImportService.GetLegacyImportKey(game, info.CreationTimeUtc, info.Length));
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Medal import: failed reading existing imported clips.", error);
        }
    }

    private void MedalImportRows_OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        if (eventArgs.NewItems is not null)
        {
            foreach (MedalImportRowViewModel row in eventArgs.NewItems) row.PropertyChanged += MedalImportRow_OnPropertyChanged;
        }
        if (eventArgs.OldItems is not null)
        {
            foreach (MedalImportRowViewModel row in eventArgs.OldItems) row.PropertyChanged -= MedalImportRow_OnPropertyChanged;
        }
        NotifyMedalImportSelectionState();
    }

    private void MedalImportRow_OnPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(MedalImportRowViewModel.IsSelected) or nameof(MedalImportRowViewModel.CanImport)) NotifyMedalImportSelectionState();
    }

    private void NotifyMedalImportSelectionState()
    {
        OnPropertyChanged(nameof(MedalImportSelectionState));
        OnPropertyChanged(nameof(CanToggleMedalImportSelection));
    }

    private static bool IsKnownMedalImport(MedalClipRecord record, ISet<string> importedKeys)
    {
        var key = MedalImportService.GetImportKey(record);
        if (importedKeys.Contains(key)) return true;

        long length;
        try { length = new FileInfo(record.VideoPath).Length; }
        catch { return false; }
        return importedKeys.Contains(MedalImportService.GetLegacyImportKey(record.GameFolderName, record.CreatedAtUtc, length)) ||
               importedKeys.Contains(MedalImportService.GetLegacyImportKey("Medal", record.CreatedAtUtc, length));
    }

    public async Task ImportSelectedMedalClipsAsync()
    {
        var selected = MedalImportRows.Where(row => row.IsSelected && row.CanImport).ToList();
        if (selected.Count == 0) return;

        using var shutdownGuard = ShutdownGuard.Begin("Importing Medal clips");
        MedalImportInProgress = true;
        MedalImportProgressPercent = 0;
        var libraryFolder = Settings.LibraryFolder;
        var imported = 0;
        var failed = 0;

        try
        {
            for (var i = 0; i < selected.Count; i++)
            {
                var row = selected[i];
                MedalImportStatusText = $"Validating {i + 1} of {selected.Count}: {row.DisplayTitle}";
                MediaDurationProbeResult probe;
                try
                {
                    probe = await _mediaProbe.ProbeDurationAsync(row.Record.VideoPath);
                }
                catch (Exception error)
                {
                    var message = "Unreadable or incomplete video; Medal did not finish writing its metadata.";
                    row.SetValidationError(message);
                    AppLog.Error($"Medal import: unreadable source {row.Record.VideoPath}", error);
                    failed++;
                    MedalImportProgressPercent = (i + 1) * 100.0 / selected.Count;
                    continue;
                }

                if (probe.Duration <= TimeSpan.Zero)
                {
                    var message = "Unreadable or incomplete video; Medal did not finish writing its metadata.";
                    row.SetValidationError(message);
                    AppLog.Error($"Medal import: unreadable source {row.Record.VideoPath}: {probe.Error}");
                    failed++;
                    MedalImportProgressPercent = (i + 1) * 100.0 / selected.Count;
                    continue;
                }

                row.SetValidatedDuration(probe.Duration);
                MedalImportStatusText = $"Importing {i + 1} of {selected.Count}: {row.DisplayTitle}";
                try
                {
                    var title = MedalImportStripEmoji ? MedalImportService.StripEmoji(row.RawTitle) : row.RawTitle;
                    if (string.IsNullOrWhiteSpace(title)) title = row.GameFolderName;
                    var extension = Path.GetExtension(row.Record.VideoPath).TrimStart('.');
                    var fileName = ClipFileNaming.BuildFileName(title, row.CreatedAtLocal, extension, Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, row.GameFolderName);
                    var destinationDir = LibraryLayout.VideoDirectory(libraryFolder, row.Duration, row.GameFolderName);
                    Directory.CreateDirectory(destinationDir);
                    var destinationPath = ClipFileNaming.BuildUniquePath(destinationDir, fileName);

                    await Task.Run(() =>
                    {
                        if (MedalImportCopyNotMove)
                        {
                            File.Copy(row.Record.VideoPath, destinationPath, overwrite: false);
                        }
                        else
                        {
                            File.Move(row.Record.VideoPath, destinationPath);
                        }

                        File.SetCreationTimeUtc(destinationPath, row.Record.CreatedAtUtc);
                        File.SetLastWriteTimeUtc(destinationPath, row.Record.CreatedAtUtc);
                    });

                    var importKey = MedalImportService.GetImportKey(row.Record);
                    ClipInfoSidecar.Save(Settings.LibraryFolder, destinationPath, new ClipInfo(row.GameFolderName, null, title, row.Record.CreatedAtUtc, importKey));
                    var importedKeys = LoadMedalImportHistory();
                    importedKeys.Add(importKey);
                    PersistMedalImportHistory(importedKeys);

                    await AddOrUpdateLibraryClipAsync(destinationPath);
                    imported++;
                    MedalImportRows.Remove(row);
                }
                catch (Exception error)
                {
                    AppLog.Error($"Medal import failed for {row.Record.VideoPath}", error);
                    failed++;
                }

                MedalImportProgressPercent = (i + 1) * 100.0 / selected.Count;
            }
        }
        finally
        {
            MedalImportInProgress = false;
            MedalImportStatusText = failed == 0
                ? $"Imported {imported} clip{(imported == 1 ? "" : "s")}."
                : $"Imported {imported}, {failed} failed - see logs.";
        }
    }

    public bool LaunchOnWindowsStartup
    {
        get => Settings.LaunchOnWindowsStartup;
        set
        {
            if (Settings.LaunchOnWindowsStartup == value) return;
            Settings.LaunchOnWindowsStartup = value;
            OnPropertyChanged();
            SaveSettings();
            ApplyStartupRegistration(value, Settings.StartMinimizedToTray);
        }
    }

    public bool StartMinimizedToTray
    {
        get => Settings.StartMinimizedToTray;
        set
        {
            if (Settings.StartMinimizedToTray == value) return;
            Settings.StartMinimizedToTray = value;
            OnPropertyChanged();
            SaveSettings();
            if (Settings.LaunchOnWindowsStartup) ApplyStartupRegistration(true, value);
        }
    }

    private void ApplyStartupRegistration(bool enabled, bool minimized)
    {
        var result = StartupService.SetLaunchOnStartup(enabled, minimized);
        StartupRegistrationError = result.Error;
        if (result.Success || result.TaskManagerDisabled) return;

        // Registry failure means toggle must reflect effective registration.
        // StartupApproved is Windows-owned: retain requested state and report it.
        Settings.LaunchOnWindowsStartup = !enabled;
        OnPropertyChanged(nameof(LaunchOnWindowsStartup));
        SaveSettings();
    }

    public string SelectedProcessPriority
    {
        get => Settings.ProcessPriority;
        set
        {
            var normalized = ProcessPriorityService.Normalize(value);
            if (Settings.ProcessPriority == normalized) return;
            Settings.ProcessPriority = normalized;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool IsStatusAreaVisible
    {
        get => Settings.IsStatusAreaVisible;
        set
        {
            if (Settings.IsStatusAreaVisible == value) return;
            Settings.IsStatusAreaVisible = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool InstallUpdatesOnLaunch
    {
        get => Settings.InstallUpdatesOnLaunch;
        set
        {
            if (Settings.InstallUpdatesOnLaunch == value) return;
            Settings.InstallUpdatesOnLaunch = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool IsNightlyChannel => string.Equals(Settings.UpdateChannel, "nightly", StringComparison.OrdinalIgnoreCase);

    public int UpdateChannelIndex => IsNightlyChannel ? 1 : 0;

    public void SetUpdateChannel(bool nightly)
    {
        Settings.UpdateChannel = nightly ? "nightly" : "stable";
        NightlyBuild.ChannelIsNightly = nightly;
        RefreshUpdateChannel();
        SaveSettings();
    }

    public void RefreshUpdateChannel()
    {
        OnPropertyChanged(nameof(IsNightlyChannel));
        OnPropertyChanged(nameof(ShowHeaderUpdateButton));
        OnPropertyChanged(nameof(UpdateChannelIndex));
        OnPropertyChanged(nameof(AppVersionDisplay));
    }

    public bool NightlyAutoBuild
    {
        get => Settings.NightlyAutoBuild;
        set
        {
            if (Settings.NightlyAutoBuild == value) return;
            Settings.NightlyAutoBuild = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ScaleClipsWithWindow
    {
        get => Settings.ScaleClipsWithWindow;
        set
        {
            if (Settings.ScaleClipsWithWindow == value) return;
            Settings.ScaleClipsWithWindow = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public AudioDeviceOption? SelectedChatAudioDevice
    {
        get => _selectedChatAudioDevice;
        set
        {
            if (!SetProperty(ref _selectedChatAudioDevice, value)) return;
            var change = AudioDeviceSelectionChange.FromPicker(value, _audioDeviceSnapshotApplyDepth > 0);
            if (!change.ShouldPersist) return;
            Settings.ChatAudioDeviceId = change.DeviceId;
            SaveSettings();
        }
    }

    // Single pick, persisted directly - this is what's actually used while
    // MultiChatAppEnabled is off (the common "at most one chat app" case), and
    // doubles as the picker for adding a new entry to ChatAudioApps once the
    // toggle is on.
    public ProcessOption? SelectedChatProcess
    {
        get => _selectedChatProcess;
        set
        {
            if (!SetProperty(ref _selectedChatProcess, value)) return;
            Settings.ChatAudioProcessName = value?.Name ?? string.Empty;
            SaveSettings();
        }
    }

    // Single pick, persisted directly - used while MultiMicrophoneEnabled is off
    // (the common one-microphone case), and doubles as the picker for adding a
    // new entry to SelectedMicrophones once the toggle is on.
    public AudioDeviceOption? SelectedMicrophoneDevice
    {
        get => _selectedMicrophoneDevice;
        set
        {
            if (!SetProperty(ref _selectedMicrophoneDevice, value)) return;
            var change = AudioDeviceSelectionChange.FromPicker(value, _audioDeviceSnapshotApplyDepth > 0);
            if (!change.ShouldPersist) return;
            Settings.MicrophoneDeviceId = change.DeviceId;
            SaveSettings();
            // A running Mic Test is pointed at the old device's endpoint.
            RestartMicTestIfRunning();
        }
    }

    public bool MultiChatAppEnabled
    {
        get => Settings.MultiChatAppEnabled;
        set
        {
            if (Settings.MultiChatAppEnabled == value) return;
            Settings.MultiChatAppEnabled = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool MultiMicrophoneEnabled
    {
        get => Settings.MultiMicrophoneEnabled;
        set
        {
            if (Settings.MultiMicrophoneEnabled == value) return;
            Settings.MultiMicrophoneEnabled = value;
            if (value) SeedFirstMicrophone();
            OnPropertyChanged();
            SaveSettings();
        }
    }

    // Separate from SelectedMicrophoneDevice: choosing what to add must not
    // also change the single-microphone setting behind it.
    public AudioDeviceOption? MicrophoneToAdd
    {
        get => _microphoneToAdd;
        set => SetProperty(ref _microphoneToAdd, value);
    }
    private AudioDeviceOption? _microphoneToAdd;
    private string? _defaultMicrophoneName;

    // The microphone already being recorded becomes Microphone 1. An empty list
    // made whatever got added first track 1 - pushing the user's own (default)
    // mic to track 2 - and recorded no microphone at all until then.
    private void SeedFirstMicrophone()
    {
        if (Settings.MicrophoneDeviceIds.Count > 0) return;
        var current = SelectedMicrophoneDevice
            ?? MicrophoneDevices.FirstOrDefault(device => device.Id == AudioDeviceOption.DefaultDeviceId);
        var id = current?.Id ?? (string.IsNullOrWhiteSpace(Settings.MicrophoneDeviceId) ? AudioDeviceOption.DefaultDeviceId : Settings.MicrophoneDeviceId);
        Settings.MicrophoneDeviceIds.Add(id);
        if (!SelectedMicrophones.Any(device => device.Id == id))
            SelectedMicrophones.Add(current ?? new AudioDeviceOption(id, id == AudioDeviceOption.DefaultDeviceId ? "Default" : id));
    }

    private void RebuildMicrophoneRows()
    {
        MicrophoneTrackRows.Clear();
        for (var i = 0; i < SelectedMicrophones.Count; i++)
            MicrophoneTrackRows.Add(new MicrophoneTrackRow($"Microphone {i + 1}", SelectedMicrophones[i]));
        RebuildMicrophonesToAdd();
    }

    private void RebuildMicrophonesToAdd()
    {
        var addsDefault = SelectedMicrophones.Any(device => device.Id == AudioDeviceOption.DefaultDeviceId);
        var addsDefaultDevice = _defaultMicrophoneName is not null &&
            SelectedMicrophones.Any(device => string.Equals(device.Name, _defaultMicrophoneName, StringComparison.Ordinal));
        MicrophonesToAdd.Clear();
        foreach (var device in MicrophoneDevices)
        {
            if (SelectedMicrophones.Any(existing => existing.Id == device.Id)) continue;
            if (device.Id == AudioDeviceOption.DefaultDeviceId && addsDefaultDevice) continue;
            if (addsDefault && string.Equals(device.Name, _defaultMicrophoneName, StringComparison.Ordinal)) continue;
            MicrophonesToAdd.Add(device);
        }
        MicrophoneToAdd = MicrophonesToAdd.FirstOrDefault();
    }

    private void SetAdditionalAudioProcess(AudioTrackProcessViewModel process)
    {
        var normalizedName = AudioProcessIdentity.Normalize(process.Name);
        foreach (var alias in Settings.AdditionalAudioProcesses.Keys
                     .Where(name => AudioProcessIdentity.Equals(name, normalizedName))
                     .ToArray())
        {
            Settings.AdditionalAudioProcesses.Remove(alias);
        }

        if (process.IsEnabled)
        {
            Settings.AdditionalAudioProcesses[normalizedName] = (int)Math.Round(process.VolumePercent);
        }

        UpdateReplayQualityRestartRequired();
        SaveSettings();
    }

    public bool SystemAudioEnabled
    {
        get => Settings.SystemAudioEnabled;
        set
        {
            if (Settings.SystemAudioEnabled == value) return;
            Settings.SystemAudioEnabled = value;
            OnPropertyChanged();
            UpdateReplayQualityRestartRequired();
            SaveSettings();
        }
    }

    public double SystemAudioVolumePercent
    {
        get => Settings.SystemAudioVolumePercent;
        set
        {
            var volume = (int)Math.Round(Math.Clamp(value, 0, 150));
            if (Settings.SystemAudioVolumePercent == volume) return;
            Settings.SystemAudioVolumePercent = volume;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSystemAudioVolumeDefault));
            SaveSettings();
        }
    }

    public bool IsSystemAudioVolumeDefault =>
        Math.Abs(SystemAudioVolumePercent - AudioTrackProcessViewModel.DefaultVolumePercent) < 0.5;

    public double GameAudioVolumePercent
    {
        get => Settings.GameAudioVolumePercent;
        set
        {
            var volume = (int)Math.Round(Math.Clamp(value, 0, 150));
            if (Settings.GameAudioVolumePercent == volume) return;
            Settings.GameAudioVolumePercent = volume;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGameAudioVolumeDefault));
            SaveSettings();
        }
    }

    public double MicrophoneVolumePercent
    {
        get => Settings.MicrophoneVolumePercent;
        set
        {
            var volume = (int)Math.Round(Math.Clamp(value, 0, 150));
            if (Settings.MicrophoneVolumePercent == volume) return;
            Settings.MicrophoneVolumePercent = volume;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMicrophoneVolumeDefault));
            SaveSettings();
        }
    }

    // The two dedicated tracks' equivalent of
    // AudioTrackProcessViewModel.IsVolumeDefault - each row's reset button is
    // only there while the row has something to reset.
    public bool IsGameAudioVolumeDefault =>
        Math.Abs(GameAudioVolumePercent - AudioTrackProcessViewModel.DefaultVolumePercent) < 0.5;

    public bool IsMicrophoneVolumeDefault =>
        Math.Abs(MicrophoneVolumePercent - AudioTrackProcessViewModel.DefaultVolumePercent) < 0.5;

    // Mono/Stereo for the microphone track. Almost every headset and desk mic
    // is a single capsule that Windows presents through a stereo mix format,
    // so recording it as stereo just doubles the data - or, on drivers that
    // only fill the left channel, puts the whole track in one ear. Stereo is
    // here for the microphones that genuinely have two capsules.
    public IReadOnlyList<string> MicrophoneChannelModes { get; } = new[] { "Mono", "Stereo" };

    public string MicrophoneChannelMode
    {
        get => Settings.MicrophoneChannelMode;
        set
        {
            var mode = string.Equals(value, "Stereo", StringComparison.OrdinalIgnoreCase) ? "Stereo" : "Mono";
            if (string.Equals(Settings.MicrophoneChannelMode, mode, StringComparison.Ordinal)) return;
            Settings.MicrophoneChannelMode = mode;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicrophoneMonoInput));
            SaveSettings();
        }
    }

    // Toggle face of MicrophoneChannelMode, which is what Settings > Audio
    // actually shows. Kept as a string underneath because the save pipeline
    // reads it as one and a third mode is a plausible future.
    public bool MicrophoneMonoInput
    {
        get => !string.Equals(Settings.MicrophoneChannelMode, "Stereo", StringComparison.OrdinalIgnoreCase);
        set => MicrophoneChannelMode = value ? "Mono" : "Stereo";
    }

    public double MicrophoneNoiseGateFloorDb => MicrophoneNoiseSuppression.MinimumGateThresholdDb;
    public double MicrophoneNoiseGateMaximumDb => MicrophoneNoiseSuppression.MaximumGateThresholdDb;

    public bool MicrophoneNoiseSuppressionEnabled
    {
        get => Settings.MicrophoneNoiseSuppressionEnabled;
        set
        {
            if (Settings.MicrophoneNoiseSuppressionEnabled == value) return;
            Settings.MicrophoneNoiseSuppressionEnabled = value;
            OnPropertyChanged();
            SaveSettings();
            // Applied inside the live capture, so the running buffer has to
            // rebuild its microphone before this means anything. The audio
            // route timer picks it up from the config on its next pass.
            RestartMicTestIfRunning();
        }
    }

    public double MicrophoneNoiseGateThresholdDb
    {
        get => Settings.MicrophoneNoiseGateThresholdDb;
        set
        {
            var threshold = Math.Round(MicrophoneNoiseSuppression.ClampGateThresholdDb(value), 1);
            if (Math.Abs(Settings.MicrophoneNoiseGateThresholdDb - threshold) < 0.05) return;
            Settings.MicrophoneNoiseGateThresholdDb = threshold;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicrophoneNoiseGateThresholdDisplay));
            SaveSettings();
            RestartMicTestIfRunning();
        }
    }

    public string MicrophoneNoiseGateThresholdDisplay =>
        Settings.MicrophoneNoiseGateThresholdDb <= MicrophoneNoiseSuppression.MinimumGateThresholdDb
            ? "Gate off"
            : $"{Settings.MicrophoneNoiseGateThresholdDb:0} dB";

    // Mic Test - a short-lived capture of the selected device, filtered exactly
    // the way the replay buffer would filter it, feeding the level meter.
    private readonly MicrophoneLevelMonitor _micLevelMonitor = new();
    private bool _isMicTestActive;
    private double _micTestLevelDb = MicrophoneLevelMonitor.FloorDb;

    public bool IsMicTestActive
    {
        get => _isMicTestActive;
        private set
        {
            if (!SetProperty(ref _isMicTestActive, value)) return;
            OnPropertyChanged(nameof(MicTestButtonLabel));
        }
    }

    public string MicTestButtonLabel => IsMicTestActive ? "Stop Test" : "Start Test";

    public double MicTestLevelDb
    {
        get => _micTestLevelDb;
        private set => SetProperty(ref _micTestLevelDb, value);
    }

    public void ToggleMicTest()
    {
        if (IsMicTestActive) StopMicTest();
        else StartMicTest();
    }

    private void StartMicTest()
    {
        try
        {
            _micLevelMonitor.LevelChanged -= MicLevelMonitor_OnLevelChanged;
            _micLevelMonitor.LevelChanged += MicLevelMonitor_OnLevelChanged;
            _micLevelMonitor.Start(
                SelectedMicrophoneDevice?.Id ?? AudioDeviceOption.DefaultDeviceId,
                Settings.MicrophoneNoiseSuppressionEnabled,
                Settings.MicrophoneNoiseGateThresholdDb);
            IsMicTestActive = true;
        }
        catch
        {
            // MicrophoneLevelMonitor already logged the reason. The meter
            // simply stays idle rather than the settings page throwing.
            IsMicTestActive = false;
        }
    }

    public void StopMicTest()
    {
        _micLevelMonitor.LevelChanged -= MicLevelMonitor_OnLevelChanged;
        _micLevelMonitor.Stop();
        IsMicTestActive = false;
        MicTestLevelDb = MicrophoneLevelMonitor.FloorDb;
    }

    // The filter lives inside the capture object, so a settings change while
    // the test is running only shows up on a fresh one.
    private void RestartMicTestIfRunning()
    {
        if (!IsMicTestActive) return;
        StopMicTest();
        StartMicTest();
    }

    private void MicLevelMonitor_OnLevelChanged(object? sender, double levelDb)
    {
        // Raised off the capture thread, at roughly one packet every 10ms.
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMicTestActive) return;
            MicTestLevelDb = levelDb;
        }, DispatcherPriority.Background);
    }

    private bool IsAudioProcessEligible(ActiveAudioProcess process)
    {
        if (process.ProcessId == Environment.ProcessId) return false;
        if (!RecordingAudioProcessPolicy.IsEligible(process.Name)) return false;
        var activeGame = AudioProcessIdentity.Normalize(ActiveGameDetection.ExeName);
        if (!string.IsNullOrWhiteSpace(activeGame) && AudioProcessIdentity.Equals(process.Name, activeGame)) return false;
        return !Settings.GameCaptureOverrides.Any(game =>
            AudioProcessIdentity.Equals(game.ProcessName, process.Name) ||
            AudioProcessIdentity.Equals(game.ExecutableName, process.Name));
    }

    private void RemoveGameAudioProcessSelections()
    {
        var removed = Settings.AdditionalAudioProcesses.Keys
            .Where(name => !IsAudioProcessEligible(new ActiveAudioProcess(name, 0, string.Empty))).ToArray();
        foreach (var name in removed) Settings.AdditionalAudioProcesses.Remove(name);
        if (removed.Length > 0) SaveSettings();
    }

    public void AddSelectedChatProcess()
    {
        var name = SelectedChatProcess?.Name;
        if (string.IsNullOrWhiteSpace(name)) return;
        if (ChatAudioApps.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        ChatAudioApps.Add(name);
        Settings.ChatAudioProcessNames.Add(name);
        SaveSettings();
    }

    public void RemoveChatAudioApp(string name)
    {
        ChatAudioApps.Remove(name);
        Settings.ChatAudioProcessNames.RemoveAll(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        SaveSettings();
    }

    public void AddSelectedMicrophone()
    {
        var device = MicrophoneToAdd;
        if (device is null) return;
        if (SelectedMicrophones.Any(existing => existing.Id == device.Id)) return;
        SelectedMicrophones.Add(device);
        Settings.MicrophoneDeviceIds.Add(device.Id);
        SaveSettings();
    }

    public void RemoveMicrophone(string id)
    {
        var match = SelectedMicrophones.FirstOrDefault(device => device.Id == id);
        if (match is not null) SelectedMicrophones.Remove(match);
        Settings.MicrophoneDeviceIds.RemoveAll(item => item == id);
        SaveSettings();
    }

    public ProcessOption? SelectedProcessExclusion
    {
        get => _selectedProcessExclusion;
        set => SetProperty(ref _selectedProcessExclusion, value);
    }

    private ProcessOption? _selectedGameProcess;

    public ProcessOption? SelectedGameProcess
    {
        get => _selectedGameProcess;
        set => SetProperty(ref _selectedGameProcess, value);
    }

    public string GameCandidatePlaceholder => GameCandidateProcesses.Count == 0
        ? "No new apps open - start the game, then Refresh"
        : "Click to select a game";

    public void ApplyFullSessionToggle(bool enabled)
    {
        var key = CaptureSessionKey;
        FullSessionHotkeyState.Toggle(Settings, key, enabled);
        if (CustomGameSettingsResolver.FindActive(Settings, key, CustomGameSettingsResolver.RecordingModeGroup) is not null)
            RebuildCustomGameTabs();
        SaveSettings();
        OnPropertyChanged(nameof(FullSessionRecordingEnabled));
        RefreshRecordingPresentation();
    }

    private FullSessionHotkeyState? _fullSessionHotkeyState;
    private FullSessionHotkeyState FullSessionHotkeyState => _fullSessionHotkeyState ??= new();

    private string? CaptureSessionKey => IsEffectiveDesktopCapture ? null
        : string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey) ? ActiveGameDetection.ExeName : ActiveGameDetection.DetectionKey;

    public void EndFullSessionHotkey(bool onlyIfSessionChanged)
    {
        if (onlyIfSessionChanged ? FullSessionHotkeyState.EndUnless(CaptureSessionKey) : FullSessionHotkeyState.End())
            OnPropertyChanged(nameof(FullSessionRecordingEnabled));
    }

    public bool FullSessionRecordingEnabled
    {
        get => Settings.FullSessionRecordingEnabled || FullSessionHotkeyState.IsStarted(CaptureSessionKey);
        set
        {
            FullSessionHotkeyState.End();
            Settings.FullSessionRecordingEnabled = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public string FullSessionRecordingFolder
    {
        get => string.IsNullOrWhiteSpace(Settings.LibraryFolder) ? string.Empty : LibraryLayout.VodsRoot(Settings.LibraryFolder);
        set { }
    }

    public string FullSessionRecordingFolderDisplay =>
        string.IsNullOrWhiteSpace(FullSessionRecordingFolder) ? "Choose a library folder" : FullSessionRecordingFolder;

    private FullSessionFormatViewModel? _fullSessionFormatSelection;
    public FullSessionFormatViewModel FullSessionFormatSelection => _fullSessionFormatSelection ??= new(Settings, SaveSettings);
    public IReadOnlyList<string> FullSessionFormats => FullSessionFormatSelection.Formats;
    public string SelectedFullSessionFormat
    {
        get => FullSessionFormatSelection.Selected;
        set
        {
            FullSessionFormatSelection.Selected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFullSessionMp4));
            OnPropertyChanged(nameof(IsFullSessionVorbisNoticeVisible));
        }
    }
    public bool IsFullSessionMp4 => FullSessionFormatSelection.IsMp4;
    // MP4 cannot hold Vorbis, so the recorder writes MKV instead.
    public bool IsFullSessionVorbisNoticeVisible => IsFullSessionMp4 && RecordingAudioCodec.RequiresMatroska(Settings.ReplayAudioCodec);
    public string FullSessionFormatRecommendation => FullSessionFormatSelection.Recommendation;
    public string FullSessionFormatWarning => FullSessionFormatSelection.Warning;
    public void UseMkv() => SelectedFullSessionFormat = "MKV";
    public void IgnoreFullSessionMp4Warning() => FullSessionFormatSelection.IgnoreWarning();
    public void HideFullSessionMp4Warning() => FullSessionFormatSelection.HideWarningPermanently();

    // Gb = -1 is the "Custom" sentinel: the actual number comes from the
    // CustomFullSessionQuotaGb text field shown while it's selected.
    public sealed record FullSessionQuotaOption(string Label, int Gb);

    public IReadOnlyList<FullSessionQuotaOption> FullSessionQuotaOptions { get; } = new FullSessionQuotaOption[]
    {
        new("Unlimited", 0),
        new("25 GB", 25),
        new("50 GB", 50),
        new("100 GB", 100),
        new("250 GB", 250),
        new("500 GB", 500),
        new("Custom", -1)
    };

    private bool _customFullSessionQuotaSelected;

    public FullSessionQuotaOption SelectedFullSessionQuota
    {
        get
        {
            if (IsCustomFullSessionQuota) return FullSessionQuotaOptions[^1];
            return FullSessionQuotaOptions.FirstOrDefault(option => option.Gb == Settings.FullSessionQuotaGb) ?? FullSessionQuotaOptions[0];
        }
        set
        {
            if (value.Gb < 0)
            {
                _customFullSessionQuotaSelected = true;
                if (Settings.FullSessionQuotaGb <= 0) Settings.FullSessionQuotaGb = 500;
            }
            else
            {
                _customFullSessionQuotaSelected = false;
                Settings.FullSessionQuotaGb = value.Gb;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomFullSessionQuota));
            OnPropertyChanged(nameof(CustomFullSessionQuotaGb));
            SaveSettings();
        }
    }

    // Custom is active when explicitly picked, or when the saved value isn't
    // one of the presets (a previously-entered custom number surviving a
    // restart).
    public bool IsCustomFullSessionQuota =>
        _customFullSessionQuotaSelected ||
        (Settings.FullSessionQuotaGb > 0 && FullSessionQuotaOptions.All(option => option.Gb != Settings.FullSessionQuotaGb));

    public string CustomFullSessionQuotaGb
    {
        get => Settings.FullSessionQuotaGb > 0 ? Settings.FullSessionQuotaGb.ToString() : string.Empty;
        set
        {
            if (int.TryParse(value, out var gb))
            {
                Settings.FullSessionQuotaGb = Math.Clamp(gb, 1, 100_000);
                SaveSettings();
            }

            SyncNumericBox(nameof(CustomFullSessionQuotaGb), value, Settings.FullSessionQuotaGb);
        }
    }

    public string SelectedVideoName
    {
        get => _selectedVideoName;
        private set => SetProperty(ref _selectedVideoName, value);
    }

    public string SelectedVideoPath
    {
        get => _selectedVideoPath;
        private set
        {
            if (!string.Equals(_selectedVideoPath, value, StringComparison.OrdinalIgnoreCase)) _pendingGameOverlayLayers.Clear();
            SetProperty(ref _selectedVideoPath, value);
        }
    }

    public IReadOnlyList<ClipEventMarker> SelectedAutoClipMarkers { get; private set; } = Array.Empty<ClipEventMarker>();

    internal string SelectedVideoCodec => _selectedVideoCodec;

    public string SelectedThumbnailPath
    {
        get => _selectedThumbnailPath;
        private set => SetProperty(ref _selectedThumbnailPath, value);
    }

    public Avalonia.Media.Imaging.Bitmap? SelectedThumbnail
    {
        get => _selectedThumbnail;
        private set
        {
            if (!SetProperty(ref _selectedThumbnail, value)) return;
            OnPropertyChanged(nameof(HasSelectedThumbnail));
        }
    }

    public bool HasSelectedThumbnail => SelectedThumbnail is not null;

    // Drives the loading poster over the editor's VideoView (which stays
    // parked offscreen meanwhile), so opening a clip shows its thumbnail
    // immediately instead of a black frame. Cleared by the open's start
    // sequence just before the video plays - see RevealOpeningVideoAsync in
    // MainWindow.axaml.cs - so the poster goes straight to moving video.
    public bool IsEditorVideoLoading
    {
        get => _isEditorVideoLoading;
        set
        {
            if (!SetProperty(ref _isEditorVideoLoading, value)) return;
            OnPropertyChanged(nameof(IsEditorVideoAreaVisible));
        }
    }
    private string _editorGraphicsRecoveryStatus = string.Empty;
    public string EditorGraphicsRecoveryStatus
    {
        get => _editorGraphicsRecoveryStatus;
        set { if (SetProperty(ref _editorGraphicsRecoveryStatus, value)) OnPropertyChanged(nameof(IsEditorGraphicsRecovering)); }
    }
    public bool IsEditorGraphicsRecovering => _editorGraphicsRecoveryStatus.Length > 0;

    public string SelectedMetadata
    {
        get => _selectedMetadata;
        private set => SetProperty(ref _selectedMetadata, value);
    }

    public string SelectedCreated
    {
        get => _selectedCreated;
        private set => SetProperty(ref _selectedCreated, value);
    }

    // The actual timestamp behind SelectedCreated's display string - Export
    // uses this (not DateTime.Now) so the filename's date suffix always
    // reflects when the clip was actually recorded, not whenever Export
    // happened to be clicked.
    public DateTime SelectedCreatedAtLocal { get; private set; }

    public string SelectedQuality
    {
        get => _selectedQuality;
        private set => SetProperty(ref _selectedQuality, value);
    }

    public string SelectedSize
    {
        get => _selectedSize;
        private set => SetProperty(ref _selectedSize, value);
    }

    // SelectedSize is a formatted display string, so the Save Trim estimate
    // had nothing numeric to work from. Same value, kept as bytes.
    public long SelectedSizeBytes
    {
        get => _selectedSizeBytes;
        private set
        {
            if (!SetProperty(ref _selectedSizeBytes, value)) return;
            OnTrimSizeEstimateChanged();
        }
    }

    /// <summary>Raw video bytes only. Encoding decisions must not treat input
    /// history or camera files as video bitrate.</summary>
    public long SelectedSourceSizeBytes
    {
        get => _selectedSourceSizeBytes;
        private set => SetProperty(ref _selectedSourceSizeBytes, value);
    }

    // Not bound to any UI element - only Share's bitrate/downscale ladder
    // reads these, so a plain get/private-set is enough (no change
    // notification needed).
    public int SelectedSourceWidth { get; private set; }
    public int SelectedSourceHeight { get; private set; }
    public double SelectedSourceFps { get; private set; }

    public string SelectedCaptureBackend
    {
        get => _selectedCaptureBackend;
        private set
        {
            if (!SetProperty(ref _selectedCaptureBackend, value)) return;
            OnPropertyChanged(nameof(HasSelectedCaptureBackend));
        }
    }

    public bool HasSelectedCaptureBackend => IsEditorVisible && !string.IsNullOrWhiteSpace(SelectedCaptureBackend);

    public string EditorTitle
    {
        get => _editorTitle;
        set => SetProperty(ref _editorTitle, value);
    }

    public string EditorDescription
    {
        get => _editorDescription;
        set => SetProperty(ref _editorDescription, value);
    }

    public TimeSpan CurrentTime
    {
        get => _currentTime;
        set
        {
            if (!SetProperty(ref _currentTime, ClampTime(value))) return;
            OnTimelinePositionChanged();
        }
    }

    public TimeSpan Duration
    {
        get => _duration;
        private set
        {
            if (!SetProperty(ref _duration, value < TimeSpan.Zero ? TimeSpan.Zero : value)) return;
            OnTimelineRangeChanged();
        }
    }

    public TimeSpan TrimStart
    {
        get => _trimStart;
        set
        {
            var clamped = ClampTime(value);
            if (TrimEnd > TimeSpan.Zero && clamped > TrimEnd) clamped = TrimEnd;
            if (!SetProperty(ref _trimStart, clamped)) return;
            OnTimelineRangeChanged();
        }
    }

    public TimeSpan TrimEnd
    {
        get => _trimEnd;
        set
        {
            var clamped = ClampTime(value);
            if (clamped < TrimStart) clamped = TrimStart;
            if (!SetProperty(ref _trimEnd, clamped)) return;
            OnTimelineRangeChanged();
        }
    }

    // ---- Editor effects --------------------------------------------------
    // Non-destructive: nothing here touches the clip on disk until Export, Share
    // or Save Trim renders it. The values live in the clip's own sidecar, so
    // reopening a clip brings its effects back with it, and the preview applies
    // them through libvlc (see MainWindow's ApplyEditorEffectPreview).

    public IReadOnlyList<double> ClipSpeedPresets => ClipRenderFilters.SpeedPresets;
    public IReadOnlyList<string> ClipCropModes => ClipRenderFilters.CropModes;

    public double ClipSpeed
    {
        get => _clipSpeed;
        set
        {
            var normalized = ClipRenderFilters.NormalizeSpeed(value);
            if (!SetProperty(ref _clipSpeed, normalized)) return;
            OnEditorEffectsChanged();
        }
    }

    public string ClipCropMode
    {
        get => _clipCropMode;
        set
        {
            var oldCrop = ActiveCropRect ?? new ClipRenderFilters.CropRect(0, 0, SelectedSourceWidth, SelectedSourceHeight);
            var normalized = ClipRenderFilters.NormalizeCropMode(value);
            if (!SetProperty(ref _clipCropMode, normalized)) return;
            if (!_suppressClipEditSave && SelectedSourceWidth > 0 && SelectedSourceHeight > 0)
            {
                var newCrop = ActiveCropRect ?? new ClipRenderFilters.CropRect(0, 0, SelectedSourceWidth, SelectedSourceHeight);
                foreach (var list in new[] { TextEffects, BlurEffects })
                    for (var i = 0; i < list.Count; i++) list[i] = TimedEffectState.Reproject(list[i], oldCrop, newCrop);
                TimedEffectsChanged?.Invoke(this, EventArgs.Empty);
            }
            OnPropertyChanged(nameof(IsClipCropActive));
            OnEditorEffectsChanged();
            // Card thumbnails must show the selected aspect, not the original
            // 16:9 frame. This is debounced/cancelled by the existing thumbnail
            // regeneration path, so quick pill changes only keep the latest one.
            if (!_suppressClipEditSave) RegenerateThumbnailAtTrimStart();
        }
    }

    // The crop window is always centred. The offsets stay in the sidecar and in
    // ComputeCrop's signature - the aspect pills are the only crop control the
    // editor offers, and a saved off-centre value from an older build would be
    // a crop nothing in the UI can move back.
    public const double ClipCropOffsetX = 0.5;
    public const double ClipCropOffsetY = 0.5;

    public bool IsClipCropActive => !string.Equals(ClipCropMode, ClipRenderFilters.NoCrop, StringComparison.Ordinal);
    public bool IsClipSpeedActive => ClipRenderFilters.IsSpeedActive(ClipSpeed);
    public bool HasClipEffects => IsClipCropActive || IsClipSpeedActive || TextEffects.Count > 0 || BlurEffects.Count > 0;

    public string ClipSpeedLabel => $"{ClipSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}x";

    // What the crop actually produces, so the sidebar can say "1080 x 1920"
    // rather than making the user work it out from the aspect and the source.
    public ClipRenderFilters.CropRect? ActiveCropRect =>
        ClipRenderFilters.ComputeCrop(ClipCropMode, ClipCropOffsetX, ClipCropOffsetY, SelectedSourceWidth, SelectedSourceHeight);

    public string ClipCropSizeLabel
    {
        get
        {
            // Dimensions arrive with the probe, which can land after the clip is
            // already on screen; say nothing rather than "0 x 0".
            if (SelectedSourceWidth <= 0 || SelectedSourceHeight <= 0) return "Reading clip...";
            if (!IsClipCropActive) return $"{SelectedSourceWidth} x {SelectedSourceHeight} (source)";
            var rect = ActiveCropRect;
            return rect is { } crop ? $"{crop.Width} x {crop.Height}" : "Source is already this shape";
        }
    }

    public string ClipEffectsSummary
    {
        get
        {
            if (!HasClipEffects) return "No effects applied";
            var parts = new List<string>();
            if (IsClipCropActive) parts.Add(ClipCropMode);
            if (IsClipSpeedActive) parts.Add(ClipSpeedLabel);
            if (TextEffects.Count > 0) parts.Add($"{TextEffects.Count} text");
            if (BlurEffects.Count > 0) parts.Add($"{BlurEffects.Count} blur");
            return string.Join("  ·  ", parts);
        }
    }

    public void ResetClipEffects()
    {
        TextEffects.Clear();
        BlurEffects.Clear();
        NotifyTimedEffectsChanged();
        ClipSpeed = 1.0;
        ClipCropMode = ClipRenderFilters.NoCrop;
    }

    // One notification point for everything downstream of an effect: the export
    // length changes with speed, the output dimensions change with crop, and both
    // belong in the clip's sidecar so reopening restores them.
    private void OnEditorEffectsChanged()
    {
        OnPropertyChanged(nameof(HasClipEffects));
        OnPropertyChanged(nameof(IsClipSpeedActive));
        OnPropertyChanged(nameof(ClipSpeedLabel));
        OnPropertyChanged(nameof(ClipCropSizeLabel));
        OnPropertyChanged(nameof(ClipEffectsSummary));
        OnPropertyChanged(nameof(ActiveCropRect));
        OnPropertyChanged(nameof(ExportDuration));
        OnPropertyChanged(nameof(ExportLengthLabel));
        if (_suppressClipEditSave) return;
        SaveSelectedClipEditState();
    }

    public string ExportLengthLabel => FormatTime(ExportDuration);

    // A video filter has to be skipped outright on an audio-only clip: the
    // multi-track path labels it as [0:v:0], and a filter_complex label for a
    // stream that does not exist fails the whole encode (unlike "-map 0:v:0?",
    // there is no optional form of a filter input).
    private string? BuildRenderVideoFilter(string? tail = null, string inputLabel = "[in]", string? outputLabel = null,
        IReadOnlyList<ClipRenderFilters.OverlayComposite>? overlays = null)
    {
        var effects = SelectedSourceWidth > 0 && SelectedSourceHeight > 0
            ? ClipRenderFilters.BuildVideoFilter(ActiveCropRect, ClipSpeed, tail)
            : tail;

        if (overlays is not { Count: > 0 }) return effects;

        // Overlays join the graph last, so they are drawn at the size the file
        // is actually written at - ahead of Share's downscale they would be
        // scaled down with the picture.
        return ClipRenderFilters.ComposeWithOverlays(effects, overlays, inputLabel, outputLabel);
    }

    /// <summary>
    /// Assigns each prepared layer its FFmpeg input index and appends the -i for
    /// it. Order is the contract: the labels in the filter graph have to match
    /// the order the inputs were appended, which is the one thing a hardcoded
    /// [1:v:0] used to get for free. Camera first, then the keyboard, then the
    /// Spotify card on top - the card is chrome and should never be occluded.
    /// </summary>
    private static List<ClipRenderFilters.OverlayComposite> AppendOverlayInputs(List<string> args, ClipOverlayRender? overlays)
    {
        var composites = new List<ClipRenderFilters.OverlayComposite>();
        if (overlays is null) return composites;
        var index = 1;
        foreach (var layer in new[] { overlays.Camera, overlays.Keyboard })
        {
            if (layer is null) continue;
            args.Add("-i"); args.Add(layer.Path);
            composites.Add(new(layer.Bounds, layer.Enable, layer.StraightAlpha, $"[{index++}:v:0]"));
        }
        if (overlays.Spotify is { } card)
        {
            args.Add("-i"); args.Add(card.Path);
            composites.Add(new(card.Bounds, null, true, $"[{index++}:v:0]"));
        }
        if (overlays.Effects is { } effects)
        {
            foreach (var blur in effects.Blur)
            {
                // A shaped blur's input is its mask: one still frame, which
                // alphamerge repeats for the rest of the clip.
                var mask = "";
                if (blur.Mask is { } maskPath) { args.Add("-i"); args.Add(maskPath); mask = $"[{index++}:v:0]"; }
                composites.Add(new(blur.Bounds, blur.Enable, false, mask, blur.Sigma, FrameWidth: effects.FrameWidth, FrameHeight: effects.FrameHeight));
            }
            foreach (var text in effects.Text)
            {
                args.AddRange(new[] { "-loop", "1", "-i", text.Path });
                composites.Add(new(text.Bounds, text.Enable, true, $"[{index++}:v:0]", StillImage: true));
            }
        }
        return composites;
    }

    /// <summary>
    /// Draws the open clip's card to a PNG for the render to composite, or null
    /// when there is nothing to draw. Rendered per render rather than cached:
    /// the placement, the clip and the frame height can all have changed since
    /// the last one.
    /// </summary>
    internal SpotifyRenderSpec SelectedSpotifySpec(int width = 0, int height = 0, RenderRange? range = null) => new(
        SpotifyTimelineSidecar.Load(Settings.LibraryFolder, SelectedVideoPath),
        string.IsNullOrWhiteSpace(_selectedSpotifyTrack) ? null : new SpotifyCard(_selectedSpotifyTrack, _selectedSpotifyArtist,
            _selectedSpotifyAlbum, _selectedSpotifyDurationMs is { } d ? TimeSpan.FromMilliseconds(d) : null, null, _selectedSpotifyArtPath),
        width > 0 ? width : ActiveCropRect?.Width ?? SelectedSourceWidth,
        height > 0 ? height : ActiveCropRect?.Height ?? SelectedSourceHeight,
        (range ?? TrimRange).Start.TotalSeconds, RenderDuration(range ?? TrimRange).TotalSeconds, ClipSpeed, Settings.SpotifyOverlayPosition, SpotifyOverlayCardRenderer.ResolveFont(),
        Settings.SpotifyOverlayDynamicBackground, SpotifyOverlayTransform);

    internal SpotifyRenderSpec? CaptureSpotifyRenderSpec(RenderRange? range = null)
    {
        if (!Settings.SpotifyOverlayEnabled || !SpotifyOverlayLayerVisible || !HasEditableSpotifyOverlay) return null;
        var spec = SelectedSpotifySpec(range: range);
        return spec.Timeline is null && spec.LegacyCard is null ? null : spec;
    }

    public async Task<SpotifyOverlayAnimation?> PrepareSpotifyAnimationAsync(CancellationToken token)
    {
        var spec = CaptureSpotifyRenderSpec();
        return spec is null ? null : await SpotifyOverlayAnimation.PrepareAsync(spec, token);
    }

    /// <summary>What the captured overlays would burn as, or null when neither
    /// is showing. Reads the corrected manifest, never the sidecar directly.</summary>
    internal ClipOverlayBurnSpec? CaptureOverlayBurnSpec(RenderRange? range = null)
    {
        var camera = HasCameraOverlayLayer && CameraOverlayLayerVisible ? _selectedOverlayManifest.Camera : null;
        var peripherals = HasPeripheralOverlayLayer && PeripheralOverlayLayerVisible ? _selectedOverlayManifest.Peripherals : null;
        if (camera is null && peripherals is null) return null;
        var span = range ?? TrimRange;
        return new(Settings.LibraryFolder, camera, CameraOverlayTransform, peripherals, PeripheralOverlayTransform,
            peripherals is null ? null : ClipInputIndex.Load(Settings.LibraryFolder, peripherals),
            span.Start.TotalSeconds, span.End.TotalSeconds, ClipSpeed);
    }

    /// <summary>
    /// Prepares every overlay that should be baked into an export of this clip.
    /// Sizes are the OUTPUT frame's, because overlays join the filter graph
    /// after the crop and after Share's downscale.
    /// </summary>
    public async Task<ClipOverlayRender?> PrepareOverlayRenderAsync(int width, int height, CancellationToken token, RenderRange? range = null)
    {
        var texts = TextEffects.ToArray();
        var blurs = BlurEffects.ToArray();
        var span = range ?? TrimRange;
        var start = span.Start.TotalSeconds;
        var end = span.End.TotalSeconds;
        var speed = ClipSpeed;
        var spec = CaptureOverlayBurnSpec(span);
        var spotifySpec = CaptureSpotifyRenderSpec(span);
        var effects = await TimedEffectRender.PrepareAsync(texts, blurs, start, end, speed, width, height, token);
        SpotifyOverlayAnimation? spotify = null;
        try
        {
        spotify = spotifySpec is null ? null : await SpotifyOverlayAnimation.PrepareAsync(spotifySpec, token).ConfigureAwait(false);
        var captured = spec is null
            ? (Camera: null, Keyboard: (ClipOverlayBurnLayer?)null)
            : await ClipOverlayBurn.PrepareAsync(spec, width, height, token).ConfigureAwait(false);
        var render = new ClipOverlayRender { Spotify = spotify, Camera = captured.Camera, Keyboard = captured.Keyboard, Effects = effects };
        return render.IsEmpty ? null : render;
        }
        catch { effects.Dispose(); spotify?.Dispose(); throw; }
    }

    /// <summary>The output frame an Export writes, which is the cropped source.</summary>
    public (int Width, int Height) ExportFrameSize() =>
        (Math.Max(1, ActiveCropRect?.Width ?? SelectedSourceWidth), Math.Max(1, ActiveCropRect?.Height ?? SelectedSourceHeight));

    internal SpotifyNowPlaying SpotifyDialogNowPlaying => _spotify.Snapshot;

    internal SpotifyRenderSpec SpotifyDialogSpec(SpotifyNowPlaying? snapshot = null, string? artworkPath = null)
    {
        var now = snapshot ?? _spotify.Snapshot;
        var liveArt = artworkPath ?? (string.Equals(now.Track, _selectedSpotifyTrack, StringComparison.Ordinal)
            && string.Equals(now.Artist, _selectedSpotifyArtist, StringComparison.Ordinal)
            && string.Equals(now.Album, _selectedSpotifyAlbum, StringComparison.Ordinal)
            ? _selectedSpotifyArtPath : null);
        var card = !string.IsNullOrWhiteSpace(now.Track)
            ? new SpotifyCard(now.Track, now.Artist, now.Album, now.Duration, now.ProgressNow, liveArt)
            : string.IsNullOrWhiteSpace(_selectedSpotifyTrack)
                ? new SpotifyCard("Your Spotify track", "Artist", "Album", TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(42), null)
                : new SpotifyCard(_selectedSpotifyTrack, _selectedSpotifyArtist, _selectedSpotifyAlbum,
                    _selectedSpotifyDurationMs is { } d ? TimeSpan.FromMilliseconds(d) : null, null, _selectedSpotifyArtPath);
        return new(null, card, 518, 291, 0, 1, 1, Settings.SpotifyOverlayPosition, SpotifyOverlayCardRenderer.ResolveFont(),
            Settings.SpotifyOverlayDynamicBackground);
    }

    internal SpotifyRenderSpec? SpotifyPreviewSpec()
    {
        if (!Settings.SpotifyOverlayEnabled || !SpotifyOverlayLayerVisible || !HasEditableSpotifyOverlay || !IsEditorVisible) return null;
        return SelectedSpotifySpec() with { Start = 0, Speed = 1 };
    }

    private string? _selectedSpotifyTrack;
    private string? _selectedSpotifyArtist;
    private string? _selectedSpotifyAlbum;
    private int? _selectedSpotifyDurationMs;
    private int? _selectedSpotifyProgressMs;
    private string? _selectedSpotifyArtPath;
    private bool _selectedSpotifyOverlayBurned;
    private ClipOverlayManifest _selectedOverlayManifest = ClipOverlayManifest.Empty;
    private bool _selectedOverlayManifestRecorded;
    private bool _cameraOverlayLayerVisible = true;
    private bool _peripheralOverlayLayerVisible = true;
    private VideoOverlayTransform? _cameraOverlayTransform;
    private VideoOverlayTransform? _peripheralOverlayTransform;
    private bool _selectedHasSpotifyTimeline;
    private bool _spotifyOverlayLayerVisible = true;
    private bool _isSpotifyOverlaySelected;
    private bool _isCameraOverlaySelected, _isPeripheralOverlaySelected;
    private SpotifyOverlayTransform? _spotifyOverlayTransform;

    public bool HasSpotifyOverlayLayer => HasSpotifyAudioTrack(TimelineTracks) &&
        (_selectedSpotifyOverlayBurned || SelectedHasSpotifyTrack || _selectedHasSpotifyTimeline);
    public bool HasEditableSpotifyOverlay => HasSpotifyOverlayLayer && !_selectedSpotifyOverlayBurned && SelectedSourceWidth > 0;
    // Distinct from "not editable": a clip recorded while Spotify was idle has
    // no overlay at all, and must not be told its overlay is baked in.
    public bool IsSpotifyOverlayFlattened => HasSpotifyOverlayLayer && !HasEditableSpotifyOverlay;
    public SpotifyOverlayTransform? SpotifyOverlayTransform => _spotifyOverlayTransform;

    public bool SpotifyOverlayLayerVisible
    {
        get => _spotifyOverlayLayerVisible;
        set
        {
            if (!HasEditableSpotifyOverlay || !SetProperty(ref _spotifyOverlayLayerVisible, value)) return;
            RefreshSpotifyOverlayLayerState();
            if (!_suppressClipEditSave) SaveSelectedClipEditState();
            RaiseSpotifyOverlayPreviewChanged();
        }
    }

    public bool IsSpotifyOverlaySelected
    {
        get => _isSpotifyOverlaySelected;
        set
        {
            if (!SetProperty(ref _isSpotifyOverlaySelected, value && HasSpotifyOverlayLayer)) return;
            RefreshSpotifyOverlayLaneState();
        }
    }

    public double SpotifyOverlayRotationDegrees
    {
        get => SpotifyOverlayTransform?.RotationDegrees ?? 0;
        set
        {
            if (!HasEditableSpotifyOverlay || !double.IsFinite(value)) return;
            var width = Math.Max(1, ActiveCropRect?.Width ?? SelectedSourceWidth);
            var height = Math.Max(1, ActiveCropRect?.Height ?? SelectedSourceHeight);
            var current = SpotifyOverlayTransform ?? SpotifyOverlayLayout.Normalize(width, height,
                new SpotifyOverlayTransform(0, 0, SpotifyOverlayCardRenderer.Scale(width, height) * SpotifyOverlayCardRenderer.SourceWidth / width));
            var snapped = Math.Round(value / 15.0) * 15.0;
            if (Math.Abs(value - snapped) <= 3) value = snapped;
            SetSpotifyOverlayTransform(current with { RotationDegrees = value });
        }
    }

    public void SetSpotifyOverlayTransform(SpotifyOverlayTransform transform, bool persist = true)
    {
        if (!HasEditableSpotifyOverlay) return;
        var width = Math.Max(1, ActiveCropRect?.Width ?? SelectedSourceWidth);
        var height = Math.Max(1, ActiveCropRect?.Height ?? SelectedSourceHeight);
        var normalized = SpotifyOverlayLayout.Normalize(width, height, transform);
        if (!SetProperty(ref _spotifyOverlayTransform, normalized, nameof(SpotifyOverlayTransform))) return;
        OnPropertyChanged(nameof(SpotifyOverlayRotationDegrees));
        if (persist) CommitSpotifyOverlayTransform();
    }

    public void CommitSpotifyOverlayTransform()
    {
        if (!HasEditableSpotifyOverlay) return;
        Settings.SpotifyOverlayDefaultTransform = SpotifyOverlayTransform;
        SaveSettings();
        if (!_suppressClipEditSave) SaveSelectedClipEditState();
        RaiseSpotifyOverlayPreviewChanged();
    }

    public void ResetSpotifyOverlayTransform()
    {
        if (!HasEditableSpotifyOverlay) return;
        _spotifyOverlayTransform = null;
        Settings.SpotifyOverlayDefaultTransform = null;
        SaveSettings();
        RefreshSpotifyOverlayLayerState();
        CommitSpotifyOverlayTransform();
    }

    private void RefreshSpotifyOverlayLayerState()
    {
        OnPropertyChanged(nameof(HasSpotifyOverlayLayer));
        OnPropertyChanged(nameof(HasEditableSpotifyOverlay));
        OnPropertyChanged(nameof(IsSpotifyOverlayFlattened));
        OnPropertyChanged(nameof(SpotifyOverlayLayerVisible));
        OnPropertyChanged(nameof(SpotifyOverlayTransform));
        OnPropertyChanged(nameof(SpotifyOverlayRotationDegrees));
        OnPropertyChanged(nameof(IsSpotifyOverlaySelected));
        RefreshSpotifyOverlayLaneState();
    }

    private void RefreshSelectedSpotifyOverlayLane()
    {
        var lane = TimelineTracks.FirstOrDefault(track => track.IsOverlay);
        var hasLayer = HasSpotifyOverlayLayer && SelectedSourceWidth > 0;
        if (lane is not null && (!hasLayer || lane.CanEditOverlay != HasEditableSpotifyOverlay))
        {
            TimelineTracks.Remove(lane);
            lane = null;
        }
        if (hasLayer && lane is null)
        {
            TimelineTracks.Insert(0, new TrackLaneViewModel(-1,
                _selectedSpotifyOverlayBurned ? "Spotify overlay (flattened)" : "Spotify overlay",
                "overlay", "#38836B", false) { CanEditOverlay = HasEditableSpotifyOverlay });
        }
        if (!hasLayer) _isSpotifyOverlaySelected = false;
        OnPropertyChanged(nameof(TimelineTrackCount));
        OnPropertyChanged(nameof(EditorTimelineHeight));
    }

    private void RefreshSpotifyOverlayLaneState()
    {
        foreach (var lane in TimelineTracks.Where(track => track.IsOverlay))
        {
            lane.IsOverlaySelected = IsSpotifyOverlaySelected;
            lane.IsOverlayVisible = _selectedSpotifyOverlayBurned || SpotifyOverlayLayerVisible;
        }
    }

    /// <summary>The track the open clip was captured over, for the editor to say so.</summary>
    public string SelectedSpotifyLabel => string.IsNullOrWhiteSpace(_selectedSpotifyTrack)
        ? string.Empty
        : string.IsNullOrWhiteSpace(_selectedSpotifyArtist)
            ? _selectedSpotifyTrack!
            : $"{_selectedSpotifyTrack} - {_selectedSpotifyArtist}";

    public bool SelectedHasSpotifyTrack => !string.IsNullOrWhiteSpace(_selectedSpotifyTrack);

    // Camera/input remain visual layers, not timeline lanes. Spotify is sole
    // overlay timeline lane because it carries its own metadata timeline.
    public bool HasCameraOverlayLayer => ClipOverlayManifest.IsUsable(Settings.LibraryFolder, _selectedOverlayManifest.Camera);
    public bool HasPeripheralOverlayLayer => ClipOverlayManifest.IsUsable(Settings.LibraryFolder, _selectedOverlayManifest.Peripherals);
    // Only one overlay is ever selected: the handles and the drag both belong
    // to whichever layer the pointer last landed on.
    public bool IsCameraOverlaySelected
    {
        get => _isCameraOverlaySelected;
        set
        {
            if (!SetProperty(ref _isCameraOverlaySelected, value && HasCameraOverlayLayer)) return;
            if (_isCameraOverlaySelected) { IsPeripheralOverlaySelected = false; IsSpotifyOverlaySelected = false; }
        }
    }

    public bool IsPeripheralOverlaySelected
    {
        get => _isPeripheralOverlaySelected;
        set
        {
            if (!SetProperty(ref _isPeripheralOverlaySelected, value && HasPeripheralOverlayLayer)) return;
            if (_isPeripheralOverlaySelected) { IsCameraOverlaySelected = false; IsSpotifyOverlaySelected = false; }
        }
    }

    public string CameraOverlayStatus => OverlayStatus(_selectedOverlayManifest.Camera, "Camera");
    public string PeripheralOverlayStatus => OverlayStatus(_selectedOverlayManifest.Peripherals, "Keyboard and mouse");
    public bool CameraOverlayLayerVisible { get => _cameraOverlayLayerVisible; set { if (SetProperty(ref _cameraOverlayLayerVisible, value)) { if (!_suppressClipEditSave) SaveSelectedClipEditState(); RaiseSpotifyOverlayPreviewChanged(); } } }
    public bool PeripheralOverlayLayerVisible { get => _peripheralOverlayLayerVisible; set { if (SetProperty(ref _peripheralOverlayLayerVisible, value)) { if (!_suppressClipEditSave) SaveSelectedClipEditState(); RaiseSpotifyOverlayPreviewChanged(); } } }
    public VideoOverlayTransform? CameraOverlayTransform => _cameraOverlayTransform;
    public VideoOverlayTransform? PeripheralOverlayTransform => _peripheralOverlayTransform;
    public ClipOverlayLayer? SelectedOverlayManifestCamera() => _selectedOverlayManifest.Camera;
    public ClipOverlayLayer? SelectedOverlayManifestPeripherals() => _selectedOverlayManifest.Peripherals;
    public void SetCameraOverlayTransform(VideoOverlayTransform transform, bool persist = true) => SetCapturedOverlayTransform("Camera", transform, persist);
    public void SetPeripheralOverlayTransform(VideoOverlayTransform transform, bool persist = true) => SetCapturedOverlayTransform("Peripherals", transform, persist);
    public void ResetCameraOverlayTransform() => ResetCapturedOverlayTransform("Camera");
    public void ResetPeripheralOverlayTransform() => ResetCapturedOverlayTransform("Peripherals");
    private readonly HashSet<string> _pendingGameOverlayLayers = [];
    private void SetCapturedOverlayTransform(string name, VideoOverlayTransform transform, bool persist)
    {
        var layer = name == "Camera" ? _selectedOverlayManifest.Camera : _selectedOverlayManifest.Peripherals;
        if (!ClipOverlayManifest.IsUsable(Settings.LibraryFolder, layer)) return;
        var aspect = name == "Camera" ? VideoOverlayLayout.CameraAspectRatio : ClipOverlayManifest.AspectOf(layer);
        var frameWidth = Math.Max(1, ActiveCropRect?.Width ?? SelectedSourceWidth);
        var frameHeight = Math.Max(1, ActiveCropRect?.Height ?? SelectedSourceHeight);
        var normalized = VideoOverlayLayout.Normalize(transform, aspect / ((double)frameWidth / frameHeight));
        if (name == "Camera") _cameraOverlayTransform = normalized; else _peripheralOverlayTransform = normalized;
        RefreshCapturedOverlayLayerState();
        if (_suppressClipEditSave) return;
        _pendingGameOverlayLayers.Add(name);
        if (persist) CommitCapturedOverlayTransform();
    }
    private void ResetCapturedOverlayTransform(string name) { var layer = name == "Camera" ? _selectedOverlayManifest.Camera : _selectedOverlayManifest.Peripherals; if (name == "Camera") _cameraOverlayTransform = layer?.InitialTransform; else _peripheralOverlayTransform = layer?.InitialTransform; RefreshCapturedOverlayLayerState(); if (!_suppressClipEditSave) SaveSelectedClipEditState(); }

    private string OverlayStatus(ClipOverlayLayer? layer, string name)
    {
        if (layer is null) return _selectedOverlayManifestRecorded
            ? $"{name} was not selected for this clip."
            : "No overlay capture data in this clip.";
        if (layer.Flattened) return $"{name} is burned into this video. Its layout is fixed.";
        if (!layer.Available) return string.IsNullOrWhiteSpace(layer.Error) ? $"{name} was unavailable while this clip recorded." : layer.Error;
        return ClipOverlayManifest.IsUsable(Settings.LibraryFolder, layer) ? $"{name} captured with this clip." : $"{name} capture asset is missing.";
    }

    private void RefreshCapturedOverlayLayerState()
    {
        OnPropertyChanged(nameof(HasCameraOverlayLayer)); OnPropertyChanged(nameof(HasPeripheralOverlayLayer));
        OnPropertyChanged(nameof(CameraOverlayStatus)); OnPropertyChanged(nameof(PeripheralOverlayStatus));
        OnPropertyChanged(nameof(CameraOverlayLayerVisible)); OnPropertyChanged(nameof(PeripheralOverlayLayerVisible));
        OnPropertyChanged(nameof(CameraOverlayTransform)); OnPropertyChanged(nameof(PeripheralOverlayTransform));
        // A layer that stopped being usable cannot stay selected, or its handles
        // outlive the thing they were drawn around.
        if (!HasCameraOverlayLayer) IsCameraOverlaySelected = false;
        if (!HasPeripheralOverlayLayer) IsPeripheralOverlaySelected = false;
    }

    /// <summary>Saves a captured overlay layout once a drag has finished. Moves
    /// run with persist:false so a drag writes the sidecar once, not per frame.</summary>
    public void CommitCapturedOverlayTransform()
    {
        if (_suppressClipEditSave) { _pendingGameOverlayLayers.Clear(); return; }
        SaveSelectedClipEditState();
        var info = string.IsNullOrWhiteSpace(SelectedVideoPath) ? null : ClipInfoSidecar.Load(Settings.LibraryFolder, SelectedVideoPath);
        string? key = null;
        if (!string.Equals(info?.CaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase))
            foreach (var layer in _pendingGameOverlayLayers)
            {
                var transform = layer == "Camera" ? _cameraOverlayTransform : _peripheralOverlayTransform;
                if (transform is not null) key = CustomGameSettingsResolver.UpdateOverlayPlacement(Settings, info?.GameDisplayName, layer, transform) ?? key;
            }
        _pendingGameOverlayLayers.Clear();
        if (key is not null)
        {
            SaveSettings();
            RebuildCustomGameTabs();
            NotifyCustomGameSettingChanged(key, CustomGameSettingChange.Group);
        }
    }

    /// <summary>Drops selection from every captured overlay layer.</summary>
    public void DeselectCapturedOverlays() { IsCameraOverlaySelected = false; IsPeripheralOverlaySelected = false; }

    /// <summary>
    /// Raised when the editor's copy of the overlay needs redrawing - a
    /// different clip, or a change made in the placement dialog while one is
    /// open behind it.
    /// </summary>
    public event EventHandler? SpotifyOverlayPreviewChanged;

    public void RaiseSpotifyOverlayPreviewChanged() => SpotifyOverlayPreviewChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Draws the open clip's track over a player, or clears it.</summary>
    /// <summary>
    /// What the placement preview draws. The open clip's own track first, then
    /// whatever is playing right now, and a stand-in only when there is neither
    /// - a preview of an empty string tells the user nothing about placement.
    /// </summary>
    public string SpotifyOverlayPreviewText
    {
        get
        {
            if (SelectedHasSpotifyTrack)
            {
                var length = _selectedSpotifyDurationMs is { } milliseconds
                    ? $"  {ClipDurationFormatter.Format(TimeSpan.FromMilliseconds(milliseconds))}"
                    : string.Empty;
                return SelectedSpotifyLabel + length;
            }

            if (_spotifySnapshot.IsConnected && !string.IsNullOrWhiteSpace(_spotifySnapshot.Track))
            {
                var length = _spotifySnapshot.Duration is { } duration
                    ? $"  {ClipDurationFormatter.Format(duration)}"
                    : string.Empty;
                return _spotifySnapshot.Label + length;
            }

            return "Song name - Artist  3:48";
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (!SetProperty(ref _isPlaying, value)) return;
            OnPropertyChanged(nameof(PlayPauseIcon));
        }
    }

    public bool IsExporting
    {
        get => _isExporting;
        set
        {
            if (!SetProperty(ref _isExporting, value)) return;
            OnPropertyChanged(nameof(ExportButtonText));
        }
    }

    public string PlayPauseIcon => IsPlaying ? "II" : ">";
    public string CurrentTimeLabel => FormatTime(CurrentTime);
    public string DurationLabel => FormatTime(Duration);
    public string TimelineStatusLabel => $"{CurrentTimeLabel} / {DurationLabel}";
    public string TrimRangeLabel => $"{FormatTime(TrimStart)} – {FormatTime(TrimEnd > TrimStart ? TrimEnd : Duration)}";
    public string TrimStartPercent => Percent(TrimStart);
    public string TrimEndPercent => Percent(TrimEnd);
    public string PlayheadPercent => Percent(CurrentTime);
    public double TrimStartPercentValue => PercentValue(TrimStart);
    public double TrimEndPercentValue => PercentValue(TrimEnd);
    public double PlayheadPercentValue => PercentValue(CurrentTime);

    // What Save Trim is about to cost, for the confirmation dialog.
    //
    // Save Trim re-encodes (BuildTrimArguments -> BuildExportCodecArguments is
    // CRF/CQ, quality-targeted with no bitrate ceiling), so the output size is
    // genuinely not knowable in advance. Scaling the source by how much of it
    // survives is the closest honest answer, which is why every figure built
    // from these is prefixed "~".
    //
    // The ratio is over the SOURCE span, not ExportDuration: clip speed changes
    // how long the result plays for, not how much source content gets encoded.
    public bool HasTrimSizeEstimate => SelectedSizeBytes > 0 && Duration > TimeSpan.Zero;

    public long TrimEstimatedBytes
    {
        get
        {
            if (!HasTrimSizeEstimate) return 0;
            var end = TrimEnd > TrimStart ? TrimEnd : Duration;
            var kept = Math.Clamp((end - TrimStart).TotalSeconds / Duration.TotalSeconds, 0, 1);
            return (long)Math.Round(SelectedSizeBytes * kept);
        }
    }

    public long TrimSavedBytes => Math.Max(0, SelectedSizeBytes - TrimEstimatedBytes);
    public string ExportButtonText => IsExporting ? "Exporting..." : "Export";

    // Cached state is authoritative for first paint. Read, normalize and build
    // every model away from the dispatcher, then make one observable commit.
    // Disk reconciliation follows and must never hold startup hostage.
    private async Task StartInitialLibraryLoadAsync()
    {
        try
        {
            var root = Settings.LibraryFolder;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // SQLite read, filesystem normalization and model construction all
            // stay off the UI thread. Cached constructors do not decode images.
            // One background hop for read and construction. This starts on the
            // UI thread while the window is still being built, so each await
            // used to queue behind that work before the next step could begin:
            // a 200 ms read logged as 2-3 s on a busy laptop, and construction
            // only started once the dispatcher came free.
            var (cached, models, readMs, builtMs) = await Task.Run(() =>
            {
                var states = _libraryCache.Load(root)
                    .OrderByDescending(state => state.Media.CreatedAt)
                    .ThenBy(state => state.Media.Path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var read = clock.ElapsedMilliseconds;
                var built = states.Length == 0
                    ? Array.Empty<ClipCardViewModel>()
                    : NormalizeCachedStates(states).Select(state => new ClipCardViewModel(state, root)).ToArray();
                return (states, built, read, clock.ElapsedMilliseconds);
            });
            AppLog.Info($"Library cache: read {cached.Length} entries in {readMs}ms.");
            if (!string.Equals(root, Settings.LibraryFolder, StringComparison.OrdinalIgnoreCase))
            {
                // Library folder changed again while this load was in flight.
                return;
            }
            if (cached.Length == 0)
            {
                _ = ReconcileLibraryAfterCacheAsync(root);
                return;
            }

            AppLog.Info($"Library cache: constructed {models.Length} models in {builtMs}ms; dispatcher reached at {clock.ElapsedMilliseconds}ms.");

            // One dispatcher transaction: no staged cards, placeholder extent,
            // per-batch filtering, or intentional frame delays. Run it at
            // Background priority so the splash gets its first render frame
            // before this deliberately bounded observable commit.
            var (queuedMs, addMs, filterMs, chromeMs, workMs) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var queued = clock.ElapsedMilliseconds;
                var work = System.Diagnostics.Stopwatch.StartNew();
                _restoredClipPaths.Clear();
                foreach (var clip in models)
                {
                    if (!_restoredClipPaths.Add(clip.Path)) continue;
                    AttachClip(clip);
                    AllClips.Add(clip);
                }
                var added = work.ElapsedMilliseconds;
                ApplyLibraryFilters();
                var filtered = work.ElapsedMilliseconds;
                // Also rebuilds both filter option lists from the cards.
                NotifyLibraryChrome(projectionCurrent: true);
                var chrome = work.ElapsedMilliseconds;
                IsInitialLibraryLoadComplete = true;
                return (queued, added, filtered - added, chrome - filtered, work.ElapsedMilliseconds);
            }, DispatcherPriority.Background);
            AppLog.Info($"Library cache: committed {AllClips.Count} models in one UI transaction at {clock.ElapsedMilliseconds}ms " +
                $"(queued until {queuedMs}ms; UI work {workMs}ms: add {addMs}, filters {filterMs}, chrome {chromeMs}).");
            _ = ReconcileLibraryAfterCacheAsync(root);
        }
        finally
        {
            // Cache misses reveal on timeout; an empty/failed cache has no
            // first card to render, so its readiness is the completed commit.
            if (!IsInitialLibraryLoadComplete) IsInitialLibraryLoadComplete = true;
        }
    }

    /// <summary>
    /// Clears what a crashed or killed mux leaves in the VODs tree: its staging
    /// folder, and the "<c>.mp4.muxing.mp4</c>" siblings older builds wrote
    /// straight into the library (those surfaced as a second card, which is the
    /// bug this staging folder exists to fix). A finished mux always renames its
    /// output away, so any survivor is garbage.
    /// </summary>
    private static void RemoveAbandonedSessionMuxArtifacts(string root)
    {
        try
        {
            var vods = LibraryLayout.VodsRoot(root);
            if (!Directory.Exists(vods)) return;
            foreach (var stale in Directory.EnumerateDirectories(vods, ".clypdat-mux-*", SearchOption.AllDirectories))
            {
                // A live mux is writing into one of these right now, and the
                // worker is a separate process - only touch folders that have
                // been untouched long enough to be certainly abandoned.
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(stale) < TimeSpan.FromMinutes(5)) continue;
                try { Directory.Delete(stale, recursive: true); AppLog.Info($"Full session: removed an abandoned mux staging folder ({stale})."); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            foreach (var legacy in Directory.EnumerateFiles(vods, "*.mp4.muxing.mp4", SearchOption.AllDirectories))
            {
                try { File.Delete(legacy); AppLog.Info($"Full session: removed a leftover mux file from an older build ({legacy})."); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Housekeeping must never block the library from loading.
        }
    }

    private async Task ReconcileLibraryAfterCacheAsync(string root)
    {
        try
        {
            AppLog.Info($"Library reconciliation: starting for '{root}'.");
            RemoveAbandonedSessionMuxArtifacts(root);
            await RefreshLibraryAsync();
            await PersistLibraryCacheSnapshotAsync();
            AppLog.Info($"Library reconciliation: complete for '{root}'.");
        }
        catch (Exception error)
        {
            AppLog.Error("Library reconciliation: failed.", error);
        }
    }

    // Whether the hand-off below has already happened, so MainWindow's
    // per-layout-pass probe can stop re-measuring once there is nothing left
    // to hand off.
    internal bool IsLibraryFirstViewportRendered => _libraryReadyForReveal.Task.IsCompleted;

    internal void NotifyLibraryFirstViewportRendered(int realizedRows)
    {
        if (_libraryReadyForReveal.TrySetResult())
        {
            AppLog.Info($"Library first viewport: realized={realizedRows}, total={AllClips.Count}.");
        }
    }

    private async Task RestoreRemainingCachedClipsAsync(IReadOnlyList<CachedClipState> states, string root, CancellationToken cancellationToken)
    {
        const int batchSize = 8;
        var cardArrivalDelay = TimeSpan.FromMilliseconds(32);
        try
        {
            for (var offset = 0; offset < states.Count; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rows = states.Skip(offset).Take(batchSize).ToArray();
                var batch = await Task.Run(() => NormalizeCachedStates(rows), cancellationToken);

                // An ItemsControl with a WrapPanel creates every card's visual
                // tree, including cards outside the viewport. Adding a whole
                // batch in one dispatcher turn starves native window moves and
                // resizes. Drip cards in at roughly one per frame instead.
                foreach (var state in batch)
                {
                    // Per card, not per batch. Realizing a card's visual tree is UI-thread
                    // work, and a clip opened mid-restore is waiting on that same thread -
                    // parking per batch would still let eight of these through first.
                    await EditorForegroundWork.ParkWhileActiveAsync(cancellationToken);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (cancellationToken.IsCancellationRequested || !string.Equals(root, Settings.LibraryFolder, StringComparison.OrdinalIgnoreCase)) return;
                        AddCachedClip(state);
                    }, DispatcherPriority.Background);
                    await Task.Delay(cardArrivalDelay, cancellationToken);
                }

                // These three are each O(every clip) and also run on the UI thread.
                await EditorForegroundWork.ParkWhileActiveAsync(cancellationToken);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || !string.Equals(root, Settings.LibraryFolder, StringComparison.OrdinalIgnoreCase)) return;
                    ApplyLibraryFilters();
                }, DispatcherPriority.Background);
            }

            if (!cancellationToken.IsCancellationRequested && string.Equals(root, Settings.LibraryFolder, StringComparison.OrdinalIgnoreCase))
            {
                NotifyLibraryChrome();
                AppLog.Info($"Library cache: restore complete, {AllClips.Count} cards available before disk reconciliation.");
                await RefreshLibraryAsync();
                await PersistLibraryCacheSnapshotAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Another library root superseded this cached snapshot.
        }
        finally
        {
            if (_cachedLibraryRestoreCts?.Token == cancellationToken)
            {
                _cachedLibraryRestoreCts.Dispose();
                _cachedLibraryRestoreCts = null;
                _isRestoringCachedLibrary = false;
                _startupLibraryStates = Array.Empty<CachedClipState>();
                _startupLibraryDateMarkers = Array.Empty<LibraryStartupDateMarker>();
                _startupVisibleClipCount = 0;
                _loadedVisibleLibraryTileCount = 0;
                _loadedStartupClipCount = 0;
                _startupLibraryIndexVersion++;
                OnPropertyChanged(nameof(StartupLibraryIndexVersion));
                OnPropertyChanged(nameof(LibraryLoadingTileCount));
                OnPropertyChanged(nameof(LoadedVisibleLibraryTileCount));
                OnPropertyChanged(nameof(ShowLibraryLoadingTiles));
                LibraryReservedContentHeight = 0;
                _restoredClipPaths.Clear();
                OnPropertyChanged(nameof(IsRestoringLibraryCache));
                OnPropertyChanged(nameof(LibraryTitle));
                RecomputeGameFilterBadges();
            }
        }
    }

    // The disk-touching half of a cached-row restore, hoisted out so it can run
    // off the dispatcher (see its callers). Nothing here reads view-model state.
    private static CachedClipState[] NormalizeCachedStates(IReadOnlyList<CachedClipState> states)
    {
        var normalized = new CachedClipState[states.Count];
        for (var index = 0; index < states.Count; index++)
        {
            var state = states[index];
            normalized[index] = state with
            {
                Media = state.Media with
                {
                    ThumbnailPath = File.Exists(state.Media.ThumbnailPath) ? state.Media.ThumbnailPath : string.Empty,
                    FilmstripPath = File.Exists(state.Media.FilmstripPath) ? state.Media.FilmstripPath : string.Empty,
                    // Old library-cache rows predate HasVideo. Their cached track list
                    // is still enough to identify audio-only files before hydration.
                    HasVideo = state.Media.Tracks.Count == 0 || state.Media.Tracks.Any(track => track.Type == "video")
                }
            };
        }

        return normalized;
    }

    // Takes an already-normalized row (NormalizeCachedStates) - this half only
    // builds the card and must stay cheap: it runs on the dispatcher, once per
    // clip, for the whole cached library.
    private void AddCachedClip(CachedClipState state)
    {
        // Set lookup, not a scan of AllClips per row - that made restoring a
        // cached library quadratic in its own size, all of it on the UI thread,
        // which is precisely the case (a big library, cold) this path exists
        // to make fast.
        if (!_restoredClipPaths.Add(state.Media.Path)) return;
        var clip = new ClipCardViewModel(state, Settings.LibraryFolder);
        AttachClip(clip);
        AllClips.Add(clip);
        // Cached cards intentionally arrive one at a time to keep first paint
        // smooth. Keep the rail's usage figure and quota ring in step with the
        // cards instead of leaving them stale until the restore finishes.
        OnPropertyChanged(nameof(LibrarySizeDisplay));
        NotifyStorageChrome();
        if (_isRestoringCachedLibrary)
        {
            _loadedStartupClipCount++;
            OnPropertyChanged(nameof(LibraryTitle));
        }
        if (clip.IsVisibleInLibrary)
        {
            _loadedVisibleLibraryTileCount++;
            OnPropertyChanged(nameof(LoadedVisibleLibraryTileCount));
        }
    }

    // Called once MainWindow has measured a hidden real card. The reservation
    // uses real card chrome, so it remains correct across display scaling and
    // avoids a scrollbar thumb that shrinks as cached cards trickle in.
    internal void CompleteInitialLibraryLayout(double measuredRowPitch, double surfaceTopInset, double surfaceHeight)
    {
        if (IsInitialLibraryLoadComplete || !HasStartupLibraryIndex) return;
        if (double.IsFinite(measuredRowPitch) && measuredRowPitch > CardImageHeight)
        {
            _startupCardChromeHeight = measuredRowPitch - CardImageHeight;
            OnPropertyChanged(nameof(LibraryLoadingRowPitch));
        }
        if (double.IsFinite(surfaceTopInset) && surfaceTopInset >= 0
            && double.IsFinite(surfaceHeight) && surfaceHeight > CardImageHeight)
        {
            _startupCardSurfaceTopInset = surfaceTopInset;
            _startupCardSurfaceChromeHeight = surfaceHeight - CardImageHeight;
            OnPropertyChanged(nameof(LibraryLoadingTileTopInset));
            OnPropertyChanged(nameof(LibraryLoadingTileHeight));
        }

        UpdateReservedLibraryExtent();
        IsInitialLibraryLoadComplete = true;
    }

    private void RefreshStartupLibraryIndex()
    {
        if (!HasStartupLibraryIndex) return;

        var visible = _startupLibraryStates.Where(IsStartupStateVisible).ToArray();
        var countsByDate = visible
            .GroupBy(state => state.Media.CreatedAt.ToLocalTime().Date)
            .ToDictionary(group => group.Key, group => group.Count());
        var seenDates = new HashSet<DateTime>();
        var markers = new List<LibraryStartupDateMarker>();
        for (var index = 0; index < visible.Length; index++)
        {
            var state = visible[index];
            var localDate = state.Media.CreatedAt.ToLocalTime();
            if (!seenDates.Add(localDate.Date)) continue;
            var format = localDate.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy";
            markers.Add(new LibraryStartupDateMarker(
                localDate.ToString(format).ToUpperInvariant(),
                index,
                countsByDate[localDate.Date]));
        }

        UpdateLoadedVisibleLibraryTileCount();
        if (_startupVisibleClipCount == visible.Length && _startupLibraryDateMarkers.SequenceEqual(markers)) return;
        _startupVisibleClipCount = visible.Length;
        _startupLibraryDateMarkers = markers;
        _startupLibraryIndexVersion++;
        OnPropertyChanged(nameof(StartupLibraryIndexVersion));
        OnPropertyChanged(nameof(LibraryLoadingTileCount));
        UpdateReservedLibraryExtent();
    }

    private void UpdateLoadedVisibleLibraryTileCount()
    {
        var count = AllClips.Count(clip => clip.IsVisibleInLibrary);
        if (_loadedVisibleLibraryTileCount == count) return;
        _loadedVisibleLibraryTileCount = count;
        OnPropertyChanged(nameof(LoadedVisibleLibraryTileCount));
    }

    private void UpdateReservedLibraryExtent()
    {
        if (!HasStartupLibraryIndex || !IsInitialLibraryLoadComplete && AllClips.Count == 0) return;
        var rows = (int)Math.Ceiling(_startupVisibleClipCount / (double)Math.Max(1, CardColumns));
        LibraryReservedContentHeight = rows * StartupLibraryRowPitch;
    }

    private bool IsStartupStateVisible(CachedClipState state)
    {
        var game = CachedStateGameFilterKey(state);
        if (_activeGameFilters.Count > 0 && !_activeGameFilters.Contains(game)) return false;
        if (_activeClipTypeFilters.Count > 0 && !MatchesCachedClipTypeFilter(state)) return false;

        var query = _librarySearchText.Trim();
        return query.Length == 0 ||
            state.Media.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            game.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (state.ClipInfo?.FileTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (state.ClipInfo?.CustomTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string CachedStateGameFilterKey(CachedClipState state) =>
        GameFilterResolver.Resolve(state.ClipInfo, state.Media.Name);

    private bool MatchesCachedClipTypeFilter(CachedClipState state)
    {
        var isMedalImport = !string.IsNullOrWhiteSpace(state.ClipInfo?.MedalImportKey);
        var isSteelSeriesImport = !string.IsNullOrWhiteSpace(state.ClipInfo?.SteelSeriesImportKey);
        var isAutoClip = !string.IsNullOrWhiteSpace(state.ClipInfo?.AutoClipEventType);
        if ((isMedalImport || isSteelSeriesImport) && _activeClipTypeFilters.Contains(ClipTypeImported)) return true;
        if (isAutoClip && _activeClipTypeFilters.Contains(ClipTypeAutoClip)) return true;
        if (isMedalImport || isSteelSeriesImport || isAutoClip) return false;
        if (IsCachedStateVod(state)) return _activeClipTypeFilters.Contains(ClipTypeVod);
        return _activeClipTypeFilters.Contains(ClipTypeManual);
    }

    // Paths already in AllClips during a cached restore pass. Live only for the
    // duration of that pass (cleared at both ends); the watcher's own insert
    // path feeds it too so a clip that lands mid-restore isn't then added a
    // second time from the snapshot. RefreshLibraryAsync reconciles everything
    // against the real folder afterwards regardless.
    private readonly HashSet<string> _restoredClipPaths = new(StringComparer.OrdinalIgnoreCase);

    private void AttachClip(ClipCardViewModel clip) => clip.PersistentStateChanged += Clip_OnPersistentStateChanged;

    private void RebuildLibraryProjection()
    {
        var projection = LibraryGridProjection.Build(AllClips, CardColumns);
        LibraryGridProjection.ReconcileRows(LibraryRows, projection.Rows);
        LibraryProjection = projection with { Rows = LibraryRows.ToArray() };
        OnPropertyChanged(nameof(LibraryProjection));
        // The presence quotes a clip count, and it is first composed at startup
        // - before the library has loaded, when that count is still zero. This
        // is the choke point every library change already runs through, so it
        // is where the status finds out the library exists. Cheap to call often:
        // SetPresence compares the whole presence and ignores an unchanged one.
        UpdateDiscordPresence();
    }

    private void DetachClip(ClipCardViewModel clip) => clip.PersistentStateChanged -= Clip_OnPersistentStateChanged;

    private void Clip_OnPersistentStateChanged(object? sender, EventArgs e) => MarkLibraryCacheDirty();

    private void MarkLibraryCacheDirty()
    {
        if (_isRestoringCachedLibrary || string.IsNullOrWhiteSpace(Settings.LibraryFolder)) return;
        _libraryCacheDirty = true;
        if (!_libraryCacheWriteTimer.IsEnabled) _libraryCacheWriteTimer.Start();
    }

    private void WriteLibraryCacheIfDirty()
    {
        _libraryCacheWriteTimer.Stop();
        if (!_libraryCacheDirty) return;
        _libraryCacheDirty = false;
        var root = Settings.LibraryFolder;
        var snapshot = AllClips.Select(clip => clip.ToCachedState()).ToArray();
        _ = Task.Run(() => _libraryCache.Save(root, snapshot));
    }

    private async Task PersistLibraryCacheSnapshotAsync()
    {
        _libraryCacheWriteTimer.Stop();
        _libraryCacheDirty = false;
        var root = Settings.LibraryFolder;
        var snapshot = AllClips.Select(clip => clip.ToCachedState()).ToArray();
        await Task.Run(() => _libraryCache.Save(root, snapshot));
        AppLog.Info($"Library cache: persisted {snapshot.Length} cards after startup reconciliation.");
    }

    public Task LoadLibraryFolderAsync(string folderPath)
    {
        _cachedLibraryRestoreCts?.Cancel();
        _libraryCacheWriteTimer.Stop();
        _libraryCacheDirty = false;
        Settings.LibraryFolder = folderPath;
        MigrateLegacyMedalImportHistory();
        SaveSettings();
        OnPropertyChanged(nameof(CanRenameAllClips));
        foreach (var clip in AllClips) DetachClip(clip);
        AllClips.Clear();
        _ = StartInitialLibraryLoadAsync();
        IsEditorVisible = false;
        SelectedCaptureBackend = string.Empty;
        return Task.CompletedTask;
    }

    public event Action? RecordingSettingsSaved;

    public void SaveSettings()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SaveSettings);
            return;
        }
        if (CustomReplayQualitySelected)
            Settings.ReplayCustomQuality = new(Settings.ReplayMaxHeight, Settings.ReplayFrameRate,
                Settings.ReplayBitrateMbps, _replayBitrateFollowsRecommendation);
        if (!AppSettingsStore.Save(Settings))
            AppLog.Error($"Settings persistence failed: {AppSettingsStore.LastSaveError}");
        RecordingSettingsSaved?.Invoke();
    }

    public async Task RenameAllClipsAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(RenameAllClipsAsync);
            return;
        }
        if (!CanRenameAllClips) return;
        using var shutdownGuard = ShutdownGuard.Begin("Renaming clips");
        IsRenamingAllClips = true;
        RenameAllClipsStatus = "Renaming library files...";
        try
        {
            var settingsSnapshot = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(Settings))!;
            var result = await Task.Run(() => RenameLibraryFiles(settingsSnapshot));
            foreach (var (oldPath, newPath) in result.MovedPaths)
            {
                var oldKey = ClipEditKey(oldPath);
                if (Settings.ClipEdits.Remove(oldKey, out var edit)) Settings.ClipEdits[ClipEditKey(newPath)] = edit;
            }

            SaveSettings();
            RenameAllClipsStatus = $"Updated {result.Renamed} file(s); {result.Skipped} already matched; {result.Failed} failed.";
            await RefreshLibraryAsync();
        }
        finally
        {
            IsRenamingAllClips = false;
        }
    }

    private (int Renamed, int Skipped, int Failed, List<(string OldPath, string NewPath)> MovedPaths) RenameLibraryFiles(AppSettings settings)
    {
        var movedPaths = new List<(string OldPath, string NewPath)>();
        var renamed = 0;
        var skipped = 0;
        var failed = 0;
        string[] paths;
        try
        {
            paths = Directory.EnumerateFiles(settings.LibraryFolder, "*.*", SearchOption.AllDirectories)
                .Where(MediaProbeService.IsVideoFile)
                .ToArray();
        }
        catch (Exception error)
        {
            AppLog.Error("Clip filename migration: failed listing library files.", error);
            return (0, 0, 1, movedPaths);
        }

        foreach (var sourcePath in paths)
        {
            using var fileOperation = SpotifyProcessingPaths.TryRead(sourcePath);
            if (fileOperation is null) { skipped++; continue; }
            try
            {
                var card = new ClipCardViewModel(_mediaProbe.CreateLibraryStub(sourcePath), settings.LibraryFolder);
                var info = ClipInfoSidecar.Load(settings.LibraryFolder, sourcePath);
                var title = info?.FileTitle ?? card.GameNameLabel;
                var game = info?.GameDisplayName ?? card.GameFilterKey;
                var timestamp = info?.CapturedAt?.LocalDateTime ?? File.GetCreationTime(sourcePath);
                var directory = Path.GetDirectoryName(sourcePath) ?? settings.LibraryFolder;
                var fileName = ClipFileNaming.BuildFileName(title, timestamp, Path.GetExtension(sourcePath), settings.ClipFileNameScheme, settings.CustomClipFileNameTemplate, game);
                var targetPath = Path.Combine(directory, fileName);
                if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                targetPath = ClipFileNaming.BuildUniquePath(directory, fileName);
                // Store naming metadata before moving so future scheme changes do
                // not have to reverse-engineer a user-defined template.
                ClipInfoSidecar.Save(settings.LibraryFolder, sourcePath, (info ?? new ClipInfo(game, null)) with { GameDisplayName = game, FileTitle = title, CapturedAt = timestamp });
                File.Move(sourcePath, targetPath);
                LibraryLayout.MoveSidecars(settings.LibraryFolder, sourcePath, targetPath);
                _mediaProbe.MoveCacheFor(sourcePath, targetPath);
                movedPaths.Add((sourcePath, targetPath));
                renamed++;
            }
            catch (Exception error)
            {
                AppLog.Error($"Clip filename migration: failed renaming {sourcePath}", error);
                failed++;
            }
        }

        return (renamed, skipped, failed, movedPaths);
    }

    private void UpdateClipFileNamePreview()
    {
        var timestamp = new DateTime(2025, 6, 26, 22, 40, 59);
        if (string.Equals(SelectedClipFileNameScheme, ClipFileNaming.CustomScheme, StringComparison.OrdinalIgnoreCase))
        {
            if (ClipFileNaming.TryBuildPreview(CustomClipFileNameTemplate, timestamp, "Counter Strike 2", "Counter Strike 2", out var preview, out var error))
            {
                ClipFileNamePreview = $"{preview}.mp4";
                ClipFileNameTemplateError = string.Empty;
            }
            else
            {
                ClipFileNamePreview = "Invalid template";
                ClipFileNameTemplateError = error;
            }

            return;
        }

        ClipFileNamePreview = ClipFileNaming.BuildFileName("Counter Strike 2", timestamp, "mp4", SelectedClipFileNameScheme, Settings.CustomClipFileNameTemplate, "Counter Strike 2");
        ClipFileNameTemplateError = string.Empty;
    }

    public void SaveSelectedClipEditState()
    {
        if (string.IsNullOrWhiteSpace(SelectedVideoPath)) return;
        var edit = new ClipEditSettings
        {
            TrimStartSeconds = Math.Max(0, TrimStart.TotalSeconds),
            TrimEndSeconds = Math.Max(0, TrimEnd.TotalSeconds),
            TrackVolumes = TimelineTracks
                .Where(track => track.IsAudio)
                .ToDictionary(track => track.StreamIndex, track => Math.Clamp(track.VolumePercent, 0, 150)),
            MutedTrackIndexes = TimelineTracks
                .Where(track => track.IsAudio && track.IsMuted)
                .Select(track => track.StreamIndex)
                .ToHashSet(),
            TextEffects = TextEffects.ToList(),
            BlurEffects = BlurEffects.ToList(),
            Description = EditorDescription ?? string.Empty,
            SpeedMultiplier = ClipSpeed,
            CropMode = ClipCropMode,
            CropOffsetX = ClipCropOffsetX,
            CropOffsetY = ClipCropOffsetY,
            SpotifyOverlayVisible = SpotifyOverlayLayerVisible,
            SpotifyOverlayTransform = SpotifyOverlayTransform,
            CameraOverlayVisible = CameraOverlayLayerVisible,
            CameraOverlayTransform = CameraOverlayTransform,
            PeripheralOverlayVisible = PeripheralOverlayLayerVisible,
            PeripheralOverlayTransform = PeripheralOverlayTransform
        };
        ClipEditSidecar.Save(Settings.LibraryFolder, SelectedVideoPath, edit, throwOnFailure: true);

        // The library card caches this clip's edit state and only reloaded it
        // on construction or a full refresh, so everything derived from it went
        // stale the moment a trim was committed - the hover preview kept
        // starting at (and running for) the previous trim range, and the card's
        // duration label kept showing the old length.
        AllClips.FirstOrDefault(clip => string.Equals(clip.Path, SelectedVideoPath, StringComparison.OrdinalIgnoreCase))
            ?.ApplyClipEdit(edit);

        // One-time cleanup: drop the old settings.json-based copy now that this
        // clip's edit state lives in its own sidecar file instead.
        if (Settings.ClipEdits.Remove(ClipEditKey(SelectedVideoPath))) SaveSettings();
    }

    // One-time cleanup: session recordings used to title as "{game} Full
    // Session"; the convention is now "Session - {game}" (matching their
    // filenames). Rewrites old sidecars so existing tiles read the same as
    // new ones. Cheap - VODs only, skips anything already migrated.
    private void MigrateLegacySessionTitles()
    {
        try
        {
            var vodsRoot = LibraryLayout.VodsRoot(Settings.LibraryFolder);
            if (!Directory.Exists(vodsRoot)) return;
            foreach (var path in Directory.EnumerateFiles(vodsRoot, "*.*", SearchOption.AllDirectories).Where(MediaProbeService.IsVideoFile))
            {
                var info = ClipInfoSidecar.Load(Settings.LibraryFolder, path);
                if (info?.FileTitle is not { } title || !title.EndsWith(" Full Session", StringComparison.OrdinalIgnoreCase)) continue;
                var game = title[..^" Full Session".Length].Trim();
                if (string.IsNullOrWhiteSpace(game)) game = info.GameDisplayName ?? "Session";
                ClipInfoSidecar.Save(Settings.LibraryFolder, path, info with { FileTitle = $"Session - {game}" });
                AppLog.Info($"Session title migrated: {path} -> \"Session - {game}\".");
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Legacy session title migration failed", error);
        }
    }

    private sealed record LibraryDiffResult(
        ClipCardViewModel[] Added,
        (ClipCardViewModel Existing, MediaFileInfo FreshMedia)[] Changed,
        ClipCardViewModel[] Removed);

    // Pure and safe to run off the UI thread: only READS the immutable
    // existingByPath snapshot handed in by the caller (never the live
    // AllClips), and only touches disk read-only. A file whose size+mtime
    // still match the card already showing it is left completely alone - no
    // CreateLibraryStub call, no sidecar reload - so a "nothing changed"
    // refresh costs one directory walk and nothing else. Building a new
    // ClipCardViewModel here (for a file with no existing card) is fine
    // off-thread since it isn't bound to anything yet; calling UpdateMedia on
    // an EXISTING, already-bound card is NOT safe here
    // (ViewModelBase.OnPropertyChanged doesn't marshal threads) - that's left
    // to the caller, back on the UI thread.
    private LibraryDiffResult DiffLibrary(string libraryFolder, IReadOnlyDictionary<string, ClipCardViewModel> existingByPath)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<ClipCardViewModel>();
        var changed = new List<(ClipCardViewModel, MediaFileInfo)>();

        foreach (var file in _mediaProbe.EnumerateVideos(libraryFolder))
        {
            seenPaths.Add(file.FullName);
            if (existingByPath.TryGetValue(file.FullName, out var existing))
            {
                if (existing.SizeBytes == file.Length && existing.LastWriteTimeUtc == file.LastWriteTimeUtc)
                {
                    // Unchanged - leave the card as-is, unless it came back from
                    // the library cache without metadata (saved while still a
                    // stub) and the file's own probe cache already has it: a
                    // JSON read, rather than 0:00 until the sweep - which a
                    // running game defers - gets to it.
                    if (!existing.IsHydrated)
                    {
                        var cached = _mediaProbe.CreateLibraryStub(file);
                        if (ClipMetadataResult.IsUsable(cached)) changed.Add((existing, cached));
                    }
                    continue;
                }
                changed.Add((existing, _mediaProbe.CreateLibraryStub(file)));
            }
            else
            {
                added.Add(new ClipCardViewModel(_mediaProbe.CreateLibraryStub(file), libraryFolder));
            }
        }

        var removed = existingByPath.Values.Where(clip => !seenPaths.Contains(clip.Path)).ToArray();
        return new LibraryDiffResult(added.ToArray(), changed.ToArray(), removed);
    }

    public async Task RefreshLibraryAsync()
    {
        await _libraryRefreshLock.WaitAsync();
        try
        {
            var scanClock = System.Diagnostics.Stopwatch.StartNew();

            // A network share that's slow or briefly unreachable makes even
            // Directory.Exists block for the OS's SMB timeout (can be several
            // seconds) - offloading it (and the scan below) keeps that off the
            // UI thread instead of freezing the whole window on every refresh.
            if (string.IsNullOrWhiteSpace(Settings.LibraryFolder) || !await Task.Run(() => Directory.Exists(Settings.LibraryFolder)))
            {
                _driveStats = (0, 0);
                StartLibraryWatcher(folderVerified: false);
                NotifyLibraryChrome();
                // A network share not mounted yet (ClypDat auto-starting at boot
                // ahead of the OS reconnecting drives is the common case) used
                // to leave the library permanently blank - nothing here ever
                // rechecked, so even once the share came back nothing noticed
                // until the user hit Refresh themselves. Retry on a timer
                // instead; it stops itself the moment a refresh actually finds
                // the folder (see below).
                ScheduleLibraryFolderRetry();
                return;
            }

            _libraryFolderRetryTimer?.Stop();
            _libraryFolderRetryTimer = null;

            var libraryFolder = Settings.LibraryFolder;
            _driveStats = await Task.Run(() => ReadDriveStats(libraryFolder));
            await Task.Run(() => LibraryLayout.EnsureRoots(libraryFolder));
            if (Settings.LibraryLayoutVersion < LibraryLayout.CurrentVersion)
            {
                await MigrateLibraryLayoutAsync();
            }

            await Task.Run(MigrateLegacySessionTitles);
            StartLibraryWatcher(folderVerified: true);

            // Remove stale duplicate cards left by older refresh races before
            // taking the path snapshot used by this reconciliation.
            var duplicateClips = AllClips
                .GroupBy(clip => clip.Path, StringComparer.OrdinalIgnoreCase)
                .SelectMany(group => group.Skip(1))
                .ToArray();
            foreach (var duplicate in duplicateClips) RemoveClipFromLibraryCore(duplicate);
            if (duplicateClips.Length > 0)
            {
                AppLog.Info($"Library refresh: removed {duplicateClips.Length} duplicate card(s) before reconciliation.");
            }

            // Snapshot what's already showing before handing off to a
            // background thread. TryAdd (not ToDictionary) so a latent
            // duplicate path can't throw and abort the whole refresh - same
            // tolerance AddOrUpdateLibraryClipAsync's FirstOrDefault already
            // has today.
            var existingByPath = new Dictionary<string, ClipCardViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var clip in AllClips) existingByPath.TryAdd(clip.Path, clip);

            var diff = await Task.Run(() => DiffLibrary(libraryFolder, existingByPath));

            foreach (var clip in diff.Removed) RemoveClipFromLibraryCore(clip);
            foreach (var (existing, freshMedia) in diff.Changed) existing.UpdateMedia(freshMedia);
            foreach (var clip in diff.Added) InsertClipSorted(clip);

            // A clip that's new/changed defaults to (or is re-evaluated for)
            // matched/visible - a still-active game/clip-type filter needs
            // reapplying across the whole set, not just the delta, since
            // RecomputeGameFilterBadges (via NotifyLibraryChrome below) only
            // reapplies a filter when rebuilding its option list happens to
            // invalidate one.
            ApplyLibraryFilters();
            NotifyLibraryChrome(projectionCurrent: true);

            // Full snapshot, not just diff.Added/Changed: HydrateLibraryClipsAsync
            // cancels and restarts on every call, so passing only the delta
            // would silently abandon hydration of any other clip still
            // mid-flight from a previous call. A snapshot (not the live
            // AllClips) because HydrateLibraryClipsAsync iterates it with
            // LINQ, which would throw if AllClips mutated concurrently
            // mid-hydration. Costs nothing extra either way - its own
            // filtering is a cheap in-memory check, not I/O.
            var currentClips = AllClips.ToArray();
            StartLibraryHydration(currentClips);
            AppLog.Info($"Library refresh: {currentClips.Length} clips ({diff.Added.Length} added, {diff.Changed.Length} changed, {diff.Removed.Length} removed) in {scanClock.ElapsedMilliseconds}ms.");
            StartClipRepairSweep(currentClips);
            // A refresh rebuilds the card objects, so any overlay a repair in
            // flight had painted is gone with them.
            ApplyClipRepairProgress();
        }
        finally
        {
            _libraryRefreshLock.Release();
        }
    }

    // Clips saved by 1.3.0 could be muxed under the wrong encoder's H.264
    // parameter sets and play back as flat grey with working audio (see
    // ClipCorruptionRepairService). The slice data is intact, so those clips can
    // be repaired without re-encoding - but only if something goes looking for
    // them. Deliberately fire-and-forget and well behind the refresh: nothing in
    // the UI waits on this, and ClipRepairSweep inspects each clip only once.
    private void StartClipRepairSweep(ClipCardViewModel[] clips)
    {
        var libraryRoot = Settings.LibraryFolder;
        if (string.IsNullOrWhiteSpace(libraryRoot) || clips.Length == 0) return;
        var paths = clips.Select(clip => clip.Path).ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                // Cold boot has the disk saturated by the library scan, thumbnail
                // loads and hydration. Let the first wave of that clear - but
                // barely: until this runs, a corrupt clip sits in the library
                // looking broken with nothing to say why.
                await Task.Delay(TimeSpan.FromSeconds(1));
                // Refresh per repair rather than once at the end, so a fixed clip
                // and its thumbnail update as soon as it is fixed instead of the
                // library appearing stuck until the whole sweep finishes.
                // Checking is silent - it finds nothing to say until it knows
                // which clips are broken. Progress<T> posts to the UI thread.
                // Explicitly onto the UI thread: Progress<T> captures the context
                // it was built on, and this was built inside Task.Run - where
                // there is none, so its callbacks would run on the thread pool
                // and touch cards and a DispatcherTimer off-thread.
                var progress = new Progress<ClipRepairSweep.Progress>(update =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        _clipRepairProgress = update;
                        ApplyClipRepairProgress();
                    }));

                var result = await ClipRepairSweep.RunAsync(libraryRoot, paths,
                    // A refresh the moment the corrupt set is known, so the
                    // affected tiles carry their overlay before any repair
                    // starts rather than looking untouched until their turn.
                    onDetected: async () => await Dispatcher.UIThread.InvokeAsync(RefreshLibraryAsync),
                    onRepaired: async repairedPath =>
                    {
                        // The cached thumbnail, filmstrip, waveform and probe
                        // JSON were all built from the broken decode - a grey
                        // frame - and the repair keeps the clip's path, size and
                        // timestamps, so nothing else would ever invalidate them.
                        try { _mediaProbe.DeleteCacheFor(repairedPath); }
                        catch (Exception error) { AppLog.Error($"Clip repair: could not clear cached media for {repairedPath}", error); }
                        await Dispatcher.UIThread.InvokeAsync(RefreshLibraryAsync);
                    },
                    progress,
                    CancellationToken.None);
                // Refreshes triggered by detection also schedule a sweep. That
                // follow-up normally loses ClipRepairSweep's gate, and used to
                // clear the real sweep's overlay anyway. Its next progress tick
                // then painted the tile again, producing the alarming flicker.
                if (!result.OwnsProgress) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _clipRepairProgress = default;
                    ApplyClipRepairProgress();
                });
            }
            catch (Exception error)
            {
                AppLog.Error("Clip repair sweep could not be started.", error);
            }
        });
    }

    // Paints the sweep's queue onto the affected tiles: the clip being repaired
    // counts down, the ones behind it show how long until their turn. Re-run
    // once a second while a repair is in flight, and again after every library
    // refresh, since a refresh rebuilds the card objects.
    private void ApplyClipRepairProgress()
    {
        var progress = _clipRepairProgress;
        var repairing = !string.IsNullOrEmpty(progress.Current);
        // Detection announces each corrupt clip as it finds one, before any
        // repair has started - so a queue with no current clip is still an
        // active state worth painting.
        var active = repairing || progress.Pending is { Count: > 0 };

        if (active && _clipRepairTicker is null)
        {
            _clipRepairTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clipRepairTicker.Tick += (_, _) => ApplyClipRepairProgress();
            _clipRepairTicker.Start();
        }
        else if (!active && _clipRepairTicker is not null)
        {
            _clipRepairTicker.Stop();
            _clipRepairTicker = null;
        }

        if (!active)
        {
            foreach (var clip in AllClips)
            {
                // Never clear a finalize overlay: the two share one surface and
                // a session mid-mux outranks a repair that is not running.
                if (clip.IsBusyOverlayVisible) clip.BusyOverlayText = string.Empty;
            }
            return;
        }

        var elapsed = DateTime.UtcNow - progress.CurrentStartedUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        // Once ffmpeg has reported real position, the clip's own pace beats the
        // size estimate it started from - so the number on the tile corrects
        // itself as it goes instead of counting down a guess made at the start.
        // Below a twentieth through, that extrapolation is still noise.
        var estimate = progress.CurrentFraction >= 0.05
            ? TimeSpan.FromSeconds(elapsed.TotalSeconds / progress.CurrentFraction)
            : progress.CurrentEstimate;
        // Never count below one second: a repair that overruns its estimate
        // showing "0s" reads as stuck.
        var remaining = estimate - elapsed;
        if (remaining < TimeSpan.FromSeconds(1)) remaining = TimeSpan.FromSeconds(1);

        // Each queued clip waits for everything ahead of it, and the estimates
        // are per-file - repair time tracks size, so a 30MB clip behind a 200MB
        // one must not claim the same wait.
        // While detection is still running there is no clip in flight to count
        // from, so those tiles say they are queued without inventing a time.
        var queueWait = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wait = remaining;
        foreach (var entry in progress.Pending)
        {
            queued.Add(entry.Path);
            if (!repairing) continue;
            queueWait[entry.Path] = wait;
            wait += entry.Estimate;
        }

        foreach (var clip in AllClips)
        {
            if (repairing && string.Equals(clip.Path, progress.Current, StringComparison.OrdinalIgnoreCase))
            {
                var percent = (int)Math.Clamp(Math.Round(progress.CurrentFraction * 100), 0, 99);
                clip.BusyOverlayText = $"Repairing corrupted clip\n{percent}% - ~{Describe(remaining)} left";
            }
            else if (queueWait.TryGetValue(clip.Path, out var startsIn))
            {
                clip.BusyOverlayText = $"Queued for repair\nstarts in ~{Describe(startsIn)}";
            }
            else if (queued.Contains(clip.Path))
            {
                clip.BusyOverlayText = "Corrupted clip found\nqueued for repair";
            }
            else if (clip.IsBusyOverlayVisible)
            {
                clip.BusyOverlayText = string.Empty;
            }
        }

        static string Describe(TimeSpan value) => value.TotalSeconds < 60
            ? $"{Math.Max(1, (int)Math.Round(value.TotalSeconds))}s"
            : $"{(int)Math.Round(value.TotalMinutes)} min";
    }

    public Task RecordingClosedAsync(string path) => AddOrUpdateLibraryClipAsync(path);

    private async Task MigrateLibraryLayoutAsync()
    {
        if (!await _libraryLayoutMigrationLock.WaitAsync(0)) return;
        using var shutdownGuard = ShutdownGuard.Begin("Organising library");
        try
        {
            var libraryRoot = Settings.LibraryFolder;
            var paths = Directory.EnumerateFiles(libraryRoot, "*.*", SearchOption.AllDirectories)
                .Where(MediaProbeService.IsVideoFile)
                .ToArray();
            var moved = 0;
            var failed = 0;
            foreach (var sourcePath in paths)
            {
                try
                {
                    var duration = await _mediaProbe.GetDurationAsync(sourcePath);
                    if (duration <= TimeSpan.Zero) throw new InvalidOperationException("Could not read the video duration.");
                    var info = ClipInfoSidecar.Load(libraryRoot, sourcePath);
                    var (game, inferredGame) = ResolveLibraryGame(sourcePath, info);
                    var title = ResolveLibraryTitle(sourcePath, info, game, inferredGame);
                    var timestamp = info?.CapturedAt?.LocalDateTime ?? File.GetCreationTime(sourcePath);
                    var destinationDir = LibraryLayout.VideoDirectory(libraryRoot, duration, game);
                    Directory.CreateDirectory(destinationDir);
                    var fileName = ClipFileNaming.BuildFileName(title, timestamp, Path.GetExtension(sourcePath), Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, game);
                    var desiredPath = Path.Combine(destinationDir, fileName);
                    var destinationPath = string.Equals(sourcePath, desiredPath, StringComparison.OrdinalIgnoreCase)
                        ? sourcePath
                        : ClipFileNaming.BuildUniquePath(destinationDir, fileName);

                    if (!string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(sourcePath, destinationPath);
                        MoveClipSidecars(sourcePath, destinationPath);
                        _mediaProbe.MoveCacheFor(sourcePath, destinationPath);
                        if (Settings.ClipEdits.Remove(ClipEditKey(sourcePath), out var edit)) Settings.ClipEdits[ClipEditKey(destinationPath)] = edit;
                        moved++;
                    }
                    else
                    {
                        LibraryLayout.MoveSidecars(libraryRoot, sourcePath, destinationPath);
                    }

                    var medalKey = info?.MedalImportKey;
                    if (string.IsNullOrWhiteSpace(medalKey) && MedalImportService.TryResolveGameFromFileName(Path.GetFileNameWithoutExtension(sourcePath), out _, out _))
                    {
                        medalKey = MedalImportService.GetImportKey(timestamp.ToUniversalTime(), new FileInfo(destinationPath).Length);
                    }
                    ClipInfoSidecar.Save(libraryRoot, destinationPath, new ClipInfo(game, info?.AutoClipEventType, title, timestamp, medalKey, SteelSeriesImportKey: info?.SteelSeriesImportKey));
                }
                catch (Exception error)
                {
                    AppLog.Error($"Library layout migration: failed moving {sourcePath}", error);
                    failed++;
                }
            }

            if (failed == 0)
            {
                Settings.LibraryLayoutVersion = LibraryLayout.CurrentVersion;
                Settings.ClipsMigratedToGameFolders = true;
            }
            SaveSettings();
            AppLog.Info($"Library layout migration: moved={moved}, failed={failed}.");
        }
        finally
        {
            _libraryLayoutMigrationLock.Release();
        }
    }

    // Renames rewrite the sidecars and folders themselves (RenameGameAsync),
    // so there's no display-name mapping layered on top - what the library
    // shows is what's actually on disk.
    private static (string Game, bool Inferred) ResolveLibraryGame(string videoPath, ClipInfo? info)
    {
        if (!string.IsNullOrWhiteSpace(info?.GameDisplayName) && !MedalImportService.IsStructuralFolderName(info.GameDisplayName))
        {
            return (MedalImportService.CanonicalGameName(info.GameDisplayName), false);
        }

        var sourceName = info?.FileTitle ?? Path.GetFileNameWithoutExtension(videoPath);
        if (MedalImportService.TryResolveGameFromFileName(sourceName, out var inferredGame, out _)) return (inferredGame, true);

        var parent = Path.GetFileName(Path.GetDirectoryName(videoPath));
        if (!string.IsNullOrWhiteSpace(parent) &&
            !MedalImportService.IsStructuralFolderName(parent) &&
            !string.Equals(parent, "Clips", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parent, "VODs", StringComparison.OrdinalIgnoreCase))
        {
            return (MedalImportService.CanonicalGameName(parent), false);
        }

        return ("Unknown Game", false);
    }

    private static string ResolveLibraryTitle(string videoPath, ClipInfo? info, string game, bool inferredGame)
    {
        var title = info?.FileTitle ?? ClipFileNaming.StripTimestampSuffix(Path.GetFileNameWithoutExtension(videoPath));
        return inferredGame && title.Contains("MedalTV", StringComparison.OrdinalIgnoreCase) ? game : title;
    }

    // One-time reorganization for clips saved before per-game subfolders
    // existed: only files sitting directly in the library root (Medal imports
    // and Full Sessions already live in their own subfolders and are left
    // alone). Reuses ClipCardViewModel's own game-name resolution (auto-clip
    // sidecar's GameDisplayName, or the filename-parsed name otherwise) so the
    // destination folder always matches what the game filter dropdown groups
    // by. Sidecars (edit state, clip info, paused ranges) move along with the
    // video; a name collision at the destination just leaves that one file
    // where it was instead of overwriting anything.
    private void MigrateFlatClipsIntoGameFolders()
    {
        var libraryFolder = Settings.LibraryFolder;
        if (string.IsNullOrWhiteSpace(libraryFolder) || !Directory.Exists(libraryFolder)) return;

        string[] topLevelVideos;
        try
        {
            topLevelVideos = Directory.EnumerateFiles(libraryFolder, "*.*", SearchOption.TopDirectoryOnly)
                .Where(MediaProbeService.IsVideoFile)
                .ToArray();
        }
        catch (Exception error)
        {
            AppLog.Error("Clip game-folder migration: failed listing library folder.", error);
            return;
        }

        var moved = 0;
        foreach (var videoPath in topLevelVideos)
        {
            try
            {
                var card = new ClipCardViewModel(_mediaProbe.CreateLibraryStub(videoPath), Settings.LibraryFolder);
                var gameFolderName = ClipFileNaming.BuildBaseName(card.GameFilterKey);
                if (string.IsNullOrWhiteSpace(gameFolderName)) continue;

                var destinationDir = Path.Combine(libraryFolder, gameFolderName);
                var destinationPath = Path.Combine(destinationDir, Path.GetFileName(videoPath));
                if (File.Exists(destinationPath)) continue;

                Directory.CreateDirectory(destinationDir);
                File.Move(videoPath, destinationPath);
                MoveClipSidecars(videoPath, destinationPath);
                moved++;
            }
            catch (Exception error)
            {
                AppLog.Error($"Clip game-folder migration: failed moving {videoPath}", error);
            }
        }

        if (moved > 0) AppLog.Info($"Clip game-folder migration: moved {moved} clip(s) into per-game folders.");
    }

    private void MoveClipSidecars(string oldVideoPath, string newVideoPath)
    {
        LibraryLayout.MoveSidecars(Settings.LibraryFolder, oldVideoPath, newVideoPath);
    }

    // Inserts at the position that keeps AllClips newest-first (CreatedAt
    // descending) without a full re-sort.
    internal static int FindSortedClipIndex(IReadOnlyList<ClipCardViewModel> clips, ClipCardViewModel clip) =>
        clips.Where(existing => !ReferenceEquals(existing, clip))
            .TakeWhile(existing => existing.CreatedAt > clip.CreatedAt)
            .Count();

    private void InsertClipSorted(ClipCardViewModel clip)
    {
        var insertIndex = FindSortedClipIndex(AllClips, clip);
        AttachClip(clip);
        AllClips.Insert(insertIndex, clip);
        // No-op outside a cached restore - see _restoredClipPaths.
        _restoredClipPaths.Add(clip.Path);
        MarkLibraryCacheDirty();
    }

    // A watcher can create a card before an import's metadata sidecar is
    // written. When the later update changes CreatedAt, keep the collection's
    // newest-first invariant so per-day headers land on the correct card.
    private void RepositionClipSorted(ClipCardViewModel clip)
    {
        var oldIndex = AllClips.IndexOf(clip);
        if (oldIndex < 0) return;

        var newIndex = FindSortedClipIndex(AllClips, clip);
        if (newIndex != oldIndex) AllClips.Move(oldIndex, newIndex);
    }

    public async Task AddOrUpdateLibraryClipAsync(string filePath, bool hydrateImages = true, bool hydrateMetadata = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        // Marked BEFORE any awaits below - the folder watcher's Created event
        // for this same file can arrive on its own thread at any point from
        // here on, and needs to see this entry the moment it's possible for
        // the event to fire, not after this method's own (slower) probe work
        // finishes.
        _recentlySelfAddedPaths[filePath] = DateTime.UtcNow;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ClipCardViewModel clip;
        await _libraryRefreshLock.WaitAsync();
        try
        {
            // RefreshLibraryAsync holds same lock across its snapshot, disk
            // diff, and collection mutation. This prevents watcher refresh from
            // snapshotting before this direct add, then inserting same path.
            var media = _mediaProbe.CreateLibraryStub(filePath);
            var existing = AllClips.FirstOrDefault(candidate =>
                string.Equals(candidate.Path, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                var previousCreatedAt = existing.CreatedAt;
                existing.UpdateMedia(media);
                if (existing.CreatedAt != previousCreatedAt) RepositionClipSorted(existing);
                clip = existing;
            }
            else
            {
                clip = new ClipCardViewModel(media, Settings.LibraryFolder);
                InsertClipSorted(clip);
                // Every new library file passes through here, including the ones
                // the folder watcher notices on its own - which is the only way
                // a Full Session VOD is ever seen, since its background finalize
                // lands well after the buffer has stopped.
                ClipAdded?.Invoke(this, clip);
            }

            NotifyLibraryChrome();
        }
        finally
        {
            _libraryRefreshLock.Release();
        }

        AppLog.Debug($"Library quick add: {filePath} in {clock.ElapsedMilliseconds}ms.");
        if (!hydrateMetadata) return;

        // Metadata first (fast - a probe-cache hit is a JSON read, and even a
        // real ffprobe is far lighter than image generation) - this alone is
        // enough for ClipCardViewModel.IsHydrated, unblocking the clip for
        // opening. Thumbnail+filmstrip generation (up to ~16 ffmpeg processes
        // between the two) used to run INLINE here first, before the clip
        // was even openable - saving a clip and immediately clicking it made
        // the editor's own playback startup (LibVLC decode, audio chunk
        // extraction) compete directly with that generation for CPU, which
        // is what made the clip you JUST saved specifically stutter/delay
        // audio on open (an already-hydrated older clip has none of this
        // cost - its images are already cached). Images now fill in after,
        // in the background, via HydrateClipImagesAsync.
        var result = await _clipMetadata.EnsureAsync(filePath, foreground: false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            clip.ApplyMetadata(result, reloadSidecars: true);
            if (result.Blocker == ClipOpenBlocker.MetadataFailed) AppLog.Info($"Clip metadata unreadable: {filePath}: {result.Error}");
            // Guarded on IsEditorVisible too - AddOrUpdateLibraryClipAsync
            // also runs after the editor closes (to refresh the library
            // card), and SelectedVideoPath still points at that clip then.
            // Without the guard, OpenMedia's unconditional IsEditorVisible =
            // true would pop the editor back open right after the user
            // closed it.
            if (result.IsReady && !SpotifyProcessingPaths.IsProcessing(filePath) && IsEditorVisible && string.Equals(SelectedVideoPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                OpenMedia(result.Media!, preserveEditorText: true);
            }
        });

        // Qualify while nobody is waiting on it, so the first open of a clip
        // just saved already decodes on the GPU instead of only the second.
        if (result.Media?.Tracks.FirstOrDefault(track => track.Type == "video")?.Codec is { } videoCodec && PlaybackSession.IsH264(videoCodec))
            _ = H264HardwareDecodeProbe.QualifyWhenIdle(filePath);

        if (hydrateImages) _ = HydrateClipImagesAsync(clip, filePath);
    }

    // Second stage of AddOrUpdateLibraryClipAsync - thumbnail/filmstrip
    // generation, run after the clip is already openable rather than
    // blocking on it. If the editor happens to already be open on this
    // exact clip (opened while its images were still generating), patches
    // the thumbnail/filmstrip directly into the live editor state instead
    // of re-running OpenMedia - OpenMedia resets zoom/trim/playhead/timeline
    // tracks from scratch, which would visibly jump/reset the editor out
    // from under the user for what should be an invisible background update.
    private async Task HydrateClipImagesAsync(ClipCardViewModel clip, string filePath)
    {
        try
        {
            // Thumbnail only. The filmstrip used to be generated here too, but
            // it costs eleven separate ffmpeg processes (one per frame plus a
            // tile pass, see MediaProbeService.EnsureFilmstripAsync) against a
            // file that was just written - the bulk of the ~15-process burst
            // that made every clip save stutter the whole machine. Nothing in
            // the library needs it; only the editor timeline does, so it's
            // generated on demand there instead (StartFilmstripLoad). It still
            // caches to disk exactly as before, so that's a one-time cost per
            // clip rather than a recurring one on the save path.
            var thumbnailPath = await _mediaProbe.EnsureThumbnailAsync(filePath, clip.Duration);
            var filmstripPath = string.Empty;
            if (string.IsNullOrEmpty(thumbnailPath)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var updated = clip.Media;
                if (!string.IsNullOrEmpty(thumbnailPath)) updated = updated with { ThumbnailPath = thumbnailPath };
                if (!string.IsNullOrEmpty(filmstripPath)) updated = updated with { FilmstripPath = filmstripPath };
                clip.UpdateMedia(updated);

                if (!IsEditorVisible || !string.Equals(SelectedVideoPath, filePath, StringComparison.OrdinalIgnoreCase)) return;

                if (!string.IsNullOrEmpty(thumbnailPath))
                {
                    SelectMediaThumbnail(filePath, thumbnailPath);
                }

                if (!string.IsNullOrEmpty(filmstripPath))
                {
                    var filmstrip = LoadBitmap(filmstripPath);
                    foreach (var track in TimelineTracks.Where(track => track.IsVideo))
                    {
                        track.Filmstrip = filmstrip;
                    }
                }
            });
        }
        catch
        {
            // Images are pure polish - a failed thumbnail/filmstrip generation shouldn't be user-visible.
        }
    }

    public void Dispose()
    {
        _recordingFlashTimer?.Stop();
        _steamGames.Changed -= SteamClassificationChanged;
        _xboxActivity.Changed -= XboxActivityChanged;
        _xboxActivity.Dispose();
        _spotify.Changed -= SpotifyChanged;
        _spotify.Sampled -= _spotifyHistory.Sample;
        SpotifyProcessingPaths.Changed -= SpotifyProcessingChanged;
        _spotifyPostSaveCancellation.Cancel();
        _spotify.Dispose();
        _spotifyProgressTimer?.Stop();
        _spotifyProgressTimer = null;
        _clypDatAccount.Changed -= ClypDatAccountChanged;
        _clypDatAccount.Dispose();
        DisposeMatchStats();
        CaptureBackgroundWorkGate.StateChanged -= CaptureBackgroundWorkGate_OnStateChanged;
        _micLevelMonitor.LevelChanged -= MicLevelMonitor_OnLevelChanged;
        _micLevelMonitor.Dispose();
        _defaultMicrophoneWatcher.Dispose();
        try { _gameIconSweepCts?.Cancel(); } catch (ObjectDisposedException) { }
        _gameIconSweepCts?.Dispose();
        _gameIconSweepCts = null;
        _cachedLibraryRestoreCts?.Cancel();
        _cachedLibraryRestoreCts?.Dispose();
        _cachedLibraryRestoreCts = null;
        CancelLibraryHydration();
        _backgroundFilmstripCts?.Cancel();
        _backgroundFilmstripCts?.Dispose();
        _backgroundFilmstripCts = null;
        _backgroundWaveformCts?.Cancel();
        _backgroundWaveformCts?.Dispose();
        _backgroundWaveformCts = null;
        CancelWaveformLoad();
        _libraryRefreshDebounce.Stop();
        _libraryCacheWriteTimer.Stop();
        _relativeDateRefreshTimer.Stop();
        if (_libraryCacheDirty)
        {
            _libraryCacheDirty = false;
            _libraryCache.Save(Settings.LibraryFolder, AllClips.Select(clip => clip.ToCachedState()).ToArray());
        }
        _libraryWatcher?.Dispose();
        _libraryWatcher = null;
    }

    public Task OpenVideoFileAsync(string filePath)
    {
        if (SpotifyProcessingPaths.IsProcessing(filePath)) return Task.CompletedTask;
        // Library hydration deliberately keeps running in the background here
        // - opening a clip shouldn't stop the rest of the library from
        // filling in behind it. Only closing ClypDat (Dispose) should stop it.
        var media = _mediaProbe.CreateLibraryStub(filePath);
        OpenMedia(media);
        _ = HydrateSelectedMediaAsync(filePath);
        return Task.CompletedTask;
    }

    // Returns whether the clip actually opened - OpenClipCardAsync (the click
    // handler) skips queuing playback when it didn't. A card clicked before
    // its metadata is in (the library sweep has not reached it, or is
    // deferred for a running game) is probed on the spot and then opens,
    // rather than telling the user to try again: see ClipOpenFlow. Opening
    // with no duration/tracks at all is still never done - that showed a
    // half-broken editor.
    public async Task<bool> OpenClipAsync(ClipCardViewModel clip)
    {
        var media = await _clipOpenFlow.ResolveAsync(clip, ShowClipNotReady);
        if (media is null) return false;
        if (ClipNotReadyMessage == ClipOpenMessages.Loading) ClipNotReadyMessage = string.Empty;
        // See OpenVideoFileAsync - hydration keeps running in the background.
        OpenMedia(media, previewImage: clip.PreviewImage);
        return true;
    }

    private void ShowClipNotReady(string message)
    {
        ClipNotReadyMessage = message;
        _clipNotReadyMessageTimer.Stop();
        _clipNotReadyMessageTimer.Start();
    }

    public bool EnableClipHoverPreview
    {
        get => Settings.EnableClipHoverPreview;
        set
        {
            if (Settings.EnableClipHoverPreview == value) return;
            Settings.EnableClipHoverPreview = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    // Share does not need an editor session, but it uses the selected-media
    // metadata for trimming, thumbnail, naming, and encode settings. Prepare
    // that state without making the Library disappear behind the editor.
    public async Task<bool> PrepareClipForShareAsync(ClipCardViewModel clip)
    {
        var media = await _clipOpenFlow.ResolveAsync(clip, ShowClipNotReady);
        if (media is null) return false;
        if (ClipNotReadyMessage == ClipOpenMessages.Loading) ClipNotReadyMessage = string.Empty;
        OpenMedia(media, showEditor: false);
        return true;
    }

    // Called by LibraryCardPanel before it measures card children.
    internal void UpdateCardLayout(LibraryCardLayout layout)
    {
        // RetainedPageHost leaves the library laid out while another page is
        // visible. Remember its latest geometry, but do not rebuild rows or
        // decode thumbnails until it returns to the screen.
        if (!IsLibraryVisible)
        {
            _pendingLibraryLayout = layout;
            return;
        }

        _pendingLibraryLayout = null;
        ApplyCardLayout(layout);
    }

    private void ApplyPendingLibraryLayout()
    {
        if (!IsLibraryVisible || _pendingLibraryLayout is not { } layout) return;
        _pendingLibraryLayout = null;
        ApplyCardLayout(layout);
    }

    private void ApplyCardLayout(LibraryCardLayout layout)
    {
        if (CardColumns == layout.Columns && CardWidth == layout.Width && CardImageHeight == layout.ImageHeight) return;

        var columnsChanged = CardColumns != layout.Columns;

        CardColumns = layout.Columns;
        CardWidth = layout.Width;
        CardImageHeight = layout.ImageHeight;
        // Rows encode only card membership. Their layout does not change
        // until a column threshold is crossed; rebuilding them for every DIP
        // width change resets the virtualized item containers during resize.
        if (columnsChanged) RebuildLibraryProjection();
        OnPropertyChanged(nameof(LibraryLoadingRowPitch));
        OnPropertyChanged(nameof(LibraryLoadingTileHeight));
        if (HasStartupLibraryIndex) UpdateReservedLibraryExtent();
        // Thumbnails decode to whatever the cards are now, not to the source's
        // full 960px - see ClipCardViewModel.SetPreviewDecodeWidth.
        ClipCardViewModel.SetPreviewDecodeWidth(layout.Width, _cardRenderScaling);
    }

    // Set by MainWindow once the window has a visual root; 1.0 until then,
    // which only means the first layout pass decodes at DIP size.
    private double _cardRenderScaling = 1.0;

    public void SetCardRenderScaling(double renderScaling)
    {
        if (Math.Abs(_cardRenderScaling - renderScaling) < 0.001) return;
        _cardRenderScaling = renderScaling;
        ClipCardViewModel.SetPreviewDecodeWidth(CardWidth, _cardRenderScaling);
    }

    public double CardImageHeight
    {
        get => _cardImageHeight;
        private set => SetProperty(ref _cardImageHeight, value);
    }

    public void SetClipSelected(ClipCardViewModel clip, bool selected)
    {
        clip.IsSelected = selected;
        if (selected) _selectedPaths.Add(clip.Path);
        else _selectedPaths.Remove(clip.Path);
        UpdateSelectionOrder(clip, selected);
        UpdateDaySelectionStates();
        NotifySelectionChrome();
    }

    // Selects/deselects every clip sharing clip's date, not just clip itself -
    // the per-card date-header checkbox's job (replaces the old shared
    // per-day group header's select-all checkbox).
    public void ToggleDaySelection(ClipCardViewModel clip, bool selected)
    {
        var date = clip.CreatedAt.ToLocalTime().Date;
        // A date can include several games. When a game filter is active,
        // keep this bulk action inside that filtered game instead of silently
        // selecting hidden clips from other games on the same day.
        foreach (var sibling in AllClips.Where(c => c.CreatedAt.ToLocalTime().Date == date && c.IsMatchedByGameFilter))
        {
            sibling.IsSelected = selected;
            if (selected) _selectedPaths.Add(sibling.Path);
            else _selectedPaths.Remove(sibling.Path);
            UpdateSelectionOrder(sibling, selected);
        }

        UpdateDaySelectionStates();
        NotifySelectionChrome();
    }

    // Header checkbox selects only cards currently present in the Library
    // view. This naturally scopes a game-filtered view to that game and also
    // honours any active clip-type or search filter.
    public bool IsLibraryHeaderSelected
    {
        get
        {
            var visible = AllClips.Where(clip => clip.IsVisibleInLibrary).ToArray();
            return visible.Length > 0 && visible.All(clip => clip.IsSelected);
        }
    }

    public void ToggleVisibleLibrarySelection(bool selected)
    {
        foreach (var clip in AllClips.Where(clip => clip.IsVisibleInLibrary))
        {
            clip.IsSelected = selected;
            if (selected) _selectedPaths.Add(clip.Path);
            else _selectedPaths.Remove(clip.Path);
            UpdateSelectionOrder(clip, selected);
        }

        UpdateDaySelectionStates();
        NotifySelectionChrome();
    }

    // Tracked separately from _selectedPaths (a HashSet, so insertion order isn't
    // guaranteed) so the card overlay can show "you selected this one 2nd" the way
    // GG's clip picker does, instead of just a plain checkmark.
    private readonly List<string> _selectionOrder = new();

    private void UpdateSelectionOrder(ClipCardViewModel clip, bool selected)
    {
        if (selected)
        {
            if (!_selectionOrder.Any(path => string.Equals(path, clip.Path, StringComparison.OrdinalIgnoreCase))) _selectionOrder.Add(clip.Path);
        }
        else
        {
            _selectionOrder.RemoveAll(path => string.Equals(path, clip.Path, StringComparison.OrdinalIgnoreCase));
        }

        for (var i = 0; i < _selectionOrder.Count; i++)
        {
            var index = i;
            var match = AllClips.FirstOrDefault(c => string.Equals(c.Path, _selectionOrder[index], StringComparison.OrdinalIgnoreCase));
            if (match is not null) match.SelectionOrder = index + 1;
        }

        if (!selected) clip.SelectionOrder = 0;
    }

    public async Task<int> DeleteSelectedAsync()
    {
        var selected = AllClips.Where(clip => clip.IsSelected && !clip.IsSpotifyProcessing).ToArray();
        using var shutdownGuard = ShutdownGuard.Begin("Deleting clips");
        HashSet<string>? importedKeys = null;
        HashSet<string>? steelSeriesKeys = null;
        foreach (var clip in selected)
        {
            using var fileOperation = SpotifyProcessingPaths.TryRead(clip.Path);
            if (fileOperation is null) continue;
            // Read the sidecar's MedalImportKey BEFORE deleting it below - once
            // gone, there's no way to know this clip was ever a Medal import,
            // and its key would stay stuck in the "already imported" history
            // forever, permanently blocking a re-import of the same clip.
            var medalImportKey = ClipInfoSidecar.Load(Settings.LibraryFolder, clip.Path)?.MedalImportKey;
            if (!string.IsNullOrWhiteSpace(medalImportKey))
            {
                importedKeys ??= LoadMedalImportHistory();
                importedKeys.Remove(medalImportKey);
            }
            var steelSeriesImportKey = ClipInfoSidecar.Load(Settings.LibraryFolder, clip.Path)?.SteelSeriesImportKey;
            if (!string.IsNullOrWhiteSpace(steelSeriesImportKey))
            {
                steelSeriesKeys ??= LoadSteelSeriesImportHistory();
                steelSeriesKeys.Remove(steelSeriesImportKey);
            }

            // Suppresses the watcher's own Deleted echo for this path -
            // reusing the same dictionary/window AddOrUpdateLibraryClipAsync
            // marks self-adds with, just for the delete side of the same
            // "don't redundantly react to our own change" pattern.
            _recentlySelfAddedPaths[clip.Path] = DateTime.UtcNow;
            RecordingFileOwnership.ThrowIfActive(clip.Path);
            await FileRetry.RunAsync(() => File.Delete(clip.Path), $"Delete clip {clip.Path}");
            _mediaProbe.DeleteCacheFor(clip.Path);
            ClipEditSidecar.Delete(Settings.LibraryFolder, clip.Path);
            ClipInfoSidecar.Delete(Settings.LibraryFolder, clip.Path);
            Settings.ClipEdits.Remove(ClipEditKey(clip.Path));
            AllClips.Remove(clip);
        }

        if (importedKeys is not null) PersistMedalImportHistory(importedKeys);
        if (steelSeriesKeys is not null) PersistSteelSeriesImportHistory(steelSeriesKeys);

        // Every currently-selected clip just got deleted above, so a plain
        // ClearSelection is correct here (not per-clip SetClipSelected) and
        // cheaper.
        ClearSelection();
        SaveSettings();
        NotifyLibraryChrome();
        return selected.Length;
    }

    public async Task DeleteClipAsync(ClipCardViewModel clip)
    {
        using var fileOperation = SpotifyProcessingPaths.TryRead(clip.Path);
        if (fileOperation is null) return;
        using var shutdownGuard = ShutdownGuard.Begin("Deleting clip");
        // Read the import keys before anything is deleted - the sidecar that carries
        // them goes below - but PERSIST the history changes only after the file is
        // actually gone. They used to be written first, so a delete that failed (a
        // locked file, say) still committed the removal: the clip stayed in the library
        // having lost its import history, and re-importing it would silently duplicate.
        // One load, not two; DeleteSelectedAsync already reads-before/persists-after.
        var info = ClipInfoSidecar.Load(Settings.LibraryFolder, clip.Path);
        var medalImportKey = info?.MedalImportKey;
        var steelSeriesImportKey = info?.SteelSeriesImportKey;

        _recentlySelfAddedPaths[clip.Path] = DateTime.UtcNow;
        // Throws on failure, so nothing below this line is committed.
        RecordingFileOwnership.ThrowIfActive(clip.Path);
            await FileRetry.RunAsync(() => File.Delete(clip.Path), $"Delete clip {clip.Path}");

        if (!string.IsNullOrWhiteSpace(medalImportKey))
        {
            var importedKeys = LoadMedalImportHistory();
            importedKeys.Remove(medalImportKey);
            PersistMedalImportHistory(importedKeys);
        }

        if (!string.IsNullOrWhiteSpace(steelSeriesImportKey))
        {
            var steelSeriesKeys = LoadSteelSeriesImportHistory();
            steelSeriesKeys.Remove(steelSeriesImportKey);
            PersistSteelSeriesImportHistory(steelSeriesKeys);
        }

        _mediaProbe.DeleteCacheFor(clip.Path);
        ClipEditSidecar.Delete(Settings.LibraryFolder, clip.Path);
        ClipInfoSidecar.Delete(Settings.LibraryFolder, clip.Path);
        Settings.ClipEdits.Remove(ClipEditKey(clip.Path));

        SaveSettings();
        RemoveClipFromLibrary(clip);
    }

    // Deleting/renaming/re-titling one clip used to call RefreshLibraryAsync,
    // which clears and re-enumerates the WHOLE library and restarts
    // hydration for every card - a full grid rebuild (lost scroll position,
    // hover state, and a re-probe of every other clip) for what's really a
    // one-card change. This just pulls the single affected card out in
    // place instead.
    private void RemoveClipFromLibrary(ClipCardViewModel clip)
    {
        RemoveClipFromLibraryCore(clip);
        NotifyLibraryChrome();
    }

    private void RemoveClipFromLibraryCore(ClipCardViewModel clip)
    {
        if (clip.IsSelected) SetClipSelected(clip, false);
        DetachClip(clip);
        AllClips.Remove(clip);
        MarkLibraryCacheDirty();
    }

    public async Task RenameClipAsync(ClipCardViewModel clip, string newTitle)
    {
        using var fileOperation = SpotifyProcessingPaths.TryRead(clip.Path);
        if (fileOperation is null) return;
        using var shutdownGuard = ShutdownGuard.Begin("Renaming clip");
        var title = newTitle?.Trim() ?? string.Empty;
        var sanitizedTitle = SanitizeFileTitle(title);
        if (string.IsNullOrWhiteSpace(sanitizedTitle)) return;

        var oldPath = clip.Path;
        var existingInfo = ClipInfoSidecar.Load(Settings.LibraryFolder, oldPath);
        // The sidecar carries what the user actually typed; only the file on
        // disk gets the substituted characters.
        var updatedInfo = existingInfo is null
            ? new ClipInfo(null, null, title)
            : existingInfo with { FileTitle = title };
        ClipInfoSidecar.Save(Settings.LibraryFolder, oldPath, updatedInfo);

        var newPath = await RenameClipFileAsync(clip, sanitizedTitle);
        SyncOpenEditorPathIfNeeded(oldPath, newPath);
        await RefreshClipInPlaceAsync(clip, newPath);
    }

    // Only the FILENAME needs to be legal - the title kept in the sidecar (and
    // shown on the card) stays exactly as it was typed, punctuation and all.
    private static string SanitizeFileTitle(string title) => ClipFileNaming.SanitizeSegment(title);

    // Renames the video file on disk, swapping just the title portion (game
    // name / custom label) while preserving whatever trailing date/time
    // suffix ClipFileNaming appended to the original filename - shared by
    // both RenameClipAsync (auto-clips/Medal imports, edits FileTitle) and
    // RenameClipTitleAsync (manual clips, edits CustomTitle), so naming a
    // clip in the Library keeps File Explorer's filename in sync either way.
    private async Task<string> RenameClipFileAsync(ClipCardViewModel clip, string sanitizedTitle, string? replacementFileName = null)
    {
        var oldPath = clip.Path;
        var oldStem = Path.GetFileNameWithoutExtension(oldPath);
        var strippedOld = ClipFileNaming.StripTimestampSuffix(oldStem);
        var suffix = oldStem[strippedOld.Length..];
        // SanitizeStem, not just SanitizeSegment: the rename path skipped the
        // reserved-device-name and length guards entirely, so renaming a clip to
        // "LPT1" or to a 400-character title produced a name File.Move would choke on.
        var newStem = ClipFileNaming.SanitizeStem(sanitizedTitle + suffix);
        var directory = Path.GetDirectoryName(oldPath) ?? Settings.LibraryFolder;
        var requestedFileName = replacementFileName ?? newStem + Path.GetExtension(oldPath);
        var requestedPath = Path.Combine(directory, requestedFileName);
        if (string.Equals(oldPath, requestedPath, StringComparison.OrdinalIgnoreCase)) return oldPath;

        var newPath = ClipFileNaming.BuildUniquePath(directory, requestedFileName);

        await FileRetry.RunAsync(() => File.Move(oldPath, newPath), $"Rename clip {oldPath} -> {newPath}");
        MoveClipSidecars(oldPath, newPath);
        _mediaProbe.MoveCacheFor(oldPath, newPath);
        return newPath;
    }

    // A rename can target the clip that's currently open in the editor -
    // without this its SelectedVideoPath would keep pointing at the
    // now-moved/renamed file. Only the identity fields are touched (path/
    // name/title), not a full OpenMedia reset, so trim/zoom/playback
    // position aren't disturbed for what's just a rename, not new media.
    private void SyncOpenEditorPathIfNeeded(string oldPath, string newPath)
    {
        if (!IsEditorVisible || !string.Equals(SelectedVideoPath, oldPath, StringComparison.OrdinalIgnoreCase)) return;

        var newName = Path.GetFileNameWithoutExtension(newPath);
        SelectedVideoPath = newPath;
        SelectedVideoName = newName;
        EditorTitle = newName;
    }

    // Save Trim bakes source effects while retaining the independent overlay.
    public async Task FinalizeSavedTrimAsync(string path)
    {
        _mediaProbe.DeleteCacheFor(path);
        // Recorded peaks describe the audio as captured. Baked volume, a short
        // trim or re-ordered streams can keep the duration check passing, so
        // the editor would draw the old waveform; decode the new file instead.
        ClipPeaksSidecar.Delete(Settings.LibraryFolder, path);
        ClipEditSidecar.ResetAfterSavedTrim(Settings.LibraryFolder, path);
        // Same reasoning as the trim above, and the same hazard: the file on disk
        // is now already cropped and already re-timed, so leaving the effects set
        // would bake them in a second time on the next export - a 2x clip saved
        // and exported would come out at 4x. Suppressed while resetting so this
        // does not restore baked effects into the reset sidecar.
        _suppressClipEditSave = true;
        try
        {
            ClipSpeed = 1;
            ClipCropMode = ClipRenderFilters.NoCrop;
            var saved = ClipEditSidecar.Load(Settings.LibraryFolder, path);
            TextEffects.Clear(); BlurEffects.Clear();
            foreach (var e in saved?.TextEffects ?? []) TextEffects.Add(e);
            foreach (var e in saved?.BlurEffects ?? []) BlurEffects.Add(e);
            NotifyTimedEffectsChanged();
        }
        finally { _suppressClipEditSave = false; }
        await AddOrUpdateLibraryClipAsync(path);
    }

    // Renames the card's own display label (shown in place of "Clip from
    // {date}" for non-auto-clip cards) - unlike RenameClipAsync above this
    // never touches FileTitle/GameDisplayName, so it can't clobber a Medal
    // import's original event title. It DOES still rename the file on disk
    // (same suffix-preserving swap as RenameClipAsync) so File Explorer's
    // filename and an already-open editor's title stay in sync with the new
    // custom label too. An empty title clears it back to "Clip from {date}"
    // and leaves the file's name alone - there's no sensible "revert" name
    // to rename it back to.
    public async Task RenameClipTitleAsync(ClipCardViewModel clip, string newCustomTitle)
    {
        using var fileOperation = SpotifyProcessingPaths.TryRead(clip.Path);
        if (fileOperation is null) return;
        var sanitized = newCustomTitle.Trim();
        var existingInfo = ClipInfoSidecar.Load(Settings.LibraryFolder, clip.Path);
        var updatedInfo = (existingInfo ?? new ClipInfo(null, null)) with
        {
            CustomTitle = string.IsNullOrWhiteSpace(sanitized) ? null : sanitized
        };

        var sanitizedForFile = string.IsNullOrWhiteSpace(sanitized) ? string.Empty : SanitizeFileTitle(sanitized);
        if (string.IsNullOrWhiteSpace(sanitizedForFile))
        {
            ClipInfoSidecar.Save(Settings.LibraryFolder, clip.Path, updatedInfo);
            // The video file itself is untouched - re-running UpdateMedia with
            // the SAME MediaFileInfo just makes the card reload the sidecar it
            // owns and re-fire its display-label bindings, no re-probe/full
            // refresh needed.
            clip.UpdateMedia(clip.Media);
            return;
        }

        var oldPath = clip.Path;
        ClipInfoSidecar.Save(Settings.LibraryFolder, oldPath, updatedInfo);
        var newPath = await RenameClipFileAsync(clip, sanitizedForFile);
        SyncOpenEditorPathIfNeeded(oldPath, newPath);
        await RefreshClipInPlaceAsync(clip, newPath);
    }

    // Batch naming differs from a normal rename: every selected clip gets a
    // filename made with its own capture timestamp and the active naming
    // scheme, and the card title mirrors the resulting filename stem. This
    // keeps a dozen clips named together distinguishable in both Explorer and
    // the library, including a collision-resolved "(2)" suffix.
    public async Task RenameClipForBatchAsync(ClipCardViewModel clip, string newTitle)
    {
        using var fileOperation = SpotifyProcessingPaths.TryRead(clip.Path);
        if (fileOperation is null) return;
        var title = newTitle.Trim();
        var sanitizedTitle = SanitizeFileTitle(title);
        if (string.IsNullOrWhiteSpace(sanitizedTitle)) return;

        var oldPath = clip.Path;
        var existingInfo = ClipInfoSidecar.Load(Settings.LibraryFolder, oldPath);
        var game = existingInfo?.GameDisplayName ?? clip.GameFilterKey;
        var timestamp = existingInfo?.CapturedAt?.LocalDateTime ?? clip.CreatedAt.LocalDateTime;
        var fileName = ClipFileNaming.BuildFileName(title, timestamp, Path.GetExtension(oldPath), Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, game);
        var newPath = await RenameClipFileAsync(clip, sanitizedTitle, fileName);
        var displayTitle = Path.GetFileNameWithoutExtension(newPath);
        var movedInfo = ClipInfoSidecar.Load(Settings.LibraryFolder, newPath) ?? existingInfo ?? new ClipInfo(game, null);
        var useFileTitle = clip.IsAutoClip || clip.IsMedalImport;
        var updatedInfo = useFileTitle
            ? movedInfo with { FileTitle = displayTitle }
            : movedInfo with { CustomTitle = displayTitle };
        ClipInfoSidecar.Save(Settings.LibraryFolder, newPath, updatedInfo);

        SyncOpenEditorPathIfNeeded(oldPath, newPath);
        await RefreshClipInPlaceAsync(clip, newPath);
    }

    // Renaming used to RemoveClipFromLibrary + AddOrUpdateLibraryClipAsync -
    // correct (the probe/thumbnail/waveform cache is keyed off the path, so
    // the moved file needs a fresh probe under its new path regardless), but
    // visibly janky: the card's whole WrapPanel container got torn down and
    // rebuilt from scratch, so it flickered out of the grid and back in a
    // moment later instead of just updating in place. Re-probing straight
    // onto the SAME ClipCardViewModel (still sitting at its same spot in
    // AllClips) gets the fresh data without ever removing it from the grid.
    private async Task RefreshClipInPlaceAsync(ClipCardViewModel clip, string newPath)
    {
        // Same self-change suppression AddOrUpdateLibraryClipAsync marks for
        // its own path - otherwise the watcher's own Renamed echo for this
        // exact move triggers a redundant full ScheduleLibraryRefresh right
        // behind it.
        _recentlySelfAddedPaths[newPath] = DateTime.UtcNow;

        clip.UpdateMedia(_mediaProbe.CreateLibraryStub(newPath));
        var probedMedia = await _mediaProbe.ProbeMetadataAsync(newPath);
        clip.UpdateMedia(probedMedia);
        _ = HydrateClipImagesAsync(clip, newPath);
    }

    /// <param name="refreshLibraryCard">
    /// False when the clip is being deleted: the re-hydrate below would re-probe a path
    /// that is about to disappear, racing the delete for the same file.
    /// </param>
    public void CloseEditor(bool refreshLibraryCard = true)
    {
        CancelWaveformLoad();
        IsPlaying = false;
        IsEditorVisible = false;
        _editorStatsSidebarPreference.Close();
        ActiveEditorSidebarSection = EditorSidebarSection.Info;
        IsVideoFullscreen = false;
        SelectedCaptureBackend = string.Empty;

        // Trim edits are saved live to the sidecar as the user drags the trim
        // handles (SaveClipEditState), but the library card's pencil icon/trimmed
        // duration only reads that sidecar via ClipCardViewModel.UpdateMedia - so
        // without this, they'd stay stale until the next full library refresh
        // (app restart or manual Refresh). Posted instead of run inline so this
        // (and its ffprobe re-hydrate) happens after the close transition has
        // already rendered, instead of stalling it.
        var editedClipPath = SelectedVideoPath;
        if (refreshLibraryCard && !string.IsNullOrWhiteSpace(editedClipPath))
        {
            Dispatcher.UIThread.Post(() => _ = AddOrUpdateLibraryClipAsync(editedClipPath));
        }

        // Cleared after the capture above, so a normal close still refreshes the card it
        // was editing. Several guards elsewhere test "IsEditorVisible && SelectedVideoPath
        // == path" to decide whether a change concerns the open clip; leaving a deleted
        // path here lets those match a file that no longer exists.
        SelectedVideoPath = string.Empty;

        // Closing the editor is the moment the app's largest caches - extracted
        // audio chunks and decoded bitmaps - become dead weight. Deferred until
        // the Library has sat idle: the trim clears those caches and does a
        // blocking compacting gen2 collection, and the next clip open usually
        // follows the close within a second or two.
        MemoryTrimmer.RequestEditorClosedTrim();
    }

    public void OpenSettings()
    {
        _wasEditorVisibleBeforeSettings = IsEditorVisible;
        // Settings goes visible BEFORE the editor goes hidden. Both raise change
        // notifications that view history samples (CurrentViewState), and doing
        // it the other way round left an instant where neither was visible -
        // which samples as Library. Opening Settings from a clip therefore
        // recorded [Library, Editor, Library, Settings], and Back landed on that
        // phantom Library entry instead of the clip. This order never leaves the
        // in-between state: the first change still samples as Editor (unchanged,
        // so nothing is recorded), and the second samples as Settings.
        IsSettingsVisible = true;
        IsEditorVisible = false;
    }

    private static readonly string[] OnboardingStepOrder =
    {
        "Capture",
        "CaptureMode",
        "Quality",
        "Audio",
        "Tracks",
        "Exclusions",
        "Startup"
    };

    public bool IsOnboardingVisible
    {
        get => _isOnboardingVisible;
        private set => SetProperty(ref _isOnboardingVisible, value);
    }

    public bool IsFirstRunOnboarding
    {
        get => _isFirstRunOnboarding;
        private set => SetProperty(ref _isFirstRunOnboarding, value);
    }

    public string OnboardingStep
    {
        get => _onboardingStep;
        private set
        {
            if (!SetProperty(ref _onboardingStep, value)) return;
            OnPropertyChanged(nameof(OnboardingStepNumber));
            OnPropertyChanged(nameof(OnboardingProgressLabel));
            OnPropertyChanged(nameof(OnboardingBackEnabled));
            OnPropertyChanged(nameof(OnboardingNextLabel));
            OnPropertyChanged(nameof(OnboardingCanContinue));
        }
    }

    public int OnboardingStepNumber => Array.IndexOf(OnboardingStepOrder, OnboardingStep) + 1;
    public int OnboardingStepCount => OnboardingStepOrder.Length;
    public string OnboardingProgressLabel => $"Step {OnboardingStepNumber} of {OnboardingStepCount}";
    public bool OnboardingBackEnabled => OnboardingStepNumber > 1;
    public string OnboardingNextLabel => OnboardingStepNumber == OnboardingStepCount ? "Finish" : "Next";
    public bool OnboardingCanContinue => OnboardingStep != "CaptureMode" || SelectedOnboardingCaptureMode is not null;
    public Task OnboardingCompletion => _onboardingCompletion?.Task ?? Task.CompletedTask;

    private static readonly string[] OnboardingCaptureModeOptions = ["Game", "Desktop", "Game (automatic)"];
    public IReadOnlyList<string> OnboardingCaptureModes => OnboardingCaptureModeOptions;

    public string? SelectedOnboardingCaptureMode
    {
        get => _selectedOnboardingCaptureMode;
        set
        {
            if (value is null || !OnboardingCaptureModeOptions.Contains(value) ||
                !SetProperty(ref _selectedOnboardingCaptureMode, value)) return;
            ReplayAutoSwitchToGameCapture = value == "Game (automatic)";
            SelectedReplayCaptureSource = value == "Game" ? "Game Capture" : "Desktop Capture";
            OnPropertyChanged(nameof(OnboardingCanContinue));
        }
    }

    public void StartOnboarding()
    {
        if (IsOnboardingVisible) return;
        IsFirstRunOnboarding = !Settings.HasSeenOnboarding;
        _onboardingCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _selectedOnboardingCaptureMode = null;
        OnPropertyChanged(nameof(SelectedOnboardingCaptureMode));
        OnboardingStep = OnboardingStepOrder[0];
        IsOnboardingVisible = true;
        // An interrupted first run must return here on the next launch.
        // Only Finish on the last step records completion.
        SaveSettings();
    }

    public void OnboardingBack()
    {
        if (!IsOnboardingVisible) return;
        var i = Array.IndexOf(OnboardingStepOrder, OnboardingStep);
        if (i > 0) OnboardingStep = OnboardingStepOrder[i - 1];
    }

    public void OnboardingNext()
    {
        if (!IsOnboardingVisible || !OnboardingCanContinue) return;
        var i = Array.IndexOf(OnboardingStepOrder, OnboardingStep);
        if (i < 0) return;
        if (i == OnboardingStepOrder.Length - 1)
        {
            FinishOnboarding();
            return;
        }

        OnboardingStep = OnboardingStepOrder[i + 1];
    }

    private void FinishOnboarding()
    {
        if (!IsOnboardingVisible || OnboardingStepNumber != OnboardingStepCount || !OnboardingCanContinue) return;
        Settings.HasSeenOnboarding = true;
        SaveSettings();
        IsOnboardingVisible = false;
        IsFirstRunOnboarding = false;
        _onboardingCompletion?.TrySetResult();
    }

    // returnToEditor: put back whatever Settings was opened over, which is right
    // for every "close Settings" affordance - the user is finished with Settings
    // and expects to be where they were. The logo button is the exception: it
    // means Library specifically, so it passes false.
    public void CloseSettings(bool returnToEditor = true)
    {
        // The test holds an open capture on the microphone. Leaving settings
        // is the clearest "done with it" signal there is, and a forgotten test
        // would otherwise keep the device busy for the rest of the session.
        StopMicTest();
        IsSettingsVisible = false;
        IsEditorVisible = returnToEditor && _wasEditorVisibleBeforeSettings && !string.IsNullOrWhiteSpace(SelectedVideoPath);
    }

    public void SetHotkey(string hotkey)
    {
        Settings.SaveReplayHotkey = hotkey;
        IsCapturingHotkey = false;
        OnPropertyChanged(nameof(HotkeyDisplay));
        SaveSettings();
    }

    public void SetFullSessionHotkey(string hotkey)
    {
        Settings.FullSessionHotkey = hotkey;
        IsCapturingHotkey = false;
        OnPropertyChanged(nameof(FullSessionHotkeyDisplay));
        SaveSettings();
    }

    public void AddExcludedProcess(string processName)
    {
        var normalized = Path.GetFileName(processName.Trim());
        if (string.IsNullOrWhiteSpace(normalized)) return;
        if (!normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) normalized += ".exe";
        if (Settings.GameAudioExcludedProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase)) return;
        Settings.GameAudioExcludedProcesses.Add(normalized);
        ExcludedProcesses.Add(normalized);
        SaveSettings();
    }

    public void AddSelectedProcessExclusion()
    {
        if (SelectedProcessExclusion is null) return;
        AddExcludedProcess(SelectedProcessExclusion.Name);
    }

    public void RemoveExcludedProcess(string processName)
    {
        Settings.GameAudioExcludedProcesses.RemoveAll(item => string.Equals(item, processName, StringComparison.OrdinalIgnoreCase));
        ExcludedProcesses.Remove(processName);
        SaveSettings();
    }

    public string NewCustomGameExecutable
    {
        get => _newCustomGameExecutable;
        set => SetProperty(ref _newCustomGameExecutable, value);
    }

    public string NewCustomGameDisplayName
    {
        get => _newCustomGameDisplayName;
        set => SetProperty(ref _newCustomGameDisplayName, value);
    }

    public string GameSearchText
    {
        get => _gameSearchText;
        set
        {
            if (!SetProperty(ref _gameSearchText, value)) return;
            ApplyGameSearchFilter();
        }
    }

    public event EventHandler? GameCatalogChanged;

    // Settings > Overlays' preview button. The badge lives in the window layer,
    // so the view raises this rather than the ViewModel showing anything.
    public event EventHandler? OverlayPreviewRequested;
    public event EventHandler? RecordingOverlayPreviewRequested;

    public void RequestOverlayPreview() => OverlayPreviewRequested?.Invoke(this, EventArgs.Empty);
    public void RequestRecordingOverlayPreview() => RecordingOverlayPreviewRequested?.Invoke(this, EventArgs.Empty);

    // Raised for a clip that is genuinely NEW to the library, not for the
    // re-adds AddOrUpdateLibraryClipAsync also handles (an edit saved over an
    // existing file, the refresh after the editor closes).
    public event EventHandler<ClipCardViewModel>? ClipAdded;

    // Settings > Game Detection's "excluded from detection" list - mirrors
    // Settings.IgnoredGameExecutables so removals from the settings page and
    // additions from the header's detected-game flyout stay in sync.
    public ObservableCollection<IgnoredGameRowViewModel> IgnoredGameExecutableRows { get; } = new();

    public void SyncIgnoredGameExecutableRows()
    {
        IgnoredGameExecutableRows.Clear();
        // Excluding a game never deletes its GameCaptureOverride (RemoveGame
        // only appends to the ignore list), so the friendly name/exe are still
        // there to look up - the key itself must stay on screen nowhere.
        var rows = Settings.IgnoredGameExecutables.Select(key =>
        {
            var overrideEntry = Settings.GameCaptureOverrides.FirstOrDefault(g => string.Equals(g.ExecutableName, key, StringComparison.OrdinalIgnoreCase));
            var displayName = string.IsNullOrWhiteSpace(overrideEntry?.DisplayName) ? key : overrideEntry.DisplayName;
            var processName = string.IsNullOrWhiteSpace(overrideEntry?.ProcessName) || string.Equals(overrideEntry.ProcessName, key, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : overrideEntry.ProcessName;
            return new IgnoredGameRowViewModel(key, displayName, processName);
        });
        var orderedRows = rows.OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < orderedRows.Count; i++)
        {
            orderedRows[i].ShowDivider = i < orderedRows.Count - 1;
            IgnoredGameExecutableRows.Add(orderedRows[i]);
        }
        OnPropertyChanged(nameof(HasIgnoredGameExecutables));
    }

    public bool HasIgnoredGameExecutables => Settings.IgnoredGameExecutables.Count > 0;

    public void AddIgnoredGameExecutable(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName)) return;
        if (Settings.IgnoredGameExecutables.Contains(executableName, StringComparer.OrdinalIgnoreCase)) return;
        Settings.IgnoredGameExecutables.Add(executableName);
        SaveSettings();
        SyncIgnoredGameExecutableRows();
        RebuildGameCaptureRows();
        GameCatalogChanged?.Invoke(this, EventArgs.Empty);
        AppLog.Info($"Game detection: user excluded {executableName}.");
    }

    public void RemoveIgnoredGameExecutable(string executableName)
    {
        if (Settings.IgnoredGameExecutables.RemoveAll(name => string.Equals(name, executableName, StringComparison.OrdinalIgnoreCase)) == 0) return;
        SaveSettings();
        SyncIgnoredGameExecutableRows();
        RebuildGameCaptureRows();
        GameCatalogChanged?.Invoke(this, EventArgs.Empty);
        AppLog.Info($"Game detection: user un-excluded {executableName}.");
    }

    private string _gameAdditionError = string.Empty;
    public string GameAdditionError
    {
        get => _gameAdditionError;
        private set => SetProperty(ref _gameAdditionError, value);
    }

    private bool RejectSoftware(string? path = null, string? executable = null, string? key = null)
    {
        var rejected = StandaloneGameClassifier.IsExcluded(path, executable) || _steamGames.IsSoftware(path, executable, key);
        GameAdditionError = rejected ? "This application is software, not a game. It cannot be added to game detection." : string.Empty;
        return rejected;
    }

    private bool IsSoftwareSetting(GameCaptureOverride entry) =>
        _steamGames.IsSoftware(executableName: entry.ProcessName, detectionKey: entry.ExecutableName);

    private void SteamClassificationChanged() => Dispatcher.UIThread.Post(() =>
    {
        RebuildGameCaptureRows();
        RebuildCustomGameTabs();
        foreach (var process in GameCandidateProcesses.Where(p => !IsGameCandidate(p)).ToArray())
            GameCandidateProcesses.Remove(process);
        if (SelectedGameProcess is { } selected && !GameCandidateProcesses.Contains(selected)) SelectedGameProcess = null;
    });

    public void AddCustomGame()
    {
        if (RejectSoftware(NewCustomGameExecutable.Trim())) return;
        var exe = Path.GetFileName(NewCustomGameExecutable.Trim());
        if (string.IsNullOrWhiteSpace(exe)) return;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";
        if (!Path.IsPathFullyQualified(NewCustomGameExecutable) && RejectSoftware(executable: exe)) return;
        if (string.IsNullOrWhiteSpace(NewCustomGameDisplayName)) return;
        var fullPath = Path.IsPathFullyQualified(NewCustomGameExecutable) ? Path.GetFullPath(NewCustomGameExecutable) : null;
        var key = fullPath is null ? exe : "standalone:" + Guid.NewGuid().ToString("N");
        Settings.GameCaptureOverrides.RemoveAll(g => fullPath is not null
            ? string.Equals(g.ExecutablePath, fullPath, StringComparison.OrdinalIgnoreCase)
            : string.Equals(g.ExecutableName, exe, StringComparison.OrdinalIgnoreCase));
        Settings.GameCaptureOverrides.Add(new GameCaptureOverride
        {
            ExecutableName = key,
            DisplayName = NewCustomGameDisplayName.Trim(),
            ProcessName = exe,
            ExecutablePath = fullPath,
            InstallationId = fullPath is null ? null : key,
            Origin = "UserCustom"
        });
        NewCustomGameExecutable = string.Empty;
        NewCustomGameDisplayName = string.Empty;
        SaveSettings();
        RebuildGameCaptureRows();
        GameCatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddGameDiscoveryFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        var full = Path.GetFullPath(folder);
        if (Settings.GameDiscoveryFolders.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
        Settings.GameDiscoveryFolders.Add(full); GameDiscoveryFolders.Add(full); SaveSettings();
        _ = ScanGameFoldersAsync();
    }

    public void RemoveGameDiscoveryFolder(string folder)
    {
        Settings.GameDiscoveryFolders.RemoveAll(x => string.Equals(x, folder, StringComparison.OrdinalIgnoreCase));
        GameDiscoveryFolders.Remove(folder); SaveSettings();
    }

    public async Task ScanGameFoldersAsync()
    {
        if (_gameDiscoveryCts is not null) return;
        _gameDiscoveryCts = new CancellationTokenSource(); OnPropertyChanged(nameof(IsScanningGameFolders));
        try
        {
            GameDiscoveryStatus = "Scanning game folders...";
            var rows = await new StandaloneGameDiscovery().ScanAsync(Settings.GameDiscoveryFolders, _gameDiscoveryCts.Token);
            foreach (var (path, classification) in rows)
            {
                if (Settings.IgnoredStandaloneGamePaths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                if (Settings.GameCaptureOverrides.Any(x => string.Equals(x.ExecutablePath, path, StringComparison.OrdinalIgnoreCase))) continue;
                if (classification.Kind == StandaloneClassificationKind.RecognizedGame) AddDiscoveredGame(path, classification.DisplayName, classification.Reason);
                else if (!DiscoveredGameReviews.Any(x => string.Equals(x.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)))
                    DiscoveredGameReviews.Add(new DiscoveredGameRowViewModel(path, classification.DisplayName, classification.Reason));
            }
            GameDiscoveryStatus = $"Scan complete. {rows.Count} game candidate(s).";
            OnPropertyChanged(nameof(HasDiscoveredGameReviews));
        }
        catch (OperationCanceledException) { GameDiscoveryStatus = "Scan cancelled."; }
        finally { _gameDiscoveryCts.Dispose(); _gameDiscoveryCts = null; OnPropertyChanged(nameof(IsScanningGameFolders)); }
    }

    public void CancelGameFolderScan() => _gameDiscoveryCts?.Cancel();

    public void AddDiscoveredGame(DiscoveredGameRowViewModel row)
    {
        AddDiscoveredGame(row.ExecutablePath, row.DisplayName, row.Reason); DiscoveredGameReviews.Remove(row); OnPropertyChanged(nameof(HasDiscoveredGameReviews));
    }

    public void IgnoreDiscoveredGame(DiscoveredGameRowViewModel row)
    {
        if (!Settings.IgnoredStandaloneGamePaths.Contains(row.ExecutablePath, StringComparer.OrdinalIgnoreCase)) Settings.IgnoredStandaloneGamePaths.Add(row.ExecutablePath);
        DiscoveredGameReviews.Remove(row); SaveSettings(); OnPropertyChanged(nameof(HasDiscoveredGameReviews));
    }

    private void AddDiscoveredGame(string path, string name, string reason)
    {
        var sameName = Settings.GameCaptureOverrides.Where(x => string.Equals(x.DisplayName, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sameName.Length > 0)
        {
            var parent = Directory.GetParent(Path.GetDirectoryName(path) ?? string.Empty)?.Name;
            if (!string.IsNullOrWhiteSpace(parent)) name += " (" + parent + ")";
            if (Settings.GameCaptureOverrides.Any(x => string.Equals(x.DisplayName, name, StringComparison.OrdinalIgnoreCase))) name += " " + Guid.NewGuid().ToString("N")[..6];
        }
        var id = "standalone:" + Guid.NewGuid().ToString("N");
        Settings.GameCaptureOverrides.Add(new GameCaptureOverride { ExecutableName = id, DisplayName = name, ProcessName = Path.GetFileName(path), ExecutablePath = path, InstallationId = id, DetectionReason = reason, Origin = "Standalone" });
        SaveSettings(); RebuildGameCaptureRows(); GameCatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddGameFromProcess()
    {
        if (SelectedGameProcess is not { Name.Length: > 0 } process) return;
        if (RejectSoftware(process.Path, process.Name)) return;
        NewCustomGameExecutable = string.IsNullOrWhiteSpace(process.Path) ? process.Name : process.Path;
        NewCustomGameDisplayName = string.IsNullOrWhiteSpace(process.WindowTitle)
            ? Path.GetFileNameWithoutExtension(process.Name)
            : process.WindowTitle;
        AddCustomGame();
        GameCandidateProcesses.Remove(process);
        SelectedGameProcess = null;
    }

    // Excluding an executable makes removal stick, so a running game does not
    // reappear in settings on its next detection pass.
    public void RemoveGame(GameBackendRowViewModel row)
    {
        if (row.IsCustom)
        {
            Settings.GameCaptureOverrides.RemoveAll(g => string.Equals(g.ExecutableName, row.ExecutableName, StringComparison.OrdinalIgnoreCase));
            SaveSettings();
            RebuildGameCaptureRows();
            GameCatalogChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        AddIgnoredGameExecutable(row.ExecutableName);
    }


    // ---- Custom Game Settings -------------------------------------------
    // Per-game overrides of the recording settings. The tab strip is the added
    // games; the panel below it belongs to whichever tab is selected.

    public ObservableCollection<CustomGameTabViewModel> CustomGameTabs { get; } = new();

    private CustomGameTabViewModel? _selectedCustomGameTab;
    private string _customGameSearchText = string.Empty;

    public CustomGameTabViewModel? SelectedCustomGameTab
    {
        get => _selectedCustomGameTab;
        set
        {
            if (ReferenceEquals(_selectedCustomGameTab, value)) return;
            if (_selectedCustomGameTab is not null) _selectedCustomGameTab.IsSelected = false;
            _selectedCustomGameTab = value;
            if (_selectedCustomGameTab is not null) _selectedCustomGameTab.IsSelected = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedCustomGame));
        }
    }

    public bool HasSelectedCustomGame => SelectedCustomGameTab is not null;

    // ---- Discord Rich Presence ------------------------------------------
    // What the status is describing right now. Kept so the elapsed timer only
    // restarts when the activity actually changes - re-sending the same kind
    // with a fresh start time would make Discord show a clock that resets
    // every time anything in the app moved.
    private string _discordActivityKind = string.Empty;
    private DateTime _discordActivityStartedUtc = DateTime.UtcNow;
    // Per-game, and zeroed whenever the played game changes - see
    // DiscordClipTally for why it keys on the game name and not the kind above.
    private readonly ClypDat.App.Services.DiscordClipTally _clipTally = new();
    private string? _discordGameImageFor;
    private string? _discordGameImageUrl;
    private string? _discordGameProfileUrl;
    private readonly XboxActivityService _xboxActivity = new();
    private readonly SpotifyNowPlayingService _spotify = new();
    private readonly SpotifyPlaybackHistory _spotifyHistory = new();
    public void PinSpotifySave(Guid id) => _spotifyHistory.Pin(id.ToString());
    public void ReleaseSpotifySave(Guid id) => _spotifyHistory.Release(id.ToString());
    private SpotifyNowPlaying _spotifySnapshot = SpotifyNowPlaying.Disconnected;
    private readonly ClypDatAccountActivityService _clypDatAccount = new();
    private XboxActivitySnapshot _xboxSnapshot = XboxActivitySnapshot.Disconnected;
    private XboxActivitySnapshot _clypDatSnapshot = XboxActivitySnapshot.Disconnected;

    private XboxActivitySnapshot EffectiveXboxSnapshot => _clypDatSnapshot.IsConnected ? _clypDatSnapshot : _xboxSnapshot;

    public bool SpotifyIsConnected => _spotifySnapshot.IsConnected;

    public bool SpotifyOverlayEnabled
    {
        get => Settings.SpotifyOverlayEnabled;
        set
        {
            if (Settings.SpotifyOverlayEnabled == value) return;
            Settings.SpotifyOverlayEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            RaiseSpotifyOverlayPreviewChanged();
        }
    }

    public bool SpotifyOverlayDynamicBackground
    {
        get => Settings.SpotifyOverlayDynamicBackground;
        set
        {
            if (Settings.SpotifyOverlayDynamicBackground == value) return;
            Settings.SpotifyOverlayDynamicBackground = value;
            SaveSettings();
            OnPropertyChanged();
            RaiseSpotifyOverlayPreviewChanged();
        }
    }

    private string _selectedSpotifyOverlayPosition = string.Empty;
    public string SelectedSpotifyOverlayPosition
    {
        get => _selectedSpotifyOverlayPosition;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _selectedSpotifyOverlayPosition) return;
            _selectedSpotifyOverlayPosition = value;
            Settings.SpotifyOverlayPosition = value;
            SaveSettings();
            OnPropertyChanged();
            RaiseSpotifyOverlayPreviewChanged();
        }
    }
    /// <summary>The user has set up their own Spotify app to sign in with.</summary>
    public bool SpotifyHasOwnApp => _spotify.IsConfigured;
    public string SpotifyOwnAppClientId => _spotify.ClientId ?? string.Empty;

    /// <summary>Where the song comes from, in a line.</summary>
    public string SpotifyAccountStatus => !_spotifySnapshot.IsConnected
        ? "Off"
        : _spotify.IsAccountConnected
            ? string.IsNullOrWhiteSpace(_spotify.AccountName) ? "Signed in with Spotify" : $"Signed in with Spotify as {_spotify.AccountName}"
            : _spotify.IsLocalAvailable
                ? "Reading the Spotify app on this PC - no sign-in needed"
                : "Open the Spotify app on this PC to show your songs";

    /// <summary>
    /// Something the user should know: an account Spotify refused, a sign-in
    /// that was cancelled or failed, a disconnect from the website. The source
    /// line above still says what is being read.
    /// </summary>
    public string SpotifyNotice => _spotifySnapshot.Error ?? string.Empty;
    public bool SpotifyHasNotice => !string.IsNullOrWhiteSpace(SpotifyNotice);
    public bool SpotifyAccountConnected => _spotify.IsAccountConnected;

    /// <summary>
    /// The now-playing line. A connected account with an idle player is its own
    /// state and says so - it is not an error, and it is not silence either.
    /// </summary>
    public string SpotifyNowPlayingLabel => !_spotifySnapshot.IsConnected
        ? "Connect to show the track playing over your clips."
        : string.IsNullOrWhiteSpace(_spotifySnapshot.Track)
            ? "Nothing playing"
            : _spotifySnapshot.IsPlaying ? _spotifySnapshot.Label : $"{_spotifySnapshot.Label} (paused)";

    /// <summary>
    /// "1:12 / 3:48" while something is playing, the track length alone when it
    /// is not. Driven by a one-second tick rather than by the poll: the poll
    /// samples where the track is, and a line that only moved when a request
    /// came back read as a stuck clock between samples.
    /// </summary>
    public string SpotifyTrackLength
    {
        get
        {
            if (_spotifySnapshot.Duration is not { } duration) return string.Empty;
            var length = ClipDurationFormatter.Format(duration);
            return _spotifySnapshot.ProgressNow is { } progress && _spotifySnapshot.IsPlaying
                ? $"{ClipDurationFormatter.Format(progress)} / {length}"
                : length;
        }
    }

    public bool SpotifyHasTrack => _spotifySnapshot.IsConnected && !string.IsNullOrWhiteSpace(_spotifySnapshot.Track);

    /// <summary>
    /// Turns Spotify on. No browser and no account: the song is read from the
    /// Spotify app on this PC, which works for anyone. Signing in with Spotify
    /// is a separate, advanced step through the user's own Spotify app
    /// (<see cref="SignInSpotifyAsync"/>).
    /// </summary>
    public void ConnectSpotify()
    {
        if (!_spotify.Enable()) return;
        EnableSpotifyAudioAfterConnect();
        _spotifySnapshot = _spotify.Snapshot;
        RaiseSpotifyStatusChanged();
    }

    /// <summary>
    /// Advanced, optional Spotify sign-in through the user's own Spotify app:
    /// Spotify's own covers, and Spotify playing on another device. Null uses
    /// the Client ID already set up. The ID is saved once a sign-in with it
    /// works, so a mistyped one is never kept.
    /// </summary>
    public async Task<bool> SignInSpotifyAsync(string? clientId = null)
    {
        var id = SpotifyNowPlayingService.NormaliseClientId(clientId ?? Settings.SpotifyClientId);
        var wasEnabled = _spotify.IsEnabled;
        SpotifyConnectBusy = true;
        try
        {
            var signedIn = await _spotify.SignInAsync(id ?? clientId ?? string.Empty).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Signing in turns Spotify on too, if it was off.
                if (!wasEnabled && _spotify.IsEnabled) EnableSpotifyAudioAfterConnect();
                if (signedIn)
                {
                    AppLog.Info("Spotify: signed in through the user's own Spotify app.");
                    Settings.SpotifyClientId = id;
                    SaveSettings();
                }
                _spotifySnapshot = _spotify.Snapshot;
                RaiseSpotifyStatusChanged();
            });
            return signedIn;
        }
        finally { SpotifyConnectBusy = false; }
    }

    public void CancelSpotifySignIn() => _spotify.CancelSignIn();

    /// <summary>Signs out and forgets the user's own Spotify app. This PC is still read.</summary>
    public void ForgetSpotifyOwnApp()
    {
        _spotify.SignOutAccount();
        _spotify.ClientId = null;
        Settings.SpotifyClientId = null;
        SaveSettings();
        _spotifySnapshot = _spotify.Snapshot;
        RaiseSpotifyStatusChanged();
    }

    /// <summary>Forgets the Spotify account; keeps reading the app on this PC.</summary>
    public void SignOutSpotifyAccount()
    {
        _spotify.SignOutAccount();
        _spotifySnapshot = _spotify.Snapshot;
        RaiseSpotifyStatusChanged();
    }

    // Belt-and-braces, the same way LinkClypDatAccountAsync does not rely
    // solely on the service's own Changed event: Publish() suppresses Changed
    // when the new snapshot reads as unchanged from the last one it saw.
    private void RaiseSpotifyStatusChanged()
    {
        OnPropertyChanged(nameof(SpotifyIsConnected));
        OnPropertyChanged(nameof(SpotifyAccountConnected));
        OnPropertyChanged(nameof(SpotifyAccountStatus));
        OnPropertyChanged(nameof(SpotifyNotice));
        OnPropertyChanged(nameof(SpotifyHasNotice));
        OnPropertyChanged(nameof(SpotifyNowPlayingLabel));
        OnPropertyChanged(nameof(SpotifyTrackLength));
        OnPropertyChanged(nameof(SpotifyHasTrack));
        OnPropertyChanged(nameof(SpotifyOverlayPreviewText));
        OnPropertyChanged(nameof(SpotifySignInEnabled));
        OnPropertyChanged(nameof(SpotifyHasOwnApp));
        OnPropertyChanged(nameof(SpotifyOwnAppClientId));
        OnPropertyChanged(nameof(SpotifyCanSignIn));
        UpdateSpotifyProgressTimer();
    }

    private void EnableSpotifyAudioAfterConnect()
    {
        const string spotify = "Spotify";
        var volume = Settings.AdditionalAudioProcesses
            .Where(pair => AudioProcessIdentity.Equals(pair.Key, spotify))
            .Select(pair => pair.Value)
            .DefaultIfEmpty(100)
            .First();
        foreach (var alias in Settings.AdditionalAudioProcesses.Keys
                     .Where(name => AudioProcessIdentity.Equals(name, spotify))
                     .ToArray())
        {
            Settings.AdditionalAudioProcesses.Remove(alias);
        }

        Settings.AdditionalAudioProcesses[AudioProcessIdentity.Normalize(spotify)] = volume;
        Settings.SpotifyEnabled = true;
        UpdateReplayQualityRestartRequired();
        SaveSettings();
        _ = RefreshOpenProcessesAsync();
    }
    public void DisconnectSpotify()
    {
        _spotify.Disconnect();
        Settings.SpotifyEnabled = false;
        SaveSettings();
        _spotifySnapshot = _spotify.Snapshot;
        RaiseSpotifyStatusChanged();
    }

    // Ticks only while a track is actually playing, and only to move one label.
    private DispatcherTimer? _spotifyProgressTimer;

    private void UpdateSpotifyProgressTimer()
    {
        var wanted = _spotifySnapshot is { IsConnected: true, IsPlaying: true, Duration: not null };
        if (wanted && _spotifyProgressTimer is null)
        {
            _spotifyProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _spotifyProgressTimer.Tick += (_, _) =>
            {
                // Re-read rather than extrapolate from the snapshot this view
                // model was last handed. The service only raises Changed when
                // the track, the playing state or the error changes - a seek
                // changes none of those - so a position scrubbed backwards or
                // skipped forwards never reached here, and the elapsed time
                // carried on counting up from wherever it last was told.
                _spotifySnapshot = _spotify.Snapshot;
                OnPropertyChanged(nameof(SpotifyTrackLength));
            };
            _spotifyProgressTimer.Start();
        }
        else if (!wanted && _spotifyProgressTimer is not null)
        {
            _spotifyProgressTimer.Stop();
            _spotifyProgressTimer = null;
        }
    }

    // Recorded source history is materialized before queued processing.
    private readonly SpotifyPostSaveCoordinator _spotifyPostSave = new();
    private readonly CancellationTokenSource _spotifyPostSaveCancellation = new();

    internal Task<SpotifyOverlayOutcome> ProcessSavedClipAsync(string clipPath, string? saveId,
        Func<Task> releaseReaders, bool retry = false)
    {
        // Keep playback and artwork separate from the recording. Export/Share
        // composites this editable layer using the clip's current placement.
        var library = Settings.LibraryFolder;
        // A save id identifies a newly recorded clip. Snapshot the user default
        // before post-save work can be delayed or retried; old/recovered clips
        // keep their legacy configured anchor until explicitly edited.
        if (saveId is not null && ClipEditSidecar.Load(library, clipPath) is null && Settings.SpotifyOverlayDefaultTransform is { } defaultTransform)
            ClipEditSidecar.Save(library, clipPath, new ClipEditSettings { SpotifyOverlayTransform = defaultTransform });
        var source = SpotifySourceWindow.Load(library, clipPath);
        var timeline = SpotifyTimelineSidecar.Load(library, clipPath);
        if (timeline is null && source is not null)
        {
            timeline = _spotifyHistory.Materialize(source);
            SpotifyTimelineSidecar.Save(library, clipPath, timeline.Samples);
        }
        _spotifyHistory.Release(saveId);
        var job = _spotifyPostSave.RunAsync(clipPath, saveId, retry, releaseReaders, async token =>
        {
            var result = SpotifyOverlayOutcome.Skipped;
            try
            {
                if (timeline is not null)
                {
                    // Covers read from the Spotify app on this PC first: they
                    // are already on disk, and cover every song the account
                    // (if any) gave no URL for.
                    timeline = await SpotifyCoverArtStore.ImportLocalArtAsync(library, timeline, token);
                    timeline = await SpotifyCoverArtStore.FetchTimelineAsync(library, clipPath, timeline, token);
                    SpotifyTimelineSidecar.Save(library, clipPath, timeline.Samples);
                    var first = timeline.Samples.FirstOrDefault(item => item.Available);
                    var info = ClipInfoSidecar.Load(library, clipPath);
                    if (first is not null && info is not null) ClipInfoSidecar.Save(library, clipPath, info with {
                        SpotifyTrack = first.Track, SpotifyArtist = first.Artist, SpotifyAlbum = first.Album,
                        SpotifyDurationMs = first.DurationMs, SpotifyProgressMs = first.ProgressMs, SpotifyArtPath = first.ArtPath });
                }
            }
            // Only ClypDat closing cancels; an art download timing out is a
            // failed Spotify step like any other.
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return SpotifyOverlayOutcome.Cancelled; }
            catch (Exception error) { AppLog.Error($"Spotify overlay post-save: {clipPath}", error); result = SpotifyOverlayOutcome.Failed; }

            // The card's metadata does not depend on the Spotify work above:
            // cover art that could not be fetched must not leave the clip
            // unopenable.
            try
            {
                await AddOrUpdateLibraryClipAsync(clipPath, hydrateImages: false);
                var card = AllClips.FirstOrDefault(c => string.Equals(c.Path, clipPath, StringComparison.OrdinalIgnoreCase));
                if (card is not null) await HydrateClipImagesAsync(card, clipPath);
                if (string.Equals(SelectedVideoPath, clipPath, StringComparison.OrdinalIgnoreCase))
                {
                    var info = ClipInfoSidecar.Load(library, clipPath);
                    if (info is not null)
                    {
                        _selectedSpotifyTrack = info.SpotifyTrack;
                        _selectedSpotifyArtist = info.SpotifyArtist;
                        _selectedSpotifyAlbum = info.SpotifyAlbum;
                        _selectedSpotifyDurationMs = info.SpotifyDurationMs;
                        _selectedSpotifyProgressMs = info.SpotifyProgressMs;
                        _selectedSpotifyArtPath = SpotifyCoverArtStore.TrustedArtPath(library, clipPath, info.SpotifyArtPath) ?? SpotifyCoverArtStore.Existing(library, clipPath);
                    }
                    // A prior burn may have completed before its sidecar was
                    // written. Never clear provenance already found by ffprobe.
                    _selectedSpotifyOverlayBurned |= info?.SpotifyOverlayBurned == true || card?.Media.SpotifyOverlayBurned == true;
                    _selectedHasSpotifyTimeline = timeline?.Samples.Any(sample => sample.Available) == true;
                    RefreshSelectedSpotifyOverlayLane();
                    OnPropertyChanged(nameof(SelectedSpotifyLabel));
                    OnPropertyChanged(nameof(SelectedHasSpotifyTrack));
                    OnPropertyChanged(nameof(SpotifyOverlayPreviewText));
                    RefreshSpotifyOverlayLayerState();
                    RaiseSpotifyOverlayPreviewChanged();
                }
            }
            catch (OperationCanceledException) { result = SpotifyOverlayOutcome.Cancelled; }
            catch (Exception error) { AppLog.Error($"Library update after save: {clipPath}", error); result = SpotifyOverlayOutcome.Failed; }
            return result;
        }, _spotifyPostSaveCancellation.Token);
        _ = AddOrUpdateLibraryClipAsync(clipPath, hydrateImages: false, hydrateMetadata: false);
        // The stub card above always gets its metadata, whatever the post-save
        // job did: skipped, failed, cancelled, or never ran its body at all (a
        // duplicate completion, or releasing the readers failed).
        _ = PostSaveMetadata.EnsureAfterAsync(job,
            () => _spotifyPostSaveCancellation.IsCancellationRequested || FindLibraryClip(clipPath)?.IsHydrated != false,
            () => AddOrUpdateLibraryClipAsync(clipPath, hydrateImages: false));
        return job;
    }

    private ClipCardViewModel? FindLibraryClip(string path) =>
        AllClips.FirstOrDefault(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase));

    public bool IsSelectedSpotifyProcessing => SpotifyProcessingPaths.IsProcessing(SelectedVideoPath);

    private void SpotifyProcessingChanged(string path) => Dispatcher.UIThread.Post(() =>
    {
        foreach (var clip in AllClips.Where(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)))
            clip.RefreshSpotifyProcessing();
        OnPropertyChanged(nameof(IsSelectedSpotifyProcessing));
    });

    private void SpotifyChanged(object? sender, SpotifyNowPlaying snapshot)
    {
        _spotifySnapshot = snapshot;
        Dispatcher.UIThread.Post(RaiseSpotifyStatusChanged);
    }

    public string XboxConnectionStatus => EffectiveXboxSnapshot.Error ?? (EffectiveXboxSnapshot.IsConnected ? "Connected" : "Not connected");
    public string XboxCurrentTitle => EffectiveXboxSnapshot.CurrentTitle ?? "No active Xbox game";
    public bool XboxIsConnected => EffectiveXboxSnapshot.IsConnected;
    public string ClypDatAccountStatus => _clypDatAccount.ConnectionCode is not null
        ? "Check the code in your browser matches this one, then press Link this PC there."
        : _clypDatAccount.IsAuthenticated
        ? _clypDatSnapshot.IsConnected ? "Connected" : "Connected. No Xbox account linked."
        : (_clypDatSnapshot.ServerUnavailable ? null : _clypDatSnapshot.Error)
            ?? "Sign in through your browser. New to ClypDat? You can make an account there.";
    public string ClypDatXboxStatus => _clypDatSnapshot.IsConnected ? "Linked through ClypDat" : "No Xbox account linked.";
    public bool ClypDatAccountIsConnected => _clypDatAccount.IsAuthenticated;
    internal Task<string> GetDiagnosticUploadTokenAsync(CancellationToken cancellationToken) =>
        _clypDatAccount.GetSupportTokenAsync(cancellationToken);
    internal Task<string> GetClipHostingTokenAsync(CancellationToken cancellationToken) =>
        _clypDatAccount.GetAccessTokenAsync("Sign in to your ClypDat account in Settings to share clips as links.", cancellationToken);
    // Null while plans are not offered to the signed-in account, which hides
    // everything about sharing clips as links.
    internal ClipPlan? ClipPlan => _clypDatAccount.IsAuthenticated ? _clypDatSnapshot.Plan : null;
    public bool ClipLinksOffered => ClipPlan is not null;
    internal void NoteClipStorageChange(long deltaBytes) => _clypDatAccount.AdjustPlanUsage(deltaBytes);
    public string ClypDatPairingCode => _clypDatAccount.ConnectionCode ?? string.Empty;
    public bool ClypDatPairingCodeVisible => _clypDatAccount.ConnectionCode is not null;
    public bool ClypDatXboxIsLinked => _clypDatSnapshot.IsConnected;
    public string DiscordAccountStatus => _clypDatSnapshot.DiscordConnected ? "Connected" : "Not connected";
    public bool DiscordAccountIsConnected => _clypDatSnapshot.DiscordConnected;
    // One button now: the site handles "not signed in yet" itself, so the old
    // "Create or sign in" step that had to come first is gone.
    public bool ClypDatAccountCanLink => !_clypDatAccount.IsAuthenticated && !ClypDatLinkBusy;
    // The "add an account" and "linked accounts" cards each render an empty
    // titled box once every provider has moved to the other one, so both ask
    // whether they still have a row to show before drawing themselves. Spotify
    // has a card of its own - it needs no ClypDat account.
    public bool HasAccountsToAdd => !_clypDatSnapshot.DiscordConnected || !_clypDatSnapshot.IsConnected;
    public bool HasLinkedAccounts => _clypDatSnapshot.DiscordConnected || _clypDatSnapshot.IsConnected;

    // The account card shows the Discord name and picture. The site sends a
    // profile only for accounts with Discord linked; anyone else keeps the
    // plain ClypDat card, and so does everyone while the picture downloads.
    public string ClypDatAccountTitle => ClypDatAccountIsConnected && !string.IsNullOrWhiteSpace(_clypDatSnapshot.ProfileName)
        ? _clypDatSnapshot.ProfileName!
        : "ClypDat";
    private AnimatedAvatar? _clypDatAvatar;
    private string? _clypDatAvatarUrl;
    public AnimatedAvatar? ClypDatAvatar => ClypDatAccountIsConnected ? _clypDatAvatar : null;
    public bool ClypDatHasAvatar => ClypDatAvatar is not null;
    // Unlinking can fail for a reason only the site knows - removing the last
    // sign-in method is refused there, not here - so the message it returns
    // needs somewhere on the page to appear.
    public string ClypDatAccountError => _clypDatSnapshot.Error ?? string.Empty;
    // Unlinking is a round trip to clypdat.xyz and back, so the button that
    // started it says so. Per provider rather than one shared flag: the rows sit
    // next to each other, and a single flag would spin all of them.
    private bool _discordUnlinkBusy;
    private bool _xboxUnlinkBusy;
    private bool _spotifyConnectBusy;
    private bool _clypDatLinkBusy;
    public bool DiscordUnlinkBusy { get => _discordUnlinkBusy; private set { if (_discordUnlinkBusy == value) return; _discordUnlinkBusy = value; OnPropertyChanged(); } }
    public bool XboxUnlinkBusy { get => _xboxUnlinkBusy; private set { if (_xboxUnlinkBusy == value) return; _xboxUnlinkBusy = value; OnPropertyChanged(); } }
    public bool SpotifyConnectBusy
    {
        get => _spotifyConnectBusy;
        private set
        {
            if (_spotifyConnectBusy == value) return;
            _spotifyConnectBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SpotifySignInEnabled));
        }
    }
    public bool SpotifyPolicyBlocked => NoticeBoardService.IsBlocked("pause-spotify");
    public PolicyPause? SpotifyPolicyPause => PolicyPauseFor("Spotify", "pause-spotify");
    public bool SpotifyConnectEnabled => !SpotifyPolicyBlocked;
    public bool SpotifySignInEnabled => !SpotifyConnectBusy && !SpotifyPolicyBlocked;
    // Set up but signed out: the card's Sign in button.
    public bool SpotifyCanSignIn => SpotifyHasOwnApp && !SpotifyAccountConnected;
    // The browser handoff (RunBrowserHandoffAsync) can take a while when the
    // user has to sign in first - this is what lets the button say so instead
    // of sitting there looking unclicked.
    public bool ClypDatLinkBusy
    {
        get => _clypDatLinkBusy;
        private set
        {
            if (_clypDatLinkBusy == value) return;
            _clypDatLinkBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClypDatAccountCanLink));
        }
    }
    public bool ClypDatAccountHasError => ClypDatAccountIsConnected && !_clypDatSnapshot.ServerUnavailable && !string.IsNullOrWhiteSpace(_clypDatSnapshot.Error);
    // clypdat.xyz itself is unreachable. Shown on the account card with a link
    // to the status page, whether or not the user is signed in.
    public bool ClypDatServerUnavailable => _clypDatSnapshot.ServerUnavailable;
    public string ClypDatServerUnavailableText => _clypDatSnapshot.ServerUnavailable ? _clypDatSnapshot.Error ?? string.Empty : string.Empty;
    public void OpenServiceStatus() =>
        Process.Start(new ProcessStartInfo("https://status.clypdat.xyz") { UseShellExecute = true });
    public bool XboxActivityForDesktop
    {
        get => Settings.XboxActivityEnabled && !XboxPolicyBlocked;
        set { if (XboxPolicyBlocked) return; if (Settings.XboxActivityEnabled == value) return; Settings.XboxActivityEnabled = value; SaveSettings(); UpdateDiscordPresence(); NotifyClypDatXboxActivityNeed(); OnPropertyChanged(); }
    }
    public bool XboxPolicyBlocked => NoticeBoardService.IsBlocked("pause-xbox-activity");
    public PolicyPause? XboxPolicyPause => PolicyPauseFor("Xbox activity", "pause-xbox-activity");

    // Live Xbox activity is read in exactly one situation: Xbox is linked
    // through the ClypDat account, "Use Xbox activity" is on, and the capture
    // source is Desktop - EffectiveClipGameName and the Discord presence both
    // ignore it otherwise. Outside that, the account service stops polling.
    private bool ClypDatXboxActivityNeeded =>
        _clypDatSnapshot.IsConnected
        && XboxActivityForDesktop
        && string.Equals(Settings.ReplayCaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase);
    private bool _lastClypDatXboxActivityNeeded;

    // Only on a real change: ClypDatAccountChanged runs after every refresh, and
    // waking the poll from there on every call would refresh in a loop.
    private void NotifyClypDatXboxActivityNeed()
    {
        var needed = ClypDatXboxActivityNeeded;
        if (needed == _lastClypDatXboxActivityNeeded) return;
        _lastClypDatXboxActivityNeeded = needed;
        _clypDatAccount.LiveActivityNeedChanged();
    }
    public string EffectiveClipGameName(string fallback, string? captureSource = null)
    {
        // Use the capture session's source when available. The live setting can
        // change while a replay buffer remains armed, which used to make an
        // Xbox-backed desktop clip fall back to the generic source label.
        var source = captureSource ?? Settings.ReplayCaptureSource;
        if (!string.Equals(source, "Desktop", StringComparison.OrdinalIgnoreCase)) return fallback;
        // A game detected on this PC names a desktop clip too: it is what the
        // user is playing, and Discord presence already says so. Clips of a
        // Hades II session used to land under "Desktop Capture" regardless.
        // Same order as presence: the PC game, then Xbox activity.
        if (ActiveGameDetection.IsDetected && !string.IsNullOrWhiteSpace(ActiveGameDetection.DisplayName))
            return ActiveGameDetection.DisplayName;
        return XboxActivityForDesktop && !string.IsNullOrWhiteSpace(EffectiveXboxSnapshot.CurrentTitle)
            ? EffectiveXboxSnapshot.CurrentTitle!
            : fallback;
    }
    public async Task LinkXboxAsync()
    {
        if (await _xboxActivity.ConnectAsync().ConfigureAwait(false))
        {
            Settings.XboxActivityEnabled = true;
            SaveSettings();
            OnPropertyChanged(nameof(XboxActivityForDesktop));
            UpdateDiscordPresence();
        }
    }
    public void UnlinkXbox()
    {
        _xboxActivity.Disconnect();
        _clypDatAccount.Disconnect();
    }

    public async Task LinkClypDatAccountAsync()
    {
        ClypDatLinkBusy = true;
        try
        {
            if (await _clypDatAccount.ConnectAsync().ConfigureAwait(false))
            {
                OnPropertyChanged(nameof(XboxConnectionStatus));
                OnPropertyChanged(nameof(XboxCurrentTitle));
                OnPropertyChanged(nameof(XboxIsConnected));
                UpdateDiscordPresence();
            }
        }
        finally { ClypDatLinkBusy = false; }
    }

    public void CancelClypDatLink() => _clypDatAccount.CancelConnect();

    /// <summary>
    /// Signs this PC out at once. Telling clypdat.xyz happens in the
    /// background and is retried until it lands, so an outage no longer leaves
    /// Sign out doing nothing (see ClypDatAccountActivityService.SignOutAsync).
    /// </summary>
    public void SignOutClypDatAccount()
    {
        var serverSignOut = _clypDatAccount.SignOutAsync();
        // The match history link rides on this sign-in; it goes with it.
        UnlinkCs2MatchHistory();
        OnPropertyChanged(nameof(ClypDatAccountStatus));
        OnPropertyChanged(nameof(ClypDatAccountCanLink));
        UpdateDiscordPresence();
        Process.Start(new ProcessStartInfo("https://www.clypdat.xyz/account/signout") { UseShellExecute = true });
        _ = serverSignOut.ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully && !task.Result)
                AppLog.Info("ClypDat account: signed out here; clypdat.xyz will be told when it answers.");
        }, TaskScheduler.Default);
    }

    public async Task UnlinkSocialAccountAsync(string provider)
    {
        DiscordUnlinkBusy = true;
        try { await _clypDatAccount.UnlinkSocialAsync(provider); }
        finally { DiscordUnlinkBusy = false; }
    }

    public async Task UnlinkClypDatXboxAsync()
    {
        XboxUnlinkBusy = true;
        try
        {
            if (!await _clypDatAccount.DisconnectXboxAsync()) return;
            Settings.XboxActivityEnabled = false;
            SaveSettings();
            OnPropertyChanged(nameof(XboxActivityForDesktop));
            UpdateDiscordPresence();
        }
        finally { XboxUnlinkBusy = false; }
    }

    public void OpenClypDatAccount()
    {
        _clypDatAccount.ExpectLinkChange();
        Process.Start(new ProcessStartInfo("https://www.clypdat.xyz/account") { UseShellExecute = true });
    }

    /// <summary>
    /// The window has come back to the foreground. If the user was off linking
    /// a provider in the browser, this is the moment they expect the page to
    /// already say so.
    /// </summary>
    public void OnWindowActivated()
    {
        _clypDatAccount.RefreshSoon();
        _spotify.RefreshSoon();
    }

    public async Task RefreshClypDatAccountAsync()
    {
        if (!_clypDatAccount.IsAuthenticated) return;
        // The Refresh button also pulls the Discord name and picture right away.
        try { await _clypDatAccount.RefreshAsync(refreshProfile: true).ConfigureAwait(false); }
        catch (Exception error) { AppLog.Error("ClypDat account: manual refresh failed.", error); }
    }

    public void OpenSocialAccount(string provider)
    {
        var suffix = _clypDatSnapshot.DiscordConnected ? string.Empty : $"?link_provider={Uri.EscapeDataString(provider)}";
        _clypDatAccount.ExpectLinkChange();
        Process.Start(new ProcessStartInfo($"https://www.clypdat.xyz/account{suffix}") { UseShellExecute = true });
    }

    private void XboxActivityChanged(object? sender, XboxActivitySnapshot snapshot)
    {
        _xboxSnapshot = snapshot;
        OnPropertyChanged(nameof(XboxConnectionStatus));
        OnPropertyChanged(nameof(XboxCurrentTitle));
        OnPropertyChanged(nameof(XboxIsConnected));
        Dispatcher.UIThread.Post(UpdateDiscordPresence);
    }

    private void ClypDatAccountChanged(object? sender, XboxActivitySnapshot snapshot)
    {
        _clypDatSnapshot = snapshot;
        NotifyClypDatXboxActivityNeed();
        UpdateClypDatAvatar(snapshot.ProfileImage);
        OnPropertyChanged(nameof(ClypDatAccountTitle));
        OnPropertyChanged(nameof(ClypDatAvatar));
        OnPropertyChanged(nameof(ClypDatHasAvatar));
        OnPropertyChanged(nameof(ClypDatAccountStatus));
        OnPropertyChanged(nameof(ClypDatAccountIsConnected));
        RaiseClipPlanChanged();
        OnPropertyChanged(nameof(ClypDatXboxStatus));
        OnPropertyChanged(nameof(ClypDatXboxIsLinked));
        OnPropertyChanged(nameof(DiscordAccountStatus));
        OnPropertyChanged(nameof(DiscordAccountIsConnected));
        OnPropertyChanged(nameof(ClypDatAccountCanLink));
        OnPropertyChanged(nameof(HasAccountsToAdd));
        OnPropertyChanged(nameof(HasLinkedAccounts));
        OnPropertyChanged(nameof(ClypDatPairingCode));
        OnPropertyChanged(nameof(ClypDatPairingCodeVisible));
        OnPropertyChanged(nameof(ClypDatAccountError));
        OnPropertyChanged(nameof(ClypDatAccountHasError));
        OnPropertyChanged(nameof(ClypDatServerUnavailable));
        OnPropertyChanged(nameof(ClypDatServerUnavailableText));
        OnPropertyChanged(nameof(XboxConnectionStatus));
        OnPropertyChanged(nameof(XboxCurrentTitle));
        OnPropertyChanged(nameof(XboxIsConnected));
        Dispatcher.UIThread.Post(UpdateDiscordPresence);
    }

    private static readonly HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static string AvatarCacheDirectory => Path.Combine(AppDataPaths.Root, "account-avatar");

    // Downloads the Discord picture once and keeps it on disk, keyed by its
    // URL: Discord changes the URL when the picture changes, so a new URL means
    // a new picture and the old file can go. Starting offline shows the saved
    // copy. A failed download leaves the ClypDat mark in place.
    private void UpdateClypDatAvatar(string? url)
    {
        if (url == _clypDatAvatarUrl) return;
        // A refresh that failed (an outage) keeps whatever picture was showing.
        if (url is null && _clypDatSnapshot.ServerUnavailable) return;
        _clypDatAvatarUrl = url;
        if (url is null)
        {
            SetClypDatAvatar(null);
            return;
        }
        _ = LoadClypDatAvatarAsync(url);
    }

    private async Task LoadClypDatAvatarAsync(string url)
    {
        AnimatedAvatar? avatar = null;
        try
        {
            // Keyed by the URL actually downloaded, so a still copy saved by an
            // older build is not mistaken for the animated one.
            var downloadUrl = DiscordAvatarDownloadUrl(url);
            var name = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(downloadUrl)))[..16] + ".img";
            var path = Path.Combine(AvatarCacheDirectory, name);
            if (!File.Exists(path))
            {
                var bytes = await AvatarHttp.GetByteArrayAsync(downloadUrl).ConfigureAwait(false);
                Directory.CreateDirectory(AvatarCacheDirectory);
                foreach (var old in Directory.EnumerateFiles(AvatarCacheDirectory)) TryDeleteFile(old);
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            }
            // 80px: the card draws it at 40, so this stays sharp at 200% scaling.
            avatar = await Task.Run(() => AnimatedAvatar.Decode(File.ReadAllBytes(path), 80)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            AppLog.Error("ClypDat account: profile picture download failed.", error);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Superseded by a newer picture, or by signing out, while this ran.
            if (_clypDatAvatarUrl != url) { avatar?.Dispose(); return; }
            SetClypDatAvatar(avatar);
        });
    }

    // Discord serves avatars at any power-of-two size. An animated one (its
    // hash starts "a_") comes as .gif and plays on the card; a still one as .png.
    private static string DiscordAvatarDownloadUrl(string url)
    {
        var withoutQuery = url.Split('?')[0];
        var dot = withoutQuery.LastIndexOf('.');
        var slash = withoutQuery.LastIndexOf('/');
        if (dot > slash)
        {
            var hash = withoutQuery[(slash + 1)..dot];
            withoutQuery = withoutQuery[..dot] + (hash.StartsWith("a_", StringComparison.Ordinal) ? ".gif" : ".png");
        }
        return withoutQuery + "?size=128";
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private void SetClypDatAvatar(AnimatedAvatar? avatar)
    {
        var previous = _clypDatAvatar;
        _clypDatAvatar = avatar;
        OnPropertyChanged(nameof(ClypDatAvatar));
        OnPropertyChanged(nameof(ClypDatHasAvatar));
        // After the compositor has drawn a frame without it; see DeferredBitmapDisposal.
        if (!ReferenceEquals(previous, avatar)) DeferredBitmapDisposal.Release(previous);
    }

    public void ApplyDiscordSettings()
    {
        DiscordRichPresenceService.Configure(
            Settings.DiscordRichPresenceEnabled,
            Settings.DiscordRichPresenceShowGetClypDatButton,
            Settings.UseClassicLogo);
        UpdateDiscordPresence();
    }

    public void UpdateDiscordPresence()
    {
        // Remote policy is applied before the constructor creates the library.
        // Normal Discord setup publishes presence after initialization.
        if (AllClips is null) return;
        if (!DiscordRichPresenceEnabled)
        {
            DiscordRichPresenceService.SetPresence(DiscordPresence.None);
            _discordActivityKind = string.Empty;
            return;
        }

        var pcGameActive = ActiveGameDetection.IsDetected && !string.IsNullOrWhiteSpace(ActiveGameDetection.DisplayName);
        var xboxGame = XboxActivityForDesktop && Settings.ReplayCaptureSource.Equals("Desktop", StringComparison.OrdinalIgnoreCase)
            ? EffectiveXboxSnapshot.CurrentTitle
            : null;
        var activityName = pcGameActive ? ActiveGameDetection.DisplayName : xboxGame;

        // Ahead of both the early return below and the state string further
        // down: the tally has to see an empty name while nothing is being
        // played, or closing a game and relaunching it resumes the old count
        // instead of starting fresh. Keyed on the game name rather than the
        // activity kind - the kind also flips when recording starts or stops
        // for the same game, which would wipe the tally mid-match.
        _clipTally.ObserveActivity(activityName);

        // Game-only presence must not reveal library, editor, or settings
        // activity. Clear the kind too, so the next detected game starts a
        // fresh Discord elapsed timer.
        if (Settings.DiscordRichPresenceOnlyWhenGameActive
            && string.IsNullOrWhiteSpace(activityName))
        {
            // The resolved image and profile link stay cached together for
            // _discordGameImageFor. Clearing only the link here meant coming
            // back to the same game re-used the cached logo with no link, so
            // clicking it in Discord went nowhere.
            DiscordRichPresenceService.SetPresence(DiscordPresence.None);
            _discordActivityKind = string.Empty;
            return;
        }

        var clips = AllClips.Count;
        var clipLine = clips == 1 ? "1 clip in library" : $"{clips:N0} clips in library";

        string kind;
        string details;
        var state = clipLine;
        GameMatchPresence? match = null;

        // A running game is the user's primary activity regardless of which
        // ClypDat page is open. Settings/editor navigation must not replace it.
        if (!string.IsNullOrWhiteSpace(activityName))
        {
            var detectionKey = pcGameActive && string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey)
                ? ActiveGameDetection.ExeName
                : pcGameActive ? ActiveGameDetection.DetectionKey : string.Empty;
            ResolveDiscordGameImage(detectionKey, activityName);
            var recording = IsReplayRecording;
            // Game name is part of the kind, so the elapsed timer Discord shows
            // is "how long on THIS game" rather than "how long recording
            // anything". Without it, alt-tabbing from one game straight into
            // another kept the first game's start time and the timer read as a
            // session that never happened.
            kind = recording
                ? $"recording:{activityName}"
                : $"playing:{activityName}";
            var onXbox = !pcGameActive;
            details = recording
                ? onXbox ? $"Recording {activityName} on an Xbox {(EffectiveXboxSnapshot.ConsoleName ?? "Xbox")}" : $"Recording {activityName}"
                : onXbox ? $"Playing {activityName} on an Xbox {(EffectiveXboxSnapshot.ConsoleName ?? "Xbox")}" : $"Playing {activityName}";
            state = _clipTally.Describe();

            // A snapshot only counts for the game it came from. One arriving
            // late from a game that just closed must not describe the next.
            if (pcGameActive && Settings.DiscordRichPresenceShowMatchDetails && _gameMatchPresence is { } current
                && string.Equals(current.GameId, AutoClipCatalog.MatchGame(ActiveGameDetection.DetectionKey, ActiveGameDetection.ExeName, ActiveGameDetection.DisplayName), StringComparison.OrdinalIgnoreCase))
            {
                match = current;
                details = current.Details;
                state = _clipTally.Count > 0 ? $"{current.State} · {_clipTally.Describe()}" : current.State;
            }
        }
        else if (IsSettingsVisible)
        {
            kind = "settings";
            details = "Adjusting settings";
        }
        else if (IsEditorVisible && !string.IsNullOrWhiteSpace(SelectedVideoPath))
        {
            kind = "editing";
            details = "Editing a clip";
            // The clip's own game is more useful than the library total while
            // the editor is open.
            var game = AllClips.FirstOrDefault(clip => string.Equals(clip.Path, SelectedVideoPath, StringComparison.OrdinalIgnoreCase))?.GameNameLabel;
            if (!string.IsNullOrWhiteSpace(game)) state = game;
        }
        else if (IsGameFilterActive || IsClipTypeFilterActive)
        {
            // A filtered library is a more useful thing to say than "browsing"
            // - it names what the user is actually looking through. The count
            // is the filtered one, not the library total, so it matches what is
            // on screen.
            var filterName = ActiveGameFilterKey ?? ActiveClipTypeFilterKey ?? "filtered";
            var shown = AllClips.Count(clip => clip.IsVisibleInLibrary);
            kind = $"filter:{filterName}";
            details = $"Browsing {filterName}";
            state = shown == 1 ? "1 clip" : $"{shown:N0} clips";
        }
        else
        {
            kind = "library";
            details = "Browsing the library";
        }

        if (!string.Equals(kind, _discordActivityKind, StringComparison.Ordinal))
        {
            _discordActivityKind = kind;
            _discordActivityStartedUtc = DateTime.UtcNow;
        }

        var gameImage = !string.IsNullOrWhiteSpace(activityName)
                        && string.Equals(_discordGameImageFor, activityName, StringComparison.Ordinal)
            ? _discordGameImageUrl
            : null;
        DiscordRichPresenceService.SetPresence(new DiscordPresence(
            details,
            state,
            match?.MatchStartedUtc ?? _discordActivityStartedUtc,
            gameImage,
            gameImage is null ? null : activityName,
            gameImage is null ? null : _discordGameProfileUrl,
            match?.SmallImageUrl,
            match?.SmallImageText));
    }

    private GameMatchPresence? _gameMatchPresence;

    /// <summary>Latest match snapshot from League, CS2 or Dota 2; null between matches.</summary>
    public void SetGameMatchPresence(GameMatchPresence? presence)
    {
        if (_gameMatchPresence == presence) return;
        _gameMatchPresence = presence;
        UpdateDiscordPresence();
    }

    /// <summary>Whether the game listeners should report match snapshots at all.</summary>
    public bool WantsGameMatchPresence => DiscordRichPresenceEnabled && Settings.DiscordRichPresenceShowMatchDetails;

    public bool DiscordRichPresenceShowMatchDetails
    {
        get => Settings.DiscordRichPresenceShowMatchDetails;
        set
        {
            if (Settings.DiscordRichPresenceShowMatchDetails == value) return;
            Settings.DiscordRichPresenceShowMatchDetails = value;
            OnPropertyChanged();
            SaveSettings();
            UpdateDiscordPresence();
        }
    }

    private void ResolveDiscordGameImage(string detectionKey, string displayName)
    {
        if (string.Equals(_discordGameImageFor, displayName, StringComparison.Ordinal)) return;

        _discordGameImageFor = displayName;
        _discordGameImageUrl = null;
        _discordGameProfileUrl = null;
        _ = Task.Run(async () =>
        {
            var imageUrl = await OfficialGameArtService.ResolveAsync(detectionKey, displayName).ConfigureAwait(false);
            var profileUrl = await OfficialGameArtService.ResolveGameProfileUrlAsync(detectionKey, displayName).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                var pcStillCurrent = ActiveGameDetection.IsDetected
                    && string.Equals(ActiveGameDetection.DisplayName, displayName, StringComparison.Ordinal);
                var xboxStillCurrent = !ActiveGameDetection.IsDetected
                    && string.Equals(EffectiveXboxSnapshot.CurrentTitle, displayName, StringComparison.Ordinal);
                if (!string.Equals(_discordGameImageFor, displayName, StringComparison.Ordinal)
                    || (!pcStillCurrent && !xboxStillCurrent)) return;

                _discordGameImageUrl = imageUrl;
                _discordGameProfileUrl = profileUrl;
                UpdateDiscordPresence();
            });
        });
    }

    public void RecordDiscordClipSaved()
    {
        _clipTally.Record();
        UpdateDiscordPresence();
    }

    public bool DiscordRichPresenceEnabled
    {
        get => Settings.DiscordRichPresenceEnabled && !DiscordPolicyBlocked;
        set
        {
            if (DiscordPolicyBlocked) return;
            if (Settings.DiscordRichPresenceEnabled == value) return;
            Settings.DiscordRichPresenceEnabled = value;
            OnPropertyChanged();
            SaveSettings();
            ApplyDiscordSettings();
        }
    }
    public bool DiscordPolicyBlocked => NoticeBoardService.IsBlocked("pause-discord-presence");
    public PolicyPause? DiscordPolicyPause => PolicyPauseFor("Discord Rich Presence", "pause-discord-presence");

    public bool DiscordRichPresenceOnlyWhenGameActive
    {
        get => Settings.DiscordRichPresenceOnlyWhenGameActive;
        set
        {
            if (Settings.DiscordRichPresenceOnlyWhenGameActive == value) return;
            Settings.DiscordRichPresenceOnlyWhenGameActive = value;
            OnPropertyChanged();
            SaveSettings();
            UpdateDiscordPresence();
        }
    }

    public bool DiscordRichPresenceShowGetClypDatButton
    {
        get => Settings.DiscordRichPresenceShowGetClypDatButton;
        set
        {
            if (Settings.DiscordRichPresenceShowGetClypDatButton == value) return;
            Settings.DiscordRichPresenceShowGetClypDatButton = value;
            OnPropertyChanged();
            SaveSettings();
            ApplyDiscordSettings();
        }
    }



    /// <summary>
    /// False when the game in the foreground has its Recording Mode set to
    /// "Off". Checked alongside the global ReplayBufferEnabled before arming,
    /// so a game the user has switched off is not recorded even while the
    /// buffer is otherwise armed.
    /// </summary>
    public bool IsRecordingEnabledForActiveGame
    {
        get
        {
            if (IsEffectiveDesktopCapture) return true;
            var key = string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey)
                ? ActiveGameDetection.ExeName
                : ActiveGameDetection.DetectionKey;
            return CustomGameSettingsResolver.Resolve(Settings, key).RecordingEnabled;
        }
    }
    public bool HasCustomGameTabs => CustomGameTabs.Count > 0;

    /// <summary>
    /// Detected games that do not already have a profile. Sourced from
    /// GameCaptureOverrides - the same list Game Detection shows - so the
    /// picker only ever offers games ClypDat has actually seen running, not a
    /// catalogue of everything that exists.
    /// </summary>
    public ObservableCollection<GameBackendRowViewModel> CustomGameCandidates { get; } = new();

    public string CustomGameSearchText
    {
        get => _customGameSearchText;
        set
        {
            if (!SetProperty(ref _customGameSearchText, value)) return;
            RebuildCustomGameCandidates();
        }
    }

    public void RebuildCustomGameTabs()
    {
        var previousKey = SelectedCustomGameTab?.DetectionKey;
        CustomGameTabs.Clear();

        foreach (var entry in Settings.CustomGameSettings.OrderBy(pair => pair.Value.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (_steamGames.IsSoftware(detectionKey: entry.Key) ||
                Settings.GameCaptureOverrides.Any(g => string.Equals(g.ExecutableName, entry.Key, StringComparison.OrdinalIgnoreCase) && IsSoftwareSetting(g))) continue;
            var installation = Settings.GameCaptureOverrides.FirstOrDefault(game =>
                string.Equals(game.ExecutableName, entry.Key, StringComparison.OrdinalIgnoreCase));
            var executablePath = installation is null ? null : StandaloneGameIdentity.ExecutablePath(installation);
            var tab = new CustomGameTabViewModel(entry.Key, entry.Value, Settings, SaveSettings,
                change => NotifyCustomGameSettingChanged(entry.Key, change), executablePath, () => IsReplayAv1Available);
            tab.RefreshReplayCodecAvailability(_replayAv1ProbeCompleted);
            tab.SyncAudioProcesses(ActiveAudioProcesses);
            CustomGameTabs.Add(tab);
        }

        SelectedCustomGameTab = CustomGameTabs.FirstOrDefault(tab => string.Equals(tab.DetectionKey, previousKey, StringComparison.OrdinalIgnoreCase))
            ?? CustomGameTabs.FirstOrDefault();
        OnPropertyChanged(nameof(HasCustomGameTabs));
        RebuildCustomGameCandidates();
    }

    public event Action<string, CustomGameSettingChange>? CustomGameSettingChanged;

    private void NotifyCustomGameSettingChanged(string detectionKey, CustomGameSettingChange change)
    {
        var activeKey = string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey)
            ? ActiveGameDetection.ExeName : ActiveGameDetection.DetectionKey;
        if (ReferenceEquals(CustomGameSettingsResolver.Find(Settings, activeKey),
                Settings.CustomGameSettings.GetValueOrDefault(detectionKey)))
            OnPropertyChanged(nameof(HotkeyDisplay));
        CustomGameSettingChanged?.Invoke(detectionKey, change);
    }

    private void RebuildCustomGameCandidates()
    {
        CustomGameCandidates.Clear();
        var query = _customGameSearchText.Trim();

        var candidates = Settings.GameCaptureOverrides
            .Where(game => !IsSoftwareSetting(game))
            .Where(game => !string.IsNullOrWhiteSpace(game.DisplayName))
            .Where(game => !Settings.CustomGameSettings.ContainsKey(game.ExecutableName))
            .Where(game => !Settings.IgnoredGameExecutables.Contains(game.ExecutableName, StringComparer.OrdinalIgnoreCase))
            // A game can be detected through more than one key over its life
            // (an exe rule and a catalog rule); the picker shows one row per
            // name so the user is not asked to choose between two identical
            // looking entries.
            .GroupBy(game => game.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Where(game => query.Length == 0
                || game.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || game.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(game => game.DisplayName, StringComparer.OrdinalIgnoreCase);

        foreach (var game in candidates)
        {
            CustomGameCandidates.Add(new GameBackendRowViewModel(
                game.ExecutableName, game.DisplayName, game.ProcessName, false));
        }
    }

    public void AddCustomGame(string detectionKey, string displayName)
    {
        if (string.IsNullOrWhiteSpace(detectionKey) || Settings.CustomGameSettings.ContainsKey(detectionKey)) return;
        var entry = Settings.GameCaptureOverrides.FirstOrDefault(g => string.Equals(g.ExecutableName, detectionKey, StringComparison.OrdinalIgnoreCase));
        if (RejectSoftware(executable: entry?.ProcessName, key: detectionKey)) return;

        // Created with no groups switched on: adding a game means "I want to
        // customise this one", not "change how it records right now". Nothing
        // about the recording changes until a group is enabled.
        var profile = new CustomGameProfile { DisplayName = displayName };
        // Recording Mode is the one group a new game starts with - see
        // CustomGameSettingsResolver.DefaultGroup. Seeded from the global
        // settings, so it describes what the game already did rather than
        // changing it.
        CustomGameSettingsResolver.SeedGroupFromGlobal(Settings, profile, CustomGameSettingsResolver.DefaultGroup);
        profile.Groups.Add(CustomGameSettingsResolver.DefaultGroup);
        Settings.CustomGameSettings[detectionKey] = profile;
        SaveSettings();
        RebuildCustomGameTabs();
        SelectedCustomGameTab = CustomGameTabs.FirstOrDefault(tab => string.Equals(tab.DetectionKey, detectionKey, StringComparison.OrdinalIgnoreCase));
        CustomGameSearchText = string.Empty;
        AppLog.Info($"Custom game settings added: game='{displayName}', key='{detectionKey}'.");
    }

    public void RemoveCustomGame(string detectionKey)
    {
        if (!Settings.CustomGameSettings.Remove(detectionKey)) return;
        SaveSettings();
        RebuildCustomGameTabs();
        AppLog.Info($"Custom game settings removed: key='{detectionKey}'.");
    }

    private void RebuildGameCaptureRows()
    {
        GameCaptureRows.Clear();

        var supplemental = Settings.GameCaptureOverrides
            .Where(game => !IsSoftwareSetting(game))
            .Where(g => !Settings.IgnoredGameExecutables.Contains(g.ExecutableName, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(g.DisplayName))
            .Select(g => (ExecutableName: g.ExecutableName, DisplayName: g.DisplayName,
                IsCustom: string.Equals(g.Origin, "UserCustom", StringComparison.OrdinalIgnoreCase)));

        // Alphabetical list keeps newly detected games in predictable spots.
        foreach (var entry in supplemental.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var overrideEntry = Settings.GameCaptureOverrides.FirstOrDefault(g => string.Equals(g.ExecutableName, entry.ExecutableName, StringComparison.OrdinalIgnoreCase));
            var row = new GameBackendRowViewModel(entry.ExecutableName, entry.DisplayName, overrideEntry?.ProcessName ?? string.Empty, entry.IsCustom);
            GameCaptureRows.Add(row);
        }

        ApplyGameSearchFilter();
    }

    // Toggles IsVisible per row instead of adding/removing rows from a separate
    // bound collection - GameCaptureRows itself is always the ItemsControl's
    // source now, so every row's container (and its Capture Backend ComboBox) is
    // realized exactly once and never torn down/recreated by the search box.
    private void ApplyGameSearchFilter()
    {
        var query = GameSearchText.Trim();
        foreach (var row in GameCaptureRows)
        {
            row.IsVisible = string.IsNullOrWhiteSpace(query) ||
                row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.ExecutableName.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        var visibleRows = GameCaptureRows.Where(row => row.IsVisible).ToList();
        for (var i = 0; i < visibleRows.Count; i++)
        {
            visibleRows[i].ShowDivider = i < visibleRows.Count - 1;
        }
    }

    public async Task RefreshAudioDevicesAsync()
    {
        var snapshot = await Task.Run(() => (
            RenderDevices: _audioDevices.GetRenderDevices(includeDisabled: true).ToArray(),
            DefaultMicrophoneName: _audioDevices.GetDefaultCaptureDeviceName(),
            CaptureDevices: _audioDevices.GetCaptureDevices().ToArray()));

        await Dispatcher.UIThread.InvokeAsync(() => ApplyAudioDeviceSnapshot(snapshot));
    }

    private void DefaultMicrophoneWatcher_OnChanged()
    {
        // The callback is a Core Audio COM thread. Snapshot/apply remains on
        // its existing worker/UI split, then Default Mic Test reopens against
        // the new physical endpoint. Explicit selections stay bound.
        Dispatcher.UIThread.Post(async () =>
        {
            var testFollowsDefault = IsMicTestActive && string.Equals(
                SelectedMicrophoneDevice?.Id ?? Settings.MicrophoneDeviceId,
                AudioDeviceOption.DefaultDeviceId,
                StringComparison.Ordinal);
            await RefreshAudioDevicesAsync();
            if (testFollowsDefault) RestartMicTestIfRunning();
        });
    }

    public bool AutomaticallyFocusOnGameExit
    {
        get => Settings.AutomaticallyFocusOnGameExit;
        set
        {
            if (Settings.AutomaticallyFocusOnGameExit == value) return;
            Settings.AutomaticallyFocusOnGameExit = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    private void ApplyAudioDeviceSnapshot((AudioDeviceOption[] RenderDevices, string? DefaultMicrophoneName, AudioDeviceOption[] CaptureDevices) snapshot)
    {
        _audioDeviceSnapshotApplyDepth++;
        try
        {
            ChatAudioDevices.Clear();
            foreach (var device in snapshot.RenderDevices) ChatAudioDevices.Add(device);
            MicrophoneDevices.Clear();
            MicrophoneDevices.Add(new AudioDeviceOption(AudioDeviceOption.DefaultDeviceId,
                string.IsNullOrWhiteSpace(snapshot.DefaultMicrophoneName) ? "Default" : $"Default - {snapshot.DefaultMicrophoneName}"));
            foreach (var device in snapshot.CaptureDevices) MicrophoneDevices.Add(device);

            // Restore the saved selection for display without persisting a fallback over it:
            // the saved device id may just be temporarily missing from this enumeration pass
            // (driver reinit, USB replug), and overwriting Settings here would permanently
            // lose the user's real choice even after the device comes back.
            var chatMatch = ChatAudioDevices.FirstOrDefault(device => device.Id == Settings.ChatAudioDeviceId);
            SetProperty(ref _selectedChatAudioDevice, chatMatch ?? ChatAudioDevices.FirstOrDefault(), nameof(SelectedChatAudioDevice));

            var micMatch = MicrophoneDevices.FirstOrDefault(device => device.Id == Settings.MicrophoneDeviceId);
            SetProperty(ref _selectedMicrophoneDevice, micMatch ?? MicrophoneDevices.FirstOrDefault(), nameof(SelectedMicrophoneDevice));

            if (micMatch is null && MicrophoneDevices.Count > 0 && !string.IsNullOrWhiteSpace(Settings.MicrophoneDeviceId))
            {
                AppLog.Info($"Saved microphone device '{Settings.MicrophoneDeviceId}' not found this pass; showing '{_selectedMicrophoneDevice?.Name}' without changing the saved setting.");
            }

            // Refresh display names for already-configured microphones (a device's
            // friendly name can change enumeration-to-enumeration) without dropping
            // ones that are temporarily missing (same "don't lose a real choice over a
            // transient re-enumeration" reasoning as above) - keep the prior entry as-is
            // if it's not in this pass.
            for (var i = 0; i < SelectedMicrophones.Count; i++)
            {
                var current = SelectedMicrophones[i];
                var refreshed = MicrophoneDevices.FirstOrDefault(device => device.Id == current.Id);
                if (refreshed is not null && refreshed.Name != current.Name) SelectedMicrophones[i] = refreshed;
            }

            foreach (var id in Settings.MicrophoneDeviceIds)
            {
                if (SelectedMicrophones.Any(device => device.Id == id)) continue;
                var match = MicrophoneDevices.FirstOrDefault(device => device.Id == id);
                SelectedMicrophones.Add(match ?? new AudioDeviceOption(id, id));
            }

            _defaultMicrophoneName = string.IsNullOrWhiteSpace(snapshot.DefaultMicrophoneName) ? null : snapshot.DefaultMicrophoneName;
            // Users who turned the toggle on before the list was seeded have
            // been recording no microphone at all.
            if (Settings.MultiMicrophoneEnabled && Settings.MicrophoneDeviceIds.Count == 0)
            {
                SeedFirstMicrophone();
                SaveSettings();
            }
            RebuildMicrophonesToAdd();
        }
        finally
        {
            _audioDeviceSnapshotApplyDepth--;
        }
    }

    public async Task RefreshOpenProcessesAsync()
    {
        var selectedChatName = SelectedChatProcess?.Name ?? Settings.ChatAudioProcessName;
        var selectedName = SelectedProcessExclusion?.Name;
        var processesTask = Task.Run(ProcessListService.GetOpenExecutables);
        var audioProcessNamesTask = Task.Run(AudioProcessCatalog.GetActiveAudioProcesses);
        await Task.WhenAll(processesTask, audioProcessNamesTask);
        var processes = await processesTask;
        var audioProcesses = await audioProcessNamesTask;
        OpenProcesses.Clear();
        foreach (var process in processes)
        {
            OpenProcesses.Add(process);
        }
        ActiveAudioProcesses.Clear();
        var activeByName = audioProcesses
            .Where(IsAudioProcessEligible)
            .GroupBy(process => AudioProcessIdentity.Normalize(process.Name), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var listedNames = activeByName.Keys
            .Concat(Settings.AdditionalAudioProcesses.Keys
                .Where(name => IsAudioProcessEligible(new ActiveAudioProcess(name, 0, string.Empty)))
                .Select(AudioProcessIdentity.Normalize))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in listedNames
                     .OrderBy(name => AudioProcessIdentity.TryGetValue(Settings.AdditionalAudioProcesses, name, out _) ? 0 : 1)
                     .ThenBy(AudioProcessIdentity.IsSocial)
                     .ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase))
        {
            activeByName.TryGetValue(name, out var process);
            var enabled = AudioProcessIdentity.TryGetValue(Settings.AdditionalAudioProcesses, name, out var volume);
            var row = new AudioTrackProcessViewModel(name, enabled, enabled ? volume : 100, SetAdditionalAudioProcess);
            if (process is not null && !string.IsNullOrWhiteSpace(process.ExecutablePath))
            {
                GameIconService.EnsureCached($"audio-{name}", process.ProcessId);
            }
            row.Icon = GameIconService.TryLoad($"audio-{name}");
            ActiveAudioProcesses.Add(row);
        }

        // Every per-game Audio card offers the same apps this list does.
        foreach (var tab in CustomGameTabs) tab.SyncAudioProcesses(ActiveAudioProcesses);

        SelectedChatProcess = string.IsNullOrWhiteSpace(selectedChatName)
            ? null
            : OpenProcesses.FirstOrDefault(process => string.Equals(process.Name, selectedChatName, StringComparison.OrdinalIgnoreCase));
        SelectedProcessExclusion =
            OpenProcesses.FirstOrDefault(process => string.Equals(process.Name, selectedName, StringComparison.OrdinalIgnoreCase)) ??
            OpenProcesses.FirstOrDefault();

        var selectedGameName = SelectedGameProcess?.Name;
        GameCandidateProcesses.Clear();
        foreach (var process in OpenProcesses.Where(IsGameCandidate))
        {
            GameCandidateProcesses.Add(process);
        }

        SelectedGameProcess = GameCandidateProcesses.FirstOrDefault(process => string.Equals(process.Name, selectedGameName, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsGameCandidate(ProcessOption process)
    {
        if (_steamGames.IsSoftware(process.Path, process.Name)) return false;
        if (Settings.GameCaptureOverrides.Any(g => string.Equals(g.ExecutableName, process.Name, StringComparison.OrdinalIgnoreCase))) return false;
        return true;
    }

    // Last "custom game settings applied" line written, so the next identical
    // one is skipped. Null means nothing is currently overridden.
    private string? _lastCustomGameSettingsLog;

    public ReplayBufferConfig CreateReplayConfig()
    {
        var desktopCapture = IsEffectiveDesktopCapture;
        var desktopMonitor = DesktopMonitorService.Resolve(Settings.ReplayDesktopMonitorDeviceName);
        var detectionKey = string.IsNullOrWhiteSpace(ActiveGameDetection.DetectionKey) ? ActiveGameDetection.ExeName : ActiveGameDetection.DetectionKey;
        var gameOverride = Settings.GameCaptureOverrides
            .FirstOrDefault(g => string.Equals(g.ExecutableName, detectionKey, StringComparison.OrdinalIgnoreCase));
        const string effectiveBackend = "Native";

        // Per-game overrides. Desktop capture is not a game, so it always
        // records with the global settings - a profile for whatever happened to
        // be in the foreground must not follow the user onto their desktop.
        var effective = desktopCapture
            ? CustomGameSettingsResolver.Resolve(Settings, null)
            : CustomGameSettingsResolver.Resolve(Settings, detectionKey);
        // CreateReplayConfig runs on every poll tick and every clip save, so an
        // unconditional line here wrote the same sentence once a second for as
        // long as a game with overrides was running - thousands of identical
        // lines in a session's log, burying everything worth reading. The event
        // is the override CHANGING, so that is what gets logged.
        var appliedSignature = effective.AppliedGroups.Length > 0
            ? $"Custom game settings applied: game='{ActiveGameDetection.DisplayName}', key='{detectionKey}', groups=[{effective.AppliedGroups}]."
            : null;
        if (appliedSignature != _lastCustomGameSettingsLog)
        {
            if (appliedSignature is not null) AppLog.Info(appliedSignature);
            _lastCustomGameSettingsLog = appliedSignature;
        }

        // SelectedChatProcess/SelectedMicrophoneDevice reflect whatever the
        // ComboBox last resolved to, and can legitimately be transiently null
        // (e.g. mid-refresh) even though a real choice is persisted in
        // Settings. CreateReplayConfig is called fresh on every single clip
        // save (not just once at buffer start), so a transient null here
        // silently dropped the mic/chat track from that one clip instead of
        // falling back to the last known-good persisted choice.
        RemoveGameAudioProcessSelections();
        var chatAudioProcessNames = Array.Empty<string>();

        var microphoneDeviceId = SelectedMicrophoneDevice?.Id;
        if (string.IsNullOrWhiteSpace(microphoneDeviceId)) microphoneDeviceId = Settings.MicrophoneDeviceId;
        var microphoneDeviceIds = Settings.MultiMicrophoneEnabled
            ? SelectedMicrophones.Select(device => device.Id).ToArray()
            : (string.IsNullOrWhiteSpace(microphoneDeviceId) ? Array.Empty<string>() : new[] { microphoneDeviceId });
        var microphoneDeviceName = Settings.MultiMicrophoneEnabled
            ? SelectedMicrophones.FirstOrDefault()?.Name ?? string.Empty
            : SelectedMicrophoneDevice?.Name ?? string.Empty;

        // Keep a bounded round of history for CS2's deferred tier selection.
        // DurationSeconds still controls manual saves and the visible preset.
        var cs2RoundHistory = !desktopCapture && Settings.AutoClipping.Enabled
            && AutoClipCatalog.MatchGame(detectionKey, ActiveGameDetection.ExeName, ActiveGameDetection.DisplayName) == "cs2"
            && Settings.AutoClipping.Games.TryGetValue("cs2", out var cs2) && cs2.Enabled
            && cs2.Events.Any(item => item.Value && item.Key.ToLowerInvariant() is "kill" or "2k" or "3k" or "4k" or "ace");

        return new ReplayBufferConfig(
            effective.ReplayDurationSeconds,
            effective.ReplayMaxHeight,
            effective.ReplayFrameRate,
            desktopCapture ? desktopMonitor.X : ReplayCaptureX,
            desktopCapture ? desktopMonitor.Y : ReplayCaptureY,
            desktopCapture ? desktopMonitor.Width : ReplayCaptureWidth,
            desktopCapture ? desktopMonitor.Height : ReplayCaptureHeight,
            string.Empty,
            string.Empty,
            chatAudioProcessNames,
            microphoneDeviceIds,
            microphoneDeviceName,
            Settings.GameAudioExcludedProcesses.ToArray(),
            desktopCapture ? "Desktop Capture" : ActiveGameDetection.DisplayName,
            desktopCapture ? string.Empty : ActiveGameDetection.ExeName,
            desktopCapture ? string.Empty : ActiveGameDetection.WindowTitle,
            desktopCapture ? string.Empty : ActiveGameDetection.WindowClass,
            effectiveBackend,
            GameWindowHandle: desktopCapture ? IntPtr.Zero : ActiveGameDetection.WindowHandle,
            FullSessionRecordingEnabled: effective.FullSessionRecordingEnabled
                || effective.RecordingEnabled && FullSessionHotkeyState.IsStarted(CaptureSessionKey),
            FullSessionRecordingFolder: LibraryLayout.VodDirectory(Settings.LibraryFolder, desktopCapture ? "Desktop Capture" : ActiveGameDetection.DisplayName),
            FullSessionContainer: FullSessionFormat.Normalize(Settings.FullSessionContainer),
            FullSessionQuotaGb: effective.FullSessionQuotaGb,
            ClipFileNameScheme: Settings.ClipFileNameScheme,
            CustomClipFileNameTemplate: Settings.CustomClipFileNameTemplate,
            LibraryFolder: Settings.LibraryFolder,
            EncoderProfile: ReplayEncoderProfilePolicy.Resolve(Settings.ReplayEncoderPresetMode, Settings.ReplayEncoderPreset),
            BitrateMbps: effective.ReplayBitrateMbps,
            VideoCodec: effective.ReplayVideoCodec,
            EncoderMode: effective.ReplayEncoderMode,
            FrameRateMode: ReplayFrameTimingPolicy.Normalize(effective.ReplayFrameRateMode),
            CaptureSource: desktopCapture ? "Desktop" : "Game",
            CaptureMonitorDeviceName: desktopCapture ? desktopMonitor.DeviceName : string.Empty,
            CaptureCursor: desktopCapture && Settings.ReplayDesktopCaptureCursor,
            ProcessPriority: Settings.ProcessPriority,
            SaveReplayHotkey: effective.SaveReplayHotkey,
            FullSessionHotkey: effective.FullSessionHotkey,
            AdditionalAudioProcesses: RecordingAudioProcessPolicy.Filter(effective.AdditionalAudioProcesses),
            GameAudioVolumePercent: effective.GameAudioVolumePercent,
            MicrophoneVolumePercent: effective.MicrophoneVolumePercent,
            MicrophoneChannelMode: Settings.MicrophoneChannelMode,
            MicrophoneNoiseSuppressionEnabled: effective.MicrophoneNoiseSuppressionEnabled,
            MicrophoneNoiseGateThresholdDb: effective.MicrophoneNoiseGateThresholdDb,
            AdaptiveFrameRateProtectionEnabled: Settings.ReplayAdaptiveFrameRateEnabled,
            ReplayHdrCompatibilityEnabled: Settings.ReplayHdrCompatibilityEnabled,
            SystemAudioEnabled: Settings.SystemAudioEnabled,
            SystemAudioVolumePercent: Settings.SystemAudioVolumePercent,
            AudioCodec: RecordingAudioCodec.Normalize(Settings.ReplayAudioCodec),
            AudioBitrateKbps: Settings.ReplayAudioBitrateKbps,
            AutoClipRetentionSeconds: cs2RoundHistory ? 300 : 0);
    }

    public void SetDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        Duration = duration;
        if (TrimEnd <= TimeSpan.Zero || TrimEnd > duration)
        {
            TrimEnd = duration;
        }
    }

    public void SeekBySeconds(double seconds)
    {
        CurrentTime = CurrentTime + TimeSpan.FromSeconds(seconds);
    }

    public void RestartPlayback()
    {
        CurrentTime = TrimStart;
    }

    // The actual length of what BuildExportArguments will encode - used by the
    // export progress popup to turn ffmpeg's "out_time" into a percentage.
    public TimeSpan ExportDuration => RenderDuration(TrimRange);

    // Clip speed shortens (or lengthens) the encode, and the export progress
    // popup divides ffmpeg's out_time by this - leave the speed out and a 2x
    // export reports 200% and sits there.
    internal TimeSpan RenderDuration(RenderRange range) => TimeSpan.FromSeconds(ClipRenderFilters.AdjustDuration(
        Math.Max(0.1, (range.End - range.Start).TotalSeconds), ClipSpeed));

    /// <summary>The source span a render covers. Share can send the whole clip
    /// even when the editor has a trim set.</summary>
    public readonly record struct RenderRange(TimeSpan Start, TimeSpan End);
    internal RenderRange TrimRange => new(TrimStart, TrimEnd > TrimStart ? TrimEnd : Duration);
    internal RenderRange WholeClipRange => new(TimeSpan.Zero, Duration);

    // Save Trim's variant of BuildExportArguments: keeps every audio stream
    // discrete (Game Audio / Chat Audio / Microphone, titles included) instead
    // of mixing them down to one track. Export mixes deliberately - most
    // players/upload targets only play a multi-track file's first audio
    // stream - but Save Trim replaces the clip itself, which must stay fully
    // editable afterward: mixing here would permanently destroy the per-track
    // mute/volume control the editor is built around. Volumes aren't baked in
    // either, for the same reason.
    public IReadOnlyList<string> BuildTrimArguments(string outputPath, bool useHardwareEncoder = true)
    {
        RecordingFileOwnership.ThrowIfActive(SelectedVideoPath);
        var startSeconds = Math.Max(0, TrimStart.TotalSeconds);
        var end = TrimEnd > TrimStart ? TrimEnd : Duration;
        var durationSeconds = Math.Max(0.1, (end - TrimStart).TotalSeconds);
        var args = new List<string>
        {
            "-y",
            "-progress", "pipe:1",
            "-stats_period", "0.1",
            "-nostats",
            "-ss", startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", durationSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-i", SelectedVideoPath,
            "-map", "0:v:0?",
            "-map", "0:a?",
            "-sn",
            // Stream titles ("Game Audio" etc.) ride along with the mapped
            // streams by default; this keeps container-level metadata too.
            "-map_metadata", "0"
        };
        // Every audio stream stays discrete here, so nothing owns a
        // filter_complex and the effects can ride on plain -vf/-af (-af applies
        // to each output audio stream in turn, which is exactly what is wanted:
        // Game Audio, Chat and Mic all have to be re-timed by the same amount or
        // they drift apart from each other).
        var trimVideoFilter = BuildRenderVideoFilter();
        if (trimVideoFilter is not null)
        {
            args.Add("-vf");
            args.Add(trimVideoFilter);
        }
        var trimAudioSpeed = ClipRenderFilters.BuildAudioSpeedFilter(ClipSpeed);
        if (trimAudioSpeed.Length > 0)
        {
            args.Add("-af");
            args.Add(trimAudioSpeed);
        }

        args.AddRange(BuildExportCodecArguments(useHardwareEncoder));
        args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });
        MediaContainerOptions.AddFinalizedOptions(args, outputPath);
        args.AddRange(new[] { "-map_metadata", "0" });
        args.Add(outputPath);
        return args;
    }

    public IReadOnlyList<string> BuildExportArguments(string outputPath, bool useHardwareEncoder = true, ClipOverlayRender? overlays = null)
    {
        var startSeconds = Math.Max(0, TrimStart.TotalSeconds);
        var end = TrimEnd > TrimStart ? TrimEnd : Duration;
        var durationSeconds = Math.Max(0.1, (end - TrimStart).TotalSeconds);
        var args = new List<string>
        {
            "-y",
            // Machine-readable progress lines on stdout (key=value, one per
            // encoded frame/chunk) - lets the export progress popup show a real
            // percentage instead of just spinning indefinitely. stats_period
            // drops ffmpeg's default 0.5s reporting interval to 100ms so the
            // bar moves smoothly instead of jumping forward twice a second.
            "-progress", "pipe:1",
            "-stats_period", "0.1",
            "-nostats",
            "-ss", startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", durationSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-i", SelectedVideoPath
        };

        // The saved clip has game/chat/mic audio as separate discrete streams (so
        // the editor can mix/mute them independently), but a blanket "-map 0:a?"
        // just copies all of those streams into the output as separate tracks.
        // Most players and upload targets (Discord, X, a browser's <video>) only
        // play the first audio track of a multi-track file by default, so chat
        // and mic audio silently "disappeared" even though the export technically
        // contained them. Mix every audio track down to one, applying each
        // track's current volume, the same way editor playback already sounds.
        var audioTracks = TimelineTracks.Where(track => track.Type == "audio").ToArray();
        AppendRenderMapsAndFilters(args, audioTracks, overlays: overlays);

        args.AddRange(BuildExportCodecArguments(useHardwareEncoder));
        if (audioTracks.Length > 0)
        {
            args.AddRange(new[] { "-c:a", "aac" });
        }

        MediaContainerOptions.AddFinalizedOptions(args, outputPath);
        args.AddRange(new[] { "-map_metadata", "0" });
        AppendOverlayBurnMarkers(args, overlays);
        args.Add(outputPath);
        return args;
    }

    /// <summary>Marks which overlays are baked into the file, so a re-export
    /// cannot burn a second copy over the first and the editor knows to stop
    /// offering handles for pixels that are now part of the picture.</summary>
    private static void AppendOverlayBurnMarkers(List<string> args, ClipOverlayRender? overlays)
    {
        if (overlays?.Spotify is not null) args.AddRange(["-metadata", SpotifyOverlayMarker.Tag + "=1"]);
        if (overlays?.Camera is not null) args.AddRange(["-metadata", ClipOverlayBurn.CameraMarker + "=1"]);
        if (overlays?.Keyboard is not null) args.AddRange(["-metadata", ClipOverlayBurn.PeripheralMarker + "=1"]);
    }

    // Stream maps plus every filter that applies to them, for Export and Share.
    // Both mix the clip's discrete audio streams down to one (most players and
    // upload targets only play a file's first audio track) and both have to
    // apply the editor's effects on top of that.
    //
    // The awkward part is that ffmpeg will not let -vf and -filter_complex both
    // touch the same stream. As soon as there is more than one audio track the
    // mixdown owns a filter_complex, so a video filter has to join that graph as
    // a labelled chain rather than ride on -vf. With one track or none, -vf is
    // fine and simpler.
    private void AppendRenderMapsAndFilters(List<string> args, IReadOnlyList<TrackLaneViewModel> audioTracks, string? videoFilterTail = null, ClipOverlayRender? overlays = null)
    {
        var audioSpeed = ClipRenderFilters.BuildAudioSpeedFilter(ClipSpeed);
        args.Add("-sn");

        var composites = AppendOverlayInputs(args, overlays);
        var hasOverlays = composites.Count > 0;
        if (audioTracks.Count > 1)
        {
            // Inside a filter_complex the video chain has to name its own input
            // and output; a -vf graph gets both for free.
            var videoFilter = BuildRenderVideoFilter(videoFilterTail, "[0:v:0]", "[vout]", composites);
            if (videoFilter is not null && !videoFilter.Contains("[vout]", StringComparison.Ordinal))
                videoFilter = $"[0:v:0]{videoFilter}[vout]";
            var filter = new System.Text.StringBuilder();
            if (videoFilter is not null) filter.Append($"{videoFilter};");

            var labels = new List<string>();
            foreach (var track in audioTracks)
            {
                var label = $"a{track.StreamIndex}";
                // aformat before amix, not after: the microphone track can be
                // mono (Settings > Audio > Microphone > Channels), and amix
                // wants every input on the same layout. Stating it here beats
                // relying on ffmpeg's automatic conversion to pick one.
                filter.Append($"[0:{track.StreamIndex}]volume={VolumeMultiplier(track.EffectiveVolumePercent).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)},aformat=channel_layouts=stereo[{label}];");
                labels.Add($"[{label}]");
            }

            // atempo after amix, not per input: one instance on the mixed result
            // instead of one per track, and the tracks stay aligned with each
            // other whatever the rate is.
            filter.Append($"{string.Join(string.Empty, labels)}amix=inputs={audioTracks.Count}:normalize=0");
            if (audioSpeed.Length > 0) filter.Append($",{audioSpeed}");
            filter.Append("[aout]");

            args.Add("-filter_complex");
            args.Add(filter.ToString());
            args.Add("-map");
            args.Add(videoFilter is null ? "0:v:0?" : "[vout]");
            args.Add("-map");
            args.Add("[aout]");
            return;
        }

        // One boolean drives both, because -map is emitted before the filter is
        // built and the two disagreeing fails the encode.
        args.Add("-map");
        args.Add(hasOverlays ? "[vout]" : "0:v:0?");
        var simpleVideoFilter = BuildRenderVideoFilter(videoFilterTail, "[0:v:0]", "[vout]", composites);
        if (simpleVideoFilter is not null)
        {
            args.Add(hasOverlays ? "-filter_complex" : "-vf");
            args.Add(simpleVideoFilter);
        }

        if (audioTracks.Count == 1)
        {
            args.Add("-map");
            args.Add($"0:{audioTracks[0].StreamIndex}?");
            var audioFilter = $"volume={VolumeMultiplier(audioTracks[0].EffectiveVolumePercent).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
            if (audioSpeed.Length > 0) audioFilter += $",{audioSpeed}";
            args.Add("-af");
            args.Add(audioFilter);
        }
    }

    // Share defaults to AV1/AAC/mp4, independent of SelectedExportCodec - AV1
    // buys real size at equal quality over H.264, and the caller (ShareDialog)
    // falls back to H.264 automatically when no encoder on the machine can
    // actually open AV1 (pre-RTX-40 NVIDIA, older AMD/Intel). Discord's inline
    // chat preview is less consistent with AV1 than H.264, which is why the
    // toggle to force H.264 stays available rather than removing it outright.
    //
    // bitrateScale exists for the "must not exceed the cap" retry: if an
    // encode lands over target, the caller re-runs with a proportionally
    // smaller budget rather than hoping a fixed safety margin was enough.
    public IReadOnlyList<string> BuildShareArguments(string outputPath, long targetBytes, ShareEncoderTier tier = ShareEncoderTier.Nvenc, bool useAv1 = true, double bitrateScale = 1.0, bool useAdvancedNvenc = true, ClipOverlayRender? overlays = null, RenderRange? range = null)
    {
        var span = range ?? TrimRange;
        var startSeconds = Math.Max(0, span.Start.TotalSeconds);
        var durationSeconds = Math.Max(0.1, (span.End - span.Start).TotalSeconds);
        // The size cap is a bitrate budget over the length of the FILE THAT COMES
        // OUT, at the dimensions it comes out at. A 2x clip is half as long and a
        // 9:16 crop is a fraction of the pixels, so feeding the source numbers
        // here would budget for a file that is not the one being made - under-
        // spending badly on a cropped clip, and blowing the cap on a slowed one.
        var croppedWidth = ActiveCropRect?.Width ?? SelectedSourceWidth;
        var croppedHeight = ActiveCropRect?.Height ?? SelectedSourceHeight;
        var outputSeconds = ClipRenderFilters.AdjustDuration(durationSeconds, ClipSpeed);
        var spec = ComputeShareEncodeSpec(outputSeconds, croppedWidth, croppedHeight, SelectedSourceFps, targetBytes, useAv1);
        // Scales both directions now - down when a previous attempt overshot
        // the cap, up when it undershot with headroom to spare (easy-to-
        // compress content can legitimately land well under the VBR target).
        // IsOriginalQuality has no bitrate cap to scale (VideoBitrateKbps is
        // 0, meaningless to multiply), so it's excluded either way.
        if (!spec.IsOriginalQuality && bitrateScale != 1.0)
        {
            spec = spec with { VideoBitrateKbps = Math.Max(80, (int)(spec.VideoBitrateKbps * bitrateScale)) };
        }

        var args = new List<string>
        {
            "-y",
            "-progress", "pipe:1",
            "-stats_period", "0.1",
            "-nostats",
            "-ss", startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", durationSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-i", SelectedVideoPath
        };

        // Same multi-track-to-one-track audio mixdown as BuildExportArguments -
        // Discord (like most players) only plays a file's first audio track.
        // Share's downscale rides along as the tail of the same video chain: the
        // crop has to happen before the scale, or the scale sizes the uncropped
        // frame and the crop then cuts the wrong amount off the result.
        //
        // lanczos rather than ffmpeg's default bilinear - a downscale is exactly
        // where a good resampler shows, and it costs nothing here. fps as a
        // filter rather than "-r": the filter drops frames on a proper timeline,
        // where -r as an output option can duplicate them and hand the encoder
        // repeated frames to pay for.
        var audioTracks = TimelineTracks.Where(track => track.Type == "audio").ToArray();
        var downscaleTail = spec.Downscaled
            ? $"scale={spec.Width}:{spec.Height}:flags=lanczos,fps={spec.Fps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}"
            : null;
        AppendRenderMapsAndFilters(args, audioTracks, downscaleTail, overlays);

        // Quality-first encoder settings. The old ones (veryfast, no B-frames,
        // no AQ, single-pass) threw away a large chunk of the bitrate budget
        // for speed nobody asked for - a Share encode runs once, on a clip
        // that is usually seconds long, so it can afford to work harder. This
        // is worth roughly a full ladder tier on its own.
        //
        // Walks the same NVENC -> AMD AMF -> Intel QSV -> CPU ladder as the
        // native capture engine's encoder candidates -
        // ShareDialog picks the tier by trying each in turn and falling
        // through on a nonzero ffmpeg exit code, since there's no cheap way
        // to ask ffmpeg's CLI "is this encoder actually usable" up front.
        switch (tier)
        {
            case ShareEncoderTier.Nvenc:
                args.AddRange(new[]
                {
                    "-c:v", useAv1 ? "av1_nvenc" : "h264_nvenc",
                    // p6 rather than p7, and a quarter-resolution rather than
                    // full-resolution first pass. Both of the heavier settings
                    // roughly double the encoder's work for low single-digit
                    // percentage gains, and this runs on the same NVENC block the
                    // replay buffer uses to record gameplay - pinning the encoder
                    // at 100% to shave a fraction off a file size is a bad trade
                    // when it can cost the user frames in the game they are
                    // actually playing.
                    "-preset", "p6",
                    "-tune", "hq",
                    "-rc", "vbr",
                    // NVENC's own two-pass: better bit allocation without paying
                    // for a second ffmpeg run, so the size target is hit more
                    // accurately AND the bits land where they matter.
                    "-multipass", "qres",
                    "-spatial-aq", "1",
                    "-rc-lookahead", "32",
                    "-bf", "3"
                });

                // Temporal AQ and B-frames-as-reference are both worth real
                // percentage points at a fixed bitrate, but they need Turing or
                // newer - an older card fails the encode outright rather than
                // ignoring them. Callers retry without these before giving up on
                // the GPU entirely, so old hardware loses the gain and nothing
                // else.
                if (useAdvancedNvenc)
                {
                    args.AddRange(new[] { "-temporal-aq", "1", "-b_ref_mode", "middle" });
                }
                break;

            case ShareEncoderTier.Amf:
                args.AddRange(new[] { "-c:v", useAv1 ? "av1_amf" : "h264_amf", "-usage", "transcoding", "-quality", "quality" });
                break;

            case ShareEncoderTier.Qsv:
                args.AddRange(new[] { "-c:v", useAv1 ? "av1_qsv" : "h264_qsv", "-preset", "veryslow", "-look_ahead", "1" });
                break;

            default:
                // x265/AV1 CPU encoders are minutes rather than seconds for a
                // clip this size, so the CPU tier always lands on H.264 -
                // callers drop useAv1 before ever reaching here (see the
                // fallback chain in ShareDialog).
                args.AddRange(new[] { "-c:v", "libx264", "-preset", "slow", "-bf", "3" });
                break;
        }

        args.AddRange(useAv1
            ? new[] { "-pix_fmt", "yuv420p" }
            : new[] { "-profile:v", "high", "-pix_fmt", "yuv420p" });

        if (spec.IsOriginalQuality)
        {
            // No size cap asked for - quality target instead of a bitrate
            // ceiling, same shape as a normal Export. Each tier's constant-
            // quality knob is spelled differently: NVENC is cq (with b:v 0 so
            // the ceiling doesn't fight it), AMF needs rc switched to cqp
            // before qp_i/qp_p mean anything, QSV's ICQ mode is just
            // global_quality on its own, and libx264 is the familiar crf.
            //
            // The NUMBER is not codec-independent, though. AV1's quantiser
            // scale runs 0-63 where H.264's runs 0-51, so the 20 that means
            // "good" to h264_nvenc means "very nearly lossless" to av1_nvenc:
            // a 28-second trim of a 183 MB 1440p90 clip came out at 349 MB,
            // heavier than the entire source. 32 is the AV1 target
            // BuildExportCodecArguments already settled on.
            var quality = useAv1 ? "32" : "20";
            args.AddRange(tier switch
            {
                ShareEncoderTier.Nvenc => new[] { "-cq", quality, "-b:v", "0" },
                ShareEncoderTier.Amf => new[] { "-rc", "cqp", "-qp_i", quality, "-qp_p", quality },
                ShareEncoderTier.Qsv => new[] { "-global_quality", quality },
                // The CPU tier is always libx264 - callers drop useAv1 before
                // they ever reach it - so this stays on the H.264 scale.
                _ => new[] { "-crf", "20" }
            });

            // Capped quality. The whole point of this mode is a trimmed clip
            // that is easy to send, so it must not come out heavier per second
            // than the recording it was cut from. The quality target above
            // decides how the bits get spent; this only stops a busy scene
            // spending more of them than the source itself ever did.
            //
            // Speed-adjusted because the ceiling is per second of OUTPUT: a 2x
            // clip packs two seconds of source into one, and capping that at
            // the source's own per-second rate would starve it.
            if (SelectedSizeBytes > 0 && Duration > TimeSpan.Zero && outputSeconds > 0)
            {
                var sourceBps = SelectedSourceSizeBytes * 8.0 / Duration.TotalSeconds;
                var speedRatio = Math.Max(1, durationSeconds / outputSeconds);
                var capKbps = Math.Max(500, (int)(sourceBps * speedRatio / 1000));
                args.AddRange(new[] { "-maxrate", $"{capKbps}k", "-bufsize", $"{capKbps * 2}k" });
            }
        }
        else
        {
            // AMF's bitrate-capped path needs rc explicitly switched to
            // vbr_peak first - left on its default (cqp) the b:v/maxrate/
            // bufsize below would be silently ignored and the file would
            // land at whatever size the quality setting happens to produce.
            if (tier == ShareEncoderTier.Amf)
            {
                args.AddRange(new[] { "-rc", "vbr_peak" });
            }
            var maxRateKbps = (int)(spec.VideoBitrateKbps * 1.45);
            var bufSizeKbps = spec.VideoBitrateKbps * 2;
            args.AddRange(new[] { "-b:v", $"{spec.VideoBitrateKbps}k", "-maxrate", $"{maxRateKbps}k", "-bufsize", $"{bufSizeKbps}k" });
        }

        args.AddRange(new[] { "-c:a", "aac", "-b:a", $"{ShareAudioBps / 1000}k" });

        MediaContainerOptions.AddFinalizedOptions(args, outputPath);
        args.AddRange(new[] { "-map_metadata", "0" });
        AppendOverlayBurnMarkers(args, overlays);
        args.Add(outputPath);
        return args;
    }

    public readonly record struct ShareEncodeSpec(int Width, int Height, double Fps, int VideoBitrateKbps, bool Downscaled, bool IsOriginalQuality);

    // Same ladder order RecorderCore uses for the
    // live capture path: NVIDIA first (this app already targets NVENC for
    // capture), then AMD AMF, then Intel QSV, then software as the last
    // resort that always works.
    public enum ShareEncoderTier { Nvenc, Amf, Qsv, Cpu }

    // 96k stereo AAC is transparent enough for game audio and buys back a
    // noticeable slice of a 10MB budget: on a one-minute clip 128k was eating
    // ~9% of everything available.
    private const int ShareAudioBps = 96_000;

    // Bits per pixel per frame below which H.264 stops holding up. 0.036 is
    // about where real encodes land at the low end of watchable - Twitch's
    // own 1080p60 at 6Mbps is 0.048, 720p30 at 1.2Mbps is 0.043 - and the
    // encoder settings above (B-frames, AQ, lookahead, slow/p6 presets) are
    // what make the bottom of that range hold together. The previous 0.07
    // was roughly "visually lossless" rather than "acceptable", which is why
    // a one-minute 1080p60 clip was being shoved all the way to 480p30 to
    // reach 10MB when 720p30 was comfortably achievable.
    private const double ShareBitsPerPixelFrameFloor = 0.036;

    // Ordered by pixel rate (width x height x fps) descending, so the first
    // tier that fits is always the most detailed one the budget allows and
    // quality steps down gently instead of falling off a cliff. Whether
    // dropping fps or resolution first is "better" is a matter of taste, so
    // this deliberately just spends the pixel budget rather than taking a
    // side: 1080p30 (62M px/s) outranks 720p60 (55M px/s), and both sit
    // between 900p60 and 900p30.
    private static readonly (int Width, int Height, double Fps)[] ShareLadder =
    {
        (1920, 1080, 60),
        (1600, 900, 60),
        (1920, 1080, 30),
        (1280, 720, 60),
        (1600, 900, 30),
        (1280, 720, 30),
        (960, 540, 30),
        (854, 480, 30)
    };

    // Picks the highest tier (never above source) whose bitrate need clears
    // the quality floor for the requested target size. If nothing clears it
    // even at the bottom tier, accepts reduced quality rather than an
    // unusably low (or negative) bitrate. targetBytes <= 0 means "no cap".
    public ShareEncodeSpec ComputeShareEncodeSpec(double durationSeconds, int sourceWidth, int sourceHeight, double sourceFps, long targetBytes, bool useAv1 = true)
    {
        // Container overhead plus whatever the rate control misses by. The
        // caller verifies the finished file and re-encodes smaller if it
        // still lands over, so this only has to be close, not a guarantee.
        const double OverheadMargin = 0.93;
        // AV1 buys roughly 45% at equal quality, so the same picture holds
        // together at a correspondingly lower bits-per-pixel.
        var floor = useAv1 ? ShareBitsPerPixelFrameFloor * 0.55 : ShareBitsPerPixelFrameFloor;

        var effectiveWidth = sourceWidth > 0 ? sourceWidth : ShareLadder[0].Width;
        var effectiveHeight = sourceHeight > 0 ? sourceHeight : ShareLadder[0].Height;
        var effectiveFps = sourceFps > 0 ? sourceFps : ShareLadder[0].Fps;

        if (targetBytes <= 0)
        {
            return new ShareEncodeSpec(effectiveWidth, effectiveHeight, effectiveFps, 0, Downscaled: false, IsOriginalQuality: true);
        }

        var videoBps = targetBytes * 8 / durationSeconds * OverheadMargin - ShareAudioBps;

        foreach (var tier in ShareLadder)
        {
            var fitted = FitShareTier(tier.Width, tier.Height, effectiveWidth, effectiveHeight);
            // 0.5 of slack on fps so a 59.94 source still counts as 60.
            if (tier.Fps > effectiveFps + 0.5) continue;
            if (videoBps < floor * fitted.Width * fitted.Height * tier.Fps) continue;

            var downscaled = fitted.Width != effectiveWidth || fitted.Height != effectiveHeight || Math.Abs(tier.Fps - effectiveFps) > 0.5;
            return new ShareEncodeSpec(fitted.Width, fitted.Height, tier.Fps, Math.Max(100, (int)(videoBps / 1000)), downscaled, IsOriginalQuality: false);
        }

        var last = ShareLadder[^1];
        var fallback = FitShareTier(last.Width, last.Height, effectiveWidth, effectiveHeight);
        var clamped = Math.Max(floor * fallback.Width * fallback.Height * last.Fps * 0.6, videoBps);
        return new ShareEncodeSpec(fallback.Width, fallback.Height, last.Fps, Math.Max(100, (int)(clamped / 1000)), Downscaled: true, IsOriginalQuality: false);
    }

    private static (int Width, int Height) FitShareTier(int tierWidth, int tierHeight, int sourceWidth, int sourceHeight)
    {
        var scale = Math.Min(1d, Math.Min((double)tierWidth / sourceWidth, (double)tierHeight / sourceHeight));
        return (
            Math.Max(2, (int)Math.Floor(sourceWidth * scale / 2) * 2),
            Math.Max(2, (int)Math.Floor(sourceHeight * scale / 2) * 2));
    }

    private static double VolumeMultiplier(double percent) => Math.Clamp(percent / 100d, 0, 1.5);

    // Hardware first: the CPU encoders here (libx265, and especially libaom-av1)
    // took minutes for clips a hardware encoder finishes in seconds. Which
    // hardware encoder is a per-machine question - this used to ask for NVENC
    // unconditionally, so AMD and Intel machines paid a guaranteed failed attempt
    // and then encoded everything on libx264 despite having a usable encoder of
    // their own. ExportEncoderProbe answers that once per run. Callers still
    // retry with useHardwareEncoder: false when ffmpeg fails, so the CPU path
    // remains the fallback for a codec the detected vendor cannot do (AV1 on
    // pre-RDNA3 AMD, say) rather than a separate user-facing choice.
    private IReadOnlyList<string> BuildExportCodecArguments(bool useHardwareEncoder)
    {
        if (useHardwareEncoder)
        {
            var codec = SelectedExportCodec?.Label;
            switch (ExportEncoderProbe.Family)
            {
                case "nvenc":
                    return codec switch
                    {
                        "H.265" => new[] { "-c:v", "hevc_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "24", "-b:v", "0" },
                        "AV1" => new[] { "-c:v", "av1_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "32", "-b:v", "0" },
                        _ => new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "20", "-b:v", "0" }
                    };

                // AMF spells quality control differently from NVENC: no -cq/-preset
                // pair, so the equivalent is constant-QP rate control with the
                // I/P quantisers set to the same targets used above.
                case "amf":
                    return codec switch
                    {
                        "H.265" => new[] { "-c:v", "hevc_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "24", "-qp_p", "24" },
                        "AV1" => new[] { "-c:v", "av1_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "32", "-qp_p", "32" },
                        _ => new[] { "-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "20", "-qp_p", "20" }
                    };

                // Quick Sync's single quality knob is -global_quality, on the same
                // 1-51 quantiser scale the other two use here.
                case "qsv":
                    return codec switch
                    {
                        "H.265" => new[] { "-c:v", "hevc_qsv", "-preset", "medium", "-global_quality", "24" },
                        "AV1" => new[] { "-c:v", "av1_qsv", "-preset", "medium", "-global_quality", "32" },
                        _ => new[] { "-c:v", "h264_qsv", "-preset", "medium", "-global_quality", "20" }
                    };
            }
        }

        return SelectedExportCodec?.Label switch
        {
            "H.265" => new[] { "-c:v", "libx265", "-preset", "veryfast", "-crf", "24" },
            "AV1" => new[] { "-c:v", "libaom-av1", "-cpu-used", "6", "-crf", "32", "-b:v", "0" },
            _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "20" }
        };
    }

    private void OpenMedia(MediaFileInfo media, bool preserveEditorText = false, bool showEditor = true,
        Avalonia.Media.Imaging.Bitmap? previewImage = null)
    {
        if (SpotifyProcessingPaths.IsProcessing(media.Path)) return;
        ResetVideoZoom();
        // Answered BEFORE SelectedVideoPath is overwritten one line down.
        // HydrateSelectedMediaAsync, HydrateOpenClipAsync and
        // AddOrUpdateLibraryClipAsync all re-enter here for the clip that is
        // ALREADY open, and rebuilding the lanes below throws away peaks that
        // are already painted - so a waveform that had finished drawing visibly
        // blanked and refilled for no reason the user could see.
        var isSameClipRebuild = string.Equals(SelectedVideoPath, media.Path, StringComparison.OrdinalIgnoreCase);
        var newEditorVisit = showEditor && (!IsEditorVisible || !isSameClipRebuild);
        if (showEditor) _editorStatsSidebarPreference.Begin(media.Path, newEditorVisit);
        else _editorStatsSidebarPreference.Close();
        // Same path is not the same FILE. Save Trim (and the corruption repair)
        // rewrite a clip in place, so a rebuild for the same path can be handed
        // bytes that have nothing to do with the peaks currently on screen.
        var mediaFileIdentity = (media.SizeBytes, media.LastWriteTimeUtc.Ticks);
        var carriedPeaksStillValid = isSameClipRebuild && SamePeakSource(_timelinePeaksSource, mediaFileIdentity);
        SelectedVideoName = media.Name;
        SelectedVideoPath = media.Path;
        _selectedVideoCodec = media.Tracks.FirstOrDefault(track => track.Type == "video")?.Codec ?? string.Empty;
        SelectMediaThumbnail(media.Path, media.ThumbnailPath, previewImage);
        // Set here, synchronously, so the thumbnail placeholder is already
        // showing by the moment IsEditorVisible flips true below - the actual
        // video load/decode is deferred a tick later (QueueEditorPlayback),
        // and without this the editor would briefly show an empty/black
        // VideoView in between.
        //
        // Only for an open that a playback start will actually follow, though.
        // Nothing else ever clears this flag, so the two calls that DON'T lead
        // to one were each raising a placeholder with no way back down:
        // PrepareClipForShare (showEditor: false) left it set for the rest of
        // the session, and the re-open from HydrateSelectedMediaAsync
        // (preserveEditorText: true) dropped it back over video that was
        // already playing.
        if (showEditor && !preserveEditorText) IsEditorVideoLoading = true;
        if (!preserveEditorText)
        {
            EditorTitle = media.Name;
            EditorDescription = string.Empty;
        }
        SelectedCreatedAtLocal = media.CreatedAt.ToLocalTime().DateTime;
        SelectedCreated = $"Created: {SelectedCreatedAtLocal:d MMM yyyy, H:mm}";
        SelectedQuality = media.Height > 0
            ? $"Video Quality: {ResolutionLabel(media.Height)}{FpsSuffix(media.Fps)}{BitrateSuffix(media.SizeBytes, media.Duration)}"
            : "Video Quality: Unknown";
        var clipInfo = ClipInfoSidecar.Load(Settings.LibraryFolder, media.Path);
        var totalSizeBytes = ClipStorageCalculator.Calculate(Settings.LibraryFolder, media.Path, clipInfo);
        SelectedSize = $"Size: {FormatBytes(totalSizeBytes)}";
        SelectedSizeBytes = totalSizeBytes;
        SelectedSourceSizeBytes = media.SizeBytes;
        SelectedAutoClipMarkers = clipInfo?.AutoClipMarkers ?? Array.Empty<ClipEventMarker>();
        OnPropertyChanged(nameof(SelectedAutoClipMarkers));
        LoadSelectedMatchStats(media, clipInfo);
        _selectedSpotifyTrack = clipInfo?.SpotifyTrack;
        _selectedSpotifyArtist = clipInfo?.SpotifyArtist;
        _selectedSpotifyAlbum = clipInfo?.SpotifyAlbum;
        _selectedSpotifyDurationMs = clipInfo?.SpotifyDurationMs;
        _selectedSpotifyProgressMs = clipInfo?.SpotifyProgressMs;
        // Sidecar-supplied: confined to the artwork archive (see SpotifyCoverArtStore).
        _selectedSpotifyArtPath = SpotifyCoverArtStore.TrustedArtPath(Settings.LibraryFolder, media.Path, clipInfo?.SpotifyArtPath) ?? SpotifyCoverArtStore.Existing(Settings.LibraryFolder, media.Path);
        _selectedSpotifyOverlayBurned = media.SpotifyOverlayBurned || clipInfo?.SpotifyOverlayBurned == true;
        _selectedOverlayManifestRecorded = clipInfo?.OverlayManifest is not null;
        _selectedOverlayManifest = ClipOverlayManifest.ForPlayback(clipInfo?.OverlayManifest ?? ClipOverlayManifest.Empty, media.Duration.TotalSeconds);
        _cameraOverlayLayerVisible = true;
        _peripheralOverlayLayerVisible = true;
        _cameraOverlayTransform = _selectedOverlayManifest.Camera?.InitialTransform;
        _peripheralOverlayTransform = _selectedOverlayManifest.Peripherals?.InitialTransform;
        _selectedHasSpotifyTimeline = SpotifyTimelineSidecar.Load(Settings.LibraryFolder, media.Path)?.Samples.Any(sample => sample.Available) == true;
        _spotifyOverlayLayerVisible = true;
        _spotifyOverlayTransform = null;
        if (!isSameClipRebuild) _isSpotifyOverlaySelected = false;
        OnPropertyChanged(nameof(SelectedSpotifyLabel));
        OnPropertyChanged(nameof(SelectedHasSpotifyTrack));
        OnPropertyChanged(nameof(SpotifyOverlayPreviewText));
        RaiseSpotifyOverlayPreviewChanged();
        var isMedalImport = !string.IsNullOrWhiteSpace(clipInfo?.MedalImportKey);
        SelectedCaptureBackend = isMedalImport
            ? "Imported from Medal"
            : "Captured with: ClypDat";
        SelectedMetadata = $"{SelectedQuality} - {SelectedSize}";
        // Share's bitrate/downscale math needs the source's raw dimensions -
        // SelectedQuality above only keeps a formatted display string.
        SelectedSourceWidth = media.Width;
        SelectedSourceHeight = media.Height;
        SelectedSourceFps = media.Fps;
        Duration = media.Duration;
        CurrentTime = TimeSpan.Zero;
        TrimStart = TimeSpan.Zero;
        TrimEnd = media.Duration;
        IsPlaying = false;
        var carriedPeaks = carriedPeaksStillValid
            ? TimelineTracks
                .Where(track => track.IsAudio && track.WaveformPeaks.Count > 0)
                .ToDictionary(track => track.StreamIndex, track => track.WaveformPeaks)
            : null;
        var nextTimelineTracks = new ObservableCollection<TrackLaneViewModel>();

        var hasVideo = false;
        var audioIndex = 0;
        var playableAudioStreams = PlayableAudioStreamIndexes(media.Tracks, isMedalImport);
        var timelineAudioTrackCount = playableAudioStreams.Count;
        // Video is not an audio track. Keep the standard roomy audio lanes
        // through Game Audio, Chat/Discord, and Microphone; compact only when
        // a fourth audio stream such as Spotify is present.
        var compactAudioLanes = timelineAudioTrackCount > 3;
        // Memory-cache lookup only. Missing strips decode asynchronously.
        Services.BitmapCache.TryGet(media.FilmstripPath, out var filmstrip);
        _mediaProbe.TryGetCachedWaveforms(media, out var cachedPeaks);
        foreach (var track in media.Tracks)
        {
            if (track.Type == "subtitle") continue;
            if (track.Type == "audio" && !playableAudioStreams.Contains(track.Index)) continue;

            var label = track.Type == "audio"
                ? AudioLaneLabel(track.Label, audioIndex)
                : "Video";
            var color = track.Type switch
            {
                "video" => "#05C7B7",
                "audio" => AudioColor(audioIndex, track.Label, label),
                _ => "#607080"
            };
            var lane = new TrackLaneViewModel(
                track.Index,
                label,
                track.Type,
                color,
                track.Type == "audio",
                track.VolumePercent,
                compactAudioLanes && track.Type == "audio");
            if (track.Type == "video")
            {
                hasVideo = true;
                lane.Filmstrip = filmstrip;
            }
            else if (track.Type == "audio")
            {
                // Memory cache first - it is authoritative for this exact
                // size+mtime - then whatever the lane being replaced was
                // already showing.
                if (cachedPeaks.TryGetValue(track.Index, out var peaks)) lane.WaveformPeaks = peaks;
                else if (carriedPeaks is not null && carriedPeaks.TryGetValue(track.Index, out var carried)) lane.WaveformPeaks = carried;
            }
            nextTimelineTracks.Add(lane);
            if (track.Type == "audio") audioIndex++;
        }

        if (!hasVideo)
        {
            nextTimelineTracks.Insert(0, new TrackLaneViewModel(0, "Video", "video", "#05C7B7", false) { Filmstrip = filmstrip });
        }

        TimelineTracks = nextTimelineTracks;
        OnPropertyChanged(nameof(TimelineTracks));

        RefreshSelectedSpotifyOverlayLane();

        // Every lane keeps its 6px separator except final audio lane. This
        // preserves gaps between game/chat/microphone tracks without leaving
        // an empty strip below the microphone row.
        var finalAudioTrack = TimelineTracks.LastOrDefault(track => track.IsAudio);
        if (finalAudioTrack is not null) finalAudioTrack.IsLastAudioTrack = true;

        OnPropertyChanged(nameof(TimelineTrackCount));
        OnPropertyChanged(nameof(EditorTimelineHeight));

        ApplyClipEditState(media.Path, restoreDescription: !preserveEditorText);
        RefreshCapturedOverlayLayerState();
        RefreshSpotifyOverlayLayerState();
        RaiseSpotifyOverlayPreviewChanged();
        if (newEditorVisit) ActiveEditorSidebarSection = EditorSidebarSection.Info;
        IsEditorVisible = showEditor;
        if (showEditor) ApplyEditorStatsDefault();
        StartFilmstripLoad(media);
        // Checked against the LANES, not against media.Tracks: the pre-mix
        // skip above means the lane set can be a strict subset of the
        // audio streams, and a track with no lane has nothing to paint.
        var everyAudioLanePainted = TimelineTracks.Where(track => track.IsAudio).All(track => track.WaveformPeaks.Count > 0);
        // Whatever the lanes are holding now came from this file.
        _timelinePeaksSource = mediaFileIdentity;
        // Deliberately the stricter flag: a decode already in flight for this
        // path was reading the PRE-rewrite bytes, so it must be restarted rather
        // than left to finish and publish into the new lanes.
        StartWaveformLoad(media, everyAudioLanePainted, carriedPeaksStillValid);
    }

    // The first stream of a multi-track Medal import is its pre-mix. New replay
    // clips identify their pre-mix by title. Timeline lanes, playback, and hover
    // warmup all use this selection so the pre-mix cannot duplicate sources.
    // A single audio stream is always playable, even if named "All Tracks".
    internal static IReadOnlyList<int> PlayableAudioStreamIndexes(IEnumerable<MediaTrackInfo> tracks, bool isMedalImport)
    {
        var audio = tracks.Where(track => track.Type == "audio").ToArray();
        var skipFirst = audio.Length > 1 && (isMedalImport || string.Equals(audio[0].Label, "All Tracks", StringComparison.Ordinal));
        return (skipFirst ? audio[1..] : audio).Select(track => track.Index).ToArray();
    }

    // The lanes may keep their painted peaks only while they still describe the
    // file being opened. Size alone already moves on any trim; ticks are only
    // compared when both sides have them, because a MediaFileInfo restored from
    // an older library-cache row can carry a default LastWriteTimeUtc, and
    // treating that as a mismatch would blank a perfectly good waveform on an
    // ordinary same-clip rebuild - the exact flicker carriedPeaks exists to
    // prevent.
    private static bool SamePeakSource((long SizeBytes, long WriteTicks) painted, (long SizeBytes, long WriteTicks) media)
    {
        if (painted.SizeBytes != media.SizeBytes) return false;
        return painted.WriteTicks == 0 || media.WriteTicks == 0 || painted.WriteTicks == media.WriteTicks;
    }

    private void ApplyClipEditState(string path, bool restoreDescription = true)
    {
        var edit = ClipEditSidecar.Load(Settings.LibraryFolder, path);
        if (edit is null)
        {
            if (!Settings.ClipEdits.TryGetValue(ClipEditKey(path), out edit)) return;
            // Migrate this clip's edit state out of settings.json and into its own
            // sidecar file the first time it's opened after upgrading.
            ClipEditSidecar.Save(Settings.LibraryFolder, path, edit);
            Settings.ClipEdits.Remove(ClipEditKey(path));
            SaveSettings();
        }
        _spotifyOverlayLayerVisible = edit.SpotifyOverlayVisible;
        _spotifyOverlayTransform = edit.SpotifyOverlayTransform;
        _cameraOverlayLayerVisible = edit.CameraOverlayVisible;
        _peripheralOverlayLayerVisible = edit.PeripheralOverlayVisible;
        _cameraOverlayTransform = edit.CameraOverlayTransform ?? _selectedOverlayManifest.Camera?.InitialTransform;
        _peripheralOverlayTransform = edit.PeripheralOverlayTransform ?? _selectedOverlayManifest.Peripherals?.InitialTransform;
        if (Duration > TimeSpan.Zero)
        {
            var start = TimeSpan.FromSeconds(Math.Clamp(edit.TrimStartSeconds, 0, Duration.TotalSeconds));
            var end = TimeSpan.FromSeconds(Math.Clamp(edit.TrimEndSeconds, 0, Duration.TotalSeconds));
            if (end <= TimeSpan.Zero || end < start) end = Duration;
            TrimStart = start;
            TrimEnd = end;
            CurrentTime = TrimStart;
        }

        foreach (var track in TimelineTracks.Where(track => track.IsAudio))
        {
            if (edit.TrackVolumes.TryGetValue(track.StreamIndex, out var volume))
            {
                track.VolumePercent = Math.Clamp(volume, 0, 150);
            }
            track.IsMuted = edit.MutedTrackIndexes?.Contains(track.StreamIndex) == true;
        }

        // NormalizeSpeed turns a sidecar written before effects existed - where
        // SpeedMultiplier deserializes as 0 - back into 1x rather than into a
        // divide that produces an infinite export length.
        _suppressClipEditSave = true;
        try
        {
            TextEffects.Clear();
            BlurEffects.Clear();
            foreach (var effect in edit.TextEffects ?? []) TextEffects.Add(effect);
            foreach (var effect in edit.BlurEffects ?? []) BlurEffects.Add(effect);
            NotifyTimedEffectsChanged();
            ClipSpeed = ClipRenderFilters.NormalizeSpeed(edit.SpeedMultiplier);
            ClipCropMode = ClipRenderFilters.NormalizeCropMode(edit.CropMode);
            // Unconditional, not left to the setters: opening a second clip with
            // the same effects as the first changes no property, but the source
            // dimensions behind ActiveCropRect and the duration behind
            // ExportDuration are the new clip's.
            OnEditorEffectsChanged();
        }
        finally
        {
            _suppressClipEditSave = false;
        }

        // OpenMedia clears this to empty before calling in, so a clip with no
        // saved description correctly shows an empty box rather than inheriting
        // the previously opened clip's text. Skipped when the caller is
        // preserving editor text (a re-open of the clip already on screen) -
        // that path exists precisely to keep what the user has typed, and
        // reloading the sidecar over it would discard an unsaved edit.
        if (restoreDescription) EditorDescription = edit.Description ?? string.Empty;
    }

    private void ClearSelection()
    {
        _selectedPaths.Clear();
        foreach (var clip in AllClips) clip.SelectionOrder = 0;
        _selectionOrder.Clear();
        NotifySelectionChrome();
    }

    // Recomputes each card's IsDaySelected against the active game scope, so
    // a filtered game's date checkbox never reflects hidden clips from other
    // games that happen to share that date.
    private void UpdateDaySelectionStates()
    {
        foreach (var dayGroup in AllClips.GroupBy(clip => clip.CreatedAt.ToLocalTime().Date))
        {
            var scoped = dayGroup.Where(clip => clip.IsMatchedByGameFilter).ToArray();
            var allSelected = scoped.Length > 0 && scoped.All(clip => clip.IsSelected);
            foreach (var clip in dayGroup) clip.IsDaySelected = allSelected;
        }
    }

    // projectionCurrent: the caller just ran ApplyLibraryFilters, so date
    // headers and the grid projection already match the library.
    private void NotifyLibraryChrome(bool projectionCurrent = false)
    {
        OnPropertyChanged(nameof(LibraryHeaderDate));
        OnPropertyChanged(nameof(LibraryHeaderGame));
        OnPropertyChanged(nameof(LibraryTitle));
        OnPropertyChanged(nameof(LibraryFolderDisplay));
        OnPropertyChanged(nameof(LibraryLocationText));
        OnPropertyChanged(nameof(LibrarySizeDisplay));
        OnPropertyChanged(nameof(HasDriveStats));
        OnPropertyChanged(nameof(LibraryDriveFreeOfTotalDisplay));
        OnPropertyChanged(nameof(LibraryDriveUsedPercentDisplay));
        OnPropertyChanged(nameof(LibraryDriveUsedFraction));
        OnPropertyChanged(nameof(LibraryUsedFractionOfDrive));
        OnPropertyChanged(nameof(LibraryOtherUsedFractionOfDrive));
        OnPropertyChanged(nameof(MedalImportFractionOfDrive));
        OnPropertyChanged(nameof(SteelSeriesImportFractionOfDrive));
        OnPropertyChanged(nameof(LibraryClipsUsageDisplay));
        OnPropertyChanged(nameof(HasMedalImports));
        OnPropertyChanged(nameof(MedalImportUsageDisplay));
        OnPropertyChanged(nameof(HasSteelSeriesImports));
        OnPropertyChanged(nameof(SteelSeriesImportUsageDisplay));
        OnPropertyChanged(nameof(LibraryOtherUsageDisplay));
        OnPropertyChanged(nameof(LibraryPossibleClipsDisplay));
        NotifyStorageChrome();
        NotifySelectionChrome();
        // Cached library data already supplied exact game counts before cards
        // began arriving. Rebuilding this for each trickled-in card would
        // replace that complete sidebar with a partial one until restore ends.
        if (!_isRestoringCachedLibrary) RecomputeGameFilterBadges();
        if (projectionCurrent) return;
        UpdateFirstOfDateFlags();
        RebuildLibraryProjection();
    }

    // AllClips is always sorted newest-first, so the first clip encountered
    // per distinct date is the one the date header should render on -
    // matches where the old shared per-day group header used to sit (the
    // top of that day's clips).
    private void UpdateFirstOfDateFlags()
    {
        var seenDates = new HashSet<DateTime>();
        foreach (var clip in AllClips.Where(clip => clip.IsVisibleInLibrary))
        {
            clip.IsFirstOfDate = seenDates.Add(clip.CreatedAt.ToLocalTime().Date);
        }

        foreach (var clip in AllClips.Where(clip => !clip.IsVisibleInLibrary)) clip.IsFirstOfDate = false;
    }

    private readonly HashSet<string> _activeGameFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeClipTypeFilters = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<FilterOptionViewModel> GameFilterOptions { get; } = new();
    public ObservableCollection<FilterOptionViewModel> ClipTypeFilterOptions { get; } = new();

    // How many games the sidebar rail shows inline before the rest fold into
    // the automatic "More Games" folder.
    private const int TopGameRailCount = 5;
    private const string AutomaticFolderId = "__more__";

    // What the sidebar rail actually renders, top to bottom: a mix of
    // FilterOptionViewModel (a loose game) and GameRailFolderViewModel (a
    // folder, expandable in place). Rebuilt by RebuildGameRail - see there for
    // the automatic-vs-customised split.
    public ObservableCollection<object> GameRailEntries { get; } = new();

    /// <summary>
    /// Renames a game for real: every clip of it moves into the new game's
    /// folder under a filename built from the new name, its sidecar's stored
    /// game is rewritten, and the settings that reference the old name follow.
    /// A display-only override would have been far less work, but it leaves
    /// the library on disk saying something different to the library on
    /// screen - and the folder names are what a user browsing their clips in
    /// Explorer actually sees.
    ///
    /// Per-clip failures (a file open in another program, a permission
    /// problem) are counted and reported rather than aborting the rest: a
    /// half-renamed game still shows both names and can simply be renamed
    /// again.
    /// </summary>
    public async Task<(int Renamed, int Failed)> RenameGameAsync(string currentName, string newName)
    {
        newName = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(currentName) || string.IsNullOrWhiteSpace(newName)) return (0, 0);
        if (string.Equals(currentName, newName, StringComparison.Ordinal)) return (0, 0);

        var libraryRoot = Settings.LibraryFolder;
        if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot)) return (0, 0);
        using var shutdownGuard = ShutdownGuard.Begin("Renaming game");

        var targets = AllClips
            .Where(clip => string.Equals(clip.GameFilterKey, currentName, StringComparison.OrdinalIgnoreCase))
            .Select(clip => (clip.Path, clip.Duration))
            .ToArray();

        var renamed = 0;
        var failed = 0;
        var moves = new List<(string OldPath, string NewPath)>();

        foreach (var (path, knownDuration) in targets)
        {
            var destination = await MoveClipToGameAsync(path, knownDuration, newName);
            if (destination is null)
            {
                failed++;
                continue;
            }

            moves.Add((path, destination));
            renamed++;
        }

        // Anything else holding the old name. The capture-backend rows are
        // keyed by executable, so only their label needs rewriting.
        foreach (var over in Settings.GameCaptureOverrides.Where(row => string.Equals(row.DisplayName, currentName, StringComparison.OrdinalIgnoreCase)))
        {
            over.DisplayName = newName;
        }

        // Any display-only override left over from before renames moved files.
        Settings.GameDisplayNameOverrides.Remove(currentName);
        foreach (var stale in Settings.GameDisplayNameOverrides
                     .Where(pair => string.Equals(pair.Value, currentName, StringComparison.OrdinalIgnoreCase))
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            Settings.GameDisplayNameOverrides.Remove(stale);
        }

        // The icon cache is keyed by display name, so carry the artwork across
        // rather than making the new name resolve from scratch - which for a
        // renamed game often finds nothing, the rename frequently being the
        // thing that made the old name unrecognisable in the first place.
        GameIconService.CopyCachedIcon(currentName, newName);

        // The game's own folders are left behind empty by the moves above.
        RemoveEmptyGameFolder(LibraryLayout.VideoDirectory(libraryRoot, TimeSpan.Zero, currentName));
        RemoveEmptyGameFolder(LibraryLayout.VodDirectory(libraryRoot, currentName));

        RebuildGameCaptureRows();
        SaveSettings();

        // The cards that moved are updated in place rather than rebuilding the
        // library: a full refresh clears every card, re-enumerates the folder
        // and re-reads a sidecar per clip, which on a big library is a visible
        // stall and a scroll position lost - for what is only ever a change of
        // name and folder on a handful of clips ClypDat has just moved itself.
        foreach (var (oldPath, newPath) in moves)
        {
            var card = AllClips.FirstOrDefault(clip => string.Equals(clip.Path, oldPath, StringComparison.OrdinalIgnoreCase));
            card?.UpdateMedia(_mediaProbe.CreateLibraryStub(newPath));
        }

        // Selection is tracked by path, and every one of those just changed.
        ClearSelection();
        RecomputeGameFilterBadges();
        NotifyLibraryChrome();
        OnPropertyChanged(nameof(LibraryTitle));

        AppLog.Info($"Game renamed: '{currentName}' -> '{newName}' ({renamed} clips moved, {failed} failed).");
        return (renamed, failed);
    }

    /// <summary>
    /// Files one clip under a game: moves it into that game's folder with a
    /// filename built from the new name, brings its sidecars and per-clip
    /// edits along, and records the game in its .info.json. Returns the new
    /// path, or null if it couldn't be moved. Shared by renaming a whole game
    /// and by assigning a game to individual clips.
    /// </summary>
    private async Task<string?> MoveClipToGameAsync(string path, TimeSpan knownDuration, string game)
    {
        using var fileOperation = SpotifyProcessingPaths.TryRead(path);
        if (fileOperation is null) return null;
        using var shutdownGuard = ShutdownGuard.Begin("Moving clip");
        var libraryRoot = Settings.LibraryFolder;
        try
        {
            if (!File.Exists(path)) return null;

            // Duration decides Clips/ vs VODs/, so it has to be right even for
            // a clip hydration hasn't reached yet.
            var duration = knownDuration > TimeSpan.Zero ? knownDuration : await _mediaProbe.GetDurationAsync(path);
            var info = ClipInfoSidecar.Load(libraryRoot, path);
            var timestamp = info?.CapturedAt?.LocalDateTime ?? File.GetCreationTime(path);
            var title = string.IsNullOrWhiteSpace(info?.FileTitle)
                ? ClipFileNaming.StripTimestampSuffix(Path.GetFileNameWithoutExtension(path))
                : info.FileTitle;

            var destinationDirectory = LibraryLayout.VideoDirectory(libraryRoot, duration, game);
            Directory.CreateDirectory(destinationDirectory);
            var fileName = ClipFileNaming.BuildFileName(title, timestamp, Path.GetExtension(path), Settings.ClipFileNameScheme, Settings.CustomClipFileNameTemplate, game);
            var desiredPath = Path.Combine(destinationDirectory, fileName);
            var destinationPath = string.Equals(path, desiredPath, StringComparison.OrdinalIgnoreCase)
                ? path
                : ClipFileNaming.BuildUniquePath(destinationDirectory, fileName);

            if (!string.Equals(path, destinationPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(path, destinationPath);
                MoveClipSidecars(path, destinationPath);
                _mediaProbe.MoveCacheFor(path, destinationPath);
                if (Settings.ClipEdits.Remove(ClipEditKey(path), out var edit)) Settings.ClipEdits[ClipEditKey(destinationPath)] = edit;
                // Same marker AddOrUpdateLibraryClipAsync uses: the folder
                // watcher will see the move, and the caller updates the card
                // itself.
                _recentlySelfAddedPaths[destinationPath] = DateTime.UtcNow;
                _recentlySelfAddedPaths[path] = DateTime.UtcNow;
            }

            ClipInfoSidecar.Save(libraryRoot, destinationPath, new ClipInfo(
                game,
                info?.AutoClipEventType,
                title,
                info?.CapturedAt?.LocalDateTime ?? timestamp,
                info?.MedalImportKey,
                SteelSeriesImportKey: info?.SteelSeriesImportKey));
            return destinationPath;
        }
        catch (Exception error)
        {
            AppLog.Error($"Could not file {path} under '{game}'", error);
            return null;
        }
    }

    /// <summary>
    /// Assigns a game to specific clips - the way out of "Unknown Game" and
    /// "No game detected", where detection had nothing to go on at capture
    /// time and the clips are all lumped together despite being from different
    /// games. Renaming the group would be wrong for exactly that reason, so
    /// this works per clip.
    /// </summary>
    public async Task<(int Moved, int Failed)> SetClipsGameAsync(IReadOnlyList<ClipCardViewModel> clips, string game)
    {
        game = game?.Trim() ?? string.Empty;
        if (clips.Count == 0 || string.IsNullOrWhiteSpace(game)) return (0, 0);

        var libraryRoot = Settings.LibraryFolder;
        if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot)) return (0, 0);

        var previousGames = clips
            .Select(clip => clip.GameFilterKey)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var moved = 0;
        var failed = 0;
        foreach (var clip in clips.ToArray())
        {
            var destination = await MoveClipToGameAsync(clip.Path, clip.Duration, game);
            if (destination is null)
            {
                failed++;
                continue;
            }

            clip.UpdateMedia(_mediaProbe.CreateLibraryStub(destination));
            moved++;
        }

        // A game the last of its clips just left has an empty folder behind it.
        foreach (var previous in previousGames.Where(name => !string.Equals(name, game, StringComparison.OrdinalIgnoreCase)))
        {
            RemoveEmptyGameFolder(LibraryLayout.VideoDirectory(libraryRoot, TimeSpan.Zero, previous));
            RemoveEmptyGameFolder(LibraryLayout.VodDirectory(libraryRoot, previous));
        }

        SaveSettings();
        ClearSelection();
        RecomputeGameFilterBadges();
        // The moved clips are the SAME ClipCardViewModel instances (just
        // UpdateMedia'd onto their new path/game above), not freshly built
        // ones - their IsMatchedByGameFilter flag still reflects whichever
        // game they matched BEFORE the move. Without this, a clip moved out
        // of the game currently being filtered on stayed visible under that
        // filter instead of instantly dropping out of view into its new
        // game's own grouping.
        ApplyGameFilters();
        ApplySearchFilter();
        NotifyLibraryChrome();
        OnPropertyChanged(nameof(LibraryTitle));
        AppLog.Info($"Clips filed under '{game}': {moved} moved, {failed} failed.");
        return (moved, failed);
    }

    private static void RemoveEmptyGameFolder(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception error)
        {
            AppLog.Error($"Game rename: could not remove empty folder {directory}", error);
        }
    }

    private bool _isRefreshingGameIcons;
    private string _gameIconRefreshStatus = string.Empty;

    public bool IsRefreshingGameIcons
    {
        get => _isRefreshingGameIcons;
        private set => SetProperty(ref _isRefreshingGameIcons, value);
    }

    public string GameIconRefreshStatus
    {
        get => _gameIconRefreshStatus;
        private set => SetProperty(ref _gameIconRefreshStatus, value);
    }

    /// <summary>
    /// Settings > Game Detection's "Refresh game icons". Icons are cached
    /// forever once found, which is right almost always and useless the one
    /// time a game resolved to a launcher's logo or the wrong store entry -
    /// this is the way out of that without going and deleting AppData by hand.
    /// Drops the cached images, refetches the curated list ignoring its
    /// once-a-day window, and looks every game up again from scratch.
    /// </summary>
    public async Task RefreshGameIconsAsync()
    {
        if (IsRefreshingGameIcons) return;
        if (CaptureBackgroundWorkGate.IsCaptureActive)
        {
            _gameIconWorkQueued = true;
            GameIconRefreshStatus = "Queued until replay stops.";
            AppLog.Info("Game icon refresh queued until replay recording stops.");
            return;
        }
        IsRefreshingGameIcons = true;
        GameIconRefreshStatus = "Refreshing...";
        try
        {
            var captureToken = CaptureBackgroundWorkGate.CaptureCancellation;
            var removed = await Task.Run(GameIconService.ClearCache);
            await RemoteGameIconsService.ForceRefreshAsync(captureToken);

            // Clearing the rail's own bitmaps is what makes the games count as
            // missing again - RequestMissingGameIcons goes off HasIcon, and the
            // options are still holding the images loaded before the wipe.
            foreach (var option in GameFilterOptions) option.Icon = null;

            var total = GameFilterOptions.Count;
            RequestMissingGameIcons();

            // The lookups themselves are fire-and-forget (each pushes its own
            // icon into the rail as it lands), so this reports the wipe, not a
            // finished download.
            GameIconRefreshStatus = total == 0
                ? $"Cleared {removed} cached icons."
                : $"Cleared {removed} cached icons - looking up {total} games again.";
            AppLog.Info($"Game icons refreshed by user: {removed} cached images removed, {total} games queued.");
        }
        catch (OperationCanceledException) when (CaptureBackgroundWorkGate.IsCaptureActive)
        {
            _gameIconWorkQueued = true;
            GameIconRefreshStatus = "Queued until replay stops.";
        }
        catch (Exception error)
        {
            AppLog.Error("Game icon refresh failed", error);
            GameIconRefreshStatus = "Refresh failed - see the log for details.";
        }
        finally
        {
            IsRefreshingGameIcons = false;
        }
    }

    // Any game with clips but no icon yet gets one resolved from the internet,
    // so artwork doesn't depend on this install ever having seen the game
    // running. Fire-and-forget: each lookup caches to disk and pushes itself
    // into the rail when it lands, and GameIconService only tries a given game
    // once per session.
    private void RequestMissingGameIcons()
    {
        // Curated assets can replace stale cached or executable icons, so sweep
        // every game name once, not only empty slots.
        var missing = GameFilterOptions.Select(option => option.Key).ToArray();
        if (missing.Length == 0) return;
        if (CaptureBackgroundWorkGate.IsCaptureActive)
        {
            _gameIconWorkQueued = true;
            return;
        }

        // Cancel only: the running sweep still reads its token and disposes
        // the source in its own finally. Disposing it here as well threw
        // ObjectDisposedException inside that sweep, unobserved.
        try { _gameIconSweepCts?.Cancel(); } catch (ObjectDisposedException) { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(CaptureBackgroundWorkGate.CaptureCancellation);
        _gameIconSweepCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var gameKey in missing)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!await GameIconService.EnsureFromNetworkAsync(gameKey, cts.Token)) continue;
                    Dispatcher.UIThread.Post(() => ApplyGameIcon(gameKey));
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                _gameIconWorkQueued = true;
            }
            finally
            {
                if (ReferenceEquals(_gameIconSweepCts, cts)) _gameIconSweepCts = null;
                cts.Dispose();
            }
        });
    }

    // A freshly-extracted icon has to reach the rail rows that were built
    // before it existed - they're the same instances in Top/Overflow, so
    // updating the GameFilterOptions entry updates whichever list shows it.
    public void ApplyGameIcon(string gameKey)
    {
        var icon = GameIconService.TryLoad(gameKey);
        if (icon is null) return;

        foreach (var option in GameFilterOptions)
        {
            if (string.Equals(option.Key, gameKey, StringComparison.OrdinalIgnoreCase)) option.Icon = icon;
        }

        // A folder's collapsed tile shows its FIRST game's icon, computed
        // from Games[0] rather than observed live - if that first game is
        // this one and its icon just landed, the folder needs telling
        // directly, or the tile would sit on its fallback badge until
        // something else happens to rebuild the whole rail.
        foreach (var folder in GameRailEntries.OfType<GameRailFolderViewModel>())
        {
            if (folder.Games.Count > 0 && string.Equals(folder.Games[0].Key, gameKey, StringComparison.OrdinalIgnoreCase))
            {
                folder.NotifyGamesChanged();
            }
        }
    }

    public bool IsGameFilterActive => _activeGameFilters.Count > 0;
    public bool IsClipTypeFilterActive => _activeClipTypeFilters.Count > 0;

    // The rail's own single-select key, for the header Back/Forward history
    // to snapshot - null when nothing's active, or when Combine has more
    // than one held at once (history only tracks the rail's single-select
    // navigation, not the checklist dropdowns' arbitrary multi-select).
    public string? ActiveGameFilterKey => _activeGameFilters.Count == 1 ? _activeGameFilters.First() : null;
    public string? ActiveClipTypeFilterKey => _activeClipTypeFilters.Count == 1 ? _activeClipTypeFilters.First() : null;

    // "All Clips" is universal reset state. It is active only when neither
    // game nor clip-type filter group is selected, including combined mode.
    public bool IsAllClipsActive => !IsGameFilterActive && !IsClipTypeFilterActive && string.IsNullOrWhiteSpace(_librarySearchText);

    private const string ClipTypeManual = "Manual";
    private const string ClipTypeAutoClip = "AutoClip";
    private const string ClipTypeVod = "Vod";
    private const string ClipTypeImported = "Imported";

    // Rebuilds the Game Filters / Clip Type Filters checklist option lists -
    // works the same for ClypDat-recorded and Medal-imported clips since both
    // resolve GameFilterKey (TileTopLabel) the same way. Re-run any time the
    // library's clip set changes, not just once.
    private void RecomputeGameFilterBadges()
    {
        var countsByGame = AllClips
            .GroupBy(clip => clip.GameFilterKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var removedAnyGameFilter = SetGameFilterOptions(countsByGame, removeMissingActiveFilter: true);

        // Same "(count)" suffix the game filter rows above already get.
        var manualCount = AllClips.Count(clip => clip.IsManualClip);
        var autoClipCount = AllClips.Count(clip => clip.IsAutoClip);
        var vodCount = AllClips.Count(clip => clip.IsVod);
        var importedCount = AllClips.Count(clip => clip.IsMedalImport || clip.IsSteelSeriesImport);
        var hasImports = importedCount > 0;
        var removedAnyClipTypeFilter = !hasImports && _activeClipTypeFilters.Remove(ClipTypeImported);

        ClipTypeFilterOptions.Clear();
        ClipTypeFilterOptions.Add(new FilterOptionViewModel(ClipTypeManual, $"Manual Clips ({manualCount})", _activeClipTypeFilters.Contains(ClipTypeManual), OnClipTypeFilterOptionChanged));
        ClipTypeFilterOptions.Add(new FilterOptionViewModel(ClipTypeAutoClip, $"Auto-Clips ({autoClipCount})", _activeClipTypeFilters.Contains(ClipTypeAutoClip), OnClipTypeFilterOptionChanged));
        ClipTypeFilterOptions.Add(new FilterOptionViewModel(ClipTypeVod, $"Full Session / VODs ({vodCount})", _activeClipTypeFilters.Contains(ClipTypeVod), OnClipTypeFilterOptionChanged));
        if (hasImports)
        {
            ClipTypeFilterOptions.Add(new FilterOptionViewModel(ClipTypeImported, $"Imported ({importedCount})", _activeClipTypeFilters.Contains(ClipTypeImported), OnClipTypeFilterOptionChanged));
        }

        if (removedAnyGameFilter) ApplyGameFilters();
        if (removedAnyClipTypeFilter) ApplyClipTypeFilters();
        if (removedAnyGameFilter || removedAnyClipTypeFilter)
        {
            OnPropertyChanged(nameof(IsGameFilterActive));
            OnPropertyChanged(nameof(IsClipTypeFilterActive));
            OnPropertyChanged(nameof(IsAllClipsActive));
            OnPropertyChanged(nameof(LibraryTitle));
        }
    }

    private bool IsCachedStateVod(CachedClipState state)
    {
        if (state.Media.Duration.TotalSeconds > LibraryLayout.ClipMaximumDurationSeconds) return true;
        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder)) return false;
        var relative = Path.GetRelativePath(LibraryLayout.VodsRoot(Settings.LibraryFolder), state.Media.Path);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private bool SetGameFilterOptions(IReadOnlyDictionary<string, int> countsByGame, bool removeMissingActiveFilter)
    {
        var removedAnyGameFilter = removeMissingActiveFilter && _activeGameFilters.RemoveWhere(name => !countsByGame.ContainsKey(name)) > 0;

        // A previously-active game filter's target game can disappear
        // entirely (its last clip got deleted) - drop it from the active
        // set rather than leave the library showing zero clips with no
        // visible way to tell why.
        GameFilterOptions.Clear();
        foreach (var game in countsByGame.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            GameFilterOptions.Add(new FilterOptionViewModel(
                game.Key,
                $"{game.Key} ({game.Value})",
                _activeGameFilters.Contains(game.Key),
                OnGameFilterOptionChanged)
            {
                Icon = GameIconService.TryLoad(game.Key)
            });
        }

        RebuildGameRail();
        RequestMissingGameIcons();
        return removedAnyGameFilter;
    }

    // ---- Sidebar game rail: folders, ordering, drag/drop ------------------
    //
    // Two modes, chosen entirely by whether Settings.GameRailOrder has
    // anything in it:
    //
    //  - Automatic (order empty): the rail is exactly what it always was -
    //    the most-clipped few games inline, everything else folded into an
    //    unnamed overflow folder. That folder is SYNTHETIC: it has no
    //    GameRailFolder behind it in settings, can't be renamed, and rebuilds
    //    itself from scratch (in clip-count order) every time. Nothing here
    //    is persisted, so a library that's never been organised looks
    //    identical to how it always did, just with the old expand-in-place
    //    chevron replaced by a real (if temporary) folder tile.
    //
    //  - Customised (order non-empty): the rail renders Settings.GameRailOrder
    //    literally - each token is either "game:<key>" (a loose game) or
    //    "folder:<id>" (a real, persisted GameRailFolder). Any current game
    //    that isn't mentioned by any token (new since the last customisation)
    //    is appended at the end, so nothing a user organised can silently
    //    swallow a game that shows up later.
    //
    // The switch from automatic to customised happens exactly once, the first
    // time the user actually does something - see EnsureCustomOrderSeeded.
    // Rendering itself (this method) never mutates settings.
    // GameRailFolderViewModel instances are rebuilt from scratch on every
    // rail action, so IsExpanded can't just live on the (disposable) view
    // model - this is what actually survives across rebuilds, keyed by
    // folder id (the automatic overflow folder's fixed sentinel id while
    // it's still automatic, a real GUID once it's been organised).
    private readonly HashSet<string> _expandedGameFolderIds = new(StringComparer.OrdinalIgnoreCase);

    private void OnGameFolderExpandedChanged(string folderId, bool expanded)
    {
        if (expanded) _expandedGameFolderIds.Add(folderId);
        else _expandedGameFolderIds.Remove(folderId);
    }

    private void RebuildGameRail()
    {
        var byKey = GameFilterOptions.ToDictionary(option => option.Key, StringComparer.OrdinalIgnoreCase);

        GameRailEntries.Clear();

        if (Settings.GameRailOrder.Count == 0)
        {
            foreach (var option in GameFilterOptions.Take(TopGameRailCount))
            {
                GameRailEntries.Add(option);
            }

            var overflow = GameFilterOptions.Skip(TopGameRailCount).ToArray();
            if (overflow.Length > 0)
            {
                var automatic = new GameRailFolderViewModel(AutomaticFolderId, "More Games", isAutomatic: true, OnGameFolderExpandedChanged);
                automatic.SetExpandedSilently(_expandedGameFolderIds.Contains(AutomaticFolderId));
                foreach (var option in overflow) automatic.Games.Add(option);
                automatic.NotifyGamesChanged();
                GameRailEntries.Add(automatic);
            }

            return;
        }

        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in Settings.GameRailOrder)
        {
            if (TryParseGameToken(token, out var gameKey))
            {
                if (!byKey.TryGetValue(gameKey, out var option) || !placed.Add(gameKey)) continue;
                GameRailEntries.Add(option);
            }
            else if (TryParseFolderToken(token, out var folderId))
            {
                var folder = Settings.GameRailFolders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));
                if (folder is null) continue;

                var folderVm = new GameRailFolderViewModel(folder.Id, folder.Name, isAutomatic: false, OnGameFolderExpandedChanged);
                folderVm.SetExpandedSilently(_expandedGameFolderIds.Contains(folder.Id));
                foreach (var key in folder.GameKeys)
                {
                    if (!byKey.TryGetValue(key, out var option) || !placed.Add(key)) continue;
                    folderVm.Games.Add(option);
                }
                folderVm.NotifyGamesChanged();
                // An empty folder (every game it held has since lost all its
                // clips) still renders - deleting it out from under the user
                // for something as transient as a clip count would be more
                // surprising than a folder that's briefly empty.
                GameRailEntries.Add(folderVm);
            }
        }

        foreach (var option in GameFilterOptions)
        {
            if (placed.Add(option.Key)) GameRailEntries.Add(option);
        }
    }

    // Which folder (if any) currently renders this game - drives the "Remove
    // from folder" menu item's visibility and excludes a game's own folder
    // from its "Move to folder" list. Reads the CURRENT render (GameRailEntries),
    // so it answers correctly in both automatic and customised mode without
    // caring which one is active.
    public string? FindContainingFolderId(string gameKey) =>
        GameRailEntries.OfType<GameRailFolderViewModel>()
            .FirstOrDefault(folder => folder.Games.Any(game => string.Equals(game.Key, gameKey, StringComparison.OrdinalIgnoreCase)))
            ?.Id;

    private static bool TryParseGameToken(string token, out string key)
    {
        if (token.StartsWith("game:", StringComparison.Ordinal))
        {
            key = token["game:".Length..];
            return true;
        }
        key = string.Empty;
        return false;
    }

    private static bool TryParseFolderToken(string token, out string id)
    {
        if (token.StartsWith("folder:", StringComparison.Ordinal))
        {
            id = token["folder:".Length..];
            return true;
        }
        id = string.Empty;
        return false;
    }

    // Converts the automatic layout into a real, persisted one - a no-op once
    // that's already happened. Called from every action that organises the
    // rail (never from rendering), so simply looking at the sidebar never
    // "customises" it, only touching it does. Returns the real folder ID that
    // replaced the automatic overflow folder (AutomaticFolderId), so a caller
    // that captured that sentinel ID from the UI before seeding can resolve
    // it to the folder that actually exists afterward - see TranslateFolderId.
    private string? EnsureCustomOrderSeeded()
    {
        if (Settings.GameRailOrder.Count > 0) return null;

        var top = GameFilterOptions.Take(TopGameRailCount).ToArray();
        var overflow = GameFilterOptions.Skip(TopGameRailCount).ToArray();

        Settings.GameRailOrder = top.Select(option => "game:" + option.Key).ToList();
        if (overflow.Length == 0) return null;

        var folder = new GameRailFolder { Name = "More Games", GameKeys = overflow.Select(option => option.Key).ToList() };
        Settings.GameRailFolders.Add(folder);
        Settings.GameRailOrder.Add("folder:" + folder.Id);
        return folder.Id;
    }

    private static string? TranslateFolderId(string? folderId, string? seededFolderId) =>
        folderId == AutomaticFolderId ? seededFolderId : folderId;

    private static string TranslateFolderToken(string token, string? seededFolderId) =>
        seededFolderId is not null && string.Equals(token, "folder:" + AutomaticFolderId, StringComparison.Ordinal)
            ? "folder:" + seededFolderId
            : token;

    /// <summary>
    /// Moves one game to a specific spot on the rail - top-level (destinationFolderId
    /// null) or inside a folder, before a given game (beforeGameKey) or at the
    /// end. The single primitive behind every game-rail organising action:
    /// reordering, filing into a folder, pulling out of one, and reordering
    /// within one are all just different combinations of these two arguments.
    /// </summary>
    public void RelocateGame(string gameKey, string? destinationFolderId, string? beforeGameKey)
    {
        if (string.IsNullOrWhiteSpace(gameKey)) return;
        var seededFolderId = EnsureCustomOrderSeeded();
        destinationFolderId = TranslateFolderId(destinationFolderId, seededFolderId);

        Settings.GameRailOrder.RemoveAll(token => TryParseGameToken(token, out var key) && string.Equals(key, gameKey, StringComparison.OrdinalIgnoreCase));
        foreach (var folder in Settings.GameRailFolders)
        {
            folder.GameKeys.RemoveAll(key => string.Equals(key, gameKey, StringComparison.OrdinalIgnoreCase));
        }
        NormalizeFolders();

        if (destinationFolderId is null)
        {
            var token = "game:" + gameKey;
            var index = beforeGameKey is null ? -1 : Settings.GameRailOrder.FindIndex(t => TryParseGameToken(t, out var key) && string.Equals(key, beforeGameKey, StringComparison.OrdinalIgnoreCase));
            if (index < 0) index = beforeGameKey is null ? -1 : Settings.GameRailOrder.FindIndex(t => TryParseFolderToken(t, out var id) && ContainsGame(id, beforeGameKey));
            if (index >= 0) Settings.GameRailOrder.Insert(index, token);
            else Settings.GameRailOrder.Add(token);
        }
        else
        {
            var folder = Settings.GameRailFolders.FirstOrDefault(f => string.Equals(f.Id, destinationFolderId, StringComparison.OrdinalIgnoreCase));
            if (folder is null) return;

            EnsureFolderTokenPresent(folder.Id);
            var index = beforeGameKey is null ? -1 : folder.GameKeys.FindIndex(key => string.Equals(key, beforeGameKey, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) folder.GameKeys.Insert(index, gameKey);
            else folder.GameKeys.Add(gameKey);
        }

        SaveSettings();
        RebuildGameRail();
    }

    private bool ContainsGame(string folderId, string gameKey) =>
        Settings.GameRailFolders.Any(folder =>
            string.Equals(folder.Id, folderId, StringComparison.OrdinalIgnoreCase) &&
            folder.GameKeys.Any(key => string.Equals(key, gameKey, StringComparison.OrdinalIgnoreCase)));

    private void EnsureFolderTokenPresent(string folderId)
    {
        var token = "folder:" + folderId;
        if (!Settings.GameRailOrder.Any(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase)))
        {
            Settings.GameRailOrder.Add(token);
        }
    }

    // Keeps every persisted folder at 0 or 2+ members - a "folder" of exactly
    // one game isn't a group any more, so moving a game out of a two-game
    // folder dissolves it rather than leaving a single-icon folder behind
    // holding what used to be its partner. Called after anything that can
    // shrink a folder's membership.
    private void NormalizeFolders()
    {
        foreach (var folder in Settings.GameRailFolders.ToArray())
        {
            if (folder.GameKeys.Count == 0)
            {
                Settings.GameRailFolders.Remove(folder);
                Settings.GameRailOrder.RemoveAll(token => TryParseFolderToken(token, out var id) && string.Equals(id, folder.Id, StringComparison.OrdinalIgnoreCase));
            }
            else if (folder.GameKeys.Count == 1)
            {
                var index = Settings.GameRailOrder.FindIndex(token => TryParseFolderToken(token, out var id) && string.Equals(id, folder.Id, StringComparison.OrdinalIgnoreCase));
                var gameToken = "game:" + folder.GameKeys[0];
                Settings.GameRailFolders.Remove(folder);
                if (index >= 0) Settings.GameRailOrder[index] = gameToken;
                else Settings.GameRailOrder.Add(gameToken);
            }
        }
    }

    /// <summary>
    /// Reorders a top-level entry (a loose game or a folder) relative to
    /// another top-level entry. Folders never nest, so this only ever
    /// operates on the top level - dragging a folder onto another folder
    /// reorders them side by side rather than merging.
    /// </summary>
    public void RelocateTopLevelEntry(string sourceToken, string? beforeToken)
    {
        if (string.IsNullOrWhiteSpace(sourceToken) || string.Equals(sourceToken, beforeToken, StringComparison.OrdinalIgnoreCase)) return;
        var seededFolderId = EnsureCustomOrderSeeded();
        sourceToken = TranslateFolderToken(sourceToken, seededFolderId);
        beforeToken = beforeToken is null ? null : TranslateFolderToken(beforeToken, seededFolderId);
        if (string.Equals(sourceToken, beforeToken, StringComparison.OrdinalIgnoreCase)) return;

        Settings.GameRailOrder.RemoveAll(t => string.Equals(t, sourceToken, StringComparison.OrdinalIgnoreCase));
        var index = beforeToken is null ? -1 : Settings.GameRailOrder.FindIndex(t => string.Equals(t, beforeToken, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) Settings.GameRailOrder.Insert(index, sourceToken);
        else Settings.GameRailOrder.Add(sourceToken);

        SaveSettings();
        RebuildGameRail();
    }

    /// <summary>
    /// Creates a brand new folder holding the given games - the "New Folder"
    /// context-menu action (a single game to start; more join later via each
    /// game's own "Move to folder"). Dragging one game onto another reorders
    /// instead of grouping - see GameRailGame_OnDrop's reasoning - so this
    /// isn't reachable from a drag gesture, only the menu.
    /// </summary>
    public void CreateGameFolder(IReadOnlyList<string> gameKeys, string? name = null)
    {
        if (gameKeys.Count == 0) return;
        EnsureCustomOrderSeeded();

        var folder = new GameRailFolder
        {
            Name = string.IsNullOrWhiteSpace(name) ? gameKeys[0] : name.Trim(),
        };
        Settings.GameRailFolders.Add(folder);

        // Anchor the new folder's rail position where the FIRST game being
        // grouped used to sit, rather than at the end - dragging one icon
        // onto another should feel like the pair merged in place, not like
        // everything jumped to the back of the rail.
        var anchorIndex = Settings.GameRailOrder.FindIndex(t => TryParseGameToken(t, out var key) && string.Equals(key, gameKeys[0], StringComparison.OrdinalIgnoreCase));

        foreach (var gameKey in gameKeys)
        {
            Settings.GameRailOrder.RemoveAll(t => TryParseGameToken(t, out var key) && string.Equals(key, gameKey, StringComparison.OrdinalIgnoreCase));
            foreach (var existing in Settings.GameRailFolders) existing.GameKeys.RemoveAll(key => string.Equals(key, gameKey, StringComparison.OrdinalIgnoreCase));
            folder.GameKeys.Add(gameKey);
        }
        NormalizeFolders();

        var folderToken = "folder:" + folder.Id;
        if (anchorIndex >= 0 && anchorIndex <= Settings.GameRailOrder.Count) Settings.GameRailOrder.Insert(anchorIndex, folderToken);
        else Settings.GameRailOrder.Add(folderToken);

        SaveSettings();
        RebuildGameRail();
    }

    public void RenameGameFolder(string folderId, string newName)
    {
        newName = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newName)) return;

        // The automatic overflow folder has nothing in settings to rename -
        // naming it for real is itself an organising action.
        var seededFolderId = EnsureCustomOrderSeeded();
        folderId = TranslateFolderId(folderId, seededFolderId) ?? folderId;
        var folder = Settings.GameRailFolders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));
        if (folder is null) return;

        folder.Name = newName;
        SaveSettings();
        RebuildGameRail();
    }

    /// <summary>
    /// Ungroups a folder - every game it held goes back to the top level, in
    /// the folder's own former position, in their former order within it.
    /// </summary>
    public void UngroupGameFolder(string folderId)
    {
        var seededFolderId = EnsureCustomOrderSeeded();
        folderId = TranslateFolderId(folderId, seededFolderId) ?? folderId;
        var folder = Settings.GameRailFolders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));
        if (folder is null) return;

        var folderToken = "folder:" + folder.Id;
        var index = Settings.GameRailOrder.FindIndex(t => string.Equals(t, folderToken, StringComparison.OrdinalIgnoreCase));
        if (index < 0) index = Settings.GameRailOrder.Count;
        else Settings.GameRailOrder.RemoveAt(index);

        Settings.GameRailFolders.Remove(folder);
        var tokens = folder.GameKeys.Select(key => "game:" + key).ToList();
        Settings.GameRailOrder.InsertRange(Math.Min(index, Settings.GameRailOrder.Count), tokens);

        SaveSettings();
        RebuildGameRail();
    }

    // Single-select nav (sidebar Games/Sections shortcuts) - unlike the
    // checklist dropdowns above, only ever one game/section active at a
    // time; passing null clears back to "All". Reuses the same
    // FilterOptionViewModel/Apply*Filters machinery the dropdowns use so
    // both UIs stay in sync with each other and with the underlying set.
    // The rail is single-select WITHIN each group either way - one game, one
    // section, never a stack of them. What CombineSidebarFilters decides is
    // whether the two groups can be held at once ("Fortnite" plus
    // "Auto-Clips") or whether picking from one drops the other, leaving
    // exactly one filter active from the rail at any time.
    public void SelectGameSection(string? gameKey)
    {
        _activeGameFilters.Clear();
        if (gameKey is not null) _activeGameFilters.Add(gameKey);
        foreach (var option in GameFilterOptions) option.SetCheckedSilently(string.Equals(option.Key, gameKey, StringComparison.OrdinalIgnoreCase));
        ApplyGameFilters();
        OnPropertyChanged(nameof(LibraryReservedContentHeight));

        // Not combined: only one filter is ever active, game or clip-type -
        // this must clear the other side whether gameKey is a real game
        // (picking one) or null (the rail's "All Games"/history restoring to
        // no game), since null is exactly what should also mean "nothing
        // else either" - a "gameKey is not null" guard here used to leave a
        // stale clip-type filter behind whenever this cleared to null.
        if (!Settings.CombineSidebarFilters && _activeClipTypeFilters.Count > 0)
        {
            _activeClipTypeFilters.Clear();
            foreach (var option in ClipTypeFilterOptions) option.SetCheckedSilently(false);
            ApplyClipTypeFilters();
            OnPropertyChanged(nameof(IsClipTypeFilterActive));
        }

        OnPropertyChanged(nameof(IsGameFilterActive));
        OnPropertyChanged(nameof(IsAllClipsActive));
        OnPropertyChanged(nameof(LibraryTitle));
        AppLog.Info($"Library game filter selected: key='{gameKey ?? ""}', visible={AllClips.Count(clip => clip.IsVisibleInLibrary)}/{AllClips.Count}.");
    }

    public void SelectClipTypeSection(string? key)
    {
        key = NormalizeClipTypeKey(key);
        _activeClipTypeFilters.Clear();
        if (key is not null) _activeClipTypeFilters.Add(key);
        foreach (var option in ClipTypeFilterOptions) option.SetCheckedSilently(string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase));
        ApplyClipTypeFilters();
        OnPropertyChanged(nameof(LibraryReservedContentHeight));

        // Same reasoning as SelectGameSection's own clear-the-other-side
        // block - "All Clips" (key null) must clear an active game filter
        // too, not just picking a real clip-type section.
        if (!Settings.CombineSidebarFilters && _activeGameFilters.Count > 0)
        {
            _activeGameFilters.Clear();
            foreach (var option in GameFilterOptions) option.SetCheckedSilently(false);
            ApplyGameFilters();
            OnPropertyChanged(nameof(IsGameFilterActive));
        }

        OnPropertyChanged(nameof(IsClipTypeFilterActive));
        OnPropertyChanged(nameof(IsAllClipsActive));
        OnPropertyChanged(nameof(LibraryTitle));
        AppLog.Info($"Library clip-type filter selected: key='{key ?? ""}', visible={AllClips.Count(clip => clip.IsVisibleInLibrary)}/{AllClips.Count}.");
    }

    // Back to the whole library in one action - both filter groups at once,
    // however many are set. Used by the logo/home button.
    public void ClearAllFilters()
    {
        if (_activeGameFilters.Count == 0
            && _activeClipTypeFilters.Count == 0
            && _librarySearchText.Length == 0) return;

        var gamesBefore = string.Join(", ", _activeGameFilters.OrderBy(key => key, StringComparer.OrdinalIgnoreCase));
        var clipTypesBefore = string.Join(", ", _activeClipTypeFilters.OrderBy(key => key, StringComparer.OrdinalIgnoreCase));
        var searchBefore = _librarySearchText;
        AppLog.Info($"Library filters reset: games=[{gamesBefore}], clipTypes=[{clipTypesBefore}], search='{searchBefore}'.");

        _activeGameFilters.Clear();
        _activeClipTypeFilters.Clear();
        foreach (var option in GameFilterOptions) option.SetCheckedSilently(false);
        foreach (var option in ClipTypeFilterOptions) option.SetCheckedSilently(false);
        SetProperty(ref _librarySearchText, string.Empty, nameof(LibrarySearchText));
        RestoreAllLibraryFilterMatches();
        UpdateFirstOfDateFlags();
        UpdateDaySelectionStates();
        if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
        // The grid renders LibraryRows, NOT the per-clip match flags -
        // LibraryGridProjection.Build is what reads IsVisibleInLibrary, and
        // nothing re-runs it on its own. ApplyGameFilters, ApplyClipTypeFilters
        // and ApplySearchFilter all end with this call; this method predates
        // the row projection and never got it, so "All Clips" restored every
        // clip's flags and updated the header count while the grid kept
        // rendering the rows built for the game filter the user just left.
        RebuildLibraryProjection();
        OnPropertyChanged(nameof(IsGameFilterActive));
        OnPropertyChanged(nameof(IsClipTypeFilterActive));
        OnPropertyChanged(nameof(IsAllClipsActive));
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));
        OnPropertyChanged(nameof(LibraryReservedContentHeight));
        OnPropertyChanged(nameof(LibraryTitle));
        var visible = AllClips.Count(clip => clip.IsVisibleInLibrary);
        AppLog.Info($"Library filters reset complete: {visible}/{AllClips.Count} clips visible.");
    }

    private void RestoreAllLibraryFilterMatches()
    {
        foreach (var clip in AllClips)
        {
            clip.IsMatchedByGameFilter = true;
            clip.IsMatchedByClipTypeFilter = true;
            clip.IsMatchedBySearch = true;
        }
    }

    public bool CombineSidebarFilters
    {
        get => Settings.CombineSidebarFilters;
        set
        {
            if (Settings.CombineSidebarFilters == value) return;
            Settings.CombineSidebarFilters = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAllClipsActive));
            SaveSettings();
            // Turning it off with one of each already held would leave a
            // combination the setting says isn't possible - drop back to just
            // the game, which is the coarser of the two.
            if (!value && _activeGameFilters.Count > 0 && _activeClipTypeFilters.Count > 0)
            {
                SelectClipTypeSection(null);
            }
        }
    }

    private void OnGameFilterOptionChanged(string gameName, bool isChecked)
    {
        if (isChecked) _activeGameFilters.Add(gameName);
        else _activeGameFilters.Remove(gameName);
        ApplyGameFilters();
        OnPropertyChanged(nameof(IsGameFilterActive));
        OnPropertyChanged(nameof(IsAllClipsActive));
        OnPropertyChanged(nameof(LibraryTitle));
    }

    private void OnClipTypeFilterOptionChanged(string key, bool isChecked)
    {
        key = NormalizeClipTypeKey(key)!;
        if (isChecked) _activeClipTypeFilters.Add(key);
        else _activeClipTypeFilters.Remove(key);
        ApplyClipTypeFilters();
        OnPropertyChanged(nameof(IsClipTypeFilterActive));
        OnPropertyChanged(nameof(IsAllClipsActive));
        OnPropertyChanged(nameof(LibraryTitle));
    }

    private static string? NormalizeClipTypeKey(string? key) =>
        key is "MedalImport" or "SteelSeriesImport" ? ClipTypeImported : key;

    // All three filters in one pass over the library. Calling the three below
    // in a row walked every clip, re-flagged date headers and rebuilt the grid
    // projection three times over, all on the UI thread.
    private void ApplyLibraryFilters()
    {
        var query = _librarySearchText.Trim();
        foreach (var clip in AllClips)
        {
            clip.IsMatchedByGameFilter = _activeGameFilters.Count == 0 || _activeGameFilters.Contains(clip.GameFilterKey);
            clip.IsMatchedByClipTypeFilter = _activeClipTypeFilters.Count == 0 || MatchesClipTypeFilter(clip);
            clip.IsMatchedBySearch = query.Length == 0 || MatchesSearch(clip, query);
        }
        UpdateFirstOfDateFlags();
        UpdateDaySelectionStates();
        if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));
        OnPropertyChanged(nameof(LibraryReservedContentHeight));
        RebuildLibraryProjection();
    }

    private void ApplyGameFilters()
    {
        foreach (var clip in AllClips)
        {
            clip.IsMatchedByGameFilter = _activeGameFilters.Count == 0 || _activeGameFilters.Contains(clip.GameFilterKey);
        }
        UpdateFirstOfDateFlags();
        UpdateDaySelectionStates();
        if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));
        OnPropertyChanged(nameof(LibraryReservedContentHeight));
        RebuildLibraryProjection();
    }

    private void ApplyClipTypeFilters()
    {
        foreach (var clip in AllClips)
        {
            clip.IsMatchedByClipTypeFilter = _activeClipTypeFilters.Count == 0 || MatchesClipTypeFilter(clip);
        }
        UpdateFirstOfDateFlags();
        if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));
        OnPropertyChanged(nameof(LibraryReservedContentHeight));
        RebuildLibraryProjection();
    }

    private string _settingsSearchText = string.Empty;

    // Filters the Settings nav list down to sections whose name matches -
    // narrower than searching every control's own text (a much bigger
    // undertaking), but a real, useful first cut at "find a setting" for
    // whichever page it lives on.
    // Matches the ConverterParameter on every settingsNavButton in
    // MainWindow.axaml, in nav order - the one list both the XAML's own
    // per-button matching and this auto-navigate check work from.
    private static readonly string[] SettingsSectionNames =
    {
        "General", "Game Detection", "Import Clips",
        "Replay Buffer", "Custom Game Settings", "Auto-Clip", "Game Stats", "Audio", "Game Audio Exclusions", "Advanced",
        "Appearance", "Overlays and Notifications", "Discord Rich Presence",
        "About"
    };

    public string SettingsSearchText
    {
        get => _settingsSearchText;
        set
        {
            if (!SetProperty(ref _settingsSearchText, value)) return;
            OnPropertyChanged(nameof(IsSettingsSearchActive));

            // Auto-Clip's own per-game list already has a working search
            // (AutoClipSearchText) - forwarding the sidebar query into it
            // means typing "Counter" there also filters that list down to
            // Counter-Strike 2, instead of the sidebar search only ever
            // reaching section-level nav/labels and never the dynamically-
            // bound game rows underneath.
            AutoClipSearchText = value;

            // A query specific enough to narrow to exactly one section
            // updates SelectedSettingsSection even though every matching
            // section's content shows at once now (see
            // SettingsSectionVisibleConverter) - purely so that clearing the
            // search leaves the user on the section they were just looking
            // at, instead of dropping them back on whatever was selected
            // before they searched.
            if (string.IsNullOrWhiteSpace(value)) return;
            var matches = SettingsSectionNames.Where(name => SettingsSearchMatchConverter.MatchesSection(value, name)).ToArray();
            if (matches.Length == 1) SelectedSettingsSection = matches[0];
        }
    }

    // All of a section's settings now show inline together while searching
    // (SettingsSectionVisibleConverter) rather than being confined to
    // whichever single section is selected - this just gates the divider
    // XAML draws above each visible section so multiple results stay
    // visually separated, without a per-section flag telling it whether
    // it's "the only content".
    public bool IsSettingsSearchActive => !string.IsNullOrWhiteSpace(SettingsSearchText);

    private bool _showScrollToTopButton;

    // Toggled by MainWindow.axaml.cs's LibraryScrollViewer_OnScrollChanged
    // once the user has scrolled far enough down for a jump-to-top shortcut
    // to be worth showing.
    public bool ShowScrollToTopButton { get => _showScrollToTopButton; set => SetProperty(ref _showScrollToTopButton, value); }

    private string _librarySearchText = string.Empty;

    // Free-text search across a clip's own title and game name - narrows the
    // library the same way a game/clip-type filter does (ANDed together via
    // IsVisibleInLibrary), rather than being a separate search results view.
    public string LibrarySearchText
    {
        get => _librarySearchText;
        set
        {
            if (!SetProperty(ref _librarySearchText, value)) return;
            ApplySearchFilter();
            OnPropertyChanged(nameof(LibraryReservedContentHeight));
            if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
            OnPropertyChanged(nameof(LibraryTitle));
            OnPropertyChanged(nameof(IsAllClipsActive));
        }
    }

    private void ApplySearchFilter()
    {
        var query = _librarySearchText.Trim();
        foreach (var clip in AllClips)
        {
            clip.IsMatchedBySearch = query.Length == 0 || MatchesSearch(clip, query);
        }
        UpdateFirstOfDateFlags();
        if (HasStartupLibraryIndex) RefreshStartupLibraryIndex();
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));
        RebuildLibraryProjection();
    }

    private static bool MatchesSearch(ClipCardViewModel clip, string query) =>
        clip.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        clip.TileTopLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        clip.TileMainLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        clip.GameFilterKey.Contains(query, StringComparison.OrdinalIgnoreCase);

    private bool MatchesClipTypeFilter(ClipCardViewModel clip)
    {
        return (clip.IsManualClip && _activeClipTypeFilters.Contains(ClipTypeManual))
            || (clip.IsAutoClip && _activeClipTypeFilters.Contains(ClipTypeAutoClip))
            || (clip.IsVod && _activeClipTypeFilters.Contains(ClipTypeVod))
            || ((clip.IsMedalImport || clip.IsSteelSeriesImport) && _activeClipTypeFilters.Contains(ClipTypeImported));
    }

    private void NotifySelectionChrome()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(ShowLibraryActions));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(IsLibraryHeaderSelected));

        // Each card's own context menu says whether renaming it would hit the
        // whole selection - only the selected cards of a multi-selection do, a
        // right-click on an unselected card being a plain single rename.
        var bulk = SelectedCount > 1;
        foreach (var clip in AllClips)
        {
            var all = bulk && clip.IsSelected;
            clip.RenameActionLabel = all ? "Rename All" : "Rename";
            clip.SetGameActionLabel = all ? $"Change game for {SelectedCount} clips" : "Change game";
        }
    }

    private void StartLibraryHydration(IReadOnlyList<ClipCardViewModel> clips)
    {
        CancelLibraryHydration();
        _libraryHydrationCts = new CancellationTokenSource();
        _ = HydrateLibraryClipsAsync(clips, _libraryHydrationCts.Token);
    }

    private void CancelLibraryHydration()
    {
        _libraryHydrationCts?.Cancel();
        _libraryHydrationCts?.Dispose();
        _libraryHydrationCts = null;
    }

    public void SetGameActiveForTimelineHydration(bool active)
    {
        if (_gameIsActive == active) return;
        _gameIsActive = active;
        if (active)
        {
            _backgroundFilmstripCts?.Cancel();
            return;
        }

        // Whatever the game postponed - see HydrateLibraryClipsAsync.
        if (_libraryHydrationDeferredForGame)
        {
            _libraryHydrationDeferredForGame = false;
            AppLog.Info("Library hydration resuming: no game running.");
            StartLibraryHydration(AllClips.ToArray());
        }

        StartBackgroundWaveformHydration();
    }

    // Waveforms are swept BEFORE filmstrips and the two never run together.
    // One waveform decode is a single ffmpeg reading audio; one filmstrip is up
    // to eleven frame grabs, which the IsEditorVisible setter above already
    // documents as the heaviest thing the app does to the library disk. Running
    // both at once just means the user's next click lands on a busier disk, and
    // the waveform is the one that has to be ready the instant the editor
    // opens.
    // See StartBackgroundWaveformHydration's MaxWarmClips comment.
    private const int ResidentWarmClips = 40;

    private void StartBackgroundWaveformHydration()
    {
        if (_gameIsActive || IsEditorVisible || _backgroundWaveformCts is not null) return;
        var cts = new CancellationTokenSource();
        _backgroundWaveformCts = cts;

        // Snapshotted HERE, on the UI thread, for the same reason the filmstrip
        // sweep does it: AllClips is an ObservableCollection the library refresh
        // mutates, and enumerating it from a background thread races that into
        // an InvalidOperationException.
        //
        // AllClips is already newest-first, which IS "most likely to be opened
        // next" - people open the clip they just recorded. Capped rather than
        // unbounded because WaveformPeakCache holds a few hundred entries:
        // warming the 900th-newest clip of a big library writes a JSON nobody
        // reads before it ages out.
        const int MaxWarmClips = 250;
        // The newest handful are additionally kept in WaveformPeakCache, so
        // opening a clip recorded today paints on the editor's FIRST frame with
        // no disk read and no dispatcher hop at all. The rest only get the JSON
        // written: a few hundred entries pushed through the LRU would evict the
        // ones the user is actually about to open, and reading one 10KB cache
        // file is already fast enough to land well inside the editor's own
        // ~260ms to first frame.
        var clips = AllClips
            .Where(clip => clip.Duration > TimeSpan.Zero)
            .Where(clip => clip.Media.Tracks.Any(track => track.Type == "audio"))
            // Network clips decode over SMB, which is the whole reason
            // LoadWaveformsAsync has a 4s head-start delay for them at all.
            // Warm the local library first; network clips only if it gets that
            // far.
            .OrderBy(clip => PlaybackSession.IsNetworkPath(clip.Path))
            .Take(MaxWarmClips)
            .Select(clip => clip.Media)
            .ToArray();
        AppLog.Debug($"Idle waveform hydration queue: {clips.Length} clip(s), {Math.Min(clips.Length, ResidentWarmClips)} kept resident.");

        _ = Task.Run(() => HydrateMissingWaveformsAsync(clips, cts.Token));
    }

    private async Task HydrateMissingWaveformsAsync(IReadOnlyList<MediaFileInfo> clips, CancellationToken cancellationToken)
    {
        var wasCancelled = false;
        var warmed = 0;
        try
        {
            if (clips.Count > 0) AppLog.Info($"Idle waveform hydration: {clips.Count} clip(s).");
            foreach (var media in clips)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Same placement and reasoning as the hydration pass: park
                // before the unit of work starts, so an editor open never has
                // to interrupt a decode already in flight.
                await EditorForegroundWork.ParkWhileActiveAsync(cancellationToken).ConfigureAwait(false);
                await _mediaProbe.EnsureWaveformsAsync(media, warmed < ResidentWarmClips, cancellationToken).ConfigureAwait(false);
                // Same idle window qualifies GPU decode, so a clip never opened
                // or hovered this session still decodes on the GPU first time.
                // A cached verdict costs one file stat; local files only.
                if (!PlaybackSession.IsNetworkPath(media.Path) &&
                    media.Tracks.FirstOrDefault(track => track.Type == "video")?.Codec is { } videoCodec && PlaybackSession.IsH264(videoCodec))
                    await H264HardwareDecodeProbe.QualifyWhenIdle(media.Path).WaitAsync(cancellationToken).ConfigureAwait(false);
                warmed++;
            }

            if (clips.Count > 0) AppLog.Info($"Idle waveform hydration complete: {warmed} clip(s).");
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            AppLog.Info($"Idle waveform hydration paused after {warmed} clip(s) ({(_gameIsActive ? "active game" : "editor open")}).");
        }
        catch (Exception error)
        {
            AppLog.Error("Idle waveform hydration failed", error);
        }
        finally
        {
            // Back to the UI thread before touching _backgroundWaveformCts or
            // starting the next sweep - both read/write ViewModel state the
            // rest of the app only ever touches from the dispatcher, and this
            // method no longer runs there.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_backgroundWaveformCts?.Token != cancellationToken) return;
                _backgroundWaveformCts.Dispose();
                _backgroundWaveformCts = null;
                if (_gameIsActive || IsEditorVisible) return;
                // Cancelled mid-flight and the interruption is already over:
                // pick the waveforms back up. Otherwise this sweep is done and
                // the filmstrip sweep gets the disk.
                if (wasCancelled) StartBackgroundWaveformHydration();
                else StartBackgroundFilmstripHydration();
            });
        }
    }

    private void StartBackgroundFilmstripHydration()
    {
        if (_gameIsActive || IsEditorVisible || _backgroundFilmstripCts is not null) return;
        var cts = new CancellationTokenSource();
        _backgroundFilmstripCts = cts;
        // This one walks the ENTIRE library, so leaving its per-clip
        // synchronous prefix on the dispatcher was the worst offender of the
        // three - library_size iterations of hashing and cache-file reads,
        // interleaved with the UI's own work.
        //
        // The candidate list is snapshotted HERE, on the UI thread, rather than
        // inside the task: AllClips is an ObservableCollection the library
        // refresh mutates, and enumerating it from a background thread races
        // that into an InvalidOperationException.
        var clips = AllClips.Where(clip => clip.Media.HasVideo && string.IsNullOrEmpty(clip.Media.FilmstripPath)).ToArray();
        _ = Task.Run(() => HydrateMissingFilmstripsAsync(clips, cts.Token));
    }

    private async Task HydrateMissingFilmstripsAsync(IReadOnlyList<ClipCardViewModel> clips, CancellationToken cancellationToken)
    {
        var wasCancelled = false;
        try
        {
            if (clips.Count > 0) AppLog.Info($"Idle timeline hydration: {clips.Count} filmstrip(s).");
            foreach (var clip in clips)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = await _mediaProbe.EnsureFilmstripAsync(clip.Path, clip.Duration, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path)) continue;
                await Dispatcher.UIThread.InvokeAsync(() => clip.UpdateMedia(clip.Media with { FilmstripPath = path }, reloadSidecars: false));
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            AppLog.Info($"Idle timeline hydration paused ({(_gameIsActive ? "active game" : "editor open")}).");
        }
        finally
        {
            // Back to the UI thread before touching _backgroundFilmstripCts or
            // re-entering StartBackgroundFilmstripHydration - both read/write
            // ViewModel state that the rest of the app only ever touches from
            // the dispatcher, and this method no longer runs there.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_backgroundFilmstripCts?.Token != cancellationToken) return;
                _backgroundFilmstripCts.Dispose();
                _backgroundFilmstripCts = null;
                // Resume only when this run was cancelled mid-flight and the
                // game closed again before its cleanup finished. Restarting a
                // completed empty queue here would recurse synchronously.
                if (wasCancelled && !_gameIsActive && !IsEditorVisible) StartBackgroundFilmstripHydration();
            });
        }
    }

    // See RefreshLibraryAsync's early-return - only ever scheduled while the
    // configured library folder can't be found, and self-cancels the
    // instant a refresh succeeds. One in-flight timer at a time (a resize/
    // manual Refresh/etc. calling RefreshLibraryAsync again while a retry is
    // already pending would otherwise stack up duplicate timers).
    private void ScheduleLibraryFolderRetry()
    {
        if (_libraryFolderRetryTimer is not null) return;

        _libraryFolderRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _libraryFolderRetryTimer.Tick += async (_, _) =>
        {
            _libraryFolderRetryTimer?.Stop();
            _libraryFolderRetryTimer = null;
            await RefreshLibraryAsync();
        };
        _libraryFolderRetryTimer.Start();
    }

    private void StartLibraryWatcher(bool folderVerified = false)
    {
        _libraryWatcher?.Dispose();
        _libraryWatcher = null;

        if (string.IsNullOrWhiteSpace(Settings.LibraryFolder) || !folderVerified) return;

        var watcher = new FileSystemWatcher(Settings.LibraryFolder)
        {
            IncludeSubdirectories = true,
            EnableRaisingEvents = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
        };

        watcher.Created += LibraryWatcher_OnChanged;
        watcher.Deleted += LibraryWatcher_OnDeleted;
        watcher.Renamed += LibraryWatcher_OnRenamed;
        watcher.Error += LibraryWatcher_OnError;
        _libraryWatcher = watcher;
    }

    // A buffer overflow (bursty writes) or the watched share going
    // unreachable both fire this and leave the watcher permanently dead -
    // no further Created/Deleted/Renamed events ever again - which is easy
    // to hit on a flaky/slow network share. Without this, the library just
    // silently stops noticing external changes until the user happens to
    // hit Refresh. Recreate it after a short delay instead.
    private void LibraryWatcher_OnError(object sender, ErrorEventArgs e)
    {
        AppLog.Error("Library folder watcher failed - restarting in 5s.", e.GetException());
        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await RefreshLibraryAsync();
        });
    }

    private void LibraryWatcher_OnChanged(object sender, FileSystemEventArgs e)
    {
        if (!MediaProbeService.IsVideoFile(e.FullPath)) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Deliberately NOT checked here - see ScheduleLibraryRefresh/the
            // debounce Tick handler for why the suppression check moved to
            // debounce-fire time instead of event-arrival time.
            _pendingLibraryChangePaths.Add(e.FullPath);
            ScheduleLibraryRefresh();
        });
    }

    // A file deleted outside ClypDat (File Explorer, another process) fires the
    // exact same watcher event a delete triggered from inside ClypDat does -
    // WasRecentlySelfAdded below is what tells the two apart (DeleteClipAsync/
    // DeleteSelectedAsync mark the path first) so an in-app delete's own
    // already-precise cleanup+card removal isn't duplicated here.
    private void LibraryWatcher_OnDeleted(object sender, FileSystemEventArgs e)
    {
        if (!MediaProbeService.IsVideoFile(e.FullPath)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (WasRecentlySelfAdded(e.FullPath)) return;

            CleanUpDeletedClipArtifacts(e.FullPath);

            var clip = AllClips.FirstOrDefault(c => string.Equals(c.Path, e.FullPath, StringComparison.OrdinalIgnoreCase));
            if (clip is not null) RemoveClipFromLibrary(clip);
            else ScheduleLibraryRefresh();
        });
    }

    // Mirrors DeleteClipAsync/DeleteSelectedAsync's own cleanup - a clip
    // deleted outside ClypDat still needs its leftover media-cache (thumbnail/
    // filmstrip/waveform), sidecars, and Medal-import-history entry cleaned
    // up the same way an in-app delete already does, otherwise these pile up
    // forever and (for a Medal import) permanently block re-importing the
    // same clip since its key never leaves the "already imported" history.
    private void CleanUpDeletedClipArtifacts(string path)
    {
        var medalImportKey = ClipInfoSidecar.Load(Settings.LibraryFolder, path)?.MedalImportKey;
        if (!string.IsNullOrWhiteSpace(medalImportKey))
        {
            var importedKeys = LoadMedalImportHistory();
            importedKeys.Remove(medalImportKey);
            PersistMedalImportHistory(importedKeys);
        }

        _mediaProbe.DeleteCacheFor(path);
        ClipEditSidecar.Delete(Settings.LibraryFolder, path);
        ClipInfoSidecar.Delete(Settings.LibraryFolder, path);
        Settings.ClipEdits.Remove(ClipEditKey(path));
        SaveSettings();
    }

    private void LibraryWatcher_OnRenamed(object sender, RenamedEventArgs e)
    {
        if (!MediaProbeService.IsVideoFile(e.FullPath) && !MediaProbeService.IsVideoFile(e.OldFullPath)) return;
        Dispatcher.UIThread.Post(() =>
        {
            // See LibraryWatcher_OnChanged - same deferred-suppression reasoning.
            _pendingLibraryChangePaths.Add(e.FullPath);
            ScheduleLibraryRefresh();
        });
    }

    // AddOrUpdateLibraryClipAsync already fully incorporates a newly-saved
    // (or renamed) clip directly, one card at a time, no full rescan needed
    // - the SAME file's Created/Renamed event still arrives here moments
    // later from the folder watcher regardless, which used to trigger a
    // full RefreshLibraryAsync/re-hydrate of the WHOLE library right on top
    // of that. That redundant pass was both the real reason a save felt
    // slow to "settle" and why the hydration progress banner briefly showed
    // a big library-wide fraction (e.g. "43/44") for what was really just
    // one clip. Suppress the one expected follow-up watcher event per
    // self-added path instead of treating it as an external change - a
    // GENUINE external change (user drops a file in manually, Medal import,
    // another ClypDat instance) was never marked here and still refreshes
    // normally.
    private bool WasRecentlySelfAdded(string path)
    {
        var isSelfAdded = _recentlySelfAddedPaths.TryGetValue(path, out var addedAtUtc) &&
                           DateTime.UtcNow - addedAtUtc < SelfAddedSuppressWindow;
        if (isSelfAdded) _recentlySelfAddedPaths.Remove(path);

        // Opportunistic cleanup of stale entries (a self-add whose watcher
        // event never arrived, e.g. it got coalesced away) - this dictionary
        // is tiny and short-lived, not worth a separate timer just for this.
        if (_recentlySelfAddedPaths.Count > 0)
        {
            foreach (var stale in _recentlySelfAddedPaths
                         .Where(pair => DateTime.UtcNow - pair.Value >= SelfAddedSuppressWindow)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _recentlySelfAddedPaths.Remove(stale);
            }
        }

        return isSelfAdded;
    }

    private void ScheduleLibraryRefresh()
    {
        _libraryRefreshDebounce.Stop();
        _libraryRefreshDebounce.Start();
    }

    // Called once a TrimStart drag actually ends (see MainWindow.axaml.cs's
    // TimelineSurface_OnPointerReleased) - not on every pointer-move tick
    // during the drag itself, which would spawn an ffmpeg process per pixel
    // of movement. The clip now opens on a different frame than before, so
    // the library card representing it should show that frame too instead of
    // whatever it looked like pre-trim.
    public void RegenerateThumbnailAtTrimStart()
    {
        if (string.IsNullOrWhiteSpace(SelectedVideoPath)) return;
        _thumbnailRegenCts?.Cancel();
        _thumbnailRegenCts?.Dispose();
        var cts = new CancellationTokenSource();
        _thumbnailRegenCts = cts;
        // The card should show the clip as it will be, not as the source is: a
         // 9:16 crop that still shows a 16:9 thumbnail reads as the crop not
         // having taken.
        var cropFilter = ActiveCropRect is { } crop ? $"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}" : null;
        _ = RegenerateThumbnailAtTrimStartAsync(SelectedVideoPath, TrimStart, cropFilter, cts.Token);
    }

    private async Task RegenerateThumbnailAtTrimStartAsync(string path, TimeSpan trimStart, string? cropFilter, CancellationToken cancellationToken)
    {
        try
        {
            var thumbnailPath = await _mediaProbe.RegenerateThumbnailAsync(path, trimStart, cropFilter);
            if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(thumbnailPath)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (string.Equals(SelectedVideoPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    SelectMediaThumbnail(path, thumbnailPath);
                }
                AllClips.FirstOrDefault(clip => string.Equals(clip.Path, path, StringComparison.OrdinalIgnoreCase))?.RefreshPreviewImage();
            });
        }
        catch (OperationCanceledException)
        {
            // Another TrimStart move superseded this one.
        }
        catch (Exception error)
        {
            AppLog.Error("Thumbnail regeneration at TrimStart failed", error);
        }
    }

    // The editor timeline's video lane is the only consumer of the filmstrip,
    // so it's built here on open rather than on the clip-save path (see
    // HydrateClipImagesAsync for why). EnsureFilmstripAsync short-circuits on
    // an existing file, so this is a no-op for any clip opened before.
    private void StartFilmstripLoad(MediaFileInfo media)
    {
        _filmstripCts?.Cancel();
        _filmstripCts?.Dispose();
        var cts = new CancellationTokenSource();
        _filmstripCts = cts;
        var requestVersion = ++_filmstripRequestVersion;
        // Task.Run, not a bare call: this runs from OpenMedia on the UI thread,
        // and everything before EnsureFilmstripAsync's first await - the cache
        // key's SHA-256, the File.Exists probes, HasCachedVideoStream's
        // File.ReadAllText + JSON deserialize - would otherwise execute right
        // here, on the dispatcher, while the user is waiting for the editor to
        // appear. The ConfigureAwait(false) chain inside MediaProbeService
        // keeps it off the UI thread from there on.
        _ = Task.Run(() => LoadFilmstripAsync(media, requestVersion, cts.Token));
    }

    private async Task LoadFilmstripAsync(MediaFileInfo media, int requestVersion, CancellationToken cancellationToken)
    {
        try
        {
            var filmstripPath = await _mediaProbe.EnsureFilmstripAsync(media.Path, media.Duration, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || string.IsNullOrEmpty(filmstripPath)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Same guard the waveform loader uses - a superseded load must
                // not paint the previous clip's strip over the current one.
                if (cancellationToken.IsCancellationRequested) return;
                if (!string.Equals(SelectedVideoPath, media.Path, StringComparison.OrdinalIgnoreCase)) return;
                if (requestVersion != _filmstripRequestVersion) return;

                var filmstrip = LoadBitmap(filmstripPath);
                foreach (var track in TimelineTracks.Where(track => track.IsVideo))
                {
                    track.Filmstrip = filmstrip;
                    track.FilmstripFrameCount = MediaProbeService.FilmstripFrameCount;
                }
                var card = AllClips.FirstOrDefault(clip => string.Equals(clip.Path, media.Path, StringComparison.OrdinalIgnoreCase));
                card?.UpdateMedia(card.Media with { FilmstripPath = filmstripPath });
            });
        }
        catch (OperationCanceledException)
        {
            // Another clip replaced this load.
        }
        catch (Exception error)
        {
            AppLog.Error("Filmstrip load failed", error);
        }
    }

    // reusePeaksInFlight: this rebuild is the same clip AND the same bytes, so a
    // decode already running for it is still decoding the right file.
    private void StartWaveformLoad(MediaFileInfo media, bool alreadyPainted, bool reusePeaksInFlight)
    {
        if (alreadyPainted)
        {
            // Nothing to decode and nothing to restart. Republishing an
            // equal-but-different double[] would also blow
            // TimelineLaneControl's ReferenceEquals-keyed geometry cache and
            // retessellate ~1400 segments per lane to draw the identical shape.
            CancelWaveformLoad();
            _waveformLoadPath = media.Path;
            AppLog.Debug($"Waveform paint: source=cache, path={media.Path}");
            return;
        }

        if (reusePeaksInFlight
            && _waveformCts is { IsCancellationRequested: false }
            && string.Equals(_waveformLoadPath, media.Path, StringComparison.OrdinalIgnoreCase))
        {
            // Already decoding this exact clip - let it finish. OnPartial looks
            // the lane up by StreamIndex on every publish, so it lands on the
            // freshly rebuilt lane objects with no rewiring.
            return;
        }

        CancelWaveformLoad();
        _waveformCts = new CancellationTokenSource();
        _waveformLoadPath = media.Path;
        var token = _waveformCts.Token;
        AppLog.Debug($"Waveform paint: source=decode, path={media.Path}");
        // Same reason as StartFilmstripLoad, and it matters more here: the
        // waveform path's synchronous prefix includes a DriveInfo.DriveType
        // probe (PlaybackSession.IsNetworkPath), which can block for seconds on
        // a dead mapped share.
        _ = Task.Run(() => LoadWaveformsAsync(media, token));
    }

    // Extracted so _waveformLoadPath can never outlive the token it describes.
    private void CancelWaveformLoad()
    {
        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        _waveformCts = null;
        _waveformLoadPath = string.Empty;
    }

    private async Task LoadWaveformsAsync(MediaFileInfo media, CancellationToken cancellationToken)
    {
        try
        {
            // The network-drive head-start delay (so waveform decode doesn't
            // contend with playback for the same remote file) now lives in
            // MediaProbeService.LoadWaveformsAsync, past its own cache check -
            // an already-cached waveform has nothing to contend with and
            // shouldn't eat that delay just to return a local JSON read.

            // Per-segment partial updates so long clips paint their waveform
            // progressively left-to-right instead of showing nothing until the
            // whole file has been decoded.
            void OnPartial(int streamIndex, IReadOnlyList<double> peaks) => Dispatcher.UIThread.Post(() =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (!string.Equals(SelectedVideoPath, media.Path, StringComparison.OrdinalIgnoreCase)) return;
                var track = TimelineTracks.FirstOrDefault(track => track.IsAudio && track.StreamIndex == streamIndex);
                if (track is not null) track.WaveformPeaks = peaks;
            });

            var waveforms = await _mediaProbe.LoadWaveformsAsync(media, cancellationToken, OnPartial);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!string.Equals(SelectedVideoPath, media.Path, StringComparison.OrdinalIgnoreCase)) return;
                foreach (var track in TimelineTracks.Where(track => track.IsAudio))
                {
                    if (waveforms.TryGetValue(track.StreamIndex, out var peaks))
                    {
                        track.WaveformPeaks = peaks;
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Another clip replaced this waveform load.
        }
        catch
        {
            // Missing waveforms should not block editing.
        }
    }

    private async Task HydrateOpenClipAsync(ClipCardViewModel clip)
    {
        try
        {
            var media = await _mediaProbe.ProbeAsync(clip.Path);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                clip.UpdateMedia(media);
                // Guarded on IsEditorVisible too - AddOrUpdateLibraryClipAsync also
                // calls this after the editor closes (to refresh the library card),
                // and SelectedVideoPath still points at that clip at that point.
                // Without the guard, OpenMedia's unconditional IsEditorVisible = true
                // would pop the editor back open right after the user closed it.
                if (IsEditorVisible && string.Equals(SelectedVideoPath, clip.Path, StringComparison.OrdinalIgnoreCase))
                {
                    OpenMedia(media, preserveEditorText: true);
                }
            });
        }
        catch
        {
            // Card stubs are enough to keep editor responsive when probe fails.
        }
    }

    private async Task HydrateSelectedMediaAsync(string filePath)
    {
        try
        {
            var media = await _mediaProbe.ProbeAsync(filePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (string.Equals(SelectedVideoPath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    OpenMedia(media, preserveEditorText: true);
                }
            });
        }
        catch
        {
            // File can still play even when metadata/thumbnail generation fails.
        }
    }

    // Staged in three passes across the WHOLE library, instead of doing
    // metadata+thumbnail+filmstrip for one clip before moving to the next -
    // every clip's duration/tracks (cheap - a probe-cache hit is just a JSON
    // read, and even a real ffprobe is far lighter than image generation)
    // lands FIRST, so every card stops showing 0:00 as fast as possible,
    // THEN thumbnails fill in across the whole library, THEN the much more
    // expensive filmstrips (up to 11 ffmpeg processes per clip) last. A
    // single clip's full pipeline no longer blocks every other clip behind
    // it in the list from getting at least its basic info quickly.
    // The one piece of hydration a game may still pay for: a blank card is
    // what the user notices on opening ClypDat mid-session. Native decode at
    // background priority, newest clips first, one at a time and capped, so
    // a library-wide gap still waits for the game to close.
    private const int MaxThumbnailsDuringGame = 12;
    // Clips the in-game pass could not picture. Without this, a dozen broken
    // newest clips took the whole cap on every pass and older cards never got
    // a turn until the game closed; the normal sweep still retries them then.
    private readonly HashSet<string> _inGameThumbnailFailures = new(StringComparer.OrdinalIgnoreCase);

    private async Task HydrateMissingThumbnailsDuringGameAsync(IReadOnlyList<ClipCardViewModel> clips, CancellationToken cancellationToken)
    {
        string[] failed;
        lock (_inGameThumbnailFailures) failed = _inGameThumbnailFailures.ToArray();
        var skipped = new HashSet<string>(failed, StringComparer.OrdinalIgnoreCase);
        var missing = clips.Where(clip => string.IsNullOrEmpty(clip.Media.ThumbnailPath) && !skipped.Contains(clip.Path))
            .OrderByDescending(clip => clip.CreatedAt)
            .Take(MaxThumbnailsDuringGame)
            .ToArray();
        if (missing.Length == 0) return;
        var made = 0;
        try
        {
            foreach (var clip in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_gameIsActive) break;
                var path = await _mediaProbe.EnsureThumbnailInBackgroundAsync(clip.Path);
                if (string.IsNullOrEmpty(path))
                {
                    lock (_inGameThumbnailFailures) _inGameThumbnailFailures.Add(clip.Path);
                    continue;
                }
                await Dispatcher.UIThread.InvokeAsync(() => clip.UpdateMedia(clip.Media with { ThumbnailPath = path }, reloadSidecars: false));
                made++;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppLog.Error("In-game thumbnail pass failed", error); }
        AppLog.Info($"In-game thumbnails: {made} of {missing.Length} missing card image(s) made.");
    }

    private async Task HydrateLibraryClipsAsync(IReadOnlyList<ClipCardViewModel> clips, CancellationToken cancellationToken)
    {
        // Not while a game is running. Only the filmstrip sweep used to wait;
        // the probe and thumbnail passes ran regardless, so launching (or
        // restarting) ClypDat mid-match spent the next minute running ffprobe
        // and ffmpeg across the library while the user was playing.
        //
        // Measured: the capture queue pinned at 30/30 with 18-30 frames dropped
        // per 2s window, capture falling from 120 frames per 2s to 20, and the
        // GAME's own presents stretching to 50ms. Clips saved in that window
        // read 31-39fps; a minute later, same build, library work finished, the
        // same capture logged a clean 120/120 with nothing dropped.
        //
        // Cards still appear meanwhile - they come from the library cache - they
        // just wait for their duration and thumbnail. Picked up by
        // SetGameActiveForTimelineHydration once the game goes away.
        if (_gameIsActive)
        {
            _libraryHydrationDeferredForGame = true;
            AppLog.Info($"Library hydration deferred: a game is running ({clips.Count} clip(s) waiting).");
            await HydrateMissingThumbnailsDuringGameAsync(clips, cancellationToken);
            return;
        }

        try
        {
            // Bar resets per phase (0/clips.Count each time, not a combined
            // 0/clips.Count*3) - RunHydrationPassAsync resets
            // HydrationCompleted/HydrationTotal (and _hydrationClock) at the
            // start of every pass, so a 300-clip library reads "0/300" for
            // each of the three phases in turn, not "0/900" for the whole
            // thing. _hydrationOverallCompleted/Total track the WHOLE job's
            // remaining-item count separately, unaffected by those per-phase
            // resets - the ETA is for the whole job finishing, not just
            // whichever phase happens to be running.
            // Only clips that are actually missing something get a pass over
            // them. CreateLibraryStub has already filled in everything the
            // caches on disk could answer (probed duration/tracks, thumbnail,
            // filmstrip), so on a library that hasn't changed since the last
            // run all three of these are empty and hydration is a no-op -
            // where it used to walk every clip, one at a time, three times,
            // re-reading caches to arrive back at what the cards were already
            // showing. That walk is what made a cold start crawl and put the
            // "Building your library" banner up on every single launch.
            var regenerateThumbnailStarts = Settings.ThumbnailStartFrameVersion < CurrentThumbnailStartFrameVersion;
            var needProbe = clips.Where(clip => clip.Duration <= TimeSpan.Zero).ToArray();
            var needThumbnail = clips.Where(clip => clip.Media.HasVideo
                && (regenerateThumbnailStarts || string.IsNullOrEmpty(clip.Media.ThumbnailPath))).ToArray();
            var needFilmstrip = clips.Where(clip => clip.Media.HasVideo && string.IsNullOrEmpty(clip.Media.FilmstripPath)).ToArray();

            _hydrationOverallCompleted = 0;
            _hydrationOverallTotal = needProbe.Length + needThumbnail.Length;
            var pending = _hydrationOverallTotal;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsHydratingLibrary = pending > 0;
                HydrationEtaText = string.Empty;
            });

            if (pending == 0)
            {
                await CleanupLegacyThumbnailCacheAsync();
                AppLog.Info($"Library hydration: nothing to do, all {clips.Count} clips served from cache.");
                // Still start the idle sweeps. Probe and thumbnail results are
                // cached per clip, so a returning user takes this branch on
                // every launch - and the sweeps hang off the END of this method,
                // which this return skips. Filmstrips got away with it because
                // theirs is also kicked off when the editor closes; waveforms
                // would simply never warm on a library that is fully hydrated,
                // which is every library after its first run.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_gameIsActive) StartBackgroundWaveformHydration();
                });
                return;
            }

            AppLog.Info($"Library hydration: {needProbe.Length} to probe, {needThumbnail.Length} thumbnails; filmstrips wait for idle (of {clips.Count} clips).");

            await RunHydrationPassAsync(needProbe, "Loading clip info", cancellationToken,
                async clip =>
                {
                    // A click or a post-save may have got here first.
                    if (clip.IsHydrated) return;
                    var result = await _clipMetadata.EnsureAsync(clip.Path, foreground: false, cancellationToken);
                    await Dispatcher.UIThread.InvokeAsync(() => clip.ApplyMetadata(result, reloadSidecars: false));
                    if (result.Blocker == ClipOpenBlocker.MetadataFailed) AppLog.Info($"Clip metadata unreadable: {clip.Path}: {result.Error}");
                });

            // Recomputed rather than reusing the list from above: a clip that
            // had no cached probe a moment ago has a real duration now, and
            // the thumbnail/filmstrip grabs seek by duration.
            needThumbnail = clips.Where(clip => clip.Media.HasVideo
                && (regenerateThumbnailStarts || string.IsNullOrEmpty(clip.Media.ThumbnailPath))).ToArray();
            var thumbnailStartRegenerationSucceeded = true;
            await RunHydrationPassAsync(needThumbnail, "Loading thumbnails", cancellationToken,
                async clip =>
                {
                    string path;
                    try
                    {
                        path = regenerateThumbnailStarts
                            ? await _mediaProbe.RegenerateThumbnailAsync(clip.Path, clip.HoverPreviewRange.Start, clip.HoverPreviewCropFilter)
                            : await _mediaProbe.EnsureThumbnailAsync(clip.Path, clip.Duration);
                    }
                    catch
                    {
                        if (regenerateThumbnailStarts) thumbnailStartRegenerationSucceeded = false;
                        throw;
                    }

                    if (string.IsNullOrEmpty(path))
                    {
                        if (regenerateThumbnailStarts) thumbnailStartRegenerationSucceeded = false;
                        return;
                    }
                    await Dispatcher.UIThread.InvokeAsync(() => clip.UpdateMedia(clip.Media with { ThumbnailPath = path }, reloadSidecars: false));
                });

            if (regenerateThumbnailStarts && thumbnailStartRegenerationSucceeded)
            {
                Settings.ThumbnailStartFrameVersion = CurrentThumbnailStartFrameVersion;
                SaveSettings();
                AppLog.Info($"Thumbnail start-frame migration: regenerated {needThumbnail.Length} tile(s).");
            }

            await CleanupLegacyThumbnailCacheAsync();

            if (!_gameIsActive) StartBackgroundWaveformHydration();
        }
        catch (OperationCanceledException)
        {
            // New folder/editor open superseded this scan.
        }
        finally
        {
            // Guarded the same way as the dispose below - a superseded scan's
            // finally still runs (just later, asynchronously), and without
            // this check it could clear IsHydratingLibrary out from under a
            // newer scan that's already replaced it and is still running.
            if (_libraryHydrationCts?.Token == cancellationToken)
            {
                _libraryHydrationCts.Dispose();
                _libraryHydrationCts = null;
                _hydrationClock.Stop();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    IsHydratingLibrary = false;
                    HydrationEtaText = string.Empty;
                });
            }
        }
    }

    private async Task CleanupLegacyThumbnailCacheAsync()
    {
        if (Settings.ThumbnailStartFrameVersion < CurrentThumbnailStartFrameVersion
            || Settings.ThumbnailCacheCleanupVersion >= CurrentThumbnailCacheCleanupVersion)
        {
            return;
        }

        if (!await Task.Run(_mediaProbe.DeleteLegacyThumbnailCache)) return;
        Settings.ThumbnailCacheCleanupVersion = CurrentThumbnailCacheCleanupVersion;
        SaveSettings();
    }

    // One pass of HydrateLibraryClipsAsync - runs `action` for every clip
    // (one at a time, matching the existing network-drive-friendly
    // MaxDegreeOfParallelism), resetting the progress bar to 0/clips.Count
    // for this phase specifically.
    private async Task RunHydrationPassAsync(
        IReadOnlyList<ClipCardViewModel> clips,
        string phaseLabel,
        CancellationToken cancellationToken,
        Func<ClipCardViewModel, Task> action)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            HydrationPhaseLabel = phaseLabel;
            HydrationCompleted = 0;
            HydrationTotal = clips.Count;
            // Restarted per-phase, not once for the whole job - ffprobe vs
            // thumbnail vs filmstrip generation cost wildly different
            // amounts, so a rate averaged since the job started stays
            // dragged toward whatever phase ran first for a long time after
            // a slower phase begins (the export/update dialogs' own ETAs
            // avoid exactly this by timing only the operation actually in
            // progress - see ExportButton_OnClick's encodeClock). Using the
            // CURRENT phase's own live rate, projected across however many
            // items are left in the WHOLE job, keeps the number both
            // accurate to what's actually running right now and still an
            // estimate for the whole job finishing.
            _hydrationClock.Restart();
        });

        await Parallel.ForEachAsync(
            clips,
            new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = cancellationToken },
            async (clip, token) =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Hydration is deliberately never cancelled by opening a clip - see
                    // OpenClipAsync - so it yields instead. Parked before the work
                    // starts rather than mid-probe, so no ffprobe/ffmpeg of ours is
                    // running against the disk while the editor needs it.
                    await EditorForegroundWork.ParkWhileActiveAsync(token);
                    await action(clip);
                    if (token.IsCancellationRequested) return;
                    await Dispatcher.UIThread.InvokeAsync(RecordHydrationStep);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // A bad clip in one pass shouldn't stop the rest of the library.
                    await Dispatcher.UIThread.InvokeAsync(RecordHydrationStep);
                }
            });
    }

    // One clip finished in whichever pass is currently running - advances
    // both the displayed per-phase count AND the overall-job counter the ETA
    // is computed from.
    private void RecordHydrationStep()
    {
        HydrationCompleted++;
        _hydrationOverallCompleted++;
        UpdateHydrationEta();
    }

    // Straight-line estimate from the CURRENT phase's own live rate
    // (items/sec since _hydrationClock last restarted, at the start of
    // whichever pass is running now - same idea as the export/save-trim
    // dialogs' encodeClock, timing only the operation actually in
    // progress), projected across every item still left in the WHOLE job
    // (_hydrationOverallTotal/_hydrationOverallCompleted, unaffected by the
    // per-phase resets above). A couple of completed items is enough to
    // trust - HydrationCompleted itself already resets to 0 at the start of
    // each phase, so it doubles as "how many samples the current rate is
    // based on" without a separate counter.
    private void UpdateHydrationEta()
    {
        const int minSamplesForEstimate = 2;
        if (HydrationCompleted < minSamplesForEstimate || _hydrationOverallTotal <= 0)
        {
            HydrationEtaText = string.Empty;
            return;
        }

        var remaining = _hydrationOverallTotal - _hydrationOverallCompleted;
        if (remaining <= 0)
        {
            HydrationEtaText = string.Empty;
            return;
        }

        var secondsPerItem = _hydrationClock.Elapsed.TotalSeconds / HydrationCompleted;
        var etaSeconds = secondsPerItem * remaining;
        HydrationEtaText = FormatHydrationEta(etaSeconds);
    }

    // Same granular "Xs" / "Xm YYs" style as MainWindow.axaml.cs's FormatEta
    // (export/save-trim's own ETA), instead of the old "~Xs left" rounded up
    // to the nearest 5 seconds / whole minute - a live class here, not a
    // ViewModel dependency on View code-behind.
    private static string FormatHydrationEta(double etaSeconds)
    {
        if (etaSeconds < 1) return "less than a second left";
        if (etaSeconds < 60) return $"{etaSeconds:0}s left";
        var remaining = TimeSpan.FromSeconds(etaSeconds);
        return $"{(int)remaining.TotalMinutes}m {remaining.Seconds:00}s left";
    }

    private TimeSpan ClampTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero) return TimeSpan.Zero;
        return Duration > TimeSpan.Zero && time > Duration ? Duration : time;
    }

    private void OnTimelinePositionChanged()
    {
        OnPropertyChanged(nameof(CurrentTimeLabel));
        OnPropertyChanged(nameof(TimelineStatusLabel));
        OnPropertyChanged(nameof(PlayheadPercent));
        OnPropertyChanged(nameof(PlayheadPercentValue));
    }

    private void OnTimelineRangeChanged()
    {
        OnTimelinePositionChanged();
        OnPropertyChanged(nameof(DurationLabel));
        OnPropertyChanged(nameof(TrimRangeLabel));
        OnPropertyChanged(nameof(TrimStartPercent));
        OnPropertyChanged(nameof(TrimEndPercent));
        OnPropertyChanged(nameof(TrimStartPercentValue));
        OnPropertyChanged(nameof(TrimEndPercentValue));
        OnPropertyChanged(nameof(ExportDuration));
        OnPropertyChanged(nameof(ExportLengthLabel));
        OnTrimSizeEstimateChanged();
    }

    private void OnTrimSizeEstimateChanged()
    {
        OnPropertyChanged(nameof(HasTrimSizeEstimate));
        OnPropertyChanged(nameof(TrimEstimatedBytes));
        OnPropertyChanged(nameof(TrimSavedBytes));
    }

    private string Percent(TimeSpan time)
    {
        return $"{PercentValue(time):0.###}%";
    }

    private double PercentValue(TimeSpan time)
    {
        return Duration <= TimeSpan.Zero
            ? 0
            : Math.Clamp(time.TotalMilliseconds / Duration.TotalMilliseconds * 100, 0, 100);
    }

    internal void SelectMediaThumbnail(string videoPath, string thumbnailPath,
        Avalonia.Media.Imaging.Bitmap? previewImage = null)
    {
        var thumbnail = LoadBitmap(thumbnailPath);
        // Metadata hydration and image generation can finish in either order.
        // Keep this clip's displayed poster until a replacement has decoded;
        // another clip must never inherit the previous selection's image.
        if (thumbnail is null && SelectedThumbnail is not null &&
            string.Equals(_selectedThumbnailVideoPath, videoPath, StringComparison.OrdinalIgnoreCase)) return;

        thumbnail ??= previewImage;
        _selectedThumbnailVideoPath = videoPath;
        SelectedThumbnailPath = thumbnailPath;
        SelectedThumbnail = thumbnail;
    }

    private static Avalonia.Media.Imaging.Bitmap? LoadBitmap(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (ClypDat.App.Services.BitmapCache.TryGet(path, out var cached)) return cached;

        Avalonia.Media.Imaging.Bitmap? bitmap;
        try
        {
            bitmap = File.Exists(path) ? new Avalonia.Media.Imaging.Bitmap(path) : null;
        }
        catch
        {
            bitmap = null;
        }

        // Only a successful decode is worth remembering. Caching the null meant
        // a path that merely wasn't written YET - a thumbnail still generating
        // when the card first asked for it - was recorded as "this clip has no
        // image" permanently, and no later regeneration could dislodge it.
        if (bitmap is not null) ClypDat.App.Services.BitmapCache.Store(path, bitmap);
        return bitmap;
    }

    private static string FormatBytes(long bytes)
    {
        // TB included: a library past 1024 GB used to read "2048 GB", which is
        // both wrong-looking and too wide for the sidebar rail it's shown in.
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    private static string FormatTime(TimeSpan time) => ClipDurationFormatter.Format(time);

    private static string ClipEditKey(string path)
    {
        return Path.GetFullPath(path).ToUpperInvariant();
    }

    private static string ResolutionLabel(int height)
    {
        if (height >= 2160) return "4K";
        if (height >= 1440) return "1440p";
        if (height >= 1080) return "1080p";
        if (height >= 720) return "720p";
        return $"{height}p";
    }

    private static string FpsSuffix(double fps)
    {
        return fps > 0 ? $"@{Math.Round(fps):0}" : string.Empty;
    }

    // Average over the whole video file (audio tracks included - a small share
    // next to the video): the probe keeps no per-stream bitrate.
    internal static string BitrateSuffix(long sizeBytes, TimeSpan duration)
    {
        if (sizeBytes <= 0 || duration.TotalSeconds < 0.5) return string.Empty;
        var bitsPerSecond = sizeBytes * 8d / duration.TotalSeconds;
        return bitsPerSecond >= 1_000_000
            ? $" · {bitsPerSecond / 1_000_000:0.#} Mbps"
            : $" · {bitsPerSecond / 1_000:0} kbps";
    }

    private static string AudioLabel(int audioIndex)
    {
        return audioIndex switch
        {
            0 => "Game Audio",
            1 => "Chat Audio",
            2 => "Microphone",
            _ => $"Audio {audioIndex + 1}"
        };
    }

    private static string AudioLaneLabel(string label, int audioIndex)
    {
        return string.IsNullOrWhiteSpace(label) ||
               label.StartsWith("Track", StringComparison.OrdinalIgnoreCase) ||
               label.StartsWith("Audio ", StringComparison.OrdinalIgnoreCase)
            ? AudioLabel(audioIndex)
            : label;
    }

    // Spotify's brand green. An app-specific track reads as that app at a glance when
    // it carries the colour people already associate with it.
    private const string SpotifyGreen = "#1ED760";

    // Matched on the LABEL rather than on the lane position. An app track is labelled
    // with its process name, and which slot it lands in depends on how many chat apps
    // and microphones are also captured - so keying off "the fourth lane" would colour
    // the wrong track as soon as that count changed.
    internal static bool HasSpotifyAudioTrack(IEnumerable<TrackLaneViewModel> tracks) =>
        tracks.Any(track => track.IsAudio && IsSpotifyTrack(track.Label));

    private static bool IsSpotifyTrack(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                candidate.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string AudioColor(int audioIndex, params string?[] labels)
    {
        // Every other app track - Apple Music included - keeps the palette colour for
        // its position, so nothing else changes.
        if (IsSpotifyTrack(labels)) return SpotifyGreen;

        return audioIndex switch
        {
            0 => "#05C7B7",
            1 => "#2F9DD4",
            2 => "#CA8F1B",
            3 => "#ff4e6b",
            _ => "#607080"
        };
    }
}
