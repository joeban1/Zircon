using System.Diagnostics;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

/// <summary>A list of what is different, optionally with a question under it.</summary>
internal sealed class ChangesForm : Form
{
    private ChangesForm(string title, string question, string accept, IReadOnlyList<RecordChange> changes)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(900, 480);

        ListView list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true, VirtualListSize = changes.Count, BorderStyle = BorderStyle.None };
        list.Columns.Add("", 70);
        list.Columns.Add("Table", 140);
        list.Columns.Add("#", 60, HorizontalAlignment.Right);
        list.Columns.Add("Record", 220);
        list.Columns.Add("Fields", 380);
        list.RetrieveVirtualItem += (_, e) =>
        {
            RecordChange change = changes[e.ItemIndex];
            e.Item = new ListViewItem([change.Kind.ToString(), change.Table, change.Index.ToString(), change.Identity, string.Join("; ", change.Fields)])
            {
                ForeColor = change.Kind switch { ChangeKind.Added => Color.Green, ChangeKind.Removed => Color.Firebrick, _ => SystemColors.WindowText }
            };
        };

        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        Button close = new() { Text = accept == null ? "Close" : "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(close);
        if (accept != null) buttons.Controls.Add(new Button { Text = accept, DialogResult = DialogResult.OK, AutoSize = true });

        Label summary = new()
        {
            Dock = DockStyle.Top, Height = 32, Padding = new Padding(6, 8, 0, 0),
            Text = $"{question} {changes.Count(x => x.Kind == ChangeKind.Added)} added, {changes.Count(x => x.Kind == ChangeKind.Changed)} changed, {changes.Count(x => x.Kind == ChangeKind.Removed)} removed."
        };

        Controls.Add(list);
        Controls.Add(summary);
        Controls.Add(buttons);
        CancelButton = close;
    }

    public static bool Ask(IWin32Window owner, string question, string accept, IReadOnlyList<RecordChange> changes)
    {
        using ChangesForm form = new("Changes", question, accept, changes);
        return form.ShowDialog(owner) == DialogResult.OK;
    }

    public static void Show(IWin32Window owner, string title, IReadOnlyList<RecordChange> changes)
    {
        using ChangesForm form = new(title, "", null, changes);
        form.ShowDialog(owner);
    }
}

internal sealed class RepairForm : Form
{
    private readonly CheckedListBox _list = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.None, HorizontalScrollbar = true };
    private readonly IReadOnlyList<Repair> _repairs;

    public IEnumerable<Repair> Chosen => _list.CheckedIndices.Cast<int>().Select(x => _repairs[x]);

    public RepairForm(IReadOnlyList<Repair> repairs)
    {
        _repairs = repairs;

        Text = "Check database";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(700, 360);

        foreach (Repair repair in repairs) _list.Items.Add(repair.Description, repair.Suggested);

        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        Button cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(new Button { Text = "Fix the ticked ones", DialogResult = DialogResult.OK, AutoSize = true });

        Controls.Add(_list);
        Controls.Add(new Label { Text = "These can be fixed. Nothing is saved until you choose Save.", Dock = DockStyle.Top, Height = 32, Padding = new Padding(6, 8, 0, 0) });
        Controls.Add(buttons);
        CancelButton = cancel;
    }
}

/// <summary>Runs one of the deploy scripts and shows what it says.</summary>
internal sealed class ScriptForm : Form
{
    private readonly TextBox _output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.5F), BackColor = Color.White };
    private readonly Button _close = new() { Text = "Close", AutoSize = true, Enabled = false };
    private readonly Process _process;

    public bool Succeeded { get; private set; }

    private ScriptForm(string title, string script, string[] arguments)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(820, 420);

        FlowLayoutPanel buttons = new() { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        buttons.Controls.Add(_close);
        _close.Click += (_, _) => Close();
        Controls.Add(_output);
        Controls.Add(buttons);

        ProcessStartInfo start = new("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(AppContext.BaseDirectory, "Deploy", script) }.Concat(arguments)) start.ArgumentList.Add(argument);

        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Write(e.Data);
        _process.ErrorDataReceived += (_, e) => Write(e.Data);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);

        try
        {
            _process.Start();
            _process.StandardInput.Close();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            await _process.WaitForExitAsync();
            Succeeded = _process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Write(ex.Message);
        }

        Write(Succeeded ? "Done." : "This did not finish. The lines above say why.");
        _close.Enabled = true;
        _close.Focus();
    }

    private void Write(string line)
    {
        if (line == null || IsDisposed) return;
        if (InvokeRequired) BeginInvoke(() => Write(line));
        else _output.AppendText(line + Environment.NewLine);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        //Stopping half way through is what the scripts go to such lengths to avoid.
        if (!_close.Enabled) e.Cancel = true;
        base.OnFormClosing(e);
    }

    public static bool Run(IWin32Window owner, string title, string script, params string[] arguments)
    {
        using ScriptForm form = new(title, script, arguments);
        form.ShowDialog(owner);
        return form.Succeeded;
    }
}
