using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kotodama.Tray;

/// <summary>Edits the single Kotodama configuration file while preserving unknown settings.</summary>
internal sealed class SettingsForm : Form
{
    private readonly string _path;
    private readonly TextBox _database = new();
    private readonly TextBox _logs = new();
    private readonly TextBox _url = new();
    private readonly TextBox _token = new() { UseSystemPasswordChar = true };
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = int.MaxValue };
    private readonly ComboBox _tempStore = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _autoUpdate = new() { AutoSize = true };

    internal SettingsForm(KotodamaSettings settings)
    {
        _path = settings.SourcePath;
        Text = TrayText.Get("SettingsTitle");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(600, 335);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 8, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(layout, 0, "DatabaseLabel", _database);
        AddRow(layout, 1, "LogDirectoryLabel", _logs);
        AddRow(layout, 2, "UrlLabel", _url);
        AddRow(layout, 3, "TokenLabel", _token);
        AddRow(layout, 4, "IntervalLabel", _interval);
        AddRow(layout, 5, "TempStoreLabel", _tempStore);
        AddRow(layout, 6, "AutoUpdateLabel", _autoUpdate);
        _database.Text = settings.DatabasePath;
        _logs.Text = settings.LogDirectory;
        _url.Text = settings.HttpUrl;
        _token.Text = settings.HttpToken ?? string.Empty;
        _interval.Value = settings.DreamIntervalSeconds;
        _tempStore.Items.AddRange(Enum.GetNames<DreamTempStore>());
        _tempStore.SelectedItem = settings.DreamTempStore.ToString();
        _autoUpdate.Checked = settings.AutoUpdate;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Text = TrayText.Get("Save"), AutoSize = true };
        var cancel = new Button { Text = TrayText.Get("Cancel"), DialogResult = DialogResult.Cancel, AutoSize = true };
        save.Click += SaveClicked;
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(save);
        layout.Controls.Add(buttons, 1, 7);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
    }

    private static void AddRow(TableLayoutPanel layout, int row, string label, Control control)
    {
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.Controls.Add(new Label { Text = TrayText.Get(label), AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        control.Dock = DockStyle.Fill;
        layout.Controls.Add(control, 1, row);
    }

    private void SaveClicked(object? sender, EventArgs e)
    {
        string? temporary = null;
        try
        {
            var document = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? throw new InvalidDataException("Expected a settings object.");
            SetProperty(document, "databasePath", _database.Text.Trim());
            SetProperty(document, "logDirectory", _logs.Text.Trim());
            SetProperty(document, "httpUrl", _url.Text.Trim());
            SetProperty(document, "httpToken", string.IsNullOrWhiteSpace(_token.Text) ? null : _token.Text);
            SetProperty(document, "dreamTempStore", _tempStore.SelectedItem?.ToString());
            SetProperty(document, "dreamIntervalSeconds", (int)_interval.Value);
            SetProperty(document, "autoUpdate", _autoUpdate.Checked);
            temporary = Path.Combine(Path.GetDirectoryName(_path)!, $".kotodama-settings-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporary, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            _ = KotodamaSettings.Load(temporary);
            File.Replace(temporary, _path, null);
            temporary = null;
            MessageBox.Show(this, TrayText.Get("SettingsSaved"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            MessageBox.Show(this, TrayText.Get("SettingsSaveFailed"), Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void SetProperty(JsonObject document, string name, JsonNode? value)
    {
        var key = document.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ?? name;
        document[key] = value;
    }
}
