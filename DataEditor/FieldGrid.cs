using System.ComponentModel;
using MirDB;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

/// <summary>
/// A grid of fields. It draws and edits values but never owns them: everything goes through the three methods below, so
/// a table and the "new record" window work the same way.
/// </summary>
[DesignerCategory("")]
internal abstract class FieldGrid : DataGridView
{
    protected EditorSession Editor { get; }

    private readonly ToolTip _tip = new() { ToolTipIcon = ToolTipIcon.Warning, ToolTipTitle = "That can't be used" };

    protected FieldGrid(EditorSession editor)
    {
        Editor = editor;

        DoubleBuffered = true;
        VirtualMode = true;
        AutoGenerateColumns = false;
        AllowUserToAddRows = false;
        AllowUserToDeleteRows = false;
        AllowUserToResizeRows = false;
        AllowUserToOrderColumns = true;
        BackgroundColor = SystemColors.Window;
        BorderStyle = BorderStyle.None;
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        GridColor = Color.FromArgb(225, 225, 225);
        RowTemplate.Height = 22;
        EnableHeadersVisualStyles = false;
        ColumnHeadersDefaultCellStyle.BackColor = SystemColors.Control;
        ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        DefaultCellStyle.SelectionBackColor = Color.FromArgb(204, 228, 247);
        DefaultCellStyle.SelectionForeColor = Color.Black;
    }

    protected abstract FieldModel FieldAt(int row, int column);
    protected abstract object ValueAt(int row, int column);

    /// <summary>What this row stands for. The rows can change while a list is open over the grid.</summary>
    protected abstract object RowKey(int row);

    /// <summary>The other values of the same record, for rules that depend on them.</summary>
    protected abstract object Read(int row, string field);

    /// <summary>Stores a value. Returns what is wrong with it, or null.</summary>
    protected abstract string Store(int row, int column, object value);

    protected override void OnCellValueNeeded(DataGridViewCellValueEventArgs e)
    {
        if (FieldAt(e.RowIndex, e.ColumnIndex) is not { } field) return;

        object value = ValueAt(e.RowIndex, e.ColumnIndex);
        string text = FieldText.Format(field, value);

        //While typing, a number is easier without separators.
        if (field.Kind == FieldKind.Integer && IsCurrentCellInEditMode && CurrentCellAddress == new Point(e.ColumnIndex, e.RowIndex)) text = text.Replace(",", "");
        if (field.Kind == FieldKind.LongText) text = text.ReplaceLineEndings(" ");

        e.Value = text;
    }

    protected override void OnCellFormatting(DataGridViewCellFormattingEventArgs e)
    {
        base.OnCellFormatting(e);

        if (e.RowIndex < 0 || FieldAt(e.RowIndex, e.ColumnIndex) is not { } field) return;

        if (!field.Editable) e.CellStyle.ForeColor = SystemColors.GrayText;
        if (field.Kind == FieldKind.Boolean && e.Value as string == "No") e.CellStyle.ForeColor = Color.Silver;
    }

    #region Editing

    private static bool HasPopup(FieldModel field) => field.Kind is FieldKind.Link or FieldKind.Choice or FieldKind.Flags or FieldKind.LongText or FieldKind.Boolean;

    protected override void OnCellBeginEdit(DataGridViewCellCancelEventArgs e)
    {
        base.OnCellBeginEdit(e);

        FieldModel field = FieldAt(e.RowIndex, e.ColumnIndex);

        if (field is not { Editable: true } || HasPopup(field)) e.Cancel = true;
    }

    protected override void OnCellDoubleClick(DataGridViewCellEventArgs e)
    {
        base.OnCellDoubleClick(e);

        if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
        if (!OpenPopup(null)) BeginEdit(true);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (!IsCurrentCellInEditMode && key is Keys.F2 or Keys.Space or (Keys.Alt | Keys.Down) && !IsCurrentCellInEditMode && OpenPopup(null)) return true;

        return base.ProcessCmdKey(ref msg, key);
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        //Typing on a cell with a list opens it with what was typed.
        if (!char.IsControl(e.KeyChar) && !IsCurrentCellInEditMode && OpenPopup(e.KeyChar.ToString()))
        {
            e.Handled = true;
            return;
        }

        base.OnKeyPress(e);
    }

