using System.Collections;
using Library;
using Library.SystemModels;
using Server.Envir;
using Shared.Rendering;
using Zircon.DatabaseTools;
using Zircon.DataEditor.MapRendering;

namespace Zircon.DataEditor;

/// <summary>Draws the cells of a map region on its map.</summary>
internal sealed class MapForm : Form
{
    private readonly EditorSession _editor;
    private readonly Panel _panel = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly VScrollBar _vertical = new() { Dock = DockStyle.Right };
    private readonly HScrollBar _horizontal = new() { Dock = DockStyle.Bottom };
    private readonly ToolStripStatusLabel _size = new(), _position = new(), _selected = new(), _help = new("Left: add cells   Right: remove   Middle: fill an area   Wheel: brush size   Ctrl+wheel: zoom") { Spring = true, TextAlign = ContentAlignment.MiddleRight, ForeColor = SystemColors.GrayText };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
    private readonly ToolStripButton _save = new("Use this selection") { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };

    private DXManager _manager;
    private MapControl _map;
    private MapRegion _region;
    private HashSet<Point> _original = [];
    private bool _failed;
    private int _failures;

    public MapForm(EditorSession editor)
    {
        _editor = editor;

        Text = "Map";
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(1200, 800);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4) };
        tools.Items.Add(_save);
        tools.Items.Add("Start over", null, (_, _) => Cancel());
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Zoom in", null, (_, _) => Zoom(2F));
        tools.Items.Add("Zoom out", null, (_, _) => Zoom(0.5F));
        tools.Items.Add("Normal size", null, (_, _) => Zoom(0));
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add(Toggle("Show selection", true, x => _map.DrawSelection = x));
        tools.Items.Add(Toggle("Show blocked cells", false, x => _map.DrawAttributes = x));
        tools.Items.Add(Toggle("Select blocked cells", false, x => _map.AttributeSelection = x));

        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Save picture...", null, (_, _) => SavePicture());

        StatusStrip status = new();
        status.Items.AddRange([_size, _position, _selected, _help]);

        Controls.Add(_panel);
        Controls.Add(_vertical);
        Controls.Add(_horizontal);
        Controls.Add(tools);
        Controls.Add(status);

        _save.Click += (_, _) => Store();
        _vertical.ValueChanged += (_, _) => { if (_map != null) _map.StartY = _vertical.Value; };
        _horizontal.ValueChanged += (_, _) => { if (_map != null) _map.StartX = _horizontal.Value; };
        _timer.Tick += (_, _) => Draw();
    }

    private ToolStripButton Toggle(string text, bool on, Action<bool> change)
    {
        ToolStripButton button = new(text) { CheckOnClick = true, Checked = on };
        button.CheckedChanged += (_, _) => { if (_map != null) change(button.Checked); };
        return button;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        _manager = new DXManager(_panel);
        _manager.Create();
        _map = new MapControl(_manager) { Size = _panel.ClientSize, DrawSelection = true };

        _panel.SizeChanged += (_, _) => PanelResized();
        _panel.MouseDown += (_, args) => _map.MouseDown(args);
        _panel.MouseMove += (_, args) =>
        {
            _map.MouseMove(args);
            if (args.Button != MouseButtons.None) _map.TextureValid = false;
        };
        _panel.MouseEnter += (_, _) => _map.MouseEnter();
        _panel.MouseLeave += (_, _) => _map.MouseLeave();
        _panel.MouseWheel += (_, args) =>
        {
            if (ModifierKeys == Keys.Control) Zoom(args.Delta > 0 ? 2F : 0.5F);
            else _map.Radius = Math.Clamp(_map.Radius - args.Delta / SystemInformation.MouseWheelScrollDelta, 0, 50);
        };

        _timer.Start();
    }

    /// <summary>Opens a region. Returns false if the current one has cells that weren't kept and the user wants to go back.</summary>
    public bool Open(MapRegion region)
    {
        if (!ConfirmLeave()) return false;

        if (region.Map == null)
        {
            MessageBox.Show(this, "This region has no map yet.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        string path = Path.Combine(Config.MapPath, region.Map.FileName + ".map");

        if (!File.Exists(path))
        {
            MessageBox.Show(this, $"The map file is missing:\n{path}\n\nCheck the client folder under File, Settings.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        if (MapSize(path) is not { } size)
        {
            MessageBox.Show(this, $"This map file is damaged or not a map:\n{path}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        _region = null;
        _map.Cells = null;
        _map.Load(region.Map.FileName);

        if (_map.Cells == null || _map.Width != size.Width || _map.Height != size.Height)
        {
            _map.Width = _map.Height = 0;
            _map.Selection.Clear();
            _map.TextureValid = false;
            Text = "Map";
            UpdateScrollBars();
            MessageBox.Show(this, $"This map file could not be read:\n{path}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        _region = region;
        _original = [.. region.GetPoints(_map.Width)];
        _map.Selection = [.. _original];
        _map.TextureValid = false;
        Text = Profile.Name(region);

        UpdateScrollBars();
        Centre();
        return true;
    }

    /// <summary>The loader keeps the previous map if it can't read a file, and then cells would go to the wrong places.</summary>
    private static Size? MapSize(string path)
    {
        using BinaryReader reader = new(File.OpenRead(path));
        if (reader.BaseStream.Length < 28) return null;

        reader.BaseStream.Seek(22, SeekOrigin.Begin);
        int width = reader.ReadInt16(), height = reader.ReadInt16();

        return width > 0 && height > 0 && reader.BaseStream.Length >= 28 + width / 2 * (height / 2) * 3L + width * height * 14L ? new Size(width, height) : null;
    }

    private void Centre()
    {
        if (_original.Count == 0) return;

        Point middle = new((int)_original.Average(x => x.X), (int)_original.Average(x => x.Y));
        Scroll(_horizontal, middle.X - (int)(_panel.ClientSize.Width / _map.CellWidth / 2));
        Scroll(_vertical, middle.Y - (int)(_panel.ClientSize.Height / _map.CellHeight / 2));
    }

    private static void Scroll(ScrollBar bar, int value) => bar.Value = Math.Clamp(value, 0, Math.Max(0, bar.Maximum - bar.LargeChange + 1));

    private bool HasEdits => _region != null && !_map.Selection.SetEquals(_original);

    private bool ConfirmLeave()
    {
        if (!HasEdits) return true;

        switch (MessageBox.Show(this, $"Keep the cells you drew for {Profile.Name(_region)}?", Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question))
        {
            case DialogResult.Yes: Store(); return true;
            case DialogResult.No: return true;
            default: return false;
        }
    }

    private void Store()
    {
        if (!HasEdits) return;

        //The smaller of the two forms, by the same rule the old editor used.
        BitArray bits = null;
        Point[] points = null;

        if (_map.Selection.Count * 8 * 8 > _map.Width * _map.Height)
        {
            bits = new BitArray(_map.Width * _map.Height);
            foreach (Point point in _map.Selection) bits[point.Y * _map.Width + point.X] = true;
        }
        else
            points = [.. _map.Selection];

        _editor.SetRegion(_region, bits, points, _map.Selection.Count);
        _original = [.. _map.Selection];
    }

    private void Cancel()
    {
        if (_region == null) return;

        _map.Selection = [.. _original];
        _map.TextureValid = false;
    }

    private void Zoom(float factor)
    {
        if (_map == null) return;

        Point middle = new(_map.StartX + (int)(_panel.ClientSize.Width / _map.CellWidth / 2), _map.StartY + (int)(_panel.ClientSize.Height / _map.CellHeight / 2));
        _map.Zoom = factor == 0 ? 1F : Math.Clamp(_map.Zoom * factor, 1 / 64F, 4F);
        UpdateScrollBars();
        Scroll(_horizontal, middle.X - (int)(_panel.ClientSize.Width / _map.CellWidth / 2));
        Scroll(_vertical, middle.Y - (int)(_panel.ClientSize.Height / _map.CellHeight / 2));
        _map.TextureValid = false;
    }

    private void PanelResized()
    {
        if (_manager == null || _map == null || _panel.ClientSize.Width == 0 || _panel.ClientSize.Height == 0) return;

        _manager.ResetDevice();
        _map.Size = _panel.ClientSize;
        UpdateScrollBars();
    }

    private void UpdateScrollBars()
    {
        Update(_horizontal, _map.Width, (int)(_panel.ClientSize.Width / _map.CellWidth));
        Update(_vertical, _map.Height, (int)(_panel.ClientSize.Height / _map.CellHeight));

        static void Update(ScrollBar bar, int cells, int visible)
        {
            bar.Enabled = cells > 0;
            bar.LargeChange = Math.Max(1, visible);
            bar.Maximum = Math.Max(0, cells + 5);
            Scroll(bar, bar.Value);
        }
    }

    private void Draw()
    {
        if (_map == null || _failed || WindowState == FormWindowState.Minimized || !Visible) return;

        SEnvir.Now = Time.Now;

        _size.Text = $"Map {_map.Width} x {_map.Height}";
        _position.Text = $"Cell {_map.MouseLocation.X}, {_map.MouseLocation.Y}   Brush {_map.Radius * 2 + 1}";
        _selected.Text = $"{_map.Selection.Count:#,##0} cells selected{(HasEdits ? " (not kept yet)" : "")}";
        _save.Enabled = HasEdits;

        try
        {
            using (_manager.ActivatePipeline())
                RenderingPipelineManager.RenderFrame(() =>
                {
                    _manager.RefreshMainSurface();
                    RenderingPipelineManager.Clear(RenderClearFlags.Target, Color.Black, 1, 0);
                    _manager.SetSurface(_manager.MainSurface);
                    _map.Draw();
                });
        }
        catch (Exception ex)
        {
            _manager.LastError ??= ex;
        }

        if (_manager.LastError is not { } error) return;

        //Resizing or waking the computer up can cost a frame. Only a problem that stays is worth stopping for.
        _manager.LastError = null;

        if (++_failures < 10)
        {
            _manager.AttemptRecovery();
            return;
        }

        _failed = true;
        _help.ForeColor = Color.Firebrick;
        _help.Text = "The map can't be drawn. Details are in EditorErrors.txt.";
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "EditorErrors.txt"), $"[{DateTime.Now:F}] Drawing the map failed{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
    }

    private void SavePicture()
    {
        if (_region == null) return;

        using SaveFileDialog dialog = new() { Filter = "PNG picture|*.png", FileName = $"{_region.Map.Description} - {_region.Description}.png" };
        if (dialog.ShowDialog(this) == DialogResult.OK) SavePicture(dialog.FileName);
    }

    /// <summary>Draws what is in view to a file. This works even when the screen is off.</summary>
    internal void SavePicture(string path)
    {
        Size size = _panel.ClientSize;
        using Bitmap picture = new(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);

        using (_manager.ActivatePipeline())
        {
            RenderTargetResource target = RenderingPipelineManager.CreateRenderTarget(size);

            try
            {
                RenderingPipelineManager.RenderFrame(() =>
                {
                    _manager.RefreshMainSurface();
                    _manager.SetSurface(target.Surface);
                    RenderingPipelineManager.Clear(RenderClearFlags.Target, Color.Black, 1, 0);
                    _map.Draw();
                    _manager.RestoreMainSurface();
                });

                using TextureLock pixels = RenderingPipelineManager.LockTexture(target.Texture, TextureLockMode.ReadOnly);
                System.Drawing.Imaging.BitmapData data = picture.LockBits(new Rectangle(Point.Empty, size), System.Drawing.Imaging.ImageLockMode.WriteOnly, picture.PixelFormat);
                byte[] row = new byte[size.Width * 4];

                for (int y = 0; y < size.Height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(pixels.DataPointer + y * pixels.Pitch, row, 0, row.Length);
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }

                picture.UnlockBits(data);
            }
            finally
            {
                RenderingPipelineManager.ReleaseRenderTarget(target);
            }
        }

        picture.Save(path);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);

        if (!ConfirmLeave())
        {
            e.Cancel = true;
            return;
        }

        _timer.Stop();
        _region = null;
        _map?.Dispose();
        _map = null;
        _manager?.Dispose();
        _manager = null;
    }
}
