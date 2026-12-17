using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace ClypDat.App.Views;

// The recording status pill: a red dot and one line of small text on a dark,
// translucent capsule. Deliberately quieter than the clip notification card -
// no logo, no accent rail, no border, and the text itself is not fully opaque.
internal static class RecordingStatusOverlayRenderer
{
    private const double Height = 22, PadLeft = 9, PadRight = 10, DotSize = 7, DotGap = 7, TextSize = 11.5;
    private const byte FillAlpha = 120;
    private const double TextOpacity = 0.82;
    private static readonly Color RecordingRed = Color.Parse("#F04452");

    public static unsafe ClipOverlayFrame Render(string text, string widthTemplate, double scaling)
    {
        Dispatcher.UIThread.VerifyAccess();
        var application = Application.Current ?? throw new InvalidOperationException("Overlay rendering requires the application.");
        var font = application.Resources.TryGetResource("ClypDatFontFamily", application.ActualThemeVariant, out var value) && value is FontFamily family
            ? family : new FontFamily("fonts:Inter#Inter, $Default");
        var typeface = new Typeface(font, weight: FontWeight.SemiBold);
        var scale = Math.Clamp(scaling, 0.75, 4);
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var brush = new SolidColorBrush(Colors.White, TextOpacity);
        var label = new FormattedText(text, culture, FlowDirection.LeftToRight, typeface, TextSize, brush);
        var template = new FormattedText(widthTemplate, culture, FlowDirection.LeftToRight, typeface, TextSize, brush);

        // Centre the capitals and digits, not the line box: the font's ascent
        // sits well above its cap height, so line-box centring leaves text high.
        var capTop = CapTop(typeface, culture, brush, label.Baseline);
        var textWidth = Math.Max(label.Width, template.Width);
        var width = PadLeft + DotSize + DotGap + textWidth + PadRight;
        // A whole number of device pixels tall, so the pill's middle is where
        // the bitmap's middle is.
        var height = Math.Max(1, Math.Round(Height * scale)) / scale;
        var size = new PixelSize((int)Math.Ceiling(width * scale), (int)Math.Round(height * scale));
        var dpi = new Vector(96 * scale, 96 * scale);
        using var bitmap = new RenderTargetBitmap(size, dpi);
        using (var context = bitmap.CreateDrawingContext())
        {
            var centre = height / 2;
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(FillAlpha, 0, 0, 0)), null,
                new RoundedRect(new Rect(0, 0, width, height), height / 2));
            context.DrawEllipse(new SolidColorBrush(RecordingRed), null, new Point(PadLeft + DotSize / 2, centre), DotSize / 2, DotSize / 2);
            var capMiddle = (capTop + label.Baseline) / 2;
            // The rasteriser puts the baseline on a whole device pixel, so
            // choose that pixel here rather than letting it round either way.
            var baseline = Math.Round((centre - capMiddle + label.Baseline) * scale) / scale;
            context.DrawText(label, new Point(PadLeft + DotSize + DotGap, baseline - label.Baseline));
        }

        var pixels = new byte[checked(size.Width * size.Height * 4)];
        fixed (byte* pointer = pixels)
        {
            using var buffer = new LockedFramebuffer((nint)pointer, size, size.Width * 4, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul, null);
            bitmap.CopyPixels(buffer);
        }
        return new ClipOverlayFrame(size.Width, size.Height, pixels);
    }

    // Where the top of a digit sits below the top of the line box, measured
    // from the glyph outline itself.
    private static double CapTop(Typeface typeface, System.Globalization.CultureInfo culture, IBrush brush, double baseline)
    {
        var probe = new FormattedText("0", culture, FlowDirection.LeftToRight, typeface, TextSize, brush);
        var bounds = probe.BuildGeometry(new Point(0, 0))?.Bounds;
        return bounds is { Height: > 0 } ink ? ink.Top : baseline - TextSize * 0.7;
    }
}
