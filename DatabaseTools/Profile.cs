using Library;
using Library.SystemModels;
using MirDB;
using Server.Envir.Events;

namespace Zircon.DatabaseTools;

public sealed record TableGroup(string Name, Type[] Types);

/// <summary>
/// What the code can't work out about a table by looking at it: where it belongs in the menu, which fields matter most,
/// and which values make sense together. A table that isn't listed here still shows up, read-only.
/// </summary>
public static class Profile
{
    public static readonly TableGroup[] Groups =
    [
        new("Items", [typeof(ItemInfo), typeof(ItemInfoStat), typeof(SetInfo), typeof(StoreInfo), typeof(BundleInfo), typeof(LootBoxInfo), typeof(CraftingRecipeInfo), typeof(CraftingLevelInfo), typeof(WeaponCraftStatInfo)]),
        new("Monsters", [typeof(MonsterInfo), typeof(MonsterInfoStat), typeof(DropInfo), typeof(RespawnInfo)]),
        new("NPCs and quests", [typeof(NPCInfo), typeof(NPCPage), typeof(QuestInfo), typeof(MilestoneInfo)]),
        new("Maps", [typeof(MapInfo), typeof(MapRegion), typeof(MovementInfo), typeof(SafeZoneInfo), typeof(InstanceInfo), typeof(DungeonInfo), typeof(FishingInfo), typeof(CastleInfo)]),
        new("Events", [typeof(WorldEventInfo), typeof(PlayerEventInfo), typeof(MonsterEventInfo)]),
        new("Players", [typeof(BaseStat), typeof(MagicInfo), typeof(CurrencyInfo), typeof(FameInfo), typeof(DisciplineInfo), typeof(CompanionInfo), typeof(CompanionLevelInfo), typeof(CompanionSkillInfo), typeof(HelpInfo)])
    ];

    /// <summary>Tables that are edited through their parent.</summary>
    private static readonly Type[] Children =
    [
        typeof(BundleItemInfo), typeof(CastleFlagInfo), typeof(CastleGateInfo), typeof(CastleGuardInfo), typeof(CompanionSpeech),
        typeof(CraftingIngredientInfo), typeof(CurrencyInfoImage), typeof(DungeonMapInfo), typeof(FameInfoReward), typeof(FameInfoStat),
        typeof(FishingDropInfo), typeof(GuardInfo), typeof(HelpItemInfo), typeof(HelpPageInfo), typeof(InstanceInfoStat),
        typeof(InstanceMapInfo), typeof(LootBoxItemInfo), typeof(MapInfoStat), typeof(MilestoneInfoTask), typeof(MineInfo),
        typeof(MonsterEventAction), typeof(MonsterEventInfoTriggerStat), typeof(MonsterEventTrigger), typeof(NPCAction), typeof(NPCButton),
        typeof(NPCCheck), typeof(NPCGood), typeof(NPCRequirement), typeof(NPCType), typeof(NPCValue), typeof(PlayerEventAction),
        typeof(PlayerEventInfoTriggerStat), typeof(PlayerEventTrigger), typeof(QuestRequirement), typeof(QuestReward), typeof(QuestTask),
        typeof(QuestTaskMonsterDetails), typeof(SetInfoStat), typeof(WorldEventAction), typeof(WorldEventInfoTriggerStat), typeof(WorldEventTrigger)
    ];

    /// <summary>Kept by the database itself, or only there as a base class.</summary>
    private static readonly HashSet<Type> Internal = [typeof(SystemDatabaseInfo), typeof(BaseEventAction)];

    private static readonly HashSet<Type> Editable = [.. Groups.SelectMany(x => x.Types), .. Children];

    public static bool IsInternal(Type type) => Internal.Contains(type);
    public static bool IsEditable(Type type) => Editable.Contains(type);
    public static bool IsKnown(Type type) => Editable.Contains(type) || Internal.Contains(type);

    #region Fields

    private static readonly HashSet<string> Hidden =
    [
        //Replaced by BuffStats. "Check database" converts any that are still set.
        "MapInfo.MonsterHealth", "MapInfo.MonsterDamage", "MapInfo.DropRate", "MapInfo.ExperienceRate", "MapInfo.GoldRate",
        "MapInfo.MaxMonsterHealth", "MapInfo.MaxMonsterDamage", "MapInfo.MaxDropRate", "MapInfo.MaxExperienceRate", "MapInfo.MaxGoldRate",

        //Left over from before instances had their own table. Setting it fails.
        "MapInfo.Instance"
    ];

