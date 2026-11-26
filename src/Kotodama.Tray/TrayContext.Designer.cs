#nullable enable
namespace Kotodama.Tray;

internal sealed partial class TrayContext
{
    private System.ComponentModel.IContainer? _components;
    private NotifyIcon _icon = null!;
    private Icon _applicationIcon = null!;
    private ContextMenuStrip _menu = null!;
    private ToolStripMenuItem _serverMenu = null!;
    private ToolStripMenuItem _status = null!;
    private ToolStripMenuItem _start = null!;
    private ToolStripMenuItem _stopServer = null!;
    private Bitmap _runningLed = null!;
    private Bitmap _stoppedLed = null!;
    private ToolStripMenuItem _restart = null!;
    private ToolStripMenuItem _logs = null!;
    private ToolStripMenuItem _config = null!;
    private ToolStripMenuItem _exit = null!;
    private System.Windows.Forms.Timer _startup = null!;

    private void InitializeComponent()
    {
        _components = new System.ComponentModel.Container();
        _menu = new ContextMenuStrip(_components);
        _serverMenu = new ToolStripMenuItem(TrayText.Get("Server"));
        _status = new ToolStripMenuItem();
        _start = new ToolStripMenuItem(TrayText.Get("StartServer"));
        _stopServer = new ToolStripMenuItem(TrayText.Get("StopServer"));
        _runningLed = CreateStatusLed(Color.LimeGreen);
        _stoppedLed = CreateStatusLed(Color.FromArgb(64, 64, 64));
        _restart = new ToolStripMenuItem();
        _logs = new ToolStripMenuItem();
        _config = new ToolStripMenuItem();
        _exit = new ToolStripMenuItem();
        _startup = new System.Windows.Forms.Timer(_components);
        _icon = new NotifyIcon(_components);
        _status.Text = string.Format(TrayText.Get("ServerStatus"), "OFF");
        _status.Image = _stoppedLed;
        _status.ToolTipText = TrayText.Get("Starting");
        _start.Enabled = false;
        _stopServer.Enabled = false;
        _start.Click += StartClicked;
        _stopServer.Click += StopClicked;
        _serverMenu.DropDownItems.AddRange([_status, _start, _stopServer]);
        _restart.Text = TrayText.Get("Restart");
        _restart.Enabled = false;
        _restart.Click += RestartClicked;
        _logs.Text = TrayText.Get("Logs");
        _logs.Click += LogsClicked;
        _config.Text = TrayText.Get("Config");
        _config.Click += ConfigClicked;
        var about = new ToolStripMenuItem(TrayText.Get("About"));
        about.Click += AboutClicked;
        _exit.Text = TrayText.Get("Exit");
        _exit.Click += ExitClicked;
        _menu.Items.AddRange([_serverMenu, _restart, _logs, _config, about, _exit]);
        _icon.ContextMenuStrip = _menu;
        using var iconStream = typeof(TrayContext).Assembly.GetManifestResourceStream("Kotodama.Tray.Icon")
            ?? throw new InvalidOperationException("The Kotodama icon resource is missing.");
        _applicationIcon = new Icon(iconStream, SystemInformation.SmallIconSize);
        _icon.Icon = _applicationIcon;
        _icon.Text = TrayText.Get("Starting");
        _icon.Visible = true;
        _startup.Interval = 100;
        _startup.Tick += StartupTick;
        _startup.Start();
    }

    private static Bitmap CreateStatusLed(Color color)
    {
        var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        graphics.FillEllipse(brush, 2, 2, 12, 12);
        return bitmap;
    }
}
