using System.Buffers.Binary;
using SkiaSharp;

namespace ClypDat.App.Services;

internal static class TrayIconBadge
{
    internal static readonly SKColor RecordingRed = SKColor.Parse("#F04452");

    internal static byte[] AddRecordingDot(byte[] ico)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        var frames = new List<(byte Width, byte Height, byte[] Png)>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = ico.AsSpan(6 + i * 16, 16);
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            frames.Add((entry[0], entry[1], DrawDot(ico.AsSpan(offset, length))));
        }

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)frames.Count);
        var dataOffset = 6 + frames.Count * 16;
        foreach (var frame in frames)
        {
            writer.Write(frame.Width);
            writer.Write(frame.Height);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(frame.Png.Length);
            writer.Write(dataOffset);
            dataOffset += frame.Png.Length;
        }
        foreach (var frame in frames) writer.Write(frame.Png);
        writer.Flush();
        return output.ToArray();
    }

    private static byte[] DrawDot(ReadOnlySpan<byte> png)
    {
        using var bitmap = SKBitmap.Decode(png) ?? throw new InvalidDataException("Icon frame is not a PNG.");
        using (var canvas = new SKCanvas(bitmap))
        {
            var size = Math.Min(bitmap.Width, bitmap.Height);
            var radius = size * 0.22f;
            var gap = Math.Max(1f, size / 16f);
            var centre = new SKPoint(bitmap.Width - radius, bitmap.Height - radius);
            // Cut a transparent ring so the dot stays readable on any taskbar colour.
            using var cut = new SKPaint { BlendMode = SKBlendMode.Clear, IsAntialias = true };
            canvas.DrawCircle(centre, radius + gap, cut);
            using var dot = new SKPaint { Color = RecordingRed, IsAntialias = true };
            canvas.DrawCircle(centre, radius, dot);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
