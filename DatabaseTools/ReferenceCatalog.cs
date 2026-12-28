using System.Reflection;
using Library;
using Library.SystemModels;
using MirDB;
using Server.DBModels;

namespace Zircon.DatabaseTools;

/// <summary>A stored field that holds the index of another record.</summary>
public sealed record LinkField(string Owner, string Column, string Target, Func<RawTable, RawRecord, int> Read)
{
    public string Name => $"{Owner}.{Column}";
}

/// <summary>
/// Every place one record points at another, including the ones the database doesn't know about because they are
/// stored as plain numbers.
/// </summary>
public static class ReferenceCatalog
{
    public static readonly Assembly SystemAssembly = typeof(ItemInfo).Assembly;
    public static readonly Assembly ServerAssembly = typeof(AccountInfo).Assembly;
    public static readonly Assembly[] Assemblies = [SystemAssembly, ServerAssembly];

    public static readonly IReadOnlyDictionary<string, Type> Types = Assemblies
        .SelectMany(x => x.GetTypes())
        .Where(x => x.IsSubclassOf(typeof(DBObject)))
        .ToDictionary(x => x.Name);

    public static bool IsPlayerData(Type type) => type.GetCustomAttribute<UserObjectAttribute>() != null;

    /// <summary>Numbers that are really links. A new one upstream has to be added here.</summary>
    private static readonly LinkField[] PlainNumbers =
    [
        Plain(nameof(CharacterBeltLink), nameof(CharacterBeltLink.LinkInfoIndex), nameof(ItemInfo)),
        Plain(nameof(AutoPotionLink), nameof(AutoPotionLink.LinkInfoIndex), nameof(ItemInfo)),
        Plain(nameof(BuffInfo), nameof(BuffInfo.ItemIndex), nameof(ItemInfo)),
        Plain(nameof(AuctionHistoryInfo), nameof(AuctionHistoryInfo.Info), nameof(ItemInfo)),
        Plain(nameof(AuctionHistoryInfo), nameof(AuctionHistoryInfo.PartIndex), nameof(ItemInfo)),
        Plain(nameof(CharacterInfo), nameof(CharacterInfo.Fame), nameof(FameInfo)),

        //An item part remembers which item it is a part of in a stat.
        When(nameof(UserItemStat), nameof(UserItemStat.Amount), nameof(ItemInfo), nameof(UserItemStat.Stat), (int)Stat.ItemIndex),

        //Loot boxes and bundles find their contents through the item's shape.
        When(nameof(ItemInfo), nameof(ItemInfo.Shape), nameof(LootBoxInfo), nameof(ItemInfo.ItemType), (int)ItemType.LootBox),
        When(nameof(ItemInfo), nameof(ItemInfo.Shape), nameof(BundleInfo), nameof(ItemInfo.ItemType), (int)ItemType.Bundle)
    ];

    public static readonly IReadOnlyList<LinkField> Links = Types.Values
        .SelectMany(type => new DBMapping(Assemblies, type).Properties
            .Where(x => x.Property.PropertyType.IsSubclassOf(typeof(DBObject)))
            .Select(x => Plain(type.Name, x.PropertyName, x.Property.PropertyType.Name)))
        .Concat(PlainNumbers)
        .ToArray();

    /// <summary>Links from anywhere to game data.</summary>
    public static readonly IReadOnlyList<LinkField> LinksToGameData = Links.Where(x => !IsPlayerData(Types[x.Target])).ToArray();

    private static readonly Dictionary<(string, string), string> Targets = Links.Where(x => !IsPlainNumber(x)).ToDictionary(x => (x.Owner, x.Column), x => x.Target);

    /// <summary>The table a stored link points into, or null if the field isn't a link.</summary>
    public static string LinkTarget(string table, string column) => Targets.GetValueOrDefault((table, column));

    public static bool IsPlainNumber(LinkField link) => Array.IndexOf(PlainNumbers, link) >= 0;

    private static LinkField Plain(string owner, string column, string target)
    {
        return new LinkField(owner, column, target, (table, record) => ToInt(table.Value(record, column)));
    }

    private static LinkField When(string owner, string column, string target, string testColumn, int testValue)
    {
        return new LinkField(owner, column, target, (table, record) =>
            ToInt(table.Value(record, testColumn)) == testValue ? ToInt(table.Value(record, column)) : 0);
    }

    private static int ToInt(object value) => value switch
    {
        null => 0,
        int i => i,
        _ => Convert.ToInt32(value)
    };

    /// <summary>The fields that tell a person which record this is, or every field if none are marked.</summary>
    public static int[] IdentityColumns(RawTable table)
    {
        int[] marked = Types.TryGetValue(table.Name, out Type type)
            ? type.GetProperties().Where(x => x.GetCustomAttribute<IsIdentityAttribute>() != null).Select(x => table.ColumnIndex(x.Name)).Where(x => x >= 0).ToArray()
            : [];

        return marked.Length > 0 ? marked : Enumerable.Range(0, table.Columns.Count).Where(x => table.Columns[x].Name != nameof(DBObject.Index)).ToArray();
    }

    public static string Identity(RawTable table, RawRecord record) => record == null ? null : table.Identity(record);
}
