using System.Text;
using MirDB;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

/// <summary>What a table screen needs from the window around it.</summary>
internal interface IEditorWindow
{
    void Open(DBObject record);
    void EditRegion(Library.SystemModels.MapRegion region);
    void Report(string message);
}

/// <summary>
/// The one screen used for every table: a grid, and under it a tab for each list that belongs to the selected record.
/// Those tabs are the same screen again.
/// </summary>
internal sealed class TableView : UserControl
{
    private readonly EditorSession _editor;
    private readonly IEditorWindow _window;
    private readonly ChildModel _childOf;
    private DBObject _parent;

    private readonly RowSource _rows;
    private readonly RecordsGrid _grid;
    private readonly ToolStripTextBox _find = new() { AutoSize = false, Width = 200, BorderStyle = BorderStyle.FixedSingle, ToolTipText = "Words anywhere in the row, or for one column: level:40, monster:\"red moon\"" };
    private readonly ToolStripLabel _count = new() { Alignment = ToolStripItemAlignment.Right };
    private readonly ToolStripButton _add, _copyRow, _delete, _fill;
    private readonly TabControl _children;
    private readonly System.Windows.Forms.Timer _delay = new() { Interval = 200 };

    public TypeModel Model { get; }

    public TableView(EditorSession editor, IEditorWindow window, TypeModel model, ChildModel childOf = null)
    {
        _editor = editor;
        _window = window;
        _childOf = childOf;
        Model = model;
        Dock = DockStyle.Fill;

        _rows = new RowSource(model, () => childOf == null ? editor.Session.GetRecords(model.Type) : _parent == null ? [] : childOf.Get(_parent));

        FieldModel[] fields = model.Fields.Where(x => x.Name != childOf?.ParentLink.Name).ToArray();
        _grid = new RecordsGrid(editor, _rows, fields) { Dock = DockStyle.Fill };

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden };
        tools.Items.Add(new ToolStripLabel("Find"));
        tools.Items.Add(_find);
        tools.Items.Add(new ToolStripSeparator());

        _add = Button(tools, "New", "Add a record (Ctrl+N)", () => AddRecord(null));
        _copyRow = Button(tools, "Duplicate", "Add a record that starts as a copy of this one (Ctrl+D)", () => AddRecord(_grid.CurrentRecord));
        _delete = Button(tools, "Delete", "Delete the selected records (Ctrl+Delete)", DeleteSelected);
        _fill = Button(tools, "Fill down", "Give every selected cell in this column the value of the current one (Ctrl+Enter)", () => _grid.FillSelection());
        tools.Items.Add(new ToolStripSeparator());
        Button(tools, "Copy", "Copy the selected cells for Excel (Ctrl+C)", _grid.CopySelection);
        Button(tools, "Paste", "Paste cells, starting at the current one (Ctrl+V)", _grid.PasteCells).Enabled = model.Editable;
        Button(tools, "Paste as new", "Add a record for every copied row. The first row has to hold the column names.", PasteNew).Enabled = model.Editable;

        if (model.Type == typeof(Library.SystemModels.MapRegion))
        {
            tools.Items.Add(new ToolStripSeparator());
            Button(tools, "Draw cells...", "Draw this region on its map", () => { if (_grid.CurrentRecord is Library.SystemModels.MapRegion region) window.EditRegion(region); });
        }

        if (childOf == null)
        {
            tools.Items.Add(new ToolStripSeparator());
            Button(tools, "Export...", "Write the selected records, or all of them, to a JSON file", Export);
            Button(tools, "Import...", "Read records from a JSON file", Import).Enabled = JsonTransfer.CanImport(model.Type);
        }

        if (!model.Editable) tools.Items.Add(new ToolStripLabel("Read-only") { ForeColor = Color.DarkRed });
        tools.Items.Add(_count);