    /// <summary>Worked out by the map viewer from the cells of the region.</summary>
    private static readonly HashSet<string> ReadOnly = ["MapRegion.Size"];

    /// <summary>Calculated values worth seeing.</summary>
    private static readonly Dictionary<Type, string[]> Calculated = new()
    {
        [typeof(DungeonInfo)] = [nameof(DungeonInfo.AverageMonsterLevel), nameof(DungeonInfo.AverageMonsterExperience)]
    };

    private static readonly HashSet<string> Percent = ["NPCGood.Rate", "CastleInfo.Discount"];
    private static readonly HashSet<string> LongText = ["NPCPage.Say", "HelpItemInfo.Content", "ItemInfo.Description", "MagicInfo.Description", "MilestoneInfo.Description", "QuestInfo.AcceptText", "QuestInfo.ProgressText", "QuestInfo.CompletedText", "QuestInfo.ArchiveText"];

    private static readonly Dictionary<string, string> Captions = new()
    {
        ["CurrencyInfo.DropItem"] = "Item",
        ["CurrencyInfo.ExchangeRate"] = "Gold Exchange Rate",
        ["InstanceInfo.SafeZoneOnly"] = "Join In Safe Zone Only",
        ["InstanceInfo.RequiredItemSingleUse"] = "Single Use Item",
        ["MineInfo.RestockTimeInMinutes"] = "Restock Time (Minutes)"
    };

    /// <summary>The order people are used to. Anything not listed follows in the order it is declared.</summary>
    private static readonly Dictionary<Type, string> Order = new()
    {
        [typeof(ItemInfo)] = "ItemName ItemType RequiredClass RequiredGender RequiredType RequiredAmount Shape ItemEffect ExteriorEffect Image Weight Durability Price StackSize SellRate StartItem CanRepair CanSell CanStore CanTrade CanDrop CanDeathDrop CanAutoPot Rarity Description Set BuffIcon PartCount",
        [typeof(MonsterInfo)] = "MonsterName Image AI Level Experience ViewRange CoolEye AttackDelay MoveDelay IsBoss Undead CanPush CanTame Flag FaceImage",
        [typeof(DropInfo)] = "Monster Item Chance Amount DropSet PartOnly EasterEvent",
        [typeof(RespawnInfo)] = "Monster Region Delay Count DropSet EventSpawn Announce EasterEventChance RespawnIndex",
        [typeof(NPCInfo)] = "Region NPCName Image EntryPage FaceImage Category MapIcon GoodsIndex",
        [typeof(NPCPage)] = "Description DialogType Say SuccessPage Arguments Currency",
        [typeof(MapInfo)] = "FileName Description MiniMap Light Fight RequiredClass AllowRT CanHorse AllowTT SkillDelay ReconnectMap MinimumLevel MaximumLevel CanMine CanAutoPath Music CanMarriageRecall Weather Background",
        [typeof(MapRegion)] = "Map Description RegionType Size",
        [typeof(MovementInfo)] = "SourceRegion DestinationRegion Icon NeedItem NeedSpawn NeedInstance NeedHole Effect RequiredClass SkipValidation",
        [typeof(MagicInfo)] = "Name Magic School Property RequiredClass Icon BaseCost LevelCost MinBasePower MaxBasePower MinLevelPower MaxLevelPower NeedLevel1 NeedLevel2 NeedLevel3 Experience1 Experience2 Experience3 Delay Description",
        [typeof(CastleInfo)] = "Name Map StartTime Duration CastleRegion ObjectiveRegion AttackSpawnRegion Item Monster Discount"
    };

    public static bool IsHidden(Type type, string field) => Hidden.Contains($"{type.Name}.{field}");
    public static bool IsReadOnly(Type type, string field) => field == nameof(DBObject.Index) || ReadOnly.Contains($"{type.Name}.{field}");
    public static bool IsPercent(Type type, string field) => Percent.Contains($"{type.Name}.{field}");
    public static bool IsLongText(Type type, string field) => LongText.Contains($"{type.Name}.{field}");
    public static string Caption(Type type, string field) => Captions.GetValueOrDefault($"{type.Name}.{field}");
    public static string[] CalculatedFields(Type type) => Calculated.GetValueOrDefault(type, []);
    public static string[] FieldOrder(Type type) => Order.TryGetValue(type, out string order) ? order.Split(' ') : [];

    #endregion

    #region Names

