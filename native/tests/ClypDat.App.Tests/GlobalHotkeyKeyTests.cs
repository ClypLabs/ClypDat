using Avalonia.Input;
using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class GlobalHotkeyKeyTests
{
    [Theory]
    [InlineData(Key.NumPad0, 0x60u)]
    [InlineData(Key.NumPad9, 0x69u)]
    [InlineData(Key.Multiply, 0x6Au)]
    [InlineData(Key.Add, 0x6Bu)]
    [InlineData(Key.Separator, 0x6Cu)]
    [InlineData(Key.Subtract, 0x6Du)]
    [InlineData(Key.Decimal, 0x6Eu)]
    [InlineData(Key.Divide, 0x6Fu)]
    public void NumpadKeysMapToTheirVirtualKey(Key key, uint expected) =>
        Assert.Equal(expected, GlobalHotkeyService.ToVirtualKey(HotkeyCombo.NormalizeKey(key.ToString())));
}
