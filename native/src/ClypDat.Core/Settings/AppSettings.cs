using System.Text.Json.Serialization;

namespace ClypDat.Core.Settings;

public sealed class AppSettings
{
    // Incremented only by AppSettingsMigrations. This makes settings changes
    // explicit and lets upgrades preserve existing user selections.
    public int SettingsSchemaVersion { get; set; }
    // Cache-content migration marker. Version 1 rebuilt every library tile
    // from its hover-preview start frame; it is written only after that pass
    // completes, so a failed or deferred pass retries on the next launch.
    public int ThumbnailStartFrameVersion { get; set; }
    // Separate cleanup marker: deleting obsolete cache files never requires
    // regenerating their v4 replacements.
    public int ThumbnailCacheCleanupVersion { get; set; }
    public string LibraryFolder { get; set; } = string.Empty;
    // Which Settings nav section was open last, so reopening Settings picks
    // up where the user left off instead of always landing on the same page.
    public string LastSettingsSection { get; set; } = string.Empty;
    // "System" preserves ClypDat's existing neutral dark palette and follows
    // the Windows accent. Named entries are bundled dark themes.
    public string ThemePreset { get; set; } = "System";
    // The original hexagon mark instead of the current one - toggled by clicking
    // the logo in Settings > About. Reaches every logo the app draws plus the
    // window, taskbar and tray icons.
    public bool UseClassicLogo { get; set; }
    // Windows exposes one accent colour app-wide; following it keeps ClypDat
    // consistent with the rest of the desktop. Turned off, each preset uses its
    // own accent instead ("System" falls back to ClypDat's indigo).
    public bool UseSystemAccent { get; set; } = true;
    // Built-in choices keep their existing names. User themes use a stable
    // custom:<guid> selection so renaming does not break the active choice.
    public List<CustomThemeSettings> CustomThemes { get; set; } = new();
    // Same shape as CustomThemes and for the same reason: the overlay's chosen
    // layout is a single string that holds either a built-in name or a stable
    // custom:<guid>, so renaming a set cannot break the active selection.
    public List<CustomKeyboardLayout> CustomKeyboardLayouts { get; set; } = new();
    public List<string> RecentThemeColors { get; set; } = new();
    // Inter is bundled with ClypDat, so the default remains available even
    // when the user has no matching system font installed.
    public string FontFamilyName { get; set; } = "Inter";
    // 0 = no limit, same convention as FullSessionQuotaGb. A soft target the
    // sidebar's storage ring fills against and warns past - nothing deletes
    // clips to enforce it.
    public int LibraryStorageLimitGb { get; set; }
    // Standard preserves the filename layout used before filename schemes were
    // configurable.  The custom template is deliberately kept separately so a
    // user can switch presets without losing their work-in-progress template.
    public string ClipFileNameScheme { get; set; } = "Standard";
    public string CustomClipFileNameTemplate { get; set; } = "{datetime:yyyy-MM-dd HH-mm-ss} - {title}";
    // Master on/off for the rolling buffer. On by default (the buffer is
    // meant to be armed and forgotten); off means no game detection ever
    // starts a capture, so nothing is recorded until it's turned back on.
    public bool ReplayBufferEnabled { get; set; } = true;
    // "Game" keeps the existing detected-game workflow. "Desktop" keeps a
    // selected display armed even when no game is running.
    public string ReplayCaptureSource { get; set; } = "Game";
    // Win32 display device path, e.g. \\.\DISPLAY1. Empty means primary.
    public string ReplayDesktopMonitorDeviceName { get; set; } = string.Empty;
    public bool ReplayDesktopCaptureCursor { get; set; } = true;
    // When Desktop Capture is selected, temporarily capture a detected game
    // window instead. The desktop monitor remains the user's saved source and
    // resumes as soon as the game exits.
    public bool ReplayAutoSwitchToGameCapture { get; set; } = true;
    public int ReplayDurationSeconds { get; set; } = 60;
    public bool OscEnabled { get; set; }
    public int OscPort { get; set; } = 9001;
    // H.264 is default for widest playback compatibility. AV1Preferred uses
    // hardware AV1 when available, then falls back through H.264.
    public string ReplayVideoCodec { get; set; } = "H.264";
    // AAC is the default for player and editor compatibility. Opus uses less
    // storage; Vorbis saves recordings as MKV.
    public string ReplayAudioCodec { get; set; } = RecordingAudioCodec.Aac;
    // NVENC presets run from fastest (P1) to highest quality (P5). Non-NVIDIA
    // encoders ignore this preference.
    public string ReplayEncoderPresetMode { get; set; } = "Automatic";
    public string ReplayEncoderPreset { get; set; } = "P1";
    // Zero keeps each audio codec's existing default bitrate.
    public int ReplayAudioBitrateKbps { get; set; }
    public string ReplayEncoderMode { get; set; } = "GPU";
    // Sustained encoder overload may lower live target FPS, then restore it
    // after recovery. Users can disable this protection.
    public bool ReplayAdaptiveFrameRateEnabled { get; set; }
    // HDR desktops need an explicit SDR conversion before the replay's BT.709
    // encoder path.  Default-on also applies to old settings files because a
    // missing JSON property uses this initializer.
    public bool ReplayHdrCompatibilityEnabled { get; set; } = true;
    // VFR follows the capture clock and avoids spending encoder work on
    // duplicate frames. CFR remains available for applications that require
    // a fixed frame grid.
    // New configurations use exact CFR. Existing explicit VFR values remain
    // intact when deserialized.
    public string ReplayFrameRateMode { get; set; } = "CFR";
    // Existing settings files need one-time migration from old Auto default.
    public bool ReplayH264DefaultApplied { get; set; }
    // Fixed CBR target for every replay backend. Persisted range: 5-100 Mbps.
    public int ReplayBitrateMbps { get; set; } = 15;
    // Existing installs that received the old 40 Mbps default are switched to
    // the current 15 Mbps default once; later user choices are preserved.
    public bool ReplayBitrateDefault15Applied { get; set; }
    public int ReplayFrameRate { get; set; } = 60;
    // CFR is the safe replay default: it preserves an exact timeline even
    // while a game is Alt-Tabbed or background-throttled. Existing explicit
    // values deserialize unchanged; absent values become this new default.
    public string ReplayFramePacingMode { get; set; } = "CFR";
    public int ReplayMaxHeight { get; set; } = 1080;
    // The Quality card's Custom choice, kept on its own: the card used to be
    // re-derived from the values at launch, so Custom at 1080p/60/20M came
    // back as High because those numbers are exactly High's.
    public bool ReplayQualityCustom { get; set; }
    public ReplayQualitySnapshot? ReplayCustomQuality { get; set; }
    public string ExportVideoCodec { get; set; } = "H.264";
    // Was "Ctrl+Shift+F9" before schema 13; AppSettingsMigrations moves untouched installs over.
    public const string DefaultSaveReplayHotkey = "Insert";
    public string SaveReplayHotkey { get; set; } = DefaultSaveReplayHotkey;
    public string FullSessionHotkey { get; set; } = "F8";
    public bool StartReplayOnLaunch { get; set; }
    public bool LaunchOnWindowsStartup { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool AutomaticallyFocusOnGameExit { get; set; }
    // Windows process priority for ClypDat's in-process capture backends.
    // Normal by default: High lets capture win CPU against the game, but it
    // also lets the save/hydration pipeline outrank the game and the desktop
    // compositor, which reads as system-wide stutter on every clip save.
    // Raise it manually if capture drops frames under load.
    public string ProcessPriority { get; set; } = "Normal";
    // Hidden on new installs. Existing serialized values remain authoritative.
    public bool IsStatusAreaVisible { get; set; }
    // On by default - MainWindowViewModel.UpdateCardLayout targets a fixed
    // card width and lets the column count itself grow on wider windows
    // (e.g. ~6 across on a 1440p-wide window) instead of always exactly 3
    // columns that just stretch wider.
    public bool ScaleClipsWithWindow { get; set; } = true;
    // Positive shifts audio EARLIER relative to video (fixes audio sounding
    // delayed/late); negative shifts audio LATER (fixes audio sounding
    // ahead). Exact WASAPI/hardware-encoder latency varies too much by
    // machine to hardcode a correction.
    public string IgnoredUpdateVersion { get; set; } = string.Empty;
    // When on, the startup loader installs an available update before the app
    // opens, rather than opening first and offering it in a dialog. Off means
    // the old behaviour: launch now, ask afterwards.
    public bool InstallUpdatesOnLaunch { get; set; } = true;
    // "stable" or "nightly".
    public string UpdateChannel { get; set; } = "stable";
    public bool NightlyAutoBuild { get; set; }
    public string ChatAudioDeviceId { get; set; } = string.Empty;
    // Single-selection fields - still the persisted choice while the matching
    // Multi*Enabled toggle below is off, so most users (one mic, at most one
    // chat app) never need to touch the multi-select add/remove list at all.
    public string ChatAudioProcessName { get; set; } = string.Empty;
    public string MicrophoneDeviceId { get; set; } = "default";
    // Multi-select lists - only consulted when the matching toggle is on.
    public bool MultiChatAppEnabled { get; set; }
    public bool MultiMicrophoneEnabled { get; set; }
    public List<string> ChatAudioProcessNames { get; set; } = new();
    // Applications explicitly enabled in Recording Audio. Each becomes its
    // own clip track; the value is its capture gain in percent (0–150).
    public Dictionary<string, int> AdditionalAudioProcesses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int GameAudioVolumePercent { get; set; } = 100;
    public bool SystemAudioEnabled { get; set; }
    public int SystemAudioVolumePercent { get; set; } = 100;
    public int MicrophoneVolumePercent { get; set; } = 100;
    // "Mono" or "Stereo". Windows hands a mono microphone back through a
    // stereo mix format, so capturing it as-is produced a two-channel track
    // that is either duplicated or - on drivers that only fill the first
    // channel - audible in one ear. Mono is the honest default; the option
    // exists because genuine stereo microphones do exist.
    public string MicrophoneChannelMode { get; set; } = "Mono";
    // RNNoise (ffmpeg's arnndn) on the microphone stream as it is captured, so
    // what lands in the replay buffer is already clean. Off by default: it
    // changes what gets recorded, and that is not a decision to make for
    // somebody silently.
    public bool MicrophoneNoiseSuppressionEnabled { get; set; }
    // Threshold of the noise gate that runs after the denoiser, in dBFS. At the
    // floor (-100) the gate is left out of the filter graph altogether.
    public double MicrophoneNoiseGateThresholdDb { get; set; } = -100;
    public List<string> MicrophoneDeviceIds { get; set; } = new();
    public List<string> GameAudioExcludedProcesses { get; set; } = new();
    public bool EnableEditorKeyboardShortcuts { get; set; } = true;
    public bool EnableClipHoverPreview { get; set; } = true;
    // Off: exactly one sidebar filter is ever active - picking a game drops
    // the section you were in and vice versa. On: one of each can be held at
    // the same time ("Fortnite" + "Auto-Clips"). Either way the rail stays
    // single-select within each group; stacking several games at once is what
    // the Game Filters dropdown is for.
    public bool CombineSidebarFilters { get; set; }
    // User-chosen display names for games, keyed by the name the library
    // resolved on its own (an executable name for a game the catalog doesn't
    // know, a Medal folder name, a detected title). Applied wherever a game
    // name is read, so a rename follows through to the sidebar, the filters,
    // the Library heading and the key its icon is looked up under - without
    // touching a single file on disk.
    public Dictionary<string, string> GameDisplayNameOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Sidebar game-rail organisation, both empty until the user actually
    // touches it (drags something, or uses a "Move to folder"/"New Folder"
    // menu action) - see MainWindowViewModel.RebuildGameRail. Empty means the
    // rail still uses its automatic layout: most-clipped games inline, the
    // rest folded into an unnamed "More Games" folder. Touching it converts
    // that automatic folder into a real one and locks in an explicit order
    // from that point on.
    public List<GameRailFolder> GameRailFolders { get; set; } = new();
    // Top-level rail order once customised - each entry is "game:<key>" or
    // "folder:<id>". A game/folder that exists but isn't listed here (a new
    // game that showed up after the last customisation) is appended to the
    // rail rather than hidden.
    public List<string> GameRailOrder { get; set; } = new();
    public string ClipOverlayPosition { get; set; } = "Top Right";
    public string ClipOverlayVolume { get; set; } = "High";
    // Editor's master output volume (fullscreen playbar slider) - separate
    // from TrackVolumes (per-clip, per-track mix levels stored in
    // ClipEditSettings), this is a single global preference like any media
    // player remembering your last volume across everything you play.
    public double EditorMasterVolume { get; set; } = 100;
    public double? WindowX { get; set; }
    public double? WindowY { get; set; }
    public double WindowWidth { get; set; } = 1180;
    public double WindowHeight { get; set; } = 780;
    public bool IsWindowMaximized { get; set; }
    public Dictionary<string, ClipEditSettings> ClipEdits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EnableClipOverlay { get; set; } = true;
    public bool EnableClipOverlaySound { get; set; } = true;
    // Keeps clip-notification overlays on the physical screen but out of
    // anything that captures it - ClypDat's own clips, Discord screenshare. Same
    // mechanism KeePassXC uses to keep its window out of screenshots
    // (SetWindowDisplayAffinity/WDA_EXCLUDEFROMCAPTURE). On by default: a
    // "Clip saved" badge belongs to the person at the desk, not baked into
    // the clip they are saving. Needs Windows 10 2004 (build 19041); below
    // that the call fails and notifications simply capture as before. Editor
    // controls and playback-state UI intentionally remain capturable.
    //
    // Convenience, not a security boundary - it only stops capture that goes
    // through DWM. A capture card, a second PC, or a phone pointed at the
    // monitor all still see it.
    public bool ExcludeOverlaysFromCapture { get; set; } = true;
    // Summary popup when a game closes, listing what that session actually
    // captured. Without it the only way to find out is to go and look in the
    // library afterwards, which is easy to forget doing.
    public bool ShowNewClipsOnGameClose { get; set; } = true;
    // Small always-on pill with the recording time and write rate while
    // recording is live. Follows ExcludeOverlaysFromCapture like the
    // notifications do. Corners only: "Top Left", "Top Right", "Bottom Left",
    // "Bottom Right".
    public bool ShowRecordingStatusOverlay { get; set; } = true;
    public string RecordingStatusOverlayPosition { get; set; } = "Top Left";
    // 20-100; clamped wherever it is read, so a hand-edited value never applies.
    public int RecordingStatusOverlayOpacityPercent { get; set; } = 100;
    // Discord Rich Presence. Off by default: it publishes what you are playing
    // to anyone who can see your Discord profile, and that is a decision to be
    // asked for rather than assumed.
    public bool DiscordRichPresenceEnabled { get; set; }
    // Presence is game-scoped by default. Existing settings files omit this
    // property and therefore inherit true from this initializer.
    public bool DiscordRichPresenceOnlyWhenGameActive { get; set; } = true;
    // Presence buttons are visible to other people viewing the profile, not
    // the account publishing it. Keep promotion opt-in and separate from
    // Rich Presence itself.
    public bool DiscordRichPresenceShowGetClypDatButton { get; set; }
    // Champion or hero, map, score and K/D/A from League, CS2 and Dota 2. More
    // than a game name, so it is its own opt-in on top of Rich Presence.
    public bool DiscordRichPresenceShowMatchDetails { get; set; }
    // Optional Xbox link. Tokens live in a separately encrypted per-user cache;
    // settings only remember whether the user enabled the activity source.
    public bool XboxActivityEnabled { get; set; }

    /// <summary>
    /// Whether ClypDat reads Spotify, and so reconnects to it on launch. Off
    /// until the user turns it on in Settings > Account, and cleared when they
    /// turn it off.
    /// </summary>
    public bool SpotifyEnabled { get; set; }

    /// <summary>
    /// Client ID of the user's own Spotify developer app, for the optional
    /// Spotify sign-in (Settings > Account > Spotify > Advanced).
    /// A public identifier, not a secret. Null uses the Spotify app on this PC
    /// only.
    /// </summary>
    public string? SpotifyClientId { get; set; }

    /// <summary>Whether a clip captured while Spotify was playing carries the track.</summary>
    public bool SpotifyOverlayEnabled { get; set; } = true;

    /// <summary>
    /// Where that overlay sits, using the same six names as the clip-save
    /// notification so a position means one thing across the app.
    /// </summary>
    public string SpotifyOverlayPosition { get; set; } = "Bottom Left";
    // The layout new recordings inherit. Existing clips always use their own
    // sidecar snapshot, so changing this never moves an older edit.
    public SpotifyOverlayTransform? SpotifyOverlayDefaultTransform { get; set; }

    /// <summary>Whether the cover-colour background moves while the clip plays.</summary>
    public bool SpotifyOverlayDynamicBackground { get; set; } = true;

    /// <summary>
    /// Retained for older settings files. Ignored: saved clips keep an editable
    /// overlay layer; Export and Share composite it into their output.
    /// </summary>
    public bool SpotifyOverlayBurnIn { get; set; }
    // Video overlays are burnt into replay and full-session video by the
    // recorder. Disabled default preserves old capture behaviour.
    public VideoOverlaySettings VideoOverlays { get; set; } = new();
    // Separate from EnableClipOverlay - "clipping started" is a distinct
    // notification kind (fires when the buffer actually starts recording a
    // detected game) from the clip-saved family, and a user may want one
    // without the other.
    public bool EnableGameDetectedOverlay { get; set; } = true;
    // "Auto clip started - X detected, ..." - fires the instant a GSI
    // listener (CS2/Dota/League) spots a highlight-worthy event, well before
    // the clip itself actually saves. Distinct concern from EnableClipOverlay
    // (which covers the save lifecycle itself): this is about event
    // detection, not file save mechanics.
    public bool EnableAutoClipPendingOverlay { get; set; } = true;
    // "Auto clip failed" - distinct from EnableClipOverlay's success-path
    // notifications so a user can keep failure alerts even with save
    // confirmations off, or vice versa.
    public bool EnableAutoClipFailedOverlay { get; set; } = true;
    public List<GameCaptureOverride> GameCaptureOverrides { get; set; } = new();

    // User-selected roots for standalone-game discovery. Empty means discovery
    // is off; no machine-specific default folder is assumed.
    public List<string> GameDiscoveryFolders { get; set; } = new();
    public List<string> IgnoredStandaloneGamePaths { get; set; } = new();
    // Per-game overrides of the global recording settings, keyed by the same
    // detection key GameCaptureOverrides uses (see GameCaptureOverride
    // .ExecutableName) so a game identified through Steam/Epic/exe resolves to
    // one profile however it was found. A game with no entry here records with
    // the global settings, which is the overwhelmingly common case - profiles
    // are only created when the user explicitly adds one.
    public Dictionary<string, CustomGameProfile> CustomGameSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Executables user explicitly told game detection to skip.
    public List<string> IgnoredGameExecutables { get; set; } = new();
    // Auto-clipping is data-driven so new game providers do not need their own
    // one-off settings model. Cs2AutoClip remains below solely to migrate older
    // settings files without losing a user's existing selections.
    public AutoClippingSettings AutoClipping { get; set; } = new();
    public Cs2AutoClipSettings Cs2AutoClip { get; set; } = new();
    // Keeps CS2's GSI feed running to record a scoreboard per match, even with
    // auto-clipping off. Linked match history (Steam ID, authentication code,
    // share codes) is deliberately not here: it is a credential and lives
    // DPAPI-encrypted beside the ClypDat sign-in (Cs2MatchHistoryLinkStore).
    public bool Cs2MatchStatsEnabled { get; set; } = true;
    // Reads Fortnite's own local replays (when Fortnite's "Record Replays" is
    // on) into a match summary per game. Read-only; nothing leaves the PC.
    public bool FortniteMatchStatsEnabled { get; set; } = true;
    public bool MedalImportStripEmoji { get; set; } = false;
    public bool MedalImportCopyNotMove { get; set; } = true;
    public bool SteelSeriesImportCopyNotMove { get; set; } = true;
    // Suppresses the startup prompt for audio-only MP4 sidecars. ClypDat
    // still keeps them in the library; it only stops asking whether to remove
    // them.
    public bool IgnoreAudioOnlyClipPrompt { get; set; }
    // Read only to migrate older settings files. New import history is stored
    // with the library in .clipinfo/medal-imports.json instead of AppData.
    [JsonPropertyName("ImportedMedalClipKeys")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyImportedMedalClipKeys { get; set; }
    // One-time migration flag: existing clips sitting flat in the library
    // root get moved into per-game subfolders the first library refresh
    // after this shipped. False (unset) on any settings.json predating it.
    public bool ClipsMigratedToGameFolders { get; set; }
    public int LibraryLayoutVersion { get; set; }
    // Defaults true so upgrading an existing install (settings.json already exists,
    // this key just isn't in it yet) never shows the walkthrough - only a genuinely
    // fresh install (no settings.json at all, see AppSettingsStore.Load) gets it
    // explicitly set to false.
    public bool HasSeenOnboarding { get; set; } = true;
    // Notice Board: ids of notices that already popped up once, and of critical
    // notices the user clicked "I understand" on (those keep popping up until then).
    public List<string> SeenNoticeIds { get; set; } = new();
    public List<string> AcknowledgedNoticeIds { get; set; } = new();
    // Off by default and requires an explicit destination folder - the ClypDat (Native)
    // backend's continuous encoder can also write the whole session to disk
    // alongside the rolling replay buffer, separate from clip saves. Native only
    // for now; Legacy would need its own, larger wiring.
    private string _fullSessionContainer = "MKV";
    public string FullSessionContainer
    {
        get => _fullSessionContainer;
        set => _fullSessionContainer = FullSessionFormat.Normalize(value);
    }
    public bool FullSessionRecordingEnabled { get; set; }
    public string FullSessionRecordingFolder { get; set; } = string.Empty;
    // Persistent opt-out for the MP4 crash-recovery notice. The format remains
    // selectable; this only suppresses the reminder.
    public bool HideFullSessionMp4Warning { get; set; }
    // Ignored compatibility data; Recording Quality owns the live codec.
    public string FullSessionVideoCodec { get; set; } = "H.264";
    // 0 = unlimited. When set, the oldest ClypDat session recordings are deleted
    // after each save until the session folder fits the quota again.
    public int FullSessionQuotaGb { get; set; }
    // Ignored compatibility data; Full Session always writes audio live.
    public bool FullSessionBackgroundFinalize { get; set; } = true;
}

// Placement is relative to the visible video frame, so it survives output
// resizing. A null transform retains the app's configured edge placement.
// Rotation is deliberately last so existing JSON containing X/Y/Width remains
// valid. Coordinates describe the unrotated card's top-left corner.
public sealed record SpotifyOverlayTransform(double X, double Y, double Width, double RotationDegrees = 0);

public sealed class ClipEditSettings
{
    public List<TimedVideoEffect> TextEffects { get; set; } = [];
    public List<TimedVideoEffect> BlurEffects { get; set; } = [];
    public double TrimStartSeconds { get; set; }
    public double TrimEndSeconds { get; set; }
    public Dictionary<int, double> TrackVolumes { get; set; } = new();
    // Keep mute separate from level so unmute restores the user's slider value.
    // Existing sidecars deserialize this as an empty set.
    public HashSet<int> MutedTrackIndexes { get; set; } = new();
    // The editor has had a Description box since before this field existed,
    // bound to a view-model property nothing ever read or persisted - typing in
    // it and closing the editor silently threw the text away. Sidecars written
    // before this simply deserialize it as empty.
    public string Description { get; set; } = string.Empty;
    // Editor effects. Defaults are deliberately "no effect" values rather than
    // type defaults - a sidecar written before these existed deserializes
    // SpeedMultiplier as 0, which would mean "infinitely long clip" everywhere
    // it divides. Load normalizes it (see ApplyClipEditState).
    public double SpeedMultiplier { get; set; } = 1.0;
    // "None", or an aspect key from ClipRenderFilters.CropModes ("16:9",
    // "9:16", "1:1", "4:5"). Stored as the key rather than a computed pixel
    // rect so the same sidecar still means the right thing if the clip is ever
    // re-encoded at a different resolution.
    public string CropMode { get; set; } = "None";
    // Where the crop window sits within the source frame, 0..1 on each axis.
    // 0.5 is centred, which is what an aspect crop should default to.
    public double CropOffsetX { get; set; } = 0.5;
    public double CropOffsetY { get; set; } = 0.5;
    public bool SpotifyOverlayVisible { get; set; } = true;
    public SpotifyOverlayTransform? SpotifyOverlayTransform { get; set; }
    // Overlay visibility and placement belong to this clip. Settings only seed
    // captures made after a user changes their preferred layout.
    public bool CameraOverlayVisible { get; set; } = true;
    public VideoOverlayTransform? CameraOverlayTransform { get; set; }
    public bool PeripheralOverlayVisible { get; set; } = true;
    public VideoOverlayTransform? PeripheralOverlayTransform { get; set; }
}

// One game's overrides. Values are seeded from the user's current global
// settings the moment a group is switched on, never from type defaults - an
// override that silently reset a game to 15Mbps H.264 because that is what the
// field initialiser said would be worse than not having the feature.
//
// Groups is what decides whether a block applies. The values below stay
// populated even for inactive groups so toggling a group off and back on
// returns the user to what they had, rather than to the global value again.
public sealed class CustomGameProfile
{
    public static readonly IReadOnlySet<string> SupportedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RecordingMode", "Quality", "Replay", "Audio", "Overlays"
    };

    // Snapshot of the game's name when the profile was created, so the settings
    // page can still label the row after a game stops being detected (a
    // reinstall, a launcher change) instead of showing a bare "steam-1172470".
    public string DisplayName { get; set; } = string.Empty;
    public List<string> Groups { get; set; } = new();
    public VideoOverlaySettings? VideoOverlays { get; set; }

    public void PruneUnknownGroups()
    {
        Groups ??= new List<string>();
        Groups = Groups.Where(SupportedGroups.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // "Manual" (replay buffer, saved by hotkey), "FullSession" (record the
    // whole session from launch) or "Off" (do not record this game at all).
    public string RecordingMode { get; set; } = "Manual";

    // Quality
    public string ReplayVideoCodec { get; set; } = "H.264";
    public string ReplayEncoderMode { get; set; } = "GPU";
    public int ReplayBitrateMbps { get; set; } = 15;
    public int ReplayFrameRate { get; set; } = 60;
    public int ReplayMaxHeight { get; set; } = 1080;
    public string ReplayFrameRateMode { get; set; } = "CFR";
    // Same as the global ReplayQualityCustom: Custom survives a restart even
    // when its values happen to equal a preset's.
    public bool ReplayQualityCustom { get; set; }
    public ReplayQualitySnapshot? ReplayCustomQuality { get; set; }
    // Per-game opt-out: accepting intentional 4K capture for one game must
    // not suppress the warning for another game's separate override.
    public bool HideQualityWarning { get; set; }

    // Replay length and recording hotkeys
    public int ReplayDurationSeconds { get; set; } = 60;
    public string SaveReplayHotkey { get; set; } = AppSettings.DefaultSaveReplayHotkey;
    public string FullSessionHotkey { get; set; } = "F8";

    // Audio. Mirrors the global AdditionalAudioProcesses: which apps get their
    // own track for this game, and at what gain. Present-but-empty is a real
    // state and means "no app tracks for this game", which is why it is only
    // consulted when the Audio group is switched on.
    public Dictionary<string, int> AdditionalAudioProcesses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int GameAudioVolumePercent { get; set; } = 100;
    public int MicrophoneVolumePercent { get; set; } = 100;
    public bool MicrophoneNoiseSuppressionEnabled { get; set; }
    public double MicrophoneNoiseGateThresholdDb { get; set; } = -100;

    // Full session recording
    public bool FullSessionRecordingEnabled { get; set; }
    public string FullSessionVideoCodec { get; set; } = "H.264";
    public int FullSessionQuotaGb { get; set; }
}

public sealed class GameCaptureOverride
{
    // The detection key, not necessarily a real filename - for Catalog-origin
    // rows this is "steam-{appid}" / "epic-{slug}" / etc (see
    // ForegroundGameDetector), so it must stay stable: it's the identity used
    // for dedupe, removal, the ignore list, and per-game backend lookup.
    public string ExecutableName { get; set; } = string.Empty;
    // Empty when row only stores capture-backend choice.
    public string DisplayName { get; set; } = string.Empty;
    // The actual exe filename (e.g. "Overwatch.exe"), separate from
    // ExecutableName above - Game Detection's UI shows this as the row's
    // subtitle. Rows saved before this field existed have it empty until the
    // game is next detected.
    public string ProcessName { get; set; } = string.Empty;
    // "Catalog" rows only remember per-game settings for a game found by the
    // shared catalog or Steam manifest. They must not turn into a process-only
    // detection rule on later launches.
    public string? Origin { get; set; }
    // Standalone installations use a full path as identity. This lets two
    // PsychEngine.exe copies remain independent games.
    public string? ExecutablePath { get; set; }
    public string? InstallationId { get; set; }
    public string? DetectionReason { get; set; }
}

public sealed class GameRailFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Folder";
    // Game display names, in the order they render inside the folder. Not
    // pruned when a game's clips are all gone - if it comes back, it lands
    // straight back where the user put it instead of at the end.
    public List<string> GameKeys { get; set; } = new();
}

public sealed class Cs2AutoClipSettings
{
    // On by default for fresh installs; an existing settings.json keeps
    // whatever the user last had (the stored value wins over this default).
    public bool Enabled { get; set; } = true;
    public bool Kill { get; set; }
    public bool TwoKill { get; set; }
    public bool ThreeKill { get; set; } = true;
    public bool FourKill { get; set; } = true;
    public bool Ace { get; set; } = true;
    public bool Headshot { get; set; }
    public bool Death { get; set; }
    public bool Assist { get; set; }
    public int GsiPort { get; set; } = 3499;
}

public sealed class AutoClippingSettings
{
    public bool Enabled { get; set; } = true;

    // Shared secret between ClypDat and the GSI configs it deploys into CS2/Dota.
    // The listeners bind loopback HTTP, which any local process - and, through a
    // no-cors POST from a web page, any site the user visits - can otherwise drive
    // into recording the screen on demand. Valve's GSI protocol carries an "auth"
    // block for exactly this. Generated on first use and persisted; empty in
    // settings written by older builds, which is why deploy regenerates it.
    public string GsiAuthToken { get; set; } = string.Empty;

    public Dictionary<string, AutoClipGameSettings> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AutoClipGameSettings
{
    public bool Enabled { get; set; } = true;
    // Deathmatch has frequent respawns, so keep its auto-clips opt-in.
    // Missing values from existing settings.json files deserialize as false.
    public bool DeathmatchClipping { get; set; }
    public int ListenerPort { get; set; }
    public Dictionary<string, bool> Events { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

// The editable quality values have their own slot while a built-in preset is active.
public sealed record ReplayQualitySnapshot(int MaxHeight, int FrameRate, int BitrateMbps, bool BitrateFollowsRecommendation = false);
