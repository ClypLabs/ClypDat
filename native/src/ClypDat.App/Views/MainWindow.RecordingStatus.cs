using Avalonia.Threading;
using ClypDat.App.Services;
using ClypDat.App.ViewModels;
using ClypDat.Capture.Abstractions;

namespace ClypDat.App.Views;

public sealed partial class MainWindow
{
    private readonly RecordingStatusTracker _recordingStatusTracker = new();
    private RecordingStatusOverlaySurface? _recordingStatusSurface;
    private DispatcherTimer? _recordingStatusTimer;
    private string? _recordingStatusShownKey;

    private static bool AffectsRecordingStatusOverlay(string? propertyName) => propertyName is
        nameof(MainWindowViewModel.IsRecordingLive) or nameof(MainWindowViewModel.IsReplayRecording)
        or nameof(MainWindowViewModel.ShowRecordingStatusOverlay) or nameof(MainWindowViewModel.SelectedRecordingStatusOverlayPosition)
        or nameof(MainWindowViewModel.ExcludeOverlaysFromCapture) or nameof(MainWindowViewModel.ActiveGameDetection)
        or nameof(MainWindowViewModel.IsEffectiveDesktopCapture) or nameof(MainWindowViewModel.SelectedDesktopMonitor)
        or nameof(MainWindowViewModel.RecordingStatusOverlayOpacityPercent);

    private void SampleRecordingStatus(ReplayCaptureHealth health)
    {
        if (health.EncodedVideoBytes > 0) _recordingStatusTracker.Sample(health.EncodedVideoBytes, health.UpdatedUtc);
        _recordingStatusTracker.SampleSession(health.FullSession.State == FullSessionState.Recording ? health.FullSession.BytesWritten : null, health.UpdatedUtc);
    }

    private void UpdateRecordingStatusOverlay()
    {
        var model = ViewModel;
        var now = DateTime.UtcNow;
        if (model is null || !model.IsReplayRecording) _recordingStatusTracker.Reset();
        var live = model?.IsRecordingLive == true;
        _recordingStatusTracker.SetLive(live, now);
        if (!live || !model!.ShowRecordingStatusOverlay)
        {
            _recordingStatusTimer?.Stop();
            if (_recordingStatusShownKey is not null) _recordingStatusSurface?.Hide();
            _recordingStatusShownKey = null;
            return;
        }

        if (_recordingStatusTimer is null)
        {
            // Twice a second so the seconds never visibly skip on timer jitter;
            // nothing is redrawn unless the text or placement changed.
            _recordingStatusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            _recordingStatusTimer.Tick += (_, _) => UpdateRecordingStatusOverlay();
        }
        _recordingStatusTimer.Start();

        try
        {
            var text = RecordingStatusFormat.Text(_recordingStatusTracker.Snapshot(now));
            var capturingDesktop = _activeReplayConfigSnapshot is { } active
                ? string.Equals(active.CaptureSource, "Desktop", StringComparison.OrdinalIgnoreCase)
                : model.IsEffectiveDesktopCapture;
            var target = ClipOverlayTargeting.Resolve(RecordingStatusLayout.Hints(ClipOverlayHints(), capturingDesktop));
            var corner = RecordingStatusLayout.Corner(model.SelectedRecordingStatusOverlayPosition);
            var exclude = model.ExcludeOverlaysFromCapture;
            var alpha = RecordingStatusLayout.WindowAlpha(model.Settings.RecordingStatusOverlayOpacityPercent);
            var key = $"{text}|{target.DeviceName}|{target.WorkArea}|{target.Scaling}|{corner}|{exclude}|{target.Window}|{alpha}";
            if (key == _recordingStatusShownKey) return;
            var frame = RecordingStatusOverlayRenderer.Render(text, RecordingStatusFormat.WidthTemplate(text), target.Scaling);
            var position = RecordingStatusLayout.Position(target.WorkArea, target.Scaling, corner, frame.Width, frame.Height);
            _recordingStatusSurface ??= new RecordingStatusOverlaySurface();
            _recordingStatusSurface.Show(new RecordingStatusOverlayState(frame, position.X, position.Y, exclude, target.Window, alpha));
            if (_recordingStatusShownKey is null)
                AppLog.Info($"Recording status overlay shown: monitor={target.DeviceName}, target={target.ReasonLabel}, corner={corner}, excludeFromCapture={exclude}.");
            _recordingStatusShownKey = key;
        }
        catch (Exception error)
        {
            _recordingStatusTimer.Stop();
            AppLog.Error("Recording status overlay update failed", error);
        }
    }

    private void DisposeRecordingStatusOverlay()
    {
        _recordingStatusTimer?.Stop();
        _recordingStatusSurface?.Dispose();
        _recordingStatusSurface = null;
    }
}