    public static string Name(DBObject ob)
    {
        return ob switch
        {
            null => "",
            MapInfo x => x.ServerDescription,
            MapRegion x => x.ServerDescription,
            NPCInfo x => $"{x.NPCName} ({x.RegionName})",
            RespawnInfo x => $"{x.MonsterName} at {x.RegionName}",
            CompanionInfo x => x.MonsterInfo?.MonsterName,
            StoreInfo x => x.Item?.ItemName,
            DropInfo x => $"{x.Monster?.MonsterName} drops {x.Item?.ItemName}",
            _ => TypeModel.Of(ob.GetType()).IdentityName(ob)
        } is { Length: > 0 } name ? name : $"{ob.GetType().Name} #{ob.Index}";
    }

    #endregion

    #region Which records and values fit

    private static readonly EventInfoHandler Events = new();

    /// <summary>Whether a record makes sense in a link field. Null means it does.</summary>
    public static string LinkProblem(Type owner, string field, DBObject target, Func<string, object> read)
    {
        switch (target)
        {
            case MapRegion region:
                RegionType[] allowed = AllowedRegions(owner, field);

                if (allowed != null && !allowed.Contains(region.RegionType))
                    return $"The region '{region.ServerDescription}' is for {region.RegionType}. This needs {string.Join(" or ", allowed)}.";

                if (owner == typeof(MineInfo) && region.Map != read(nameof(MineInfo.Map)) as MapInfo)
                    return "Mining regions must be on the same map.";
                break;

            case MonsterInfo monster when owner == typeof(CastleInfo) || owner == typeof(CastleFlagInfo) || owner == typeof(CastleGateInfo) || owner == typeof(CastleGuardInfo):
                if (monster.Flag != MonsterFlag.CastleObjective && monster.Flag != MonsterFlag.CastleDefense)
                    return $"{monster.MonsterName} isn't a castle objective or defence.";
                break;

            case ItemInfo item when owner == typeof(CurrencyInfo) && field == nameof(CurrencyInfo.DropItem):
                if (item.ItemType != ItemType.Currency)
                    return $"{item.ItemName} isn't a currency item.";
                break;

            case MapInfo map when owner == typeof(DungeonMapInfo) && field == nameof(DungeonMapInfo.Map):
                if (map.DungeonMap != null && map.DungeonMap.Dungeon != read(nameof(DungeonMapInfo.Dungeon)) as DungeonInfo)
                    return $"{map.ServerDescription} already belongs to {map.DungeonMap.Dungeon?.Name}.";
                break;
        }

        return null;
    }

    private static RegionType[] AllowedRegions(Type owner, string field)
    {
        if (owner == typeof(RespawnInfo)) return [RegionType.None, RegionType.Spawn, RegionType.SpawnConnection];
        if (owner == typeof(NPCInfo)) return [RegionType.None, RegionType.Npc];
        if (owner == typeof(FishingInfo)) return [RegionType.None, RegionType.Spawn];
        if (owner == typeof(MovementInfo)) return [RegionType.None, RegionType.Connection, RegionType.SpawnConnection];
        if (owner == typeof(MilestoneInfoTask)) return [RegionType.None, RegionType.Area];
        if (owner.Name.Contains("Event") && field.StartsWith("Region")) return [RegionType.None, RegionType.Area];

        return null;
    }

    /// <summary>The choices for an enum field, or null for all of them.</summary>
    public static IReadOnlyCollection<object> AllowedValues(Type owner, string field)
    {
        if (field != nameof(BaseEventAction.Type)) return null;

        if (owner == typeof(WorldEventAction)) return Events.GetWorldEventActions().Cast<object>().ToArray();
        if (owner == typeof(PlayerEventAction)) return Events.GetPlayerEventActions().Cast<object>().ToArray();
        if (owner == typeof(MonsterEventAction)) return Events.GetMonsterEventActions().Cast<object>().ToArray();

        return null;
    }

