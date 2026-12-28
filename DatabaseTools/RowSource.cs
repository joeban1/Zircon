using MirDB;

namespace Zircon.DatabaseTools;

/// <summary>
/// The rows a grid shows. This is always a separate list: the database looks records up by their position, so its own
/// list must never be sorted.
/// </summary>
public sealed class RowSource(TypeModel model, Func<List<DBObject>> load)
{
    public TypeModel Model { get; } = model;
    public IReadOnlyList<DBObject> Rows => _rows;
    public int Total { get; private set; }

    public string Filter { get; private set; } = "";
    public FieldModel SortField { get; private set; }
    public bool Descending { get; private set; }

    /// <summary>An extra condition, such as "only regions that aren't used yet".</summary>
    public Func<DBObject, bool> Condition { get; set; }

    private List<DBObject> _rows = [];

    public void SetFilter(string text)
    {
        Filter = text?.Trim() ?? "";
        Refresh();
    }

    public void SortBy(FieldModel field)
    {
        if (SortField != field)
        {
            SortField = field;
            Descending = false;
        }
        else if (!Descending)
            Descending = true;
        else
        {
            SortField = null;
            Descending = false;
        }

        Refresh();
    }

    public void Refresh()
    {
        List<DBObject> all = load();
        Total = all.Count;

        IEnumerable<DBObject> rows = all;

        if (Condition != null) rows = rows.Where(Condition);
        if (Filter.Length > 0) rows = rows.Where(Matches);

        if (SortField != null)
        {
            Comparer<object> comparer = Comparer<object>.Create(Compare);
            rows = Descending ? rows.OrderByDescending(SortKey, comparer) : rows.OrderBy(SortKey, comparer);
        }

        _rows = rows.ToList();
    }

    private object SortKey(DBObject ob)
    {
        object value = SortField.Get(ob);

        return value switch
        {
            DBObject link => Profile.Name(link),
            Enum => value.ToString(),
            _ => value
        };
    }

    private static int Compare(object a, object b)
    {
        if (a is string x && b is string y) return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        if (a == null || b == null) return a == b ? 0 : a == null ? -1 : 1;

        return a is IComparable comparable ? comparable.CompareTo(b) : 0;
    }

    /// <summary>Every word has to appear somewhere in the row. "level:40" looks in one column only.</summary>
    private bool Matches(DBObject ob)
    {
        foreach (string word in Words(Filter))
        {
            int colon = word.IndexOf(':');
            FieldModel only = colon > 0 ? Model.Fields.FirstOrDefault(x => x.Caption.Replace(" ", "").Equals(word[..colon], StringComparison.OrdinalIgnoreCase)) : null;

            if (only != null)
            {
                string wanted = word[(colon + 1)..], text = FieldText.Format(only, only.Get(ob));
                bool number = only.Kind is FieldKind.Integer or FieldKind.Decimal;

                if (number ? text.Replace(",", "") != wanted.Replace(",", "") : !text.Contains(wanted, StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }

            if (!Model.Fields.Any(x => FieldText.Format(x, x.Get(ob)).Contains(word, StringComparison.OrdinalIgnoreCase))) return false;
        }

        return true;
    }

    private static IEnumerable<string> Words(string filter)
    {
        //Text in quotes stays together.
        return filter.Split('"').SelectMany((part, i) => i % 2 == 1 ? [part] : part.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(x => x.Length > 0);
    }
}
