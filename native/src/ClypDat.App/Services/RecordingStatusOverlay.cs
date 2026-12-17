using System.Globalization;
using Avalonia;

namespace ClypDat.App.Services;

internal readonly record struct RecordingStatusSnapshot(bool Live, TimeSpan Elapsed, double? BytesPerSecond, long? SessionBytes = null);

// How long recording has been live and how fast the encoder is producing data,
// from the recording state and the cumulative byte counter in capture health.
// A short drop out of the live state (worker recovery, a display change) keeps
// the timer running; a longer one, or recording being switched off, restarts it.
internal sealed class RecordingStatusTracker
{
    internal static readonly TimeSpan ResumeGrace = TimeSpan.FromSeconds(15);
    // Health arrives about once a second; a rate older than this is not shown.
    internal static readonly TimeSpan RateLifetime = TimeSpan.FromSeconds(5);
    private const double Smoothing = 0.5, MinimumSampleSeconds = 0.2;

    private DateTime? _startedUtc, _lastLiveUtc;
    private bool _live;
    private long _lastBytes = -1;
    private DateTime _lastBytesUtc, _rateUtc;
    private double? _rate;
    private long? _sessionBytes;
    private DateTime _sessionUtc;

    public void Reset()
    {
        _startedUtc = _lastLiveUtc = null;
        _live = false;
        _rate = null;
        _lastBytes = -1;
        _sessionBytes = null;
    }

    // What the Full Session file holds so far; null when no session is recording.
    public void SampleSession(long? bytesWritten, DateTime sampleUtc)
    {
        _sessionBytes = bytesWritten is > 0 ? bytesWritten : null;
        _sessionUtc = sampleUtc;
    }

    public void SetLive(bool live, DateTime nowUtc)
    {
        if (live)
        {
            if (_startedUtc is null || (!_live && _lastLiveUtc is { } last && nowUtc - last > ResumeGrace))
            {
                _startedUtc = nowUtc;
                _rate = null;
            }
            _lastLiveUtc = nowUtc;
        }
        else if (_live) _lastLiveUtc = nowUtc;
        _live = live;
    }

    public void Sample(long encodedBytes, DateTime sampleUtc)
    {
        // A lower count means a new session, and a long gap would average over
        // time nothing was recorded: either way the sample only sets a baseline.
        if (_lastBytes >= 0 && encodedBytes >= _lastBytes)
        {
            var seconds = (sampleUtc - _lastBytesUtc).TotalSeconds;
            // Repeats of one native sample (storage-only health updates) carry
            // its timestamp, and would otherwise read as zero bytes written.
            if (seconds < MinimumSampleSeconds) return;
            if (seconds <= RateLifetime.TotalSeconds)
            {
                var instant = (encodedBytes - _lastBytes) / seconds;
                _rate = _rate is { } previous ? previous + (instant - previous) * Smoothing : instant;
                _rateUtc = sampleUtc;
            }
        }
        _lastBytes = encodedBytes;
        _lastBytesUtc = sampleUtc;
    }

    public RecordingStatusSnapshot Snapshot(DateTime nowUtc)
    {
        if (_live) _lastLiveUtc = nowUtc;
        var elapsed = _startedUtc is { } started && nowUtc > started ? nowUtc - started : TimeSpan.Zero;
        var rate = _rate is { } value && nowUtc - _rateUtc <= RateLifetime ? value : (double?)null;
        var session = _sessionBytes is { } bytes && nowUtc - _sessionUtc <= RateLifetime ? bytes : (long?)null;
        return new RecordingStatusSnapshot(_live, elapsed, rate, session);
    }
}

internal static class RecordingStatusFormat
{
    public static string Elapsed(TimeSpan elapsed) => ClipDurationFormatter.Format(TimeSpan.FromSeconds(Math.Floor(elapsed.TotalSeconds)));