    /// <summary>
    /// Checks a whole record as it would be after an edit. <paramref name="self"/> is null for a new record.
    /// </summary>
    public static string RecordProblem(Session session, Type type, DBObject self, Func<string, object> read)
    {
        if (type == typeof(CurrencyInfo))
        {
            CurrencyType wanted = (CurrencyType)(read(nameof(CurrencyInfo.Type)) ?? CurrencyType.Other);

            if (self is CurrencyInfo currency && currency.Type != CurrencyType.Other && currency.Type != wanted)
                return $"{currency.Name} has to stay the {currency.Type} currency. The server and every account depend on it.";

            if (wanted != CurrencyType.Other && session.GetCollection<CurrencyInfo>().Binding.Any(x => x != self && x.Type == wanted))
                return $"There is already a {wanted} currency.";

            if (wanted == CurrencyType.Gold && read(nameof(CurrencyInfo.DropItem)) == null)
                return "The Gold currency needs an item.";
        }

        if (type == typeof(ItemInfo) && self is ItemInfo old && old.ItemType == ItemType.Currency
            && !Equals(read(nameof(ItemInfo.ItemType)), ItemType.Currency)
            && session.GetCollection<CurrencyInfo>().Binding.Any(x => x.DropItem == old))
            return $"{old.ItemName} is used by a currency, so it has to stay a currency item.";

        if (type == typeof(DungeonMapInfo))
        {
            if (read(nameof(DungeonMapInfo.Map)) is not MapInfo map)
                return "A dungeon map needs a map.";

            if (session.GetCollection<DungeonMapInfo>().Binding.FirstOrDefault(x => x != self && x.Map == map) is { } duplicate)
                return $"{map.ServerDescription} already belongs to {duplicate.Dungeon?.Name}.";
        }

        if (type == typeof(CraftingIngredientInfo))
        {
            (CraftingRecipeInfo Recipe, IEnumerable<CraftingIngredientInfo> List)[] designs = new[]
            {
                (Recipe: read(nameof(CraftingIngredientInfo.Design1Recipe)) as CraftingRecipeInfo, Design: 1),
                (Recipe: read(nameof(CraftingIngredientInfo.Design2Recipe)) as CraftingRecipeInfo, Design: 2),
                (Recipe: read(nameof(CraftingIngredientInfo.Design3Recipe)) as CraftingRecipeInfo, Design: 3)
            }.Where(x => x.Recipe != null).Select(x => (x.Recipe, x.Design switch
            {
                1 => x.Recipe.Design1Ingredients,
                2 => x.Recipe.Design2Ingredients,
                _ => (IEnumerable<CraftingIngredientInfo>)x.Recipe.Design3Ingredients
            })).ToArray();

            if (designs.Length > 1)
                return "An ingredient can only belong to one design.";

            if (designs.Length == 1)
            {
                List<CraftingIngredientInfo> others = designs[0].List.Where(x => x != self).ToList();

                if (others.Count >= 5)
                    return "A crafting design can have at most five ingredients.";

                if (read(nameof(CraftingIngredientInfo.Item)) is ItemInfo item && others.Any(x => x.Item == item))
                    return $"{item.ItemName} is already in this design.";
            }
        }

        if (type == typeof(SafeZoneInfo))
        {
            bool needed = !Equals(read(nameof(SafeZoneInfo.StartClass)) ?? RequiredClass.None, RequiredClass.None) || Equals(read(nameof(SafeZoneInfo.RedZone)), true);

            if (needed && (read(nameof(SafeZoneInfo.Region)) as MapRegion)?.Map == null)
                return "A safe zone where players start or respawn needs a region on a map. Without it the server can't start.";
        }

        if (type == typeof(MapRegion) && self is MapRegion home && home.SafeZones.Count > 0 && read(nameof(MapRegion.Map)) == null)
            return "This region is a safe zone, so it has to be on a map.";

        if (type == typeof(MapRegion) && self is MapRegion region && read(nameof(MapRegion.Map)) as MapInfo != region.Map && region.Size > 0)
            return "This region already has cells drawn on its map. Make a new region instead.";

        return null;
    }

    #endregion

    #region Deleting

    /// <summary>
    /// Child lists that hold records with a life of their own. They have to be moved or deleted first, so that deleting a
    /// map can't quietly take its NPCs, spawns and quests with it.
    /// </summary>
    private static readonly HashSet<string> Independent =
    [
        "MapInfo.Regions", "MapInfo.Castles",
        "MapRegion.SourceMovements", "MapRegion.DestinationMovements", "MapRegion.NPCs", "MapRegion.Respawns",
        "MapRegion.SafeZones", "MapRegion.BindSafeZones", "MapRegion.QuestTasks",
        "MonsterInfo.Events", "MonsterInfo.QuestDetails",
        "NPCInfo.StartQuests", "NPCInfo.FinishQuests", "SetInfo.Items"
    ];

    /// <summary>Whether the records in this list are deleted together with their parent.</summary>
    public static bool IsOwned(Type parent, string list) => !Independent.Contains($"{parent.Name}.{list}");

    #endregion
}