    protected override void OnCellValidating(DataGridViewCellValidatingEventArgs e)
    {
        base.OnCellValidating(e);

        if (!IsCurrentCellInEditMode || !IsCurrentCellDirty) return;
        if (FieldAt(e.RowIndex, e.ColumnIndex) is not { } field) return;

        string problem;

        if (FieldText.TryParse(Editor.Session, field, (string)e.FormattedValue, out object value, out problem))
            problem = Store(e.RowIndex, e.ColumnIndex, value);

        if (problem == null)
        {
            _tip.Hide(this);
            return;
        }

        e.Cancel = true;
        ShowProblem(problem, e.RowIndex, e.ColumnIndex);
    }

    //The value was stored while it was being checked.
    protected override void OnCellValuePushed(DataGridViewCellValueEventArgs e) { }

    protected override void OnCellEndEdit(DataGridViewCellEventArgs e)
    {
        base.OnCellEndEdit(e);
        _tip.Hide(this);
        InvalidateRow(e.RowIndex);
    }

    protected void ShowProblem(string problem, int row, int column)
    {
        Rectangle cell = GetCellDisplayRectangle(column, row, true);
        _tip.Show(problem, this, cell.Left, cell.Bottom + 2, 6000);
    }

    private bool OpenPopup(string typed)
    {
        if (CurrentCell == null) return false;

        int row = CurrentCell.RowIndex, column = CurrentCell.ColumnIndex;
        FieldModel field = FieldAt(row, column);

        if (field is not { Editable: true } || !HasPopup(field)) return false;

        object current = ValueAt(row, column), key = RowKey(row);
        Rectangle cell = RectangleToScreen(GetCellDisplayRectangle(column, row, true));
        object result;

        switch (field.Kind)
        {
            case FieldKind.Boolean:
                if (typed != null && typed != " " && "yn".Contains(typed, StringComparison.OrdinalIgnoreCase)) result = typed.Equals("y", StringComparison.OrdinalIgnoreCase);
                else result = !(bool)(current ?? false);
                break;

            case FieldKind.LongText:
                if (!LongTextForm.Edit(this, field.Caption, typed == null ? (string)current : current + typed, out result)) return true;
                break;

            case FieldKind.Flags:
                if (!FlagsForm.Pick(this, cell, field.Type, current ?? Activator.CreateInstance(field.Type), out result)) return true;
                break;

            case FieldKind.Choice:
                IEnumerable<object> values = Profile.AllowedValues(field.Owner, field.Name) ?? Enum.GetValues(field.Type).Cast<object>().Distinct().ToArray();
                if (!PickerForm.Pick(this, cell, values.Select(x => new Choice(x, x.ToString())).ToArray(), current, typed, out result)) return true;
                break;

            default:
                List<Choice> records = [new(null, "(none)")];
                records.AddRange(Editor.Session.GetRecords(field.Type)
                    .Where(x => Profile.LinkProblem(field.Owner, field.Name, x, name => Read(row, name)) == null)
                    .Select(x => new Choice(x, $"{Profile.Name(x)}   #{x.Index}")));

                (string text, Func<object, bool> hide) = UsedFilter(field);
                if (!PickerForm.Pick(this, cell, records, current, typed, out result, text, hide)) return true;
                break;
        }

        if (row >= RowCount || !ReferenceEquals(RowKey(row), key)) return true;
        if (Equals(result, current) || current == null && result is "") return true;

        if (Store(row, column, result) is { } problem) ShowProblem(problem, row, column);
        InvalidateRow(row);
        return true;
    }

    /// <summary>When linking up maps, it helps to only see the exits that aren't connected yet.</summary>
    private static (string, Func<object, bool>) UsedFilter(FieldModel field)
    {
        if (field.Owner != typeof(Library.SystemModels.MovementInfo)) return default;

        return field.Name switch
        {
            nameof(Library.SystemModels.MovementInfo.SourceRegion) => ("Hide regions already used as a source", x => ((Library.SystemModels.MapRegion)x).SourceMovements.Count > 0),
            nameof(Library.SystemModels.MovementInfo.DestinationRegion) => ("Hide regions already used as a destination", x => ((Library.SystemModels.MapRegion)x).DestinationMovements.Count > 0),
            _ => default
        };
    }

    #endregion

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
