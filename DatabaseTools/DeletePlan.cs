using System.Reflection;
using MirDB;

namespace Zircon.DatabaseTools;

/// <summary>
/// What deleting some records would do, worked out before anything is touched. A plan with blockers can't be run.
/// </summary>
public sealed class DeletePlan
{
    private const int MaxListed = 8;

    /// <summary>Everything that would go, children before their parents.</summary>
    public IReadOnlyList<DBObject> Records { get; }
    public IReadOnlyList<string> Blockers { get; }
    public bool Allowed => Blockers.Count == 0 && Records.Count > 0;

    private readonly Session _session;

    public DeletePlan(Session session, IEnumerable<DBObject> records)
    {
        _session = session;

        List<DBObject> order = [];
        HashSet<DBObject> all = [];
        List<string> blockers = [];

        foreach (DBObject record in records)
            Collect(record, all, order, blockers);

        AddReferences(all, blockers);

        Records = order;
        Blockers = blockers;
    }

    public string Summary()
    {
        return string.Join(", ", Records.GroupBy(x => x.GetType()).Select(x => $"{x.Count()} {TypeModel.Of(x.Key).Caption}"));
    }

    private static void Collect(DBObject record, HashSet<DBObject> all, List<DBObject> order, List<string> blockers)
    {
        if (record == null || !all.Add(record)) return;

        TypeModel model = TypeModel.Of(record.GetType());

        if (!model.Editable)
            blockers.Add($"{model.Caption} can't be edited here.");

        if (record is Library.SystemModels.CurrencyInfo { Type: not Library.CurrencyType.Other } currency)
            blockers.Add($"{currency.Name} is the {currency.Type} currency, which the server needs.");

        foreach (ChildModel children in model.Children)
        {
            List<DBObject> list = children.Get(record);
            if (list.Count == 0) continue;

            if (children.Owned)
                foreach (DBObject child in list) Collect(child, all, order, blockers);
            else
                blockers.Add($"{Profile.Name(record)} still has {list.Count} {children.Caption}: {Names(list)}");
        }

        order.Add(record);
    }

    private void AddReferences(HashSet<DBObject> all, List<string> blockers)
    {
        if (all.Count == 0) return;

        HashSet<Type> targets = [.. all.Select(x => x.GetType())];

        foreach (Type owner in _session.GetRecordTypes(true))
        {
            TypeModel model = TypeModel.Of(owner);
            FieldModel[] links = model.StoredFields.Where(x => x.Kind == FieldKind.Link && targets.Contains(x.Type)).ToArray();
            if (links.Length == 0) continue;

            List<DBObject> records = _session.GetRecords(owner);

            foreach (FieldModel link in links)
            {
                List<DBObject> users = records.Where(x => !all.Contains(x) && link.Get(x) is DBObject target && all.Contains(target)).ToList();
                if (users.Count == 0) continue;

                //Already reported as a child list.
                if (users.All(x => IsListedChild(link, x))) continue;

                blockers.Add($"Used as {link.Caption} by {users.Count} {model.Caption}: {Names(users)}");
            }
        }

        foreach (string blocker in PlainNumberUsers(all)) blockers.Add(blocker);
    }

    private static bool IsListedChild(FieldModel link, DBObject child)
    {
        DBObject parent = (DBObject)link.Get(child);
        return TypeModel.Of(parent.GetType()).Children.Any(x => !x.Owned && x.ChildType == child.GetType() && x.ParentLink.Name == link.Name);
    }

    /// <summary>Loot boxes and bundles are found through the shape number of their item.</summary>
    private IEnumerable<string> PlainNumberUsers(HashSet<DBObject> all)
    {
        List<DBObject> items = null;

        foreach (DBObject target in all.Where(x => x is Library.SystemModels.LootBoxInfo or Library.SystemModels.BundleInfo))
        {
            items ??= _session.GetRecords(typeof(Library.SystemModels.ItemInfo));
            Library.ItemType type = target is Library.SystemModels.LootBoxInfo ? Library.ItemType.LootBox : Library.ItemType.Bundle;

            List<DBObject> users = items.Where(x => x is Library.SystemModels.ItemInfo item && item.ItemType == type && item.Shape == target.Index && !all.Contains(x)).ToList();

            if (users.Count > 0)
                yield return $"Opened by the item{(users.Count == 1 ? "" : "s")} {Names(users)}";
        }
    }

    private static string Names(List<DBObject> records)
    {
        string text = string.Join(", ", records.Take(MaxListed).Select(Profile.Name));
        return records.Count > MaxListed ? $"{text} and {records.Count - MaxListed} more" : text;
    }

    /// <summary>
    /// Deletes the records. If this throws, the session can't be trusted any more and has to be reopened.
    /// </summary>
    public void Run()
    {
        if (!Allowed) throw new InvalidOperationException("These records can't be deleted: " + string.Join(" ", Blockers));

        foreach (DBObject record in Records)
        {
            //Deleting follows links marked as owned, even upwards: deleting a castle would delete its map.
            foreach (FieldModel link in TypeModel.Of(record.GetType()).StoredFields.Where(x => x.Kind == FieldKind.Link))
                if (link.Property.GetCustomAttribute<AssociationAttribute>() is { Aggregate: true } && link.Get(record) != null)
                    link.Property.SetValue(record, null);

            record.Delete();
        }

        HashSet<DBObject> gone = [.. Records];

        foreach (Type type in _session.GetRecordTypes(true))
        {
            FieldModel[] links = TypeModel.Of(type).StoredFields.Where(x => x.Kind == FieldKind.Link).ToArray();

            foreach (DBObject record in _session.GetRecords(type))
            {
                if (gone.Contains(record))
                    throw new InvalidDataException($"{type.Name} #{record.Index} was deleted but is still in the table.");

                foreach (FieldModel link in links)
                    if (link.Get(record) is DBObject target && gone.Contains(target))
                        throw new InvalidDataException($"{type.Name} #{record.Index} still points at a deleted record.");
            }
        }
    }
}
