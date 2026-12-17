using ClypDat.App.Services;
using SkiaSharp;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class TrayIconBadgeTests
{
    [Theory]
    [InlineData("clypdat-icon.ico")]
    [InlineData("clypdat-classic.ico")]
    public void RecordingDotKeepsEverySizeAndPaintsTheCorner(string name)
    {
        var source = File.ReadAllBytes(Path.Combine(RepositoryRoot(), "assets", name));
        var badged = TrayIconBadge.AddRecordingDot(source);

        var sourceSizes = Sizes(source);
        Assert.Equal(sourceSizes, Sizes(badged));
        foreach (var (size, png) in Frames(badged))
        {
            using var bitmap = SKBitmap.Decode(png);
            Assert.Equal(size, bitmap.Width);
            var dot = bitmap.GetPixel(size - 1 - (int)(size * 0.22f), size - 1 - (int)(size * 0.22f));
            Assert.Equal(TrayIconBadge.RecordingRed.WithAlpha(255), dot.WithAlpha(255));
            Assert.True(dot.Alpha > 200);
        }
    }

    private static int[] Sizes(byte[] ico) => Frames(ico).Select(frame => frame.Size).ToArray();

    private static IEnumerable<(int Size, byte[] Png)> Frames(byte[] ico)
    {
        var count = BitConverter.ToUInt16(ico, 4);
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            var length = BitConverter.ToInt32(ico, entry + 8);
            var offset = BitConverter.ToInt32(ico, entry + 12);
            yield return (ico[entry] == 0 ? 256 : ico[entry], ico[offset..(offset + length)]);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "assets"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("assets");
    }
}
