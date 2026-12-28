using System.Diagnostics;
using Library.SystemModels;
using MirDB;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

internal sealed class MainForm : Form, IEditorWindow
{
    private const string AppName = "Zircon Data Editor";

    private readonly EditorSettings _settings;
    private readonly TreeView _menu = new() { Dock = DockStyle.Fill, HideSelection = false, ShowLines = false, FullRowSelect = true, BorderStyle = BorderStyle.None, ItemHeight = 22 };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly ToolStripButton _save = new("Save") { ToolTipText = "Save the working copy (Ctrl+S)", Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };
    private readonly ToolStripButton _undo = new("Undo") { ToolTipText = "Undo the last edit (Ctrl+Z)" };
    private readonly ToolStripButton _publish = new("Publish...") { ToolTipText = "Check this database and put it on the server" };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _version = new();

    private EditorSession _editor;
    private Session _shown;
    private MapForm _map;

    public MainForm(EditorSettings settings)
    {
        _settings = settings;

        Text = AppName;
        Icon = SystemIcons.Application;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(1400, 860);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = settings.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        KeyPreview = true;

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4) };
        ToolStripDropDownButton file = new("File");
        file.DropDownItems.Add("Open a System.db as a working copy...", null, (_, _) => OpenOther());
        file.DropDownItems.Add("Go back to an earlier version...", null, (_, _) => GoBack());
        file.DropDownItems.Add("Throw away unsaved changes", null, (_, _) => ThrowAway());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Client folder...", null, (_, _) => ChooseClient());
        file.DropDownItems.Add("Show the working folder", null, (_, _) => Process.Start(new ProcessStartInfo(settings.WorkFolder) { UseShellExecute = true }));

        tools.Items.Add(file);
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Get latest from server...", null, (_, _) => Pull());
        tools.Items.Add(_save);
        tools.Items.Add(_undo);
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Check database", null, (_, _) => Check());
        tools.Items.Add("What changed?", null, (_, _) => ShowChanges());
        tools.Items.Add(_publish);
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Close tab", null, (_, _) => CloseTab()).ToolTipText = "Ctrl+W";

        StatusStrip status = new();
        status.Items.AddRange([_status, _version]);

        SplitContainer split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, Size = new Size(1400, 800), SplitterDistance = 190 };
        split.Panel1.Controls.Add(_menu);
        split.Panel2.Controls.Add(_tabs);

        Controls.Add(split);
        Controls.Add(tools);
        Controls.Add(status);

        _save.Click += (_, _) => Save();
        _undo.Click += (_, _) => Undo();
        _publish.Click += (_, _) => Publish();
        _menu.AfterSelect += (_, e) => { if (e.Action == TreeViewAction.ByMouse && e.Node.Tag is Type type) OpenTable(type); };
        _menu.NodeMouseClick += (_, e) => { if (e.Node.Tag is Type type) OpenTable(type); };
        _menu.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter && _menu.SelectedNode?.Tag is Type type) OpenTable(type); };
        _tabs.SelectedIndexChanged += (_, _) => Current?.RefreshRows();
        _tabs.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Middle) return;
            for (int i = 0; i < _tabs.TabCount; i++)
                if (_tabs.GetTabRect(i).Contains(e.Location)) { _tabs.SelectedIndex = i; CloseTab(); return; }
        };
    }

    private TableView Current => _tabs.SelectedTab?.Controls[0] as TableView;

    #region Opening

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        if (File.Exists(Path.Combine(_settings.WorkFolder, "Database", "System.db")))
            Use(EditorSession.Open(_settings.WorkFolder));
        else
        {
            _status.Text = "There is no working copy yet. Choose 'Get latest from server', or open a System.db from the File menu.";
            UpdateWindow();
        }
    }

    private void Use(EditorSession editor)
    {
        CloseMap(true);
        if (_editor != null) _editor.Changed -= UpdateWindow;

        _editor = editor;
        _shown = editor.Session;
        _editor.Changed += UpdateWindow;

        //Views belong to one working copy.
        List<Type> open = _tabs.TabPages.Cast<TabPage>().Select(x => ((TableView)x.Controls[0]).Model.Type).ToList();
        while (_tabs.TabCount > 0) _tabs.TabPages[0].Dispose();

        FillMenu();
        foreach (Type type in open) OpenTable(type);
        UpdateWindow();

        if (_editor.OpenChanges.Count > 0) ChangesForm.Show(this, "Opening this database upgraded it", _editor.OpenChanges);
    }

    private void FillMenu()
    {
        _menu.BeginUpdate();
        _menu.Nodes.Clear();

        foreach (TableGroup group in Profile.Groups)
        {
            TreeNode node = _menu.Nodes.Add(group.Name);
            node.NodeFont = new Font(_menu.Font, FontStyle.Bold);
            foreach (Type type in group.Types) node.Nodes.Add(new TreeNode(TypeModel.Of(type).Caption) { Tag = type });
        }

        //Tables a new version of the game brought along.
        Type[] unknown = _editor.Session.GetRecordTypes(true).Where(x => !Profile.IsKnown(x)).ToArray();

        if (unknown.Length > 0)
        {
            TreeNode node = _menu.Nodes.Add("New, read-only");
            node.NodeFont = new Font(_menu.Font, FontStyle.Bold);
            foreach (Type type in unknown) node.Nodes.Add(new TreeNode(TypeModel.Of(type).Caption) { Tag = type });
        }

        _menu.ExpandAll();
        _menu.EndUpdate();
        if (_menu.Nodes.Count > 0) _menu.Nodes[0].EnsureVisible();
    }

    private TableView OpenTable(Type type)
    {
        if (_editor == null) return null;

        foreach (TabPage page in _tabs.TabPages)
            if (page.Controls[0] is TableView open && open.Model.Type == type)
            {
                _tabs.SelectedTab = page;
                return open;
            }

        TableView view = new(_editor, this, TypeModel.Of(type));
        TabPage added = new(view.Model.Caption) { UseVisualStyleBackColor = true };
        added.Controls.Add(view);
        _tabs.TabPages.Add(added);
        _tabs.SelectedTab = added;
        view.RefreshRows();
        return view;
    }

    public void Open(DBObject record) => OpenTable(record.GetType())?.Select(record);

    public void EditRegion(MapRegion region)
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientFolder) && !ChooseClient()) return;

        if (_map == null || _map.IsDisposed)
        {
            _map = new MapForm(_editor);
            _map.Show();
        }

        if (_map.Open(region)) _map.Activate();
        Current?.Refresh();
    }

    public void Report(string message) => _status.Text = message;

    /// <summary>Returns false if somebody wants to keep drawing.</summary>
    private bool CloseMap(bool force = false)
    {
        if (_map == null || _map.IsDisposed) return true;

        _map.Close();
        if (!_map.IsDisposed && force) _map.Dispose();
        return _map.IsDisposed;
    }

    private void CloseTab()
    {
        if (_tabs.SelectedTab is { } page) page.Dispose();
    }

