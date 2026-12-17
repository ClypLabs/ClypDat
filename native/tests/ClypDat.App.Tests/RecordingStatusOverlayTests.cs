using Avalonia;
using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class RecordingStatusOverlayTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Top Left", 112, 212)]
    [InlineData("Top Right", 1788, 212)]
    [InlineData("Bottom Left", 112, 1168)]
    [InlineData("Bottom Right", 1788, 1168)]
    public void SitsInsetFromTheChosenCornerOfTheWorkArea(string setting, int x, int y)
    {
        var workArea = new PixelRect(100, 200, 1820, 1000);
        var position = RecordingStatusLayout.Position(workArea, 1.0, RecordingStatusLayout.Corner(setting), 120, 20);
        Assert.Equal(new PixelPoint(x, y), position);
    }

    [Fact]
    public void DesktopRecordingTargetsTheRecordedMonitorOverADetectedGame()
    {
        var hints = new ClipOverlayTargetHints(GameWindow: 42, CaptureMonitorDeviceName: @"\\.\DISPLAY2");
        var monitors = new FakeMonitors();
        Assert.Equal(@"\\.\DISPLAY2", ClipOverlayTargeting.Resolve(RecordingStatusLayout.Hints(hints, capturingDesktop: true), monitors).DeviceName);
        Assert.Equal(@"\\.\DISPLAY1", ClipOverlayTargeting.Resolve(RecordingStatusLayout.Hints(hints, capturingDesktop: false), monitors).DeviceName);
    }

    [Fact]
    public void DesktopRecordingFallsBackToTheConfiguredMonitor()
    {
        var hints = new ClipOverlayTargetHints(GameWindow: 42, DesktopMonitorDeviceName: @"\\.\DISPLAY2");
        Assert.Equal(@"\\.\DISPLAY2", ClipOverlayTargeting.Resolve(RecordingStatusLayout.Hints(hints, capturingDesktop: true), new FakeMonitors()).DeviceName);
    }

    private sealed class FakeMonitors : IClipOverlayMonitors
    {
        private static ClipOverlayMonitor Monitor(string name, int x) => new(name, new PixelRect(x, 0, 1920, 1080), new PixelRect(x, 0, 1920, 1040), 1.0);
        public ClipOverlayMonitor? FromWindow(nint window) => window == 42 ? Monitor(@"\\.\DISPLAY1", 0) : null;
        public ClipOverlayMonitor? FromDeviceName(string deviceName) => deviceName == @"\\.\DISPLAY2" ? Monitor(deviceName, 1920) : null;
        public ClipOverlayMonitor Primary() => Monitor(@"\\.\DISPLAY1", 0);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(55.4, 55)]
    [InlineData(5, 20)]
    [InlineData(250, 100)]
    [InlineData(double.NaN, 100)]
    public void OpacityStaysInItsRange(double value, int expected)
        => Assert.Equal(expected, RecordingStatusLayout.OpacityPercent(value));

    [Theory]
    [InlineData(100, 255)]
    [InlineData(50, 128)]
    [InlineData(20, 51)]
    [InlineData(0, 51)]
    public void OpacityBecomesTheWindowsConstantAlpha(int percent, byte expected)
        => Assert.Equal(expected, RecordingStatusLayout.WindowAlpha(percent));

    [Fact]
    public void DefaultOpacityKeepsTheCurrentLook()
        => Assert.Equal(100, new ClypDat.Core.Settings.AppSettings().RecordingStatusOverlayOpacityPercent);

    [Fact]
    public void InsetScalesWithTheMonitor()
    {
        var position = RecordingStatusLayout.Position(new PixelRect(0, 0, 3840, 2160), 2.0, ClipOverlayPlacement.BottomRight, 200, 44);
        Assert.Equal(new PixelPoint(3840 - 24 - 200, 2160 - 24 - 44), position);
    }

    [Theory]
    [InlineData("Center Left", "TopLeft")]
    [InlineData("Center Right", "TopRight")]
    [InlineData("", "TopRight")]
    [InlineData("bottom left", "BottomLeft")]
    public void OnlyCornersAreUsed(string setting, string expected)
        => Assert.Equal(expected, RecordingStatusLayout.Corner(setting).ToString());

    [Theory]
    [InlineData(0, "0 KB/s")]
    [InlineData(850_000, "850 KB/s")]
    [InlineData(6_140_000, "6.1 MB/s")]
    [InlineData(12_600_000, "13 MB/s")]
    public void RatesReadInDecimalUnits(double bytesPerSecond, string expected)
        => Assert.Equal(expected, RecordingStatusFormat.Rate(bytesPerSecond));

    [Fact]
    public void TextShowsElapsedAndRateOnceKnown()
    {
        Assert.Equal("4:05", RecordingStatusFormat.Text(new RecordingStatusSnapshot(true, TimeSpan.FromSeconds(245.9), null)));
        Assert.Equal("1:00:00  ·  6.1 MB/s", RecordingStatusFormat.Text(new RecordingStatusSnapshot(true, TimeSpan.FromHours(1), 6_140_000)));
    }

    [Theory]
    [InlineData(0L, "0 MB")]
    [InlineData(850_400_000L, "850 MB")]
    [InlineData(4_390_000_000L, "4.3 GB")]
    [InlineData(12_900_000_000L, "12 GB")]
    public void SessionSizeNeverRoundsUp(long bytes, string expected)
        => Assert.Equal(expected, RecordingStatusFormat.Size(bytes));

    [Fact]
    public void FullSessionAddsItsWrittenSizeAfterTheRate()
    {
        Assert.Equal("12:04  ·  6.1 MB/s  ·  4.3 GB",
            RecordingStatusFormat.Text(new RecordingStatusSnapshot(true, new TimeSpan(0, 12, 4), 6_140_000, 4_300_000_000)));
        Assert.Equal("12:04  ·  4.3 GB",
            RecordingStatusFormat.Text(new RecordingStatusSnapshot(true, new TimeSpan(0, 12, 4), null, 4_300_000_000)));
        Assert.Equal("00:00  ·  0.0 MB/s  ·  0.0 GB", RecordingStatusFormat.WidthTemplate("12:04  ·  6.1 MB/s  ·  4.3 GB"));
    }

    [Fact]
    public void SessionSizeShowsOnlyWhileFullSessionReportsIt()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.SampleSession(4_300_000_000, Start);
        Assert.Equal(4_300_000_000, tracker.Snapshot(Start.AddSeconds(1)).SessionBytes);
        Assert.Null(tracker.Snapshot(Start + RecordingStatusTracker.RateLifetime + TimeSpan.FromSeconds(1)).SessionBytes);
        tracker.SampleSession(null, Start.AddSeconds(2));
        Assert.Null(tracker.Snapshot(Start.AddSeconds(2)).SessionBytes);
        tracker.SampleSession(4_300_000_000, Start.AddSeconds(3));
        tracker.Reset();
        Assert.Null(tracker.Snapshot(Start.AddSeconds(3)).SessionBytes);
    }

    [Fact]
    public void WidthTemplateZeroesEveryDigit()
        => Assert.Equal("00:00  ·  0.0 MB/s", RecordingStatusFormat.WidthTemplate("12:34  ·  6.1 MB/s"));

    [Fact]
    public void ElapsedCountsFromWhenRecordingWentLive()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        Assert.Equal(TimeSpan.FromSeconds(90), tracker.Snapshot(Start.AddSeconds(90)).Elapsed);
    }

    [Fact]
    public void ABriefDropKeepsTheTimerButALongOneRestartsIt()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.SetLive(false, Start.AddSeconds(60));
        tracker.SetLive(true, Start.AddSeconds(65));
        Assert.Equal(TimeSpan.FromSeconds(70), tracker.Snapshot(Start.AddSeconds(70)).Elapsed);

        tracker.SetLive(false, Start.AddSeconds(80));
        tracker.SetLive(true, Start.AddSeconds(80) + RecordingStatusTracker.ResumeGrace + TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(4), tracker.Snapshot(Start.AddSeconds(80) + RecordingStatusTracker.ResumeGrace + TimeSpan.FromSeconds(5)).Elapsed);
    }

    [Fact]
    public void ResetRestartsTheTimer()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.Reset();
        tracker.SetLive(true, Start.AddSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(1), tracker.Snapshot(Start.AddSeconds(31)).Elapsed);
    }

    [Fact]
    public void RateIsTheSmoothedDifferenceBetweenSamples()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.Sample(1_000_000, Start);
        Assert.Null(tracker.Snapshot(Start).BytesPerSecond);
        tracker.Sample(7_000_000, Start.AddSeconds(1));
        Assert.Equal(6_000_000, tracker.Snapshot(Start.AddSeconds(1)).BytesPerSecond);
        tracker.Sample(11_000_000, Start.AddSeconds(2));
        Assert.Equal(5_000_000, tracker.Snapshot(Start.AddSeconds(2)).BytesPerSecond);
    }

    [Fact]
    public void ARepeatedSampleDoesNotReadAsZero()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.Sample(0, Start);
        tracker.Sample(6_000_000, Start.AddSeconds(1));
        tracker.Sample(6_000_000, Start.AddSeconds(1));
        Assert.Equal(6_000_000, tracker.Snapshot(Start.AddSeconds(1)).BytesPerSecond);
    }

    [Fact]
    public void ACounterResetOnlySetsANewBaseline()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.Sample(50_000_000, Start);
        tracker.Sample(56_000_000, Start.AddSeconds(1));
        tracker.Sample(1_000, Start.AddSeconds(2));
        Assert.Equal(6_000_000, tracker.Snapshot(Start.AddSeconds(2)).BytesPerSecond);
        tracker.Sample(4_001_000, Start.AddSeconds(3));
        Assert.Equal(5_000_000, tracker.Snapshot(Start.AddSeconds(3)).BytesPerSecond);
    }

    [Fact]
    public void AStaleRateIsNotShown()
    {
        var tracker = new RecordingStatusTracker();
        tracker.SetLive(true, Start);
        tracker.Sample(0, Start);
        tracker.Sample(6_000_000, Start.AddSeconds(1));
        Assert.Null(tracker.Snapshot(Start.AddSeconds(1) + RecordingStatusTracker.RateLifetime + TimeSpan.FromSeconds(1)).BytesPerSecond);
    }
}