        if (model.Children.Count > 0)
        {
            _children = new TabControl { Dock = DockStyle.Fill };

            foreach (ChildModel child in model.Children)
            {
                TabPage page = new(child.Caption) { UseVisualStyleBackColor = true, Tag = child };
                page.Controls.Add(new TableView(editor, window, TypeModel.Of(child.ChildType), child));
                _children.TabPages.Add(page);
            }

            SplitContainer split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = new Size(800, 600), SplitterDistance = 330, SplitterWidth = 6, Panel1MinSize = 80, Panel2MinSize = 60 };
            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_children);
            Controls.Add(split);

            _children.SelectedIndexChanged += (_, _) => ShowChildren();
        }
        else
            Controls.Add(_grid);

        Controls.Add(tools);

        _delay.Tick += (_, _) =>
        {
            _delay.Stop();
            _rows.SetFilter(_find.Text);
            ShowRows();
        };
        _find.TextChanged += (_, _) =>
        {
            _delay.Stop();
            _delay.Start();
        };
        _grid.CurrentCellChanged += (_, _) => ShowChildren();
        _grid.RowsReordered += ShowRows;
        _grid.ContextMenuStrip = Menu();
    }

    private static ToolStripButton Button(ToolStrip tools, string text, string tip, Action click)
    {
        ToolStripButton button = new(text) { ToolTipText = tip };
        button.Click += (_, _) => click();
        tools.Items.Add(button);
        return button;
    }

    #region Showing

    public void RefreshRows()
    {
        _rows.Refresh();
        ShowRows();
    }

    /// <summary>After the file was reopened every record is a new object, so nothing old may stay on screen.</summary>
    public void Forget()
    {
        _parent = null;
        foreach (TableView child in ChildViews()) child.Forget();
    }

    public void Select(DBObject record)
    {
        if (!_rows.Rows.Contains(record))
        {
            _find.Text = "";
            _delay.Stop();
            _rows.SetFilter("");
            ShowRows();
        }

        _grid.Select(record);
    }

    private void ShowRows()
    {
        DBObject current = _grid.CurrentRecord;
        _grid.Reload();
        if (current != null) _grid.Select(current);

        _count.Text = _rows.Rows.Count == _rows.Total ? $"{_rows.Total:#,##0}" : $"{_rows.Rows.Count:#,##0} of {_rows.Total:#,##0}";
        _add.Enabled = Model.Editable && (_childOf == null || _parent != null);
        _copyRow.Enabled = _delete.Enabled = _fill.Enabled = Model.Editable && _rows.Rows.Count > 0;
        ShowChildren();
    }

#if DEBUG
    public int ShowEverything(int depth = 0)
    {
        int lists = 0;

        foreach (int row in new[] { 0, _rows.Rows.Count / 2, _rows.Rows.Count - 1 }.Distinct().Where(x => x >= 0 && x < _rows.Rows.Count))
        {
            Select(_rows.Rows[row]);

            for (int c = 0; c < _grid.ColumnCount; c++)
            {
                _grid.FirstDisplayedScrollingColumnIndex = Math.Max(1, c) < _grid.ColumnCount ? Math.Max(1, c) : c;
                _ = _grid[c, _grid.CurrentCell.RowIndex].FormattedValue;
            }

            _grid.Refresh();
            if (_children == null || depth > 3) continue;

            foreach (TabPage page in _children.TabPages)
            {
                _children.SelectedTab = page;
                lists += 1 + ((TableView)page.Controls[0]).ShowEverything(depth + 1);
            }
        }

        return lists;
    }
