using System.Drawing;
using Xunit;

namespace Kotodama.Tray.Tests;

public sealed class TrayStatusIconsTests
{
    [Theory]
    [InlineData(ServerState.Running)]
    [InlineData(ServerState.NotResponding)]
    [InlineData(ServerState.Error)]
    [InlineData(ServerState.Stopped)]
    public void KnownStates_DrawLampInStateColor(object stateValue)
    {
        var state = (ServerState)stateValue;
        using var baseIcon = CreateBaseIcon(new Size(16, 16));
        using var icons = new TrayStatusIcons(baseIcon);
        var icon = icons.For(state);
        Assert.NotSame(baseIcon, icon);
        Assert.Equal(baseIcon.Size, icon.Size);
        using var bitmap = icon.ToBitmap();
        var lamp = TrayStatusIcons.LampBounds(bitmap.Size);
        var center = bitmap.GetPixel((int)(lamp.X + lamp.Width / 2), (int)(lamp.Y + lamp.Height / 2));
        AssertClose(StatusLed.ColorFor(state), center);
        AssertClose(Color.FromArgb(30, 60, 200), bitmap.GetPixel(1, 1));
    }

    [Fact]
    public void UnknownState_UsesIconWithoutLamp()
    {
        using var baseIcon = CreateBaseIcon(new Size(16, 16));
        using var icons = new TrayStatusIcons(baseIcon);
        Assert.Same(baseIcon, icons.For(ServerState.Unknown));
    }

    [Fact]
    public void StatesUseDistinctColorsSharedWithMenuLamp()
    {
        var colors = new[] { ServerState.Running, ServerState.NotResponding, ServerState.Error, ServerState.Stopped }
            .Select(state => StatusLed.ColorFor(state).ToArgb()).ToArray();
        Assert.Equal(colors.Length, colors.Distinct().Count());
        Assert.Equal(StatusLed.ColorFor(ServerState.Stopped), StatusLed.ColorFor(ServerState.Unknown));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void Lamp_StaysInsideBottomRightCorner(int size)
    {
        var bounds = TrayStatusIcons.LampBounds(new Size(size, size));
        Assert.True(bounds.Right <= size && bounds.Bottom <= size);
        Assert.True(bounds.Left >= size / 2f - 0.01f && bounds.Top >= size / 2f - 0.01f);
        Assert.True(bounds.Width >= 7f);
    }

    [Fact]
    public void Dispose_KeepsBaseIconUsable()
    {
        using var baseIcon = CreateBaseIcon(new Size(16, 16));
        var icons = new TrayStatusIcons(baseIcon);
        icons.Dispose();
        Assert.Same(baseIcon, icons.For(ServerState.Running));
        using var stillUsable = baseIcon.ToBitmap();
        Assert.Equal(16, stillUsable.Width);
    }

    private static Icon CreateBaseIcon(Size size)
    {
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.FromArgb(30, 60, 200));
        var handle = bitmap.GetHicon();
        using var temporary = Icon.FromHandle(handle);
        return (Icon)temporary.Clone();
    }

    private static void AssertClose(Color expected, Color actual)
    {
        Assert.True(Math.Abs(expected.R - actual.R) <= 8 && Math.Abs(expected.G - actual.G) <= 8 && Math.Abs(expected.B - actual.B) <= 8,
            $"expected {expected}, actual {actual}");
    }
}
