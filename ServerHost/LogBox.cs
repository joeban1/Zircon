using System.Collections.Concurrent;
using System.Text;

namespace Zircon.ServerHost;

/// <summary>Shows a log queue, following the newest line unless somebody has scrolled up to read.</summary>
internal sealed class LogBox : UserControl
{
    private const int MaxLines = 5000;

    private readonly ConcurrentQueue<string> _source;
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true, SelectionMode = SelectionMode.MultiExtended, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9F) };

    public LogBox(ConcurrentQueue<string> source)
    {
        _source = source;

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden };
        tools.Items.Add("Copy selected", null, (_, _) => Copy());
        tools.Items.Add("Clear", null, (_, _) => _list.Items.Clear());

        _list.KeyDown += (_, e) =>
        {
            if (e is { Control: true, KeyCode: Keys.C }) Copy();
            if (e is { Control: true, KeyCode: Keys.A })
                for (int i = 0; i < _list.Items.Count; i++) _list.SetSelected(i, true);
        };

        Controls.Add(_list);
        Controls.Add(tools);
    }

    public void Pull()
    {
        if (_source.IsEmpty) return;

        bool atEnd = _list.TopIndex >= _list.Items.Count - _list.ClientSize.Height / Math.Max(1, _list.ItemHeight) - 1;

        _list.BeginUpdate();

        while (_source.TryDequeue(out string line))
            foreach (string part in line.Split('\n'))
                _list.Items.Add(part.TrimEnd('\r'));

        while (_list.Items.Count > MaxLines) _list.Items.RemoveAt(0);
        if (atEnd) _list.TopIndex = Math.Max(0, _list.Items.Count - 1);

        _list.EndUpdate();
    }

    private void Copy()
    {
        if (_list.SelectedItems.Count == 0) return;

        StringBuilder text = new();
        foreach (object line in _list.SelectedItems) text.AppendLine((string)line);
        Clipboard.SetText(text.ToString());
    }
}
