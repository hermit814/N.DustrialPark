using HipHopFile;
using IndustrialPark.Archives;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace IndustrialPark.ArchiveEditors
{
    // Edit > Import Crash NSF...: every entry of one or more Crash Bandicoot NSF files as assets (GOOL, ZDAT, WGEO,
    // TPAG, ...), and CENV and CENT assets made from their zones (Archives/Functions/CrashNSF.cs).
    public class ImportNSF : Form
    {
        private readonly ListBox listFiles = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended };
        private readonly CheckBox checkEntries = new CheckBox { Text = "Import the entries (GOOL, ZDAT, WGEO, TPAG, models, ...)", Checked = true, AutoSize = true };
        private readonly CheckBox checkUnused = new CheckBox { Text = "Also import entries EvilEngine doesn't use (ADIO, LDAT, LINK)", Checked = false, AutoSize = true };
        private readonly CheckBox checkEnvironment = new CheckBox { Text = "Create a CENV (Crash Environment) listing the zones", Checked = true, AutoSize = true };
        private readonly CheckBox checkEntities = new CheckBox { Text = "Create a CENT (Crash Entity) for each object the zones place", Checked = true, AutoSize = true };
        private readonly CheckBox checkSpawn = new CheckBox { Text = "Objects spawn when the scene starts (otherwise on Run)", Checked = true, AutoSize = true };
        private readonly CheckBox checkZoneData = new CheckBox { Text = "Give objects their zone's flags, box, water and lighting", Checked = true, AutoSize = true };
        private readonly CheckBox checkUnspawnable = new CheckBox { Text = "Leave out unspawnable entities (group not 3)", Checked = true, AutoSize = true };
        private readonly CheckBox checkPlayerPack = new CheckBox { Text = "Crash player pack (PLC1.HIP): only Crash and what he uses (a PLYR asset places him)", Checked = false, AutoSize = true };
        private readonly CheckBox checkOverwrite = new CheckBox { Text = "Overwrite assets with the same name", Checked = true, AutoSize = true };
        private readonly NumericUpDown numScale = MakeNumber(1m, 0.001m, 1000m);
        private readonly NumericUpDown numOriginX = MakeNumber(0m, -1000000m, 1000000m);
        private readonly NumericUpDown numOriginY = MakeNumber(0m, -1000000m, 1000000m);
        private readonly NumericUpDown numOriginZ = MakeNumber(0m, -1000000m, 1000000m);
        private readonly Button buttonOK = new Button { Text = "Import", DialogResult = DialogResult.OK, AutoSize = true, Enabled = false };

        private static NumericUpDown MakeNumber(decimal value, decimal min, decimal max) => new NumericUpDown
        {
            DecimalPlaces = 3,
            Minimum = min,
            Maximum = max,
            Value = value,
            Increment = 0.1m,
            Width = 90,
        };

        public ImportNSF()
        {
            Text = "Import Crash NSF";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new System.Drawing.Size(520, 550);

            var buttonAdd = new Button { Text = "Add NSF files...", AutoSize = true };
            buttonAdd.Click += (s, e) =>
            {
                using var dialog = new OpenFileDialog
                {
                    Multiselect = true,
                    Filter = "Crash NSF files (*.nsf)|*.nsf|All files (*.*)|*.*",
                };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    foreach (string f in dialog.FileNames)
                        if (!listFiles.Items.Contains(f))
                            listFiles.Items.Add(f);
                buttonOK.Enabled = listFiles.Items.Count > 0;
            };
            var buttonRemove = new Button { Text = "Remove", AutoSize = true };
            buttonRemove.Click += (s, e) =>
            {
                foreach (object o in listFiles.SelectedItems.Cast<object>().ToList())
                    listFiles.Items.Remove(o);
                buttonOK.Enabled = listFiles.Items.Count > 0;
            };
            var buttonCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            AcceptButton = buttonOK;
            CancelButton = buttonCancel;

            checkEntities.CheckedChanged += (s, e) =>
            {
                checkSpawn.Enabled = checkZoneData.Enabled = checkUnspawnable.Enabled = checkEntities.Checked;
            };
            checkEntries.CheckedChanged += (s, e) => checkUnused.Enabled = checkEntries.Checked;
            checkPlayerPack.CheckedChanged += (s, e) =>
            {
                // a player pack is Crash alone: no level, and he's placed by the party, not by the level origin
                bool level = !checkPlayerPack.Checked;
                checkEntries.Enabled = checkEnvironment.Enabled = checkEntities.Enabled = level;
                checkSpawn.Enabled = checkZoneData.Enabled = checkUnspawnable.Enabled = level && checkEntities.Checked;
                checkUnused.Enabled = !level || checkEntries.Checked;
            };

            var fileButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
            fileButtons.Controls.AddRange(new Control[] { buttonAdd, buttonRemove });

            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            options.Controls.AddRange(new Control[] { checkPlayerPack, checkEntries, checkUnused, checkEnvironment, checkEntities, checkSpawn, checkZoneData, checkUnspawnable, checkOverwrite });
            foreach (Control c in new Control[] { checkUnused, checkSpawn, checkZoneData, checkUnspawnable })
                c.Margin = new Padding(20, c.Margin.Top, c.Margin.Right, c.Margin.Bottom);

            var placement = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4 };
            var labelScale = new Label { Text = "World scale (GOOL_WORLD_SCALE):", AutoSize = true, Anchor = AnchorStyles.Left };
            var labelOrigin = new Label { Text = "Level origin in meters (gGoolWorldOrigin) X, Y, Z:", AutoSize = true, Anchor = AnchorStyles.Left };
            placement.Controls.Add(labelScale, 0, 0);
            placement.SetColumnSpan(labelScale, 3);
            placement.Controls.Add(numScale, 3, 0);
            placement.Controls.Add(labelOrigin, 0, 1);
            placement.SetColumnSpan(labelOrigin, 4);
            placement.Controls.Add(numOriginX, 0, 2);
            placement.Controls.Add(numOriginY, 1, 2);
            placement.Controls.Add(numOriginZ, 2, 2);

            var okButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            okButtons.Controls.AddRange(new Control[] { buttonCancel, buttonOK });

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(8) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { Text = "NSF files:", AutoSize = true }, 0, 0);
            layout.Controls.Add(listFiles, 0, 1);
            layout.Controls.Add(fileButtons, 0, 2);
            layout.Controls.Add(options, 0, 3);
            layout.Controls.Add(placement, 0, 4);
            layout.Controls.Add(okButtons, 0, 5);
            Controls.Add(layout);
        }

        private CrashNSFImportOptions Options() => new CrashNSFImportOptions
        {
            ImportEntries = checkEntries.Checked,
            ImportUnusedEntries = checkUnused.Checked,
            CreateEnvironment = checkEnvironment.Checked,
            CreateEntities = checkEntities.Checked,
            SpawnOnStart = checkSpawn.Checked,
            IncludeZoneData = checkZoneData.Checked,
            SkipUnspawnable = checkUnspawnable.Checked,
            WorldScale = (float)numScale.Value,
            OriginX = (float)numOriginX.Value,
            OriginY = (float)numOriginY.Value,
            OriginZ = (float)numOriginZ.Value,
            PlayerPack = checkPlayerPack.Checked,
        };

        // The assets of every NSF picked, as headers the archive imports; report says what was made and left out
        public static (List<Section_AHDR> AHDRs, bool overwrite, string report) GetAssets(Game game, Platform platform)
        {
            using var dialog = new ImportNSF();
            if (dialog.ShowDialog() != DialogResult.OK || dialog.listFiles.Items.Count == 0)
                return (null, false, null);

            var options = dialog.Options();
            // the 3D view draws Crash geometry where the engine will put it
            IndustrialPark.Assets.CrashGfx.WorldScale = options.WorldScale;
            IndustrialPark.Assets.CrashGfx.UnitsPerMeter = options.UnitsPerMeter;
            IndustrialPark.Assets.CrashGfx.Origin = new SharpDX.Vector3(options.OriginX, options.OriginY, options.OriginZ);
            var log = new List<string>();
            var byName = new Dictionary<string, CrashNSFAsset>();
            var order = new List<string>();

            foreach (string path in dialog.listFiles.Items.Cast<string>())
            {
                try
                {
                    foreach (CrashNSFAsset a in CrashNSF.Import(path, options, name => Functions.BKDRHash(name), log))
                    {
                        // an entry several NSFs share (the same EID) goes in once
                        if (!byName.ContainsKey(a.Name))
                            order.Add(a.Name);
                        else if (a.TypeCode is "CENT" or "CENV")
                            log.Add($"  {a.TypeCode} {a.Name} replaces one of the same name");
                        byName[a.Name] = a;
                    }
                }
                catch (Exception ex)
                {
                    log.Add($"{Path.GetFileName(path)}: couldn't be read ({ex.Message})");
                }
            }

            var AHDRs = new List<Section_AHDR>();
            foreach (string name in order)
            {
                CrashNSFAsset a = byName[name];
                Section_ADBG ADBG = new Section_ADBG(0, a.Name, "", 0);
                AHDRs.Add(new Section_AHDR(Functions.BKDRHash(a.Name), AssetType.Custom, AssetService.AHDRFlagsFromAssetType(AssetType.Custom), ADBG, a.Data, game, platform)
                {
                    fileSize = a.Data.Length,
                    customAssetTypeCode = a.TypeCode,
                });
            }
            log.Add($"{AHDRs.Count} assets to import.");
            return (AHDRs, dialog.checkOverwrite.Checked, string.Join(Environment.NewLine, log));
        }
    }
}
