using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ClypDat.App.Services;
using ClypDat.App.Views;

namespace ClypDat.App.Controls;

// A miniature screen with the real recording status pill on it, drawn by the
// overlay's own renderer, in the chosen corner and at the chosen opacity.
internal sealed class RecordingStatusPreview : Control
{
    public static readonly StyledProperty<string?> PositionProperty =
        AvaloniaProperty.Register<RecordingStatusPreview, string?>(nameof(Position));
    public static readonly StyledProperty<double> OpacityPercentProperty =
        AvaloniaProperty.Register<RecordingStatusPreview, double>(nameof(OpacityPercent), 100);

    internal const string SampleText = "12:04  ·  6.1 MB/s";
    // The pill at full size would cover most of a screen this small.
    private const double PillScale = 0.75, InsetDips = 8, CornerRadius = 6;
    private static readonly IBrush Sky = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#3B4E6E"), 0), new GradientStop(Color.Parse("#7A6A73"), 1) }
    };
    private static readonly IBrush FarHills = new SolidColorBrush(Color.Parse("#2E3A3C"));
    private static readonly IBrush NearHills = new SolidColorBrush(Color.Parse("#1B2421"));
    private static readonly IPen Edge = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1);

    private WriteableBitmap? _pill;
    private double _pillScaling;

    static RecordingStatusPreview() => AffectsRender<RecordingStatusPreview>(PositionProperty, OpacityPercentProperty);

    public string? Position { get => GetValue(PositionProperty); set => SetValue(PositionProperty, value); }
    public double OpacityPercent { get => GetValue(OpacityPercentProperty); set => SetValue(OpacityPercentProperty, value); }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 1 || bounds.Height < 1) return;
        var screen = new RoundedRect(bounds, CornerRadius);
        using (context.PushClip(screen))
        {
            context.DrawRectangle(Sky, null, bounds);
            context.DrawGeometry(FarHills, null, Hills(bounds, 0.58, 0.12, 2.3));
            context.DrawGeometry(NearHills, null, Hills(bounds, 0.74, 0.08, 3.7));
            DrawPill(context, bounds);
        }
        context.DrawRectangle(null, Edge, screen.Deflate(0.5, 0.5));
    }

    private void DrawPill(DrawingContext context, Rect bounds)
    {
        var scaling = (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1) * PillScale;
        if (_pill is null || Math.Abs(_pillScaling - scaling) > 0.001)
        {
            _pill?.Dispose();
            _pill = Rasterize(RecordingStatusOverlayRenderer.Render(SampleText, RecordingStatusFormat.WidthTemplate(SampleText), scaling), scaling);
            _pillScaling = scaling;
        }
        var deviceScaling = scaling / PillScale;
        var size = new Size(_pill.PixelSize.Width / deviceScaling, _pill.PixelSize.Height / deviceScaling);
        var corner = RecordingStatusLayout.Corner(Position);
        var left = corner is ClipOverlayPlacement.TopLeft or ClipOverlayPlacement.BottomLeft;
        var top = corner is ClipOverlayPlacement.TopLeft or ClipOverlayPlacement.TopRight;
        var x = left ? InsetDips : bounds.Width - InsetDips - size.Width;
        var y = top ? InsetDips : bounds.Height - InsetDips - size.Height;
        // Whole device pixels, so the measured text centring survives the blit.
        x = Math.Round(x * deviceScaling) / deviceScaling;
        y = Math.Round(y * deviceScaling) / deviceScaling;
        using (context.PushOpacity(RecordingStatusLayout.OpacityPercent(OpacityPercent) / 100.0))
            context.DrawImage(_pill, new Rect(_pill.Size), new Rect(new Point(x, y), size));
    }

    private static WriteableBitmap Rasterize(ClipOverlayFrame frame, double scaling)
    {
        var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96 * scaling, 96 * scaling), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = bitmap.Lock();
        var stride = frame.Width * 4;
        for (var row = 0; row < frame.Height; row++)
            Marshal.Copy(frame.Pixels, row * stride, buffer.Address + row * buffer.RowBytes, stride);
        return bitmap;
    }

    private static StreamGeometry Hills(Rect bounds, double baseline, double amplitude, double waves)
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        var y0 = bounds.Height * baseline;
        context.BeginFigure(new Point(0, bounds.Height), true);
        const int steps = 32;
        for (var step = 0; step <= steps; step++)
        {
            var t = step / (double)steps;
            context.LineTo(new Point(bounds.Width * t, y0 - Math.Sin(t * Math.PI * waves) * bounds.Height * amplitude * (0.6 + 0.4 * Math.Cos(t * 5))));
        }
        context.LineTo(new Point(bounds.Width, bounds.Height));
        context.EndFigure(true);
        return geometry;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pill?.Dispose();
        _pill = null;
    }
}
