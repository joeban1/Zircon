using Library;
using Library.SystemModels;
using MirDB;

namespace Zircon.DatabaseTools;

public sealed class CheckReport
{
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Notes { get; } = [];

    public bool Passed => Errors.Count == 0;

    public IEnumerable<string> Lines()
    {
        foreach (string line in Notes) yield return "  note   " + line;
        foreach (string line in Warnings) yield return "  WARN   " + line;
        foreach (string line in Errors) yield return "  ERROR  " + line;
        yield return Passed ? "RESULT: PASS" : $"RESULT: FAIL ({Errors.Count} problem{(Errors.Count == 1 ? "" : "s")})";
    }
}

/// <summary>
/// Decides whether a new System.db is safe to put on the server. Works on the stored bytes, because loading the files
/// the normal way hides exactly the damage this is looking for.
/// </summary>
public static class PublishCheck
{
    private const int ExamplesPerProblem = 5;

    /// <param name="current">The System.db the server uses now.</param>
    /// <param name="candidate">The one to publish.</param>
    /// <param name="players">The matching Users.db, or null to check the game data alone.</param>
    /// <param name="strict">For a server that is about to get this data for the first time: nothing is excused as having been broken before.</param>
    /// <param name="configLinks">Links kept in Server.ini, such as the Mystery Ship region.</param>
    public static CheckReport Run(RawDatabase current, RawDatabase candidate, RawDatabase players,
        IEnumerable<(string Name, string Target, int Index)> configLinks = null, bool strict = false)
    {
        CheckReport report = new();

        CheckStructure(current, candidate, report);
        CheckIndexes(current, candidate, report);
        CheckCurrencies(current, candidate, report);
        CheckLinks(candidate, current, candidate, "game data", report);

        if (players == null)
            report.Warnings.Add("Player data was not checked.");
        else
        {
            CheckKnown(players, report);
            CheckLinks(players, current, candidate, "player data", report, strict);
        }

        foreach ((string name, string target, int index) in configLinks ?? [])
            CheckTarget($"Server.ini {name}", target, index, current, candidate, report, new Dictionary<string, int>());

        List<RecordChange> changes = DatabaseDiff.Compare(current, candidate);
        report.Notes.Add($"{changes.Count(x => x.Kind == ChangeKind.Added)} added, {changes.Count(x => x.Kind == ChangeKind.Changed)} changed, {changes.Count(x => x.Kind == ChangeKind.Removed)} removed.");

        return report;
    }

    private static void CheckStructure(RawDatabase current, RawDatabase candidate, CheckReport report)
    {
        foreach (RawTable old in current.Tables.Where(x => x.Records.Count > 0))
        {
            RawTable now = candidate.Table(old.Name);

            if (now == null)
            {
                report.Errors.Add($"The whole table {old.Name} ({old.Records.Count} records) is missing.");
                continue;
            }

            if (now.Records.Count == 0)
                report.Errors.Add($"The table {old.Name} had {old.Records.Count} records and is now empty.");

            foreach (RawColumn column in old.Columns.Where(x => now.ColumnIndex(x.Name) < 0))
                report.Errors.Add($"The field {old.Name}.{column.Name} is missing. The editor is older than the server's database.");
        }

        CheckKnown(candidate, report);
    }

    private static void CheckKnown(RawDatabase database, CheckReport report)
    {
        foreach (RawTable table in database.Tables.Where(x => x.Records.Count > 0))
        {
            //The full name has to match too. The server skips a table it can't place, and then deletes whatever used it.
            if (!ReferenceCatalog.Types.TryGetValue(table.Name, out Type type) || type.FullName != table.TypeName)
            {
                report.Errors.Add($"This version of the server doesn't know the table {table.Name} and would drop it.");
                continue;
            }

            List<DBValue> stored = new DBMapping(ReferenceCatalog.Assemblies, type).Properties;
            HashSet<string> known = [.. stored.Select(x => x.PropertyName)];

            foreach (DBValue value in stored)
                if (table.Columns.FirstOrDefault(x => x.Name == value.PropertyName) is { } column && column.Type != value.PropertyType)
                    report.Errors.Add($"{table.Name}.{column.Name} is stored as {column.Type.Name}, but this version of the server expects {value.PropertyType.Name}.");

            foreach (System.Reflection.PropertyInfo property in type.GetProperties())
                if (Attribute.GetCustomAttribute(property, typeof(MigrationPropertyAttribute)) is MigrationPropertyAttribute migration)
                    known.Add(migration.PropertyName);

            foreach (RawColumn column in table.Columns.Where(x => !known.Contains(x.Name)))
                report.Errors.Add($"This version of the server doesn't know the field {table.Name}.{column.Name} and would drop it.");
        }
    }