    // Decimal units, as encoder bitrates are quoted.
    public static string Rate(double bytesPerSecond)
    {
        var value = Math.Max(0, bytesPerSecond);
        if (value < 1_000_000) return $"{Math.Round(value / 1000).ToString("0", CultureInfo.InvariantCulture)} KB/s";
        var megabytes = value / 1_000_000;
        return megabytes < 10
            ? $"{megabytes.ToString("0.0", CultureInfo.InvariantCulture)} MB/s"
            : $"{Math.Round(megabytes).ToString("0", CultureInfo.InvariantCulture)} MB/s";
    }

    public static string Size(long bytes)
    {
        var value = Math.Max(0, bytes);
        if (value < 1_000_000_000) return $"{Math.Floor(value / 1_000_000d).ToString("0", CultureInfo.InvariantCulture)} MB";
        var gigabytes = value / 1_000_000_000d;
        return gigabytes < 10
            ? $"{(Math.Floor(gigabytes * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture)} GB"
            : $"{Math.Floor(gigabytes).ToString("0", CultureInfo.InvariantCulture)} GB";
    }

    public static string Text(RecordingStatusSnapshot snapshot)
    {
        var parts = new List<string>(3) { Elapsed(snapshot.Elapsed) };
        if (snapshot.BytesPerSecond is { } rate) parts.Add(Rate(rate));
        if (snapshot.SessionBytes is { } written) parts.Add(Size(written));
        return string.Join("  ·  ", parts);
    }

    // The same text with every digit as a zero: the pill is sized to this, so
    // it holds still while the digits tick over rather than resizing each second.
    public static string WidthTemplate(string text)
    {
        var characters = text.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
            if (char.IsAsciiDigit(characters[index])) characters[index] = '0';
        return new string(characters);
    }
}

internal static class RecordingStatusLayout
{
    internal const double InsetDips = 12;
    internal const int MinimumOpacityPercent = 20, MaximumOpacityPercent = 100;

    public static int OpacityPercent(double value)
        => double.IsFinite(value) ? (int)Math.Round(Math.Clamp(value, MinimumOpacityPercent, MaximumOpacityPercent)) : MaximumOpacityPercent;

    // Applied to the whole pill as the layered window's constant alpha, on top
    // of its own translucency; 100% is the pill as drawn.
    public static byte WindowAlpha(int opacityPercent) => (byte)Math.Round(OpacityPercent(opacityPercent) * 255 / 100.0);

    public static ClipOverlayPlacement Corner(string? value) => ClipOverlayPlacementParser.Parse(value) switch
    {
        ClipOverlayPlacement.TopLeft or ClipOverlayPlacement.CenterLeft => ClipOverlayPlacement.TopLeft,
        ClipOverlayPlacement.BottomLeft => ClipOverlayPlacement.BottomLeft,
        ClipOverlayPlacement.BottomRight => ClipOverlayPlacement.BottomRight,
        _ => ClipOverlayPlacement.TopRight
    };

    // Recording the desktop means recording a monitor, so the pill goes on
    // that monitor even when a detected game is open on another one.
    public static ClipOverlayTargetHints Hints(ClipOverlayTargetHints hints, bool capturingDesktop)
        => capturingDesktop && (!string.IsNullOrWhiteSpace(hints.CaptureMonitorDeviceName) || !string.IsNullOrWhiteSpace(hints.DesktopMonitorDeviceName))
            ? hints with { GameWindow = 0, CaptureWindow = 0 }
            : hints;

    public static PixelPoint Position(PixelRect workArea, double scaling, ClipOverlayPlacement corner, int width, int height)
    {
        var inset = (int)Math.Round(InsetDips * Math.Clamp(scaling, 0.75, 4));
        var left = corner is ClipOverlayPlacement.TopLeft or ClipOverlayPlacement.BottomLeft;
        var top = corner is ClipOverlayPlacement.TopLeft or ClipOverlayPlacement.TopRight;
        return new PixelPoint(
            left ? workArea.X + inset : workArea.Right - inset - width,
            top ? workArea.Y + inset : workArea.Bottom - inset - height);
    }
}
