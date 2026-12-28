using Library;
using Library.SystemModels;
using MirDB;

namespace Zircon.DatabaseTools;

/// <param name="Suggested">False for a fix that could be unwanted, so it isn't ticked to begin with.</param>
public sealed record Repair(string Description, Action Apply, bool Suggested = true);

/// <summary>
/// The old editor made these changes by itself whenever certain screens were opened. Here they are listed first and only
/// happen when asked for.
/// </summary>
public static class Repairs
{
    public static List<Repair> Find(Session session)
    {
        List<Repair> repairs = [];

        FindCurrencies(session, repairs);
        FindMapRates(session, repairs);

        CurrencyInfo gold = Currency(session, CurrencyType.Gold);

        foreach (CompanionInfo companion in session.GetCollection<CompanionInfo>().Binding.Where(x => x.Currency == null))
            if (gold != null)
                repairs.Add(new Repair($"The companion {Profile.Name(companion)} has no currency. Use {gold.Name}.", () => companion.Currency = gold));

        return repairs;
    }

    private static CurrencyInfo Currency(Session session, CurrencyType type)
    {
        return session.GetCollection<CurrencyInfo>().Binding.FirstOrDefault(x => x.Type == type);
    }

    private static void FindCurrencies(Session session, List<Repair> repairs)
    {
        (CurrencyType Type, string Name, string Short, CurrencyCategory Category, string Item, int Image, bool CanDrop)[] wanted =
        [
            (CurrencyType.Gold, "Gold", "Gold", CurrencyCategory.Basic, "Gold", 121, true),
            (CurrencyType.GameGold, "Game Gold", "GG", CurrencyCategory.Other, null, 0, false),
            (CurrencyType.HuntGold, "Hunt Gold", "HG", CurrencyCategory.Other, null, 0, false),
            (CurrencyType.FP, "Fame Point", "FP", CurrencyCategory.Player, "Fame Point", 4010, false),
            (CurrencyType.CP, "Contribution Point", "CP", CurrencyCategory.Player, "Contribution Point", 4012, false)
        ];

        foreach (var want in wanted)
        {
            CurrencyInfo currency = Currency(session, want.Type);

            if (currency == null)
            {
                repairs.Add(new Repair($"The {want.Name} currency is missing. Add it.", () =>
                {
                    CurrencyInfo added = session.GetCollection<CurrencyInfo>().CreateNewObject();
                    added.Name = want.Name;
                    added.Abbreviation = want.Short;
                    added.Type = want.Type;
                    added.Category = want.Category;
                    if (want.Item != null) added.DropItem = FindOrAddItem(session, want.Item, want.Image, want.CanDrop);
                }));
                continue;
            }

            if (string.IsNullOrEmpty(currency.Abbreviation))
                repairs.Add(new Repair($"{currency.Name} has no abbreviation. Use {want.Short}.", () => currency.Abbreviation = want.Short));

            if (want.Type == CurrencyType.Gold && currency.DropItem == null)
                repairs.Add(new Repair("Gold has no item, so it can't drop. Link the Gold item.", () => currency.DropItem = FindOrAddItem(session, want.Item, want.Image, want.CanDrop)));

            if (want.Type == CurrencyType.Gold && currency.Images.Count == 0)
                repairs.Add(new Repair("Gold has no pictures for different amounts. Add the usual eight.", () => AddGoldImages(session, currency)));
        }

        foreach (CurrencyInfo currency in session.GetCollection<CurrencyInfo>().Binding.Where(x => x.DropItem != null && x.DropItem.ItemType != ItemType.Currency))
            repairs.Add(new Repair($"{currency.DropItem.ItemName} is used by {currency.Name} but isn't a currency item. Change item #{currency.DropItem.Index} to one.", () => currency.DropItem.ItemType = ItemType.Currency, false));
    }

    private static ItemInfo FindOrAddItem(Session session, string name, int image, bool canDrop)
    {
        //Something else can have the same name, and players may own it. Only a real currency item will do.
        ItemInfo item = session.GetCollection<ItemInfo>().Binding.FirstOrDefault(x => x.ItemName == name && x.ItemType == ItemType.Currency);
        if (item != null) return item;

        item = session.GetCollection<ItemInfo>().CreateNewObject();
        item.ItemName = name;
        item.ItemType = ItemType.Currency;
        item.StackSize = 25000;
        item.Image = image;
        item.SellRate = 0;
        item.CanDrop = canDrop;
        return item;
    }

    private static void AddGoldImages(Session session, CurrencyInfo gold)
    {
        (int Image, int Amount)[] images = [(120, 0), (121, 100), (122, 200), (123, 500), (124, 1000), (125, 1000000), (126, 5000000), (127, 10000000)];

        foreach ((int image, int amount) in images)
        {
            CurrencyInfoImage added = session.GetCollection<CurrencyInfoImage>().CreateNewObject();
            added.Image = image;
            added.Amount = amount;
            added.Currency = gold;
        }
    }

    private static void FindMapRates(Session session, List<Repair> repairs)
    {
        (string Field, Stat Stat)[] rates =
        [
            (nameof(MapInfo.MonsterHealth), Stat.MonsterHealth), (nameof(MapInfo.MonsterDamage), Stat.MonsterDamage),
            (nameof(MapInfo.DropRate), Stat.MonsterDrop), (nameof(MapInfo.ExperienceRate), Stat.MonsterExperience),
            (nameof(MapInfo.GoldRate), Stat.MonsterGold), (nameof(MapInfo.MaxMonsterHealth), Stat.MaxMonsterHealth),
            (nameof(MapInfo.MaxMonsterDamage), Stat.MaxMonsterDamage), (nameof(MapInfo.MaxDropRate), Stat.MaxMonsterDrop),
            (nameof(MapInfo.MaxExperienceRate), Stat.MaxMonsterExperience), (nameof(MapInfo.MaxGoldRate), Stat.MaxMonsterGold)
        ];

        foreach (MapInfo map in session.GetCollection<MapInfo>().Binding)
            foreach ((string field, Stat stat) in rates)
            {
                System.Reflection.PropertyInfo property = typeof(MapInfo).GetProperty(field);
                if ((int)property.GetValue(map) is not (var amount and not 0)) continue;

                repairs.Add(new Repair($"{map.ServerDescription} still uses the old {TypeModel.Words(field)} field ({amount}). Move it to Buff Stats.", () =>
                {
                    MapInfoStat added = session.GetCollection<MapInfoStat>().CreateNewObject();
                    added.Stat = stat;
                    added.Amount = amount;
                    added.Map = map;
                    property.SetValue(map, 0);
                }));
            }
    }
}
