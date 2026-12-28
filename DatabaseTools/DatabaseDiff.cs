using MirDB;

namespace Zircon.DatabaseTools;

public enum ChangeKind { Added, Removed, Changed }

public sealed record RecordChange(string Table, int Index, ChangeKind Kind, string Identity, IReadOnlyList<string> Fields)
{
    public override string ToString() =>
        $"{Kind,-7} {Table} #{Index} {Identity}" + (Fields.Count == 0 ? "" : "  (" + string.Join(", ", Fields) + ")");
}

public static class DatabaseDiff
{
    /// <summary>Written by every save, so a change here on its own means nothing.</summary>
    public const string VersionTable = "SystemDatabaseInfo";

    public static List<RecordChange> Compare(RawDatabase before, RawDatabase after)
    {
        List<RecordChange> changes = [];

        foreach (string name in before.Tables.Concat(after.Tables).Select(x => x.Name).Distinct())
        {
            if (name == VersionTable) continue;

            RawTable a = before.Table(name), b = after.Table(name);

            foreach (RawRecord record in a?.Records ?? [])
                if (b?.Find(record.Index) == null)
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Removed, Trim(Describe(before, a, record)), []));

            foreach (RawRecord record in b?.Records ?? [])
            {
                RawRecord old = a?.Find(record.Index);

                if (old == null)
                {
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Added, Trim(Describe(after, b, record)), []));
                    continue;
                }

                List<string> fields = ChangedFields(before, a, old, after, b, record);

                if (fields.Count > 0)
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Changed, Trim(Describe(after, b, record)), fields));
            }
        }

        return changes;
    }

    private static List<string> ChangedFields(RawDatabase before, RawTable a, RawRecord old, RawDatabase after, RawTable b, RawRecord now)
    {
        List<string> fields = [];

        foreach (string column in a.Columns.Concat(b.Columns).Select(x => x.Name).Distinct())
        {
            object was = a.Value(old, column), isNow = b.Value(now, column);

            if (RawDatabase.ValueText(was) == RawDatabase.ValueText(isNow)) continue;

            fields.Add($"{column}: {Trim(Readable(before, a, column, was))} -> {Trim(Readable(after, b, column, isNow))}");
        }

        return fields;
    }

    #region Names instead of numbers

    private static readonly Dictionary<(string, string), string> LinkTargets = ReferenceCatalog.Links.Where(x => !ReferenceCatalog.IsPlainNumber(x)).ToDictionary(x => (x.Owner, x.Column), x => x.Target);

    /// <summary>What a person would call this record, following links such as "this monster drops that item".</summary>
    private static string Describe(RawDatabase database, RawTable table, RawRecord record, int depth = 0)
    {
        return string.Join(", ", ReferenceCatalog.IdentityColumns(table).Take(4)
            .Select(x => Readable(database, table, table.Columns[x].Name, record.Values[x], depth + 1)).Where(x => x.Length > 0));
    }

    private static string Readable(RawDatabase database, RawTable table, string column, object value, int depth = 0)
    {
        if (value is int index && LinkTargets.TryGetValue((table.Name, column), out string target))
        {
            if (index == 0) return "(none)";

            RawTable targets = database.Table(target);
            RawRecord record = targets?.Find(index);

            return record == null ? $"missing #{index}" : depth > 2 ? $"#{index}" : Describe(database, targets, record, depth);
        }

        if (value != null && ReferenceCatalog.Types.TryGetValue(table.Name, out Type type) && type.GetProperty(column)?.PropertyType is { IsEnum: true } choice)
            return Enum.ToObject(choice, value).ToString();

        return value switch
        {
            TimeSpan time => time.ToString(),
            DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss"),
            Array array => $"{array.Length} cells",
            System.Collections.BitArray bits => $"{bits.Cast<bool>().Count(x => x)} cells",
            _ => RawDatabase.ValueText(value)
        };
    }

    #endregion


    private static string Trim(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 60 ? text : text[..57] + "...";
    }
}
