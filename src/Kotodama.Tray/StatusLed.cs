using System.Drawing.Drawing2D;

namespace Kotodama.Tray;

/// <summary>4色の16pxピル型ランプを共有し、終了時に破棄します。</summary>
internal sealed class StatusLed : IDisposable
{
    private readonly Bitmap _running = Draw(ColorFor(ServerState.Running));
    private readonly Bitmap _notResponding = Draw(ColorFor(ServerState.NotResponding));
    private readonly Bitmap _error = Draw(ColorFor(ServerState.Error));
    private readonly Bitmap _stopped = Draw(ColorFor(ServerState.Stopped));

    /// <summary>メニューのランプとトレイアイコンのランプで共有する状態色です。</summary>
    internal static Color ColorFor(ServerState state) => state switch
    {
        ServerState.Running => Color.FromArgb(40, 190, 70),
        ServerState.NotResponding => Color.FromArgb(240, 170, 30),
        ServerState.Error => Color.FromArgb(215, 50, 45),
        _ => Color.FromArgb(150, 150, 150),
    };

    internal Image For(ServerState state) => state switch
    {
        ServerState.Running => _running,
        ServerState.NotResponding => _notResponding,
        ServerState.Error => _error,
        _ => _stopped,
    };

    private static Bitmap Draw(Color color)
    {
        var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);
        var body = new RectangleF(0.5f, 4.5f, 15f, 7f);
        using (var path = Pill(body))
        {
            using var fill = new LinearGradientBrush(body, Lighten(color), Darken(color, 0.1f), LinearGradientMode.Vertical);
            graphics.FillPath(fill, path);
            using var rim = new Pen(Darken(color, 0.45f), 1f);
            graphics.DrawPath(rim, path);
        }
        using var highlight = Pill(new RectangleF(body.X + 3f, body.Y + 1.2f, body.Width - 6f, 2f));
        using var brush = new SolidBrush(Color.FromArgb(160, Color.White));
        graphics.FillPath(brush, highlight);
        return bitmap;
    }

    private static Color Lighten(Color color) => Color.FromArgb(
        color.R + (int)((255 - color.R) * 0.6f), color.G + (int)((255 - color.G) * 0.6f), color.B + (int)((255 - color.B) * 0.6f));

    private static Color Darken(Color color, float amount) => Color.FromArgb(
        (int)(color.R * (1 - amount)), (int)(color.G * (1 - amount)), (int)(color.B * (1 - amount)));

    private static GraphicsPath Pill(RectangleF bounds)
    {
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, bounds.Height, bounds.Height, 90, 180);
        path.AddArc(bounds.Right - bounds.Height, bounds.Y, bounds.Height, bounds.Height, 270, 180);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _running.Dispose();
        _notResponding.Dispose();
        _error.Dispose();
        _stopped.Dispose();
    }
}
