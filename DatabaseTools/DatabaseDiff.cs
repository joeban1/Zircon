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
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Removed, Short(a, record), []));

            foreach (RawRecord record in b?.Records ?? [])
            {
                RawRecord old = a?.Find(record.Index);

                if (old == null)
                {
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Added, Short(b, record), []));
                    continue;
                }

                List<string> fields = ChangedFields(a, old, b, record);

                if (fields.Count > 0)
                    changes.Add(new RecordChange(name, record.Index, ChangeKind.Changed, Short(b, record), fields));
            }
        }

        return changes;
    }

    private static List<string> ChangedFields(RawTable a, RawRecord old, RawTable b, RawRecord now)
    {
        List<string> fields = [];

        foreach (string column in a.Columns.Concat(b.Columns).Select(x => x.Name).Distinct())
        {
            string before = RawDatabase.ValueText(a.Value(old, column));
            string after = RawDatabase.ValueText(b.Value(now, column));

            if (before == after) continue;

            fields.Add($"{column}: {Trim(before)} -> {Trim(after)}");
        }

        return fields;
    }

    private static string Short(RawTable table, RawRecord record) => Trim(ReferenceCatalog.Identity(table, record));

    private static string Trim(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 60 ? text : text[..57] + "...";
    }
}
