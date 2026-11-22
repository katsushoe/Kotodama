using System.Reflection;

namespace Kotodama.Tray;

internal sealed class AboutForm : Form
{
    internal AboutForm(Icon applicationIcon)
    {
        var assembly = typeof(AboutForm).Assembly;
        var name = assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "Kotodama";
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
        var company = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company;

        Text = TrayText.Get("About");
        Icon = applicationIcon;
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;

        var details = new TableLayoutPanel
        {
            AutoSize = true,
            ColumnCount = 1,
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
        };
        details.Controls.Add(new Label { Text = name, AutoSize = true });
        details.Controls.Add(new Label { Text = TrayText.Get("AboutDescription"), AutoSize = true });
        details.Controls.Add(new Label { Text = string.Format(TrayText.Get("AboutVersion"), version?.Split('+', 2)[0]), AutoSize = true });
        details.Controls.Add(new Label { Text = string.Format(TrayText.Get("AboutDeveloper"), company), AutoSize = true });
        details.Controls.Add(new Label { Text = TrayText.Get("AboutLicense"), AutoSize = true });

        var close = new Button
        {
            Text = TrayText.Get("Close"),
            DialogResult = DialogResult.OK,
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(3, 12, 3, 3),
        };
        details.Controls.Add(close);
        Controls.Add(details);
        AcceptButton = close;
        CancelButton = close;
    }
}