#if DEBUG
    /// <summary>Shows every table, every list under it and a few rows of each, which finds anything that can't be drawn.</summary>
    public void OpenEverything(string file)
    {
        List<string> lines = [];

        try
        {
            foreach (Type type in _editor.Session.GetRecordTypes(true))
            {
                TableView view = OpenTable(type);
                int lists = view.ShowEverything();
                lines.Add($"{type.Name}: {lists} lists");
                CloseTab();
            }

            lines.Add($"unsaved changes: {_editor.UnsavedCount}");
        }
        catch (Exception ex)
        {
            lines.Add(ex.ToString());
        }

        File.WriteAllLines(file, lines);
        Environment.Exit(0);
    }

    /// <summary>Lets a script check the map drawing: DataEditor [folder] --picture [region number] [file]</summary>
    public void TakePicture(int region, string file)
    {
        EditRegion((MapRegion)_editor.Session.FindRecord(typeof(MapRegion), region));
        _map.SavePicture(file);
        Environment.Exit(0);
    }
#endif

    private bool ChooseClient()
    {
        using FolderBrowserDialog dialog = new() { Description = "Choose the game client folder. It holds Map and Data.", UseDescriptionForTitle = true, InitialDirectory = _settings.ClientFolder };
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;

        if (!Directory.Exists(Path.Combine(dialog.SelectedPath, "Map")))
        {
            MessageBox.Show(this, "There is no Map folder in there.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        _settings.ClientFolder = dialog.SelectedPath;
        _settings.Save();
        _settings.Apply();
        return true;
    }

    #endregion

    #region Working copy

    private void UpdateWindow()
    {
        if (InvokeRequired)
        {
            BeginInvoke(UpdateWindow);
            return;
        }

        bool changes = _editor?.UnsavedCount > 0;
        _save.Enabled = changes;
        _undo.Enabled = _editor?.CanUndo == true;
        _publish.Enabled = _editor != null;
        _publish.Text = "Publish...";

        if (_editor == null) return;

        Text = $"{(changes ? "* " : "")}{AppName} - {_editor.Info.Source}";
        _status.Text = changes ? $"{_editor.UnsavedCount} record{(_editor.UnsavedCount == 1 ? "" : "s")} changed, not saved" : "Saved";
        _version.Text = $"Version {_editor.Session.SystemDatabaseVersion}, from the server on {_editor.Info.Pulled:g}";

        if (ReferenceEquals(_shown, _editor.Session)) return;

        //The file was reopened, so every record on screen is out of date.
        _shown = _editor.Session;
        if (_map is { IsDisposed: false }) _map.Dispose();

        foreach (TabPage page in _tabs.TabPages)
        {
            ((TableView)page.Controls[0]).Forget();
            ((TableView)page.Controls[0]).RefreshRows();
        }
    }

    private bool Save()
    {
        if (_editor == null || !Validate()) return false;

        try
        {
            UseWaitCursor = true;
            _editor.Save();
            return true;
        }
        catch (EditProblem ex)
        {
            MessageBox.Show(this, ex.Message, "Save", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private void Undo()
    {
        _editor?.Undo();
        Current?.RefreshRows();
    }

    private void ThrowAway()
    {
        if (_editor == null || !_editor.HasChanges) return;
        if (MessageBox.Show(this, "Throw away everything since the last save?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        _editor.Reload();
    }

    /// <summary>Asks about unsaved changes. Returns false to stop what was about to happen.</summary>
    private bool Settle()
    {
        if (!CloseMap()) return false;
        if (_editor == null || !_editor.HasChanges) return true;

        return MessageBox.Show(this, "Save your changes to the working copy?", AppName, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question) switch
        {
            DialogResult.Yes => Save(),
            DialogResult.No => true,
            _ => false
        };
    }

    private bool MayReplace()
    {
        if (!Settle()) return false;
        if (_editor == null || !File.Exists(_editor.WorkingPath)) return true;

        List<RecordChange> changes = _editor.ChangesSincePull();
        return changes.Count == 0 || ChangesForm.Ask(this, "Replace the working copy? These changes were not published. They stay in the Versions folder.", "Replace", changes);
    }

    private void OpenOther()
    {
        using OpenFileDialog dialog = new() { Filter = "Zircon database|*.db", Title = "The file is copied. The original is never changed." };
        if (dialog.ShowDialog(this) != DialogResult.OK || !MayReplace()) return;

        Replace(dialog.FileName, dialog.FileName);
    }

    private void GoBack()
    {
        if (_editor == null) return;

        using OpenFileDialog dialog = new() { Filter = "Earlier versions|*.db", InitialDirectory = _editor.VersionsPath };
        if (dialog.ShowDialog(this) != DialogResult.OK || !Settle()) return;

        List<RecordChange> changes = DatabaseDiff.Compare(RawDatabase.Load(_editor.WorkingPath), RawDatabase.Load(dialog.FileName));
        if (!ChangesForm.Ask(this, "Go back to this version?", "Go back", changes)) return;

        //Still based on what came from the server, so publishing keeps comparing with the right file.
        string from = _editor.Folder;
        File.Copy(_editor.WorkingPath, Path.Combine(_editor.VersionsPath, $"{DateTime.Now:yyyyMMdd-HHmmss-fff} went-back.db"));
        File.Copy(dialog.FileName, _editor.WorkingPath, true);
        Use(EditorSession.Open(from));
    }

    private void Replace(string file, string description)
    {
        try
        {
            Use(EditorSession.Create(_settings.WorkFolder, file, description, true));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"That isn't a database this version can read.\n\n{ex.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Check()
    {
        if (_editor == null) return;

        List<Repair> repairs = Repairs.Find(_editor.Session);

        if (repairs.Count == 0)
        {
            MessageBox.Show(this, "Nothing to fix.", "Check database", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using RepairForm form = new(repairs);
        if (form.ShowDialog(this) != DialogResult.OK) return;

        _editor.Run(form.Chosen.ToList());
        Current?.RefreshRows();
    }

    private void ShowChanges()
    {
        if (_editor == null || !Settle()) return;
        ChangesForm.Show(this, "Changed since the last 'Get latest'", _editor.ChangesSincePull());
    }

    #endregion

    #region Server

    private void Pull()
    {
        if (!MayReplace()) return;

        string file = Path.Combine(_settings.WorkFolder, "pulled.db");
        File.Delete(file);
        if (!ScriptForm.Run(this, "Get latest from server", "Pull-SystemDb.ps1", "-Output", file) || !File.Exists(file)) return;

        Replace(file, "Server");
        File.Delete(file);
    }

    private void Publish()
    {
        if (_editor == null || !Settle()) return;

        List<RecordChange> changes = _editor.ChangesSincePull();

        if (changes.Count == 0)
        {
            MessageBox.Show(this, "Nothing has changed since you got this database from the server.", "Publish", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        CheckReport report = PublishCheck.Run(RawDatabase.Load(_editor.BasePath), RawDatabase.Load(_editor.WorkingPath), null);

        if (!report.Passed)
        {
            MessageBox.Show(this, "This database can't be published:\n\n" + string.Join("\n\n", report.Errors.Take(10)), "Publish", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (!ChangesForm.Ask(this, "Publish these changes? Stop the server, the game client and the bots first.", "Publish", changes)) return;

        if (!ScriptForm.Run(this, "Publish to the server", "Publish-SystemDb.ps1", "-File", _editor.WorkingPath, "-ExpectedHash", _editor.Info.BaseHash)) return;

        //What was published is what the server has now.
        Replace(_editor.WorkingPath, "Server");
    }

    #endregion

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        switch (key)
        {
            case Keys.Control | Keys.S: Save(); return true;
            case Keys.Control | Keys.Z when ActiveControl is not TextBoxBase && _undo.Enabled: Undo(); return true;
            case Keys.Control | Keys.W: CloseTab(); return true;
        }

        return base.ProcessCmdKey(ref msg, key);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);

        if (!Settle())
        {
            e.Cancel = true;
            return;
        }

        _settings.Maximized = WindowState == FormWindowState.Maximized;
        _settings.Save();
    }
}