    private static void CheckIndexes(RawDatabase current, RawDatabase candidate, CheckReport report)
    {
        foreach (RawTable table in candidate.Tables)
        {
            int previous = 0;

            foreach (RawRecord record in table.Records)
            {
                if (record.Index <= previous)
                {
                    report.Errors.Add($"{table.Name} is out of order at #{record.Index}, so the server can't look records up.");
                    break;
                }

                previous = record.Index;
            }

            if (previous > table.Counter)
                report.Errors.Add($"{table.Name} would hand out index {table.Counter + 1} again although it is in use.");

            if (current.Table(table.Name) is { } old && table.Counter < old.Counter)
                report.Errors.Add($"The index counter of {table.Name} went back from {old.Counter} to {table.Counter}.");
        }
    }

    private static void CheckCurrencies(RawDatabase current, RawDatabase candidate, CheckReport report)
    {
        RawTable table = candidate.Table(nameof(CurrencyInfo)), before = current.Table(nameof(CurrencyInfo));

        //Balances belong to a currency by its number. If two currencies swapped their type, everyone's Game Gold would
        //turn into Hunt Gold, although nothing looks missing.
        foreach (RawRecord old in before?.Records ?? [])
        {
            CurrencyType type = (CurrencyType)Convert.ToInt32(before.Value(old, nameof(CurrencyInfo.Type)));
            if (type == CurrencyType.Other) continue;

            RawRecord now = table?.Find(old.Index);

            if (now == null || Convert.ToInt32(table.Value(now, nameof(CurrencyInfo.Type))) != (int)type)
                report.Errors.Add($"Currency #{old.Index} was {type} and has to stay that. Player balances depend on it.");
        }

        foreach (CurrencyType type in new[] { CurrencyType.Gold, CurrencyType.GameGold, CurrencyType.HuntGold })
        {
            List<RawRecord> found = table?.Records.Where(x => Convert.ToInt32(table.Value(x, nameof(CurrencyInfo.Type))) == (int)type).ToList() ?? [];

            if (found.Count != 1)
                report.Errors.Add($"There must be exactly one {type} currency, but there are {found.Count}. The server needs it to start.");
            else if (type == CurrencyType.Gold && Convert.ToInt32(table.Value(found[0], nameof(CurrencyInfo.DropItem))) == 0)
                report.Errors.Add("The Gold currency has no item, so gold can't drop.");
        }
    }

    private static void CheckLinks(RawDatabase source, RawDatabase current, RawDatabase candidate, string what, CheckReport report, bool strict = false)
    {
        Dictionary<string, int> counts = new();

        foreach (LinkField link in ReferenceCatalog.LinksToGameData)
        {
            RawTable owner = source.Table(link.Owner);
            if (owner == null || owner.ColumnIndex(link.Column) < 0) continue;

            RawTable ownerBefore = ReferenceEquals(source, candidate) ? current.Table(link.Owner) : owner;

            foreach (RawRecord record in owner.Records)
            {
                int index = link.Read(owner, record);
                if (index <= 0) continue;

                //A link that was already broken before this change isn't this change's fault.
                bool alreadyBroken = ownerBefore?.Find(record.Index) is { } before
                    && link.Read(ownerBefore, before) == index
                    && current.Table(link.Target)?.Find(index) == null;

                if (alreadyBroken && !strict)
                {
                    Count(counts, link.Name + "|old", report.Warnings, $"{link.Name} already pointed at a missing {link.Target} #{index}");
                    continue;
                }

                CheckTarget($"{link.Name} (#{record.Index})", link.Target, index, current, candidate, report, counts);
            }
        }

        foreach ((string key, int count) in counts.Where(x => x.Value > ExamplesPerProblem))
            (key.EndsWith("|old") ? report.Warnings : report.Errors).Add($"... and {count - ExamplesPerProblem} more in {what}: {key.Replace("|old", "").Replace("|", " -> ")}");
    }

    private static void CheckTarget(string from, string target, int index, RawDatabase current, RawDatabase candidate,
        CheckReport report, Dictionary<string, int> counts)
    {
        if (index <= 0) return;

        RawTable before = current.Table(target), after = candidate.Table(target);
        RawRecord old = before?.Find(index), now = after?.Find(index);
        string key = from.Split(' ')[0] + "|" + target;

        if (now == null)
        {
            string name = old == null ? "" : $" ({ReferenceCatalog.Identity(before, old)})";
            Count(counts, key, report.Errors, $"{from} uses {target} #{index}{name}, which no longer exists");
            return;
        }

        if (old == null) return;

        string was = ReferenceCatalog.Identity(before, old), isNow = ReferenceCatalog.Identity(after, now);
        if (was == isNow) return;

        //Renaming a record is a normal edit. The old name turning up under another number means the numbers moved.
        bool moved = after.CountIdentity(was) > 0 && before.CountIdentity(was) == 1;

        if (moved)
            Count(counts, key + " moved", report.Errors, $"{from} uses {target} #{index}, which was '{was}' and is now '{isNow}'");
    }

    private static void Count(Dictionary<string, int> counts, string key, List<string> list, string message)
    {
        int count = counts[key] = counts.GetValueOrDefault(key) + 1;
        if (count <= ExamplesPerProblem) list.Add(message);
    }
}
