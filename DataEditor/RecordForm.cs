using MirDB;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

/// <summary>
/// Fills in a new record. It only becomes real when Add is pressed and every value fits, so closing the window leaves
/// nothing behind.
/// </summary>
internal sealed class RecordForm : Form
{
    private readonly Dictionary<string, object> _values;

    public DBObject Added { get; private set; }

    public RecordForm(EditorSession editor, TypeModel model, DBObject copyOf, ChildModel childOf, DBObject parent)
    {
        _values = new Dictionary<string, object>(Defaults.For(model));

        if (copyOf != null)
            foreach (FieldModel field in model.Fields.Where(x => x.Editable)) _values[field.Name] = field.Get(copyOf);

        if (childOf != null) _values[childOf.ParentLink.Name] = parent;

        Text = $"New {model.Caption}{(parent == null ? "" : $" for {Profile.Name(parent)}")}";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = new Font("Segoe UI", 9F);
        KeyPreview = true;

        FieldModel[] fields = model.Fields.Where(x => x.Editable && x.Name != childOf?.ParentLink.Name).ToArray();
        RecordGrid grid = new(editor, fields, _values) { Dock = DockStyle.Fill };
        ClientSize = new Size(560, Math.Min(640, fields.Length * 22 + 90));

        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        Button cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true }, add = new() { Text = "Add", AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(add);

        add.Click += (_, _) =>
        {
            if (!grid.EndEdit()) return;

            try
            {
                Added = editor.Add(model, _values, childOf, parent);
                DialogResult = DialogResult.OK;
            }
            catch (EditProblem ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && !grid.IsCurrentCellInEditMode) DialogResult = DialogResult.Cancel;
        };

        Controls.Add(grid);
        Controls.Add(buttons);
    }

    private sealed class RecordGrid : FieldGrid
    {
        private readonly FieldModel[] _fields;
        private readonly Dictionary<string, object> _values;

        public RecordGrid(EditorSession editor, FieldModel[] fields, Dictionary<string, object> values) : base(editor)
        {
            _fields = fields;
            _values = values;

            RowHeadersVisible = false;
            ColumnHeadersVisible = false;
            MultiSelect = false;

            Columns.Add(new DataGridViewTextBoxColumn { ReadOnly = true, Width = 190, DefaultCellStyle = { BackColor = SystemColors.Control } });
            Columns.Add(new DataGridViewTextBoxColumn { AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });

            RowCount = fields.Length;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (RowCount > 0) CurrentCell = this[1, 0];
        }

        protected override FieldModel FieldAt(int row, int column) => column == 1 ? _fields[row] : null;
        protected override object RowKey(int row) => _fields[row];
        protected override object Read(int row, string field) => _values.GetValueOrDefault(field);

        protected override object ValueAt(int row, int column)
        {
            FieldModel field = _fields[row];
            return _values.TryGetValue(field.Name, out object value) ? value : field.Type.IsValueType ? Activator.CreateInstance(field.Type) : null;
        }

        protected override void OnCellValueNeeded(DataGridViewCellValueEventArgs e)
        {
            if (e.ColumnIndex == 0) e.Value = _fields[e.RowIndex].Caption;
            else base.OnCellValueNeeded(e);
        }

        protected override string Store(int row, int column, object value)
        {
            //The whole record is checked when it is added.
            _values[_fields[row].Name] = value;
            return null;
        }
    }
}
