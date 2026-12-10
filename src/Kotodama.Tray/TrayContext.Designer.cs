#nullable enable
namespace Kotodama.Tray;

internal sealed partial class TrayContext
{
    private System.ComponentModel.IContainer? _components;
    private NotifyIcon _icon = null!;
    private Icon _applicationIcon = null!;
    private TrayStatusIcons _statusIcons = null!;
    private ContextMenuStrip _menu = null!;
    private ToolStripMenuItem _serverMenu = null!;
    private ToolStripLabel _status = null!;
    private ToolStripMenuItem _start = null!;
    private ToolStripMenuItem _stopServer = null!;
    private readonly StatusLed _led = new();
    private ToolStripMenuItem _check = null!;
    private ToolStripMenuItem _restart = null!;
    private ToolStripMenuItem _logs = null!;
    private ToolStripMenuItem _config = null!;
    private ToolStripMenuItem _exit = null!;
    private System.Windows.Forms.Timer _startup = null!;
    private System.Windows.Forms.Timer _statusPoll = null!;

    private void InitializeComponent()
    {
        _components = new System.ComponentModel.Container();
        _menu = new ContextMenuStrip(_components);
        _serverMenu = new ToolStripMenuItem(TrayText.Get("Server"));
        _status = new ToolStripLabel();
        _start = new ToolStripMenuItem(TrayText.Get("StartServer"));
        _stopServer = new ToolStripMenuItem(TrayText.Get("StopServer"));
        _check = new ToolStripMenuItem(TrayText.Get("CheckStatus"));
        _restart = new ToolStripMenuItem();
        _logs = new ToolStripMenuItem();
        _config = new ToolStripMenuItem();
        _exit = new ToolStripMenuItem();
        _startup = new System.Windows.Forms.Timer(_components);
        _statusPoll = new System.Windows.Forms.Timer(_components);
        _icon = new NotifyIcon(_components);
        _status.Text = TrayText.Get("ServerUnknown");
        _status.Image = _serverMenu.Image = _led.For(ServerState.Unknown);
        _check.Click += CheckClicked;
        _serverMenu.DropDownOpening += ServerMenuOpened;
        _start.Click += StartClicked;
        _stopServer.Click += StopClicked;
        var productName = new ToolStripLabel(TrayText.Get("ProductName"));
        _serverMenu.DropDownItems.AddRange([productName, _status, new ToolStripSeparator(), _check, _start, _stopServer]);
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
        _menu.Items.AddRange([_restart, _logs, _config, about, new ToolStripSeparator(),
            _serverMenu, new ToolStripSeparator(), _exit]);
        _icon.ContextMenuStrip = _menu;
        using var iconStream = typeof(TrayContext).Assembly.GetManifestResourceStream("Kotodama.Tray.Icon")
            ?? throw new InvalidOperationException("The Kotodama icon resource is missing.");
        _applicationIcon = new Icon(iconStream, SystemInformation.SmallIconSize);
        _statusIcons = new TrayStatusIcons(_applicationIcon);
        _icon.Icon = _statusIcons.For(ServerState.Unknown);
        _icon.Text = TrayText.Get("TrayUnknown");
        _icon.Visible = true;
        _startup.Interval = 100;
        _startup.Tick += StartupTick;
        _startup.Start();
        _statusPoll.Tick += StatusPollTick;
    }

}
