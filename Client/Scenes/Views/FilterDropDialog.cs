using Client.Controls;
using Client.Envir;
using Client.Models;
using Client.UserModels;
using Library;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace Client.Scenes.Views
{
    public class FilterDropDialog : DXWindow
    {
        public Dictionary<int, DXTextBox> DropFiltersMap = new Dictionary<int, DXTextBox>();

        public override WindowType Type => WindowType.FilterDropBox;
        public override bool CustomSize => false;
        public override bool AutomaticVisibility => false;

        public FilterDropDialog()
        {
            HasTitle = true;
            TitleLabel.Text = CEnvir.Language.FilterDialogTitle;

            SetClientSize(new Size(266, 511));

            for (int i = 0; i < 10; i++)
            {
                DXLabel filterLabel = new DXLabel
                {
                    Parent = this,
                    Text = string.Format(CEnvir.Language.FilterDialogFilterLabel, (i + 1))
                };
                filterLabel.Location = new Point(20, 50 + (10 + filterLabel.Size.Height) * i);
                DropFiltersMap[i] = new DXTextBox
                {
                    Parent = this,
                    Border = true,
                    BorderColour = Constants.PrimaryColour,
                    Location = new Point(90, filterLabel.Location.Y),
                    Size = new Size(150, 18)
                };
            }

            // Ground-loot toggles: gear on the left, everything else on the right. Each applies at once
            // (Models/LootFilter.cs); the highlight names above are always shown whatever is ticked.
            DXLabel groundLabel = new DXLabel
            {
                Parent = this,
                Text = CEnvir.Language.FilterDialogShowOnGroundLabel,
                Location = new Point(20, 316)
            };

            DXCheckBox[] gearBoxes =
            {
                LootToggle(CEnvir.Language.FilterDialogLootWeapons, () => Config.LootShowWeapons, v => Config.LootShowWeapons = v),
                LootToggle(CEnvir.Language.FilterDialogLootArmour, () => Config.LootShowArmour, v => Config.LootShowArmour = v),
                LootToggle(CEnvir.Language.FilterDialogLootJewellery, () => Config.LootShowJewellery, v => Config.LootShowJewellery = v),
                LootToggle(CEnvir.Language.FilterDialogLootCommonGear, () => Config.LootShowCommonGear, v => Config.LootShowCommonGear = v),
                LootToggle(CEnvir.Language.FilterDialogLootOtherClassGear, () => Config.LootShowOtherClassGear, v => Config.LootShowOtherClassGear = v),
            };
            DXCheckBox[] otherBoxes =
            {
                LootToggle(CEnvir.Language.FilterDialogLootPotions, () => Config.LootShowPotions, v => Config.LootShowPotions = v),
                LootToggle(CEnvir.Language.FilterDialogLootScrolls, () => Config.LootShowScrolls, v => Config.LootShowScrolls = v),
                LootToggle(CEnvir.Language.FilterDialogLootBooks, () => Config.LootShowBooks, v => Config.LootShowBooks = v),
                LootToggle(CEnvir.Language.FilterDialogLootMaterials, () => Config.LootShowMaterials, v => Config.LootShowMaterials = v),
                LootToggle(CEnvir.Language.FilterDialogLootGold, () => Config.LootShowGold, v => Config.LootShowGold = v),
            };

            // The box sits right of its label, so right-align each column on its boxes.
            int gearRight = 20;
            foreach (DXCheckBox box in gearBoxes)
                gearRight = Math.Max(gearRight, 20 + box.Size.Width);
            int top = groundLabel.Location.Y + groundLabel.Size.Height + 6;
            for (int i = 0; i < gearBoxes.Length; i++)
                gearBoxes[i].Location = new Point(gearRight - gearBoxes[i].Size.Width, top + 22 * i);
            for (int i = 0; i < otherBoxes.Length; i++)
                otherBoxes[i].Location = new Point(246 - otherBoxes[i].Size.Width, top + 22 * i);

            DXButton filterButton = new DXButton
            {
                Parent = this,
                Label = { Text = CEnvir.Language.FilterDialogSaveButtonLabel, },
                ButtonType = ButtonType.SmallButton,
                Size = new Size(80, SmallButtonHeight)
            };
            filterButton.Location = new Point(100, Size.Height - 30);
            filterButton.MouseClick += (o, e) =>
            {
                List<string> dropItems = new List<string>();
                for (int i = 0; i < 10; i++)
                {
                    dropItems.Add(DropFiltersMap[i].TextBox.Text);
                }
                Config.HighlightedItems = String.Join(",", dropItems);
                GameScene.Game.ReceiveChat(CEnvir.Language.FilterConfigSaved, MessageType.System);
            };
        }

        private DXCheckBox LootToggle(string text, Func<bool> get, Action<bool> set)
        {
            DXCheckBox box = new DXCheckBox
            {
                Label = { Text = text },
                Parent = this,
                Checked = get(),
            };
            box.CheckedChanged += (o, e) =>
            {
                set(box.Checked);
                LootFilter.Changed();
            };
            return box;
        }

        public void UpdateDropFilters()
        {
            if (Config.HighlightedItems != string.Empty)
            {
                string[] items = Config.HighlightedItems.Split(',');
                for (int i = 0; i < 10; i++)
                {
                    DropFiltersMap[i].TextBox.Text = items[i];
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (!disposing) return;

            if (DropFiltersMap != null)
            {
                foreach (KeyValuePair<int, DXTextBox> pair in DropFiltersMap)
                {
                    DXTextBox textBox = pair.Value;

                    if (textBox == null) continue;
                    if (textBox.IsDisposed) continue;

                    textBox.Dispose();
                }

                DropFiltersMap.Clear();
                DropFiltersMap = null;
            }
        }

    }
}