public sealed class RecordingStatusOverlayRenderTests
{
    // Digits run from cap top to baseline, so the middle of their ink is the
    // middle of the capitals. It has to match the pill's middle, and the dot's.
    [Theory]
    [Trait("Category", "IsolatedSTA")]
    [InlineData(0.75)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DigitsAndDotSitOnThePillsCentreLine(double scale)
    {
        AvaloniaTestThread.Run(() =>
        {
            var frame = ClypDat.App.Views.RecordingStatusOverlayRenderer.Render("00:00", "00:00", scale);
            var textStart = (int)Math.Ceiling(23 * scale) + 1;
            var dotEnd = (int)Math.Floor(16 * scale);
            var centre = frame.Height / 2.0;
            var text = InkMiddle(frame, textStart, frame.Width, (b, g, r) => g);
            var dot = InkMiddle(frame, 0, dotEnd, (b, g, r) => r - g);
            Assert.True(Math.Abs(text - centre) <= 0.5, $"text middle {text:F2} vs pill middle {centre:F2} at {scale}x");
            Assert.True(Math.Abs(dot - centre) <= 0.5, $"dot middle {dot:F2} vs pill middle {centre:F2} at {scale}x");
        }, TimeSpan.FromSeconds(30), "Rendering the recording status pill timed out.");
    }

    // The opacity percentage is a TextBlock centred on the slider by its line
    // box, which only centres the digits if the font's line box is balanced
    // around them. Measured from the glyph outline, not assumed.
    [Fact]
    [Trait("Category", "IsolatedSTA")]
    public void PercentLabelDigitsSitOnItsLineBoxCentre()
    {
        AvaloniaTestThread.Run(() =>
        {
            var font = new Avalonia.Media.FontFamily("fonts:Inter#Inter, $Default");
            var typeface = new Avalonia.Media.Typeface(font, weight: Avalonia.Media.FontWeight.SemiBold);
            var text = new Avalonia.Media.FormattedText("100%", System.Globalization.CultureInfo.InvariantCulture,
                Avalonia.Media.FlowDirection.LeftToRight, typeface, 11.5, Avalonia.Media.Brushes.White);
            var digit = new Avalonia.Media.FormattedText("0", System.Globalization.CultureInfo.InvariantCulture,
                Avalonia.Media.FlowDirection.LeftToRight, typeface, 11.5, Avalonia.Media.Brushes.White);
            var ink = digit.BuildGeometry(new Avalonia.Point(0, 0))!.Bounds;
            var capMiddle = (ink.Top + ink.Bottom) / 2;
            // 2x is the finest scale it is drawn at; half a device pixel there.
            Assert.True(Math.Abs(capMiddle - text.Height / 2) <= 0.25, $"digit middle {capMiddle:F2} vs line box middle {text.Height / 2:F2}");
        }, TimeSpan.FromSeconds(30), "Measuring the percentage label timed out.");
    }

    [Theory]
    [Trait("Category", "IsolatedSTA")]
    [InlineData("Top Left", true, true)]
    [InlineData("Top Right", false, true)]
    [InlineData("Bottom Left", true, false)]
    [InlineData("Bottom Right", false, false)]
    public void PreviewDrawsThePillInTheChosenCorner(string position, bool left, bool top)
    {
        AvaloniaTestThread.Run(() =>
        {
            var preview = new ClypDat.App.Controls.RecordingStatusPreview { Position = position, Width = 288, Height = 162 };
            var window = new Avalonia.Controls.Window { Content = preview, SizeToContent = Avalonia.Controls.SizeToContent.WidthAndHeight };
            window.Show();
            try
            {
                window.UpdateLayout();
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(288, 162));
                bitmap.Render(preview);
                var pixels = new byte[288 * 162 * 4];
                unsafe
                {
                    fixed (byte* pointer = pixels)
                    {
                        using var buffer = new Avalonia.Platform.LockedFramebuffer((nint)pointer, new Avalonia.PixelSize(288, 162), 288 * 4, new Avalonia.Vector(96, 96),
                            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul, null);
                        bitmap.CopyPixels(buffer);
                    }
                }
                double sumX = 0, sumY = 0; var count = 0;
                for (var y = 0; y < 162; y++)
                for (var x = 0; x < 288; x++)
                {
                    var index = (y * 288 + x) * 4;
                    if (pixels[index + 2] > 180 && pixels[index + 1] < 110 && pixels[index] < 120) { sumX += x; sumY += y; count++; }
                }
                Assert.True(count > 4, "no red recording dot drawn");
                Assert.Equal(left, sumX / count < 144);
                Assert.Equal(top, sumY / count < 81);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(30), "Rendering the recording status preview timed out.");
    }

    // Rows whose strongest ink reaches half the overall strongest: a half-
    // coverage edge, so antialiasing on either side counts the same.
    private static double InkMiddle(ClypDat.App.Views.ClipOverlayFrame frame, int fromX, int toX, Func<int, int, int, int> ink)
    {
        var rows = new int[frame.Height];
        for (var y = 0; y < frame.Height; y++)
        for (var x = Math.Max(0, fromX); x < Math.Min(frame.Width, toX); x++)
        {
            var index = (y * frame.Width + x) * 4;
            rows[y] = Math.Max(rows[y], ink(frame.Pixels[index], frame.Pixels[index + 1], frame.Pixels[index + 2]));
        }
        var threshold = rows.Max() / 2.0;
        var top = Array.FindIndex(rows, value => value >= threshold);
        var bottom = Array.FindLastIndex(rows, value => value >= threshold);
        Assert.True(top >= 0, "no ink found");
        return (top + bottom + 1) / 2.0;
    }
}
