using Savepoint.Agent.Services;
using Savepoint.Core.Api;
using Savepoint.Core.Paths;
using Savepoint.Core.Sync;

namespace Savepoint.Agent.UI;

/// <summary>Add/Edit an emulator collection: a folder whose subfolders are each a game.</summary>
public sealed class CollectionEditForm : Form
{
    private readonly AgentService _agent;
    private readonly Collection? _collection;
    private readonly TextBox _name = new() { Width = 300, PlaceholderText = "GBA" };
    private readonly TextBox _folder = new() { Width = 420, PlaceholderText = "%GBAROM%" };
    private readonly Label _preview = new() { AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText };
    private readonly TextBox _includes = new() { Multiline = true, Width = 270, Height = 70, ScrollBars = ScrollBars.Vertical, PlaceholderText = "(blank = every file)" };
    private readonly TextBox _excludes = new() { Multiline = true, Width = 270, Height = 70, ScrollBars = ScrollBars.Vertical, PlaceholderText = "**/*.tmp" };
    private readonly TextBox _exes = new() { Multiline = true, Width = 270, Height = 50, ScrollBars = ScrollBars.Vertical, PlaceholderText = "mGBA.exe" };
    private readonly RadioButton _auto = new() { Text = "Auto: restore and resolve conflicts automatically (newer wins)", AutoSize = true };
    private readonly RadioButton _manual = new() { Text = "Manual: ask me first", AutoSize = true };
    private readonly CheckBox _syncHere = new() { Text = "Sync this collection on this PC", AutoSize = true, Checked = true };
    private readonly Button _save = new() { Text = "Save", AutoSize = true };

    public CollectionEditForm(AgentService agent, Collection? collection)
    {
        _agent = agent;
        _collection = collection;
        Text = collection is null ? "Add emulator collection" : $"Edit {collection.Name}";
        Icon = TrayIcons.App;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = SystemFonts.MessageBoxFont ?? Font;

        if (collection is not null)
        {
            _name.Text = collection.Name;
            _folder.Text = collection.RootTemplate;
            _includes.Text = string.Join(Environment.NewLine, collection.Includes);
            _excludes.Text = string.Join(Environment.NewLine, collection.Excludes);
            _exes.Text = string.Join(Environment.NewLine, collection.ExeNames);
            (collection.SyncMode == SyncModes.Auto ? _auto : _manual).Checked = true;
            _syncHere.Checked = collection.SyncEnabled;
        }
        else
        {
            _auto.Checked = true;
        }

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(Hint("A folder where every subfolder is one game, e.g. GBA\\ROMS\\<game>\\ holding the ROM and its saves. " +
                                 "Each game gets its own versions and rollback; new folders are picked up automatically and copied to your other PCs."));
        layout.Controls.Add(Caption("Name"));
        layout.Controls.Add(_name);
        layout.Controls.Add(Caption("Folder"));
        var browse = new Button { Text = "Browse…", AutoSize = true };
        var folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        folderRow.Controls.AddRange(new Control[] { _folder, browse });
        layout.Controls.Add(folderRow);
        layout.Controls.Add(Hint("Use a path variable such as %GBAROM% and set it on each PC in Settings, so the folder can live anywhere."));
        layout.Controls.Add(_preview);

        var lists = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        lists.Controls.Add(Caption("Include (globs, one per line)"), 0, 0);
        lists.Controls.Add(Caption("Exclude (globs, one per line)"), 1, 0);
        lists.Controls.Add(_includes, 0, 1);
        lists.Controls.Add(_excludes, 1, 1);
        layout.Controls.Add(lists);

        layout.Controls.Add(Caption("Emulator exe names (one per line)"));
        var pick = new Button { Text = "Pick running…", AutoSize = true };
        var exeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        exeRow.Controls.AddRange(new Control[] { _exes, pick });
        layout.Controls.Add(exeRow);

        layout.Controls.Add(Caption("Sync mode"));
        var modes = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0) };
        modes.Controls.AddRange(new Control[] { _auto, _manual });
        layout.Controls.Add(modes);
        layout.Controls.Add(Caption("This PC"));
        layout.Controls.Add(_syncHere);

        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(_save);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _save;
        CancelButton = cancel;

        _folder.TextChanged += (_, _) => UpdatePreview();
        browse.Click += (_, _) => BrowseFolder();
        pick.Click += (_, _) =>
        {
            using var picker = new ProcessPickerForm();
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var lines = Lines(_exes);
            foreach (var n in picker.SelectedExeNames)
                if (!lines.Contains(n, StringComparer.OrdinalIgnoreCase)) lines.Add(n);
            _exes.Lines = lines.ToArray();
        };
        _save.Click += async (_, _) => await SaveAsync();
        Shown += (_, _) => UpdatePreview();
    }

    private static Label Caption(string text) =>
        new() { Text = text, AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont ?? DefaultFont, FontStyle.Bold), Margin = new Padding(0, 10, 0, 2) };

    private static Label Hint(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 4) };

    private void UpdatePreview()
    {
        var template = _folder.Text.Trim();
        if (template.Length == 0) { _preview.Text = ""; return; }
        string path;
        try { path = PathTemplate.Resolve(template, _agent.Paths); }
        catch (PathTemplateException ex)
        {
            _preview.Text = "⚠ " + ex.Message + (ex.MissingVariable is not null ? " Set it in Settings → Path variables." : "");
            return;
        }
        var folders = CollectionFolders.List(path);
        _preview.Text = Directory.Exists(path)
            ? $"On this PC: {path} ({folders.Count} game folder{(folders.Count == 1 ? "" : "s")})"
            : $"On this PC: {path} (doesn't exist yet)";
    }

    private void BrowseFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose the folder that holds one subfolder per game",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        try
        {
            var current = PathTemplate.Resolve(_folder.Text.Trim(), _agent.Paths);
            if (Directory.Exists(current)) dlg.InitialDirectory = current;
        }
        catch (PathTemplateException) { }
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _folder.Text = PathTemplate.ToTemplate(dlg.SelectedPath, _agent.Paths);
        if (!_folder.Text.Contains('%'))
        {
            MessageBox.Show(this,
                "This is a fixed path, so it must be the same on every PC. To let each PC keep its ROMs somewhere " +
                "else, add a path variable in Settings (e.g. GBAROM) pointing at this folder, then choose it again.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(_name.Text) || string.IsNullOrWhiteSpace(_folder.Text))
        {
            MessageBox.Show(this, "Give the collection a name and a folder.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var input = new CollectionInput
        {
            Name = _name.Text.Trim(),
            RootTemplate = _folder.Text.Trim(),
            Includes = Lines(_includes),
            Excludes = Lines(_excludes),
            ExeNames = Lines(_exes),
            SyncMode = _auto.Checked ? SyncModes.Auto : SyncModes.Manual,
        };
        _save.Enabled = false;
        UseWaitCursor = true;
        try
        {
            await _agent.SaveCollectionAsync(_collection?.Id, input, _syncHere.Checked);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (ex is ApiException or ServerUnreachableException or InvalidOperationException)
        {
            MessageBox.Show(this, $"Couldn't save the collection:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _save.Enabled = true;
            UseWaitCursor = false;
        }
    }

    private static List<string> Lines(TextBox box) =>
        box.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();
}
