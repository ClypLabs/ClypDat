using ClypDat.Core.Settings;

namespace ClypDat.App.Services;

// A hotkey start belongs to the current capture session and is never saved: a
// stray press used to leave Full Session on for every later game. A hotkey stop
// of a saved "on" is still saved, and pressing again in that session undoes it.
internal sealed class FullSessionHotkeyState
{
    private string? _session;
    private bool _started, _stoppedSaved;

    // detectionKey is null for Desktop Capture.
    public void Toggle(AppSettings settings, string? detectionKey, bool enabled)
    {
        EndUnless(detectionKey);
        _session = SessionOf(detectionKey);
        var savedOn = CustomGameSettingsResolver.Resolve(settings, detectionKey).FullSessionRecordingEnabled;
        if (enabled)
        {
            if (_stoppedSaved) Save(settings, detectionKey, true);
            else _started = !savedOn;
            _stoppedSaved = false;
            return;
        }
        _started = false;
        if (!savedOn) return;
        Save(settings, detectionKey, false);
        _stoppedSaved = true;
    }

    public bool IsStarted(string? detectionKey) =>
        _started && string.Equals(_session, SessionOf(detectionKey), StringComparison.OrdinalIgnoreCase);

    public bool EndUnless(string? detectionKey) =>
        !string.Equals(_session, SessionOf(detectionKey), StringComparison.OrdinalIgnoreCase) && End();

    public bool End()
    {
        var wasStarted = _started;
        _session = null;
        _started = _stoppedSaved = false;
        return wasStarted;
    }

    private static string SessionOf(string? detectionKey) => detectionKey is null ? "desktop" : "game|" + detectionKey;

    private static void Save(AppSettings settings, string? detectionKey, bool enabled)
    {
        var profile = CustomGameSettingsResolver.FindActive(settings, detectionKey, CustomGameSettingsResolver.RecordingModeGroup);
        if (profile is null) settings.FullSessionRecordingEnabled = enabled;
        else profile.RecordingMode = enabled ? CustomGameSettingsResolver.FullSessionMode : CustomGameSettingsResolver.ManualMode;
    }
}
