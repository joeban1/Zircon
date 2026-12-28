using System.Collections;
using System.Data;
using System.Reflection;
using Library;
using MirDB;
using Server.DBModels;
using Server.Envir;

namespace Zircon.ServerHost;

/// <summary>
/// Read-only pictures of the player data. They are taken on the game thread, because reading its lists from here while
/// people are playing could crash either side.
/// </summary>
internal sealed class LiveDataView : UserControl
{
    private const int MaxRows = 20000;

    private static readonly (string Name, Func<IEnumerable> Records, string[] Fields)[] Tables =
    [
        ("Accounts", () => SEnvir.AccountInfoList?.Binding, ["Index", "EMailAddress", "RealName", "CreationDate", "LastLogin", "LastIP", "Activated", "Banned", "BanExpiry", "BanReason", "Admin", "Observer"]),
        ("Characters", () => SEnvir.CharacterInfoList?.Binding, ["Index", "Account", "CharacterName", "Class", "Gender", "Level", "Experience", "LastLogin", "Deleted", "PlayTime"]),
        ("Mail", () => SEnvir.MailInfoList?.Binding, []),
        ("User drops", () => SEnvir.UserDropList?.Binding, ["Index", "Account", "Item", "Progress", "DropCount"]),
        ("Store sales", () => SEnvir.GameStoreSaleList?.Binding, []),
        ("Payments", () => SEnvir.GameGoldPaymentList?.Binding, []),
        ("Conquest stats", () => SEnvir.UserConquestStatsList?.Binding, []),
        ("NPC data", () => SEnvir.GameNPCList?.Binding, [])
    ];

    private readonly ToolStripComboBox _table = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ToolStripTextBox _filter = new() { Width = 180, ToolTipText = "Show rows containing this text" };
    private readonly ToolStripLabel _status = new("Start the server, then choose Refresh.");
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.None, SelectionMode = DataGridViewSelectionMode.CellSelect
    };

    private DateTime _taken;
    private int _request;

    public LiveDataView()
    {
        foreach ((string name, _, _) in Tables) _table.Items.Add(name);
        _table.SelectedIndex = 0;

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden };
        tools.Items.Add(_table);
        tools.Items.Add("Refresh", null, (_, _) => Take());
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add(new ToolStripLabel("Find"));
        tools.Items.Add(_filter);
        tools.Items.Add(_status);

        _table.SelectedIndexChanged += (_, _) => Take();
        _filter.TextChanged += (_, _) => Filter();

        Controls.Add(_grid);
        Controls.Add(tools);
    }

    private void Take()
    {
        (string name, Func<IEnumerable> records, string[] fields) = Tables[_table.SelectedIndex];

        int request = ++_request;

        bool asked = SEnvir.TryRunOnGameThread(() =>
        {
            DataTable table = Copy(name, records(), fields);
            BeginInvoke(() =>
            {
                //Somebody may have picked another table in the meantime.
                if (request == _request) Show(table);
            });
        });

        if (!asked) _grid.DataSource = null;
        _status.Text = asked ? "Reading..." : "The server isn't running.";
    }

    private static DataTable Copy(string name, IEnumerable records, string[] fields)
    {
        DataTable table = new(name);
        if (records == null) return table;

        Type type = records.GetType().GetGenericArguments()[0];

        PropertyInfo[] properties = type.GetProperties()
            .Where(x => x.GetIndexParameters().Length == 0 && Shown(x.PropertyType) && (fields.Length == 0 || fields.Contains(x.Name)))
            .Where(x => !x.Name.Contains("Password") && !x.Name.Contains("Key"))
            .OrderBy(x => fields.Length == 0 ? x.Name == "Index" ? 0 : 1 : Array.IndexOf(fields, x.Name))
            .ToArray();

        foreach (PropertyInfo property in properties)
            table.Columns.Add(property.Name, property.PropertyType.IsPrimitive || property.PropertyType == typeof(decimal) || property.PropertyType == typeof(DateTime) ? property.PropertyType : typeof(string));

        foreach (object record in records)
        {
            if (table.Rows.Count >= MaxRows) break;

            table.Rows.Add(properties.Select((x, i) =>
            {
                object value = x.GetValue(record);
                return table.Columns[i].DataType == typeof(string) ? Text(value) : value;
            }).ToArray());
        }

        return table;
    }

    private static bool Shown(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(TimeSpan) || type.IsSubclassOf(typeof(DBObject));

    private static string Text(object value) => value switch
    {
        null => "",
        AccountInfo account => account.EMailAddress,
        CharacterInfo character => character.CharacterName,
        TimeSpan span => span.ToString(@"d\.hh\:mm\:ss"),
        DBObject link when link.ToString() == link.GetType().ToString() => $"{link.GetType().Name} #{link.Index}",
        _ => value.ToString()
    };

    private void Show(DataTable table)
    {
        _taken = DateTime.Now;
        _grid.DataSource = table;
        foreach (DataGridViewColumn column in _grid.Columns) column.SortMode = DataGridViewColumnSortMode.Automatic;
        _grid.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells);
        Filter();
    }

    private void Filter()
    {
        if (_grid.DataSource is not DataTable table) return;

        string text = _filter.Text.Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("*", "[*]");
        table.DefaultView.RowFilter = text.Length == 0 ? "" : string.Join(" OR ", table.Columns.Cast<DataColumn>().Select(x => $"CONVERT([{x.ColumnName}], 'System.String') LIKE '%{text}%'"));

        _status.Text = $"{table.DefaultView.Count:#,##0} rows, as of {_taken:T}.{(table.Rows.Count >= MaxRows ? " More were left out." : "")}";
    }
}
