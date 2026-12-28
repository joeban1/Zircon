using MirDB;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

internal sealed record Choice(object Value, string Text);

/// <summary>A small list under a cell. Typing narrows it down, Enter takes the highlighted line.</summary>
internal sealed class PickerForm : Form
{
    private readonly TextBox _search = new() { Dock = DockStyle.Top, BorderStyle = BorderStyle.FixedSingle };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, HeaderStyle = ColumnHeaderStyle.None, FullRowSelect = true, VirtualMode = true, MultiSelect = false, HideSelection = false, BorderStyle = BorderStyle.None };
    private readonly CheckBox _condition;

    private readonly IReadOnlyList<Choice> _all;
    private readonly Func<object, bool> _hide;
    private List<Choice> _shown = [];

    public object Result { get; private set; }

    private PickerForm(IReadOnlyList<Choice> choices, object current, string typed, string conditionText, Func<object, bool> hide)
    {
        _all = choices;
        _hide = hide;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        Padding = new Padding(1);
        BackColor = SystemColors.Highlight;
        Font = new Font("Segoe UI", 9F);

        _list.Columns.Add("", 100);
        _list.RetrieveVirtualItem += (_, e) => e.Item = new ListViewItem(_shown[e.ItemIndex].Text);
        _list.MouseClick += (_, _) => Accept();

        Controls.Add(_list);

        if (hide != null)
        {
            _condition = new CheckBox { Text = conditionText, Dock = DockStyle.Top, BackColor = SystemColors.Control, Padding = new Padding(4, 0, 0, 0) };
            _condition.CheckedChanged += (_, _) => Narrow(null);
            Controls.Add(_condition);
        }

        Controls.Add(_search);

        _search.Text = typed ?? "";
        _search.TextChanged += (_, _) => Narrow(null);
        _search.SelectionStart = _search.TextLength;

        Narrow(typed == null ? current : null);
    }

    /// <summary>Returns false if nothing was chosen.</summary>
    public static bool Pick(Control owner, Rectangle cell, IReadOnlyList<Choice> choices, object current, string typed, out object result, string conditionText = null, Func<object, bool> hide = null)
    {
        using PickerForm form = new(choices, current, typed, conditionText, hide);

        int width = Math.Clamp(choices.Take(3000).Select(x => x.Text.Length).DefaultIfEmpty(10).Max() * 7 + 50, Math.Clamp(cell.Width, 220, 640), 640);
        form.Size = new Size(width, Math.Min(380, 40 + (hide != null ? 26 : 0) + Math.Max(4, choices.Count) * 20));
        form._list.Columns[0].Width = width - 24;

        Rectangle screen = Screen.FromControl(owner).WorkingArea;
        Point at = new(Math.Min(cell.Left, screen.Right - width), cell.Bottom);
        if (at.Y + form.Height > screen.Bottom) at.Y = Math.Max(screen.Top, cell.Top - form.Height);
        form.Location = at;

        bool chosen = form.ShowDialog(owner) == DialogResult.OK;
        result = form.Result;
        return chosen;
    }

    private void Narrow(object current)
    {
        string[] words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        _shown = _all.Where(x => words.All(w => x.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(x => _condition is not { Checked: true } || x.Value == null || !_hide(x.Value))
            .ToList();

        //What people type is usually the start of the name.
        if (_search.TextLength > 0)
            _shown = _shown.OrderBy(x => x.Text.StartsWith(_search.Text, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();

        _list.VirtualListSize = _shown.Count;
        _list.Invalidate();

        int index = current == null ? 0 : _shown.FindIndex(x => Equals(x.Value, current));
        Highlight(Math.Max(0, index));
    }

    private void Highlight(int index)
    {
        if (_shown.Count == 0) return;

        index = Math.Clamp(index, 0, _shown.Count - 1);
        _list.SelectedIndices.Clear();
        _list.SelectedIndices.Add(index);
        _list.EnsureVisible(index);
    }

    private int Selected => _list.SelectedIndices.Count == 0 ? -1 : _list.SelectedIndices[0];

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        switch (key)
        {
            case Keys.Escape: DialogResult = DialogResult.Cancel; return true;
            case Keys.Enter or Keys.Tab: Accept(); return true;
            case Keys.Down: Highlight(Selected + 1); return true;
            case Keys.Up: Highlight(Selected - 1); return true;
            case Keys.PageDown: Highlight(Selected + 12); return true;
            case Keys.PageUp: Highlight(Selected - 12); return true;
        }

        return base.ProcessCmdKey(ref msg, key);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _search.Focus();
        _search.SelectionStart = _search.TextLength;
        if (Selected >= 0) _list.EnsureVisible(Selected);
    }

    private void Accept()
    {
        if (Selected < 0) return;

        Result = _shown[Selected].Value;
        DialogResult = DialogResult.OK;
    }
}

/// <summary>Tick boxes for values that can be combined, such as classes or days.</summary>
internal sealed class FlagsForm : Form
{
    private readonly CheckedListBox _list = new() { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.None, IntegralHeight = false };
    private readonly long[] _bits;

    private FlagsForm(Type type, object current)
    {
        long value = Convert.ToInt64(current);

        //Only the single flags. Combinations such as "All" are what you get by ticking them.
        _bits = Enum.GetValues(type).Cast<object>().Select(Convert.ToInt64).Where(x => x > 0 && (x & (x - 1)) == 0).Distinct().ToArray();
        foreach (long bit in _bits) _list.Items.Add(Enum.ToObject(type, bit), (value & bit) != 0);

        Text = TypeModel.Words(type.Name);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(220, Math.Min(420, _bits.Length * 20 + 44));

        Button ok = new() { Text = "OK", Dock = DockStyle.Bottom, Height = 32, DialogResult = DialogResult.OK };
        Controls.Add(_list);
        Controls.Add(ok);
        AcceptButton = ok;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key != Keys.Escape) return base.ProcessCmdKey(ref msg, key);
        DialogResult = DialogResult.Cancel;
        return true;
    }

    public static bool Pick(Control owner, Rectangle cell, Type type, object current, out object result)
    {
        using FlagsForm form = new(type, current);
        Rectangle screen = Screen.FromControl(owner).WorkingArea;
        form.Location = new Point(Math.Min(cell.Left, screen.Right - form.Width), Math.Min(cell.Bottom, screen.Bottom - form.Height));

        bool chosen = form.ShowDialog(owner) == DialogResult.OK;
        long value = form._list.CheckedIndices.Cast<int>().Aggregate(0L, (x, i) => x | form._bits[i]);
        result = Enum.ToObject(type, value);
        return chosen;
    }
}

internal sealed class LongTextForm : Form
{
    private readonly TextBox _text = new() { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, AcceptsTab = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Segoe UI", 10F) };

    private LongTextForm(string title, string text)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        ClientSize = new Size(640, 400);

        _text.Text = (text ?? "").ReplaceLineEndings();
        _text.Select(_text.TextLength, 0);

        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        Button cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true }, ok = new() { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        Controls.Add(_text);
        Controls.Add(buttons);
        CancelButton = cancel;
    }

    public static bool Edit(Control owner, string title, string text, out object result)
    {
        using LongTextForm form = new(title, text);
        bool accepted = form.ShowDialog(owner) == DialogResult.OK;

        //Keep the kind of line ending the text already had, so looking at it isn't a change.
        string ending = text?.Contains("\r\n") != false ? "\r\n" : "\n";
        result = form._text.Text.ReplaceLineEndings(ending);
        return accepted;
    }
}