#endif

    private IEnumerable<TableView> ChildViews() => _children?.TabPages.Cast<TabPage>().Select(x => (TableView)x.Controls[0]) ?? [];

    private void ShowChildren()
    {
        if (_children == null) return;

        DBObject record = _grid.CurrentRecord;

        foreach (TabPage page in _children.TabPages)
        {
            ChildModel child = (ChildModel)page.Tag;
            int count = record == null ? 0 : child.Get(record).Count;
            string text = count == 0 ? child.Caption : $"{child.Caption} ({count})";
            if (page.Text != text) page.Text = text;
        }

        ((TableView)_children.SelectedTab.Controls[0]).ShowFor(record);
    }

    private void ShowFor(DBObject parent)
    {
        if (ReferenceEquals(_parent, parent) && _rows.Total == (parent == null ? 0 : _childOf.Get(parent).Count)) return;

        _parent = parent;
        RefreshRows();
    }

    #endregion

    #region Changing

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (_grid.ContainsFocus && !_grid.IsCurrentCellInEditMode)
            switch (key)
            {
                case Keys.Control | Keys.C: _grid.CopySelection(); return true;
                case Keys.Control | Keys.V when Model.Editable: _grid.PasteCells(); return true;
                case Keys.Control | Keys.N when _add.Enabled: AddRecord(null); return true;
                case Keys.Control | Keys.D when _copyRow.Enabled: AddRecord(_grid.CurrentRecord); return true;
                case Keys.Control | Keys.Delete when _delete.Enabled: DeleteSelected(); return true;
                case Keys.Control | Keys.Enter when _fill.Enabled: _grid.FillSelection(); return true;
                case Keys.F3: OpenLink(); return true;
            }

        if (key == (Keys.Control | Keys.F) && ContainsFocus)
        {
            _find.Focus();
            _find.SelectAll();
            return true;
        }

        return base.ProcessCmdKey(ref msg, key);
    }

    private ContextMenuStrip Menu()
    {
        ContextMenuStrip menu = new();
        ToolStripMenuItem open = new("Open", null, (_, _) => OpenLink()), used = new("Where is this used?", null, (_, _) => ShowUses());
        menu.Items.AddRange([open, used]);

        menu.Opening += (_, _) =>
        {
            DBObject link = _grid.CurrentLink;
            open.Text = link == null ? "Open linked record" : $"Open {Profile.Name(link)}";
            open.Enabled = link != null;
            used.Enabled = _grid.CurrentRecord != null;
        };

        return menu;
    }

    private void OpenLink()
    {
        if (_grid.CurrentLink is { } link) _window.Open(link);
    }

    private void ShowUses()
    {
        if (_grid.CurrentRecord is not { } record) return;

        DeletePlan plan = new(_editor.Session, [record]);
        string uses = plan.Blockers.Count == 0 ? "Nothing else points at it." : string.Join("\n\n", plan.Blockers);
        if (plan.Records.Count > 1) uses += $"\n\nIt contains {plan.Records.Count - 1} records of its own.";
        MessageBox.Show(this, uses, Profile.Name(record), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void AddRecord(DBObject copyOf)
    {
        using RecordForm form = new(_editor, Model, copyOf, _childOf, _parent);
        if (form.ShowDialog(this) != DialogResult.OK) return;

        ShowAdded(form.Added);
    }

    private void ShowAdded(DBObject record)
    {
        _rows.Refresh();
        ShowRows();
        Select(record);
    }

    private void DeleteSelected()
    {
        List<DBObject> records = _grid.SelectedRecords;
        if (records.Count == 0) return;

        DeletePlan plan = new(_editor.Session, records);

        if (!plan.Allowed)
        {
            MessageBox.Show(this, "This can't be deleted while other records depend on it:\n\n" + string.Join("\n\n", plan.Blockers.Take(12)) + (plan.Blockers.Count > 12 ? $"\n\n... and {plan.Blockers.Count - 12} more reasons." : ""), "Delete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string question = records.Count == 1 ? $"Delete {Profile.Name(records[0])}?" : $"Delete these {records.Count} records?";
        if (plan.Records.Count > records.Count) question += $"\n\nThis removes {plan.Summary()}.";

        if (MessageBox.Show(this, question, "Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        try
        {
            _editor.Delete(plan);
        }
        catch (EditProblem ex)
        {
            MessageBox.Show(this, ex.Message, "Delete", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        RefreshRows();
    }

    private void PasteNew()
    {
        if (_childOf != null && _parent == null) return;

        List<string[]> cells = Table.Parse(Clipboard.GetText());

        if (cells.Count < 2)
        {
            MessageBox.Show(this, "Copy some rows first, including a row with the column names.", "Paste as new", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            FieldModel[] fields = cells[0].Select(name => Model.Fields.FirstOrDefault(x => x.Caption.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase) || x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new EditProblem($"There is no column called '{name}'.")).ToArray();

            List<Dictionary<string, object>> rows = [];

            for (int r = 1; r < cells.Count; r++)
            {
                Dictionary<string, object> values = [];

                for (int c = 0; c < fields.Length && c < cells[r].Length; c++)
                {
                    if (!fields[c].Editable || fields[c].Name == _childOf?.ParentLink.Name) continue;
                    if (!FieldText.TryParse(_editor.Session, fields[c], cells[r][c], out object value, out string problem)) throw new EditProblem($"Row {r}, {fields[c].Caption}: {problem}");
                    values[fields[c].Name] = value;
                }

                rows.Add(values);
            }

            if (MessageBox.Show(this, $"Add {rows.Count} new records?", "Paste as new", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            List<DBObject> added = _editor.AddAll(Model, rows, _childOf, _parent);
            ShowAdded(added[^1]);
        }
        catch (EditProblem ex)
        {
            MessageBox.Show(this, ex.Message + "\n\nNothing was added.", "Paste as new", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    #endregion

    #region Files

    private string ExportFolder()
    {
        string folder = Path.Combine(_editor.Folder, "Exports", Model.Type.Name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void Export()
    {
        List<DBObject> records = _grid.SelectedRecords;
        if (records.Count <= 1) records = [.. _rows.Rows];

        using SaveFileDialog dialog = new() { InitialDirectory = ExportFolder(), Filter = "JSON files|*.json", FileName = $"{Model.Type.Name} - {records.Count} - {DateTime.Now:yyyy-MM-dd HH-mm-ss}.json", Title = $"Export {records.Count} records" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        JsonTransfer.Export(_editor.Session, Model.Type, records, dialog.FileName);
        _window.Report($"{records.Count} records written to {dialog.FileName}");
    }

    private void Import()
    {
        if (_editor.HasChanges)
        {
            MessageBox.Show(this, "Save or undo your changes first.", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using OpenFileDialog dialog = new() { InitialDirectory = ExportFolder(), Filter = "JSON files|*.json" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            UseWaitCursor = true;
            ImportResult result = JsonTransfer.Try(_editor, Model.Type, dialog.FileName);
            UseWaitCursor = false;

            if (!result.Allowed)
            {
                MessageBox.Show(this, "Nothing was imported.\n\n" + string.Join("\n\n", result.Problems.Take(10)), "Import", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (result.Changes.Count == 0)
            {
                result.Discard();
                MessageBox.Show(this, "Everything in this file is already in the database.", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (ChangesForm.Ask(this, "Import these changes?", "Import", result.Changes)) _editor.Accept(result);
            else result.Discard();
        }
        catch (Exception ex) when (ex is EditProblem or IOException)
        {
            MessageBox.Show(this, ex.Message, "Import", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    #endregion

    protected override void Dispose(bool disposing)
    {
        if (disposing) _delay.Dispose();
        base.Dispose(disposing);
    }

    private sealed class RecordsGrid : FieldGrid
    {
        private const int SampleRows = 60;

        private readonly RowSource _rows;
        private readonly FieldModel[] _fields;
        private bool _sized;

        public event Action RowsReordered;

        public RecordsGrid(EditorSession editor, RowSource rows, FieldModel[] fields) : base(editor)
        {
            _rows = rows;
            _fields = fields;

            RowHeadersWidth = 26;
            SelectionMode = DataGridViewSelectionMode.RowHeaderSelect;
            ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable;

            foreach (FieldModel field in fields)
                Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = field.Caption,
                    Name = field.Name,
                    ToolTipText = field.Editable ? field.Name : field.Name + " (read-only)",
                    SortMode = DataGridViewColumnSortMode.Programmatic,
                    Frozen = field.Name == nameof(DBObject.Index),
                    DefaultCellStyle = { Alignment = field.Kind is FieldKind.Integer or FieldKind.Decimal ? DataGridViewContentAlignment.MiddleRight : DataGridViewContentAlignment.MiddleLeft }
                });
        }

        private DBObject RecordAt(int row) => row >= 0 && row < _rows.Rows.Count ? _rows.Rows[row] : null;

        protected override FieldModel FieldAt(int row, int column) => RecordAt(row) == null || column < 0 ? null : _fields[column];
        protected override object ValueAt(int row, int column) => RecordAt(row) is { } record ? _fields[column].Get(record) : null;
        protected override object RowKey(int row) => RecordAt(row);
        protected override object Read(int row, string field) => RecordAt(row) is { } record ? _rows.Model.Type.GetProperty(field)?.GetValue(record) : null;

        protected override string Store(int row, int column, object value)
        {
            return Try([new EditorSession.Edit(RecordAt(row), _fields[column], value)]);
        }

        private string Try(IReadOnlyCollection<EditorSession.Edit> edits)
        {
            try
            {
                Editor.Apply(edits);
                return null;
            }
            catch (EditProblem ex)
            {
                return ex.Message;
            }
        }

        public DBObject CurrentRecord => CurrentCell == null ? null : RecordAt(CurrentCell.RowIndex);
        public DBObject CurrentLink => CurrentCell == null ? null : ValueAt(CurrentCell.RowIndex, CurrentCell.ColumnIndex) as DBObject;

        public List<DBObject> SelectedRecords => SelectedCells.Cast<DataGridViewCell>().Select(x => x.RowIndex)
            .Concat(SelectedRows.Cast<DataGridViewRow>().Select(x => x.Index)).Distinct().Order().Select(RecordAt).Where(x => x != null).ToList();

        public void Reload()
        {
            if (IsCurrentCellInEditMode) CancelEdit();

            if (RowCount != _rows.Rows.Count)
            {
                //Going through zero is much faster than taking rows away one by one.
                RowCount = 0;
                RowCount = _rows.Rows.Count;
            }

            if (!_sized && RowCount > 0)
            {
                _sized = true;
                SizeColumns();
            }

            foreach (DataGridViewColumn column in Columns)
                column.HeaderCell.SortGlyphDirection = _rows.SortField?.Name != column.Name ? SortOrder.None : _rows.Descending ? SortOrder.Descending : SortOrder.Ascending;

            Invalidate();
        }

        private void SizeColumns()
        {
            for (int c = 0; c < _fields.Length; c++)
            {
                int step = Math.Max(1, _rows.Rows.Count / SampleRows), widest = TextRenderer.MeasureText(_fields[c].Caption, Font).Width + 22;

                for (int r = 0; r < _rows.Rows.Count; r += step)
                {
                    string text = FieldText.Format(_fields[c], ValueAt(r, c));
                    if (text.Length > 60) text = text[..60];
                    widest = Math.Max(widest, TextRenderer.MeasureText(text, Font).Width + 12);
                }

                Columns[c].Width = Math.Clamp(widest, 50, 360);
            }
        }

        public void Select(DBObject record)
        {
            int row = -1;
            for (int i = 0; i < _rows.Rows.Count && row < 0; i++)
                if (ReferenceEquals(_rows.Rows[i], record)) row = i;

            if (row < 0 || ColumnCount == 0) return;

            int column = CurrentCell?.ColumnIndex ?? Math.Min(1, ColumnCount - 1);
            CurrentCell = this[column, row];
        }

        protected override void OnColumnHeaderMouseClick(DataGridViewCellMouseEventArgs e)
        {
            base.OnColumnHeaderMouseClick(e);

            if (e.Button != MouseButtons.Left) return;

            _rows.SortBy(_fields[e.ColumnIndex]);
            RowsReordered?.Invoke();
        }

        protected override void OnCellMouseDown(DataGridViewCellMouseEventArgs e)
        {
            //A right click works on the cell under the mouse.
            if (e is { Button: MouseButtons.Right, RowIndex: >= 0, ColumnIndex: >= 0 } && !this[e.ColumnIndex, e.RowIndex].Selected) CurrentCell = this[e.ColumnIndex, e.RowIndex];
            base.OnCellMouseDown(e);
        }

        private int[] VisibleOrder => Columns.Cast<DataGridViewColumn>().Where(x => x.Visible).OrderBy(x => x.DisplayIndex).Select(x => x.Index).ToArray();

        public void CopySelection()
        {
            List<(int Row, int Column)> cells = SelectedCells.Cast<DataGridViewCell>().Select(x => (x.RowIndex, x.ColumnIndex)).ToList();
            if (cells.Count == 0) return;

            int[] rows = cells.Select(x => x.Row).Distinct().Order().ToArray(), columns = VisibleOrder.Where(x => cells.Any(c => c.Column == x)).ToArray();
            HashSet<(int, int)> selected = [.. cells];

            List<string[]> table = [];
            if (rows.Length > 1 || columns.Length > 1) table.Add(columns.Select(x => _fields[x].Caption).ToArray());
            table.AddRange(rows.Select(r => columns.Select(c => selected.Contains((r, c)) ? FieldText.FormatForCopy(Editor.Session, _fields[c], ValueAt(r, c)) : "").ToArray()));

            Clipboard.SetText(Table.Write(table) is { Length: > 0 } text ? text : " ");
        }

        public void PasteCells()
        {
            if (CurrentCell == null || !Clipboard.ContainsText()) return;

            List<string[]> table = Table.Parse(Clipboard.GetText());
            if (table.Count == 0) return;

            int[] order = VisibleOrder;

            //A block copied from here starts with its column names.
            FieldModel[] named = table.Count > 1 ? table[0].Select(x => _fields.FirstOrDefault(f => f.Caption.Equals(x, StringComparison.OrdinalIgnoreCase))).ToArray() : [null];
            if (named.All(x => x != null)) table.RemoveAt(0);

            List<(int Row, int Column)> selected = SelectedCells.Cast<DataGridViewCell>().Select(x => (x.RowIndex, x.ColumnIndex)).ToList();
            int top = selected.Min(x => x.Row), left = selected.Min(x => Array.IndexOf(order, x.Column));
            List<EditorSession.Edit> edits = [];

            void Add(int row, int column, string text)
            {
                if (RecordAt(row) is not { } record) throw new EditProblem("There are more copied rows than rows below this one. Use 'Paste as new' to add records.");

                FieldModel field = _fields[column];
                if (!field.Editable) throw new EditProblem($"{field.Caption} can't be edited.");
                if (!FieldText.TryParse(Editor.Session, field, text, out object value, out string problem)) throw new EditProblem($"{Profile.Name(record)}, {field.Caption}: {problem}");

                edits.Add(new EditorSession.Edit(record, field, value));
            }

            try
            {
                if (table.Count == 1 && table[0].Length == 1)
                    foreach ((int row, int column) in selected) Add(row, column, table[0][0]);
                else
                    for (int r = 0; r < table.Count; r++)
                        for (int c = 0; c < table[r].Length; c++)
                        {
                            if (left + c >= order.Length) throw new EditProblem("There are more copied columns than columns to the right of this one.");
                            Add(top + r, order[left + c], table[r][c]);
                        }

                Editor.Apply(edits);
            }
            catch (EditProblem ex)
            {
                MessageBox.Show(this, ex.Message + "\n\nNothing was pasted.", "Paste", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            Invalidate();
        }

        public void FillSelection()
        {
            if (CurrentCell == null || !_fields[CurrentCell.ColumnIndex].Editable) return;

            int column = CurrentCell.ColumnIndex;
            object value = ValueAt(CurrentCell.RowIndex, column);
            EditorSession.Edit[] edits = SelectedCells.Cast<DataGridViewCell>().Where(x => x.ColumnIndex == column).Select(x => new EditorSession.Edit(RecordAt(x.RowIndex), _fields[column], value)).ToArray();

            if (edits.Length < 2)
            {
                MessageBox.Show(this, "Select several cells in one column first. They all get the value of the cell you clicked last.", "Fill down", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (Try(edits) is { } problem) MessageBox.Show(this, problem + "\n\nNothing was changed.", "Fill down", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Invalidate();
        }
    }
}

/// <summary>Cells as text, the way Excel puts them on the clipboard.</summary>
internal static class Table
{
    public static string Write(IEnumerable<string[]> rows)
    {
        StringBuilder text = new();

        foreach (string[] row in rows)
            text.AppendJoin('\t', row.Select(x => x.AsSpan().IndexOfAny("\t\r\n\"") >= 0 ? $"\"{x.Replace("\"", "\"\"")}\"" : x)).Append("\r\n");

        return text.ToString();
    }

    public static List<string[]> Parse(string text)
    {
        List<string[]> rows = [];
        List<string> row = [];
        StringBuilder cell = new();
        bool quoted = false;

        void EndRow()
        {
            row.Add(cell.ToString());
            cell.Clear();
            rows.Add([.. row]);
            row.Clear();
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == '\t')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\n') EndRow();
            else if (c != '\r') cell.Append(c);
        }

        if (cell.Length > 0 || row.Count > 0) EndRow();
        return rows;
    }
}
