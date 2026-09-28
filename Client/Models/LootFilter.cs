using Client.Envir;
using Client.Scenes;
using Library;
using Library.SystemModels;

namespace Client.Models
{
    /// <summary>
    /// Which ground items to show, from the toggles at the bottom of the Ctrl+F filter panel.
    ///
    /// A hidden item is not drawn, has no name label, is left out of a pile's loot list and cannot be
    /// hovered - and the pickup key skips it (MapControl.EnqueuePickUp). It is still on the ground
    /// and still the server's; nothing here changes what can be picked up by other means.
    ///
    /// Never hidden, whatever the toggles say: anything named in the highlight list above the
    /// toggles (the player asked for it by name), and anything outside the groups below - quest and
    /// system items, companion items, poison, amulets and the like - so nothing important vanishes.
    ///
    /// Gear is grouped by item type, class restriction and rarity rather than by DC/MC/SC: an item
    /// can carry several of those stats, a random roll can add one, and much gear has none of them.
    /// </summary>
    internal static class LootFilter
    {
        /// <summary>Bumped on every toggle, so cached per-cell loot lists know to rebuild.</summary>
        public static int Version { get; private set; }

        public static void Changed() => Version++;

        /// <summary>True when any toggle is off; when all are on nothing is hidden and the pickup key
        /// behaves exactly as it always has.</summary>
        public static bool Active =>
            !(Config.LootShowWeapons && Config.LootShowArmour && Config.LootShowJewellery &&
              Config.LootShowOtherClassGear && Config.LootShowCommonGear && Config.LootShowPotions &&
              Config.LootShowScrolls && Config.LootShowBooks && Config.LootShowMaterials &&
              Config.LootShowGold);

        public static bool Hidden(ItemObject item)
        {
            ItemInfo info = item?.Item?.Info;
            if (info == null || !Active) return false;

            if (ItemHighlights.Contains(item.Name)) return false;

            if (info == Globals.GoldInfo) return !Config.LootShowGold;

            switch (info.ItemType)
            {
                case ItemType.Weapon:
                    return !Config.LootShowWeapons || HiddenGear(info);

                case ItemType.Armour:
                case ItemType.Helmet:
                case ItemType.Shield:
                case ItemType.Shoes:
                case ItemType.Torch:
                    return !Config.LootShowArmour || HiddenGear(info);

                case ItemType.Necklace:
                case ItemType.Bracelet:
                case ItemType.Ring:
                case ItemType.Emblem:
                    return !Config.LootShowJewellery || HiddenGear(info);

                case ItemType.Consumable:
                case ItemType.Meat:
                case ItemType.Flower:
                case ItemType.CompanionFood:
                    return !Config.LootShowPotions;

                case ItemType.Scroll:
                    return !Config.LootShowScrolls;

                case ItemType.Book:
                    return !Config.LootShowBooks;

                case ItemType.Ore:
                case ItemType.DarkStone:
                case ItemType.RefineSpecial:
                case ItemType.ItemPart:
                    return !Config.LootShowMaterials;

                default:
                    return false;
            }
        }

        /// <summary>The gear-wide toggles: other classes' gear, and plain (Common) gear.</summary>
        private static bool HiddenGear(ItemInfo info)
        {
            if (!Config.LootShowCommonGear && info.Rarity == Rarity.Common) return true;

            if (!Config.LootShowOtherClassGear)
            {
                RequiredClass mine = ClassFlag(GameScene.Game?.User?.Class);
                if (mine != RequiredClass.None && (info.RequiredClass & mine) == 0) return true;
            }

            return false;
        }

        private static RequiredClass ClassFlag(MirClass? mirClass)
        {
            switch (mirClass)
            {
                case MirClass.Warrior: return RequiredClass.Warrior;
                case MirClass.Wizard: return RequiredClass.Wizard;
                case MirClass.Taoist: return RequiredClass.Taoist;
                case MirClass.Assassin: return RequiredClass.Assassin;
                default: return RequiredClass.None;
            }
        }
    }
}
