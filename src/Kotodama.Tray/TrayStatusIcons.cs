using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Kotodama.Tray;

/// <summary>
/// 通知領域アイコンの右下にMCPサーバー状態のランプを重ねたアイコンを、状態ごとに1つずつ保持します。
/// 状態が未確認の間はランプなしの元アイコンを使います。
/// </summary>
internal sealed class TrayStatusIcons : IDisposable
{
    private readonly Icon _base;
    private readonly Dictionary<ServerState, Icon> _icons = [];

    internal TrayStatusIcons(Icon baseIcon)
    {
        _base = baseIcon;
        foreach (var state in new[] { ServerState.Running, ServerState.NotResponding, ServerState.Error, ServerState.Stopped })
            _icons[state] = WithLamp(baseIcon, StatusLed.ColorFor(state));
    }

    /// <summary>状態に対応する共有アイコンを返します。インスタンスはこのオブジェクトの破棄まで有効です。</summary>
    internal Icon For(ServerState state) => _icons.TryGetValue(state, out var icon) ? icon : _base;

    /// <summary>元アイコンを描き、右下に白い縁取り付きの円形ランプを重ねた画像を作ります。</summary>
    internal static Bitmap DrawWithLamp(Icon baseIcon, Color color)
    {
        var size = baseIcon.Size;
        var bitmap = new Bitmap(size.Width, size.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Transparent);
        graphics.DrawIcon(baseIcon, new Rectangle(Point.Empty, size));
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var diameter = Math.Max(7f, size.Width * 0.5f);
        var area = LampBounds(size);
        using (var ring = new SolidBrush(Color.White)) graphics.FillEllipse(ring, area);
        var border = Math.Max(1f, diameter / 7f);
        area.Inflate(-border, -border);
        using (var fill = new SolidBrush(color)) graphics.FillEllipse(fill, area);
        return bitmap;
    }

    /// <summary>ランプを描く領域（アイコン右下）です。</summary>
    internal static RectangleF LampBounds(Size size)
    {
        var diameter = Math.Max(7f, size.Width * 0.5f);
        return new RectangleF(size.Width - diameter, size.Height - diameter, diameter, diameter);
    }

    private static Icon WithLamp(Icon baseIcon, Color color)
    {
        using var bitmap = DrawWithLamp(baseIcon, color);
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values) icon.Dispose();
        _icons.Clear();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
