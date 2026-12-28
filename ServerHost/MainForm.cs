using Server.Envir;

namespace Zircon.ServerHost;

internal sealed class MainForm : Form
{
    private readonly ToolStripButton _start = new("Start server") { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };
    private readonly ToolStripButton _stop = new("Stop server");
    private readonly ToolStripButton _restart = new("Restart");
    private readonly ToolStripLabel _phase = new() { Alignment = ToolStripItemAlignment.Right, Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };

    private readonly LogBox _log = new(SEnvir.DisplayLogs) { Dock = DockStyle.Fill };
    private readonly LogBox _chat = new(SEnvir.DisplayChatLogs) { Dock = DockStyle.Fill };
    private readonly PropertyGrid _config = new() { Dock = DockStyle.Fill, PropertySort = PropertySort.CategorizedAlphabetical, ToolbarVisible = false, HelpVisible = false };
    private readonly ToolStripLabel _configStatus = new();

    private readonly ToolStripStatusLabel[] _status = Enumerable.Range(0, 8).Select(_ => new ToolStripStatusLabel { BorderSides = ToolStripStatusLabelBorderSides.Right }).ToArray();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

    private readonly bool _startNow;
    private bool _closeWhenStopped, _restartWhenStopped, _hasRun;
    private string _stopRequest;
    private EnvirPhase _lastPhase = EnvirPhase.Stopped;

    public MainForm(bool startNow)
    {
        _startNow = startNow;

        Text = "Zircon Server";
        Icon = SystemIcons.Application;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(1100, 650);
        MinimumSize = new Size(700, 400);
        StartPosition = FormStartPosition.CenterScreen;

        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4) };
        tools.Items.AddRange([_start, _stop, _restart, _phase]);

        TabControl tabs = new() { Dock = DockStyle.Fill };
        AddTab(tabs, "Log", _log);
        AddTab(tabs, "Chat", _chat);
        AddTab(tabs, "Settings", ConfigPage());
        AddTab(tabs, "Player data", new LiveDataView { Dock = DockStyle.Fill });

        StatusStrip status = new();
        status.Items.AddRange(_status);

        Controls.Add(tabs);
        Controls.Add(tools);
        Controls.Add(status);

        _start.Click += (_, _) => StartServer();
        _stop.Click += (_, _) => StopServer(false);
        _restart.Click += (_, _) => StopServer(true);
        _timer.Tick += (_, _) => UpdateWindow();

        SEnvir.Log($"Program folder: {AppContext.BaseDirectory}");
        SEnvir.Log($"Maps: {Path.GetFullPath(Config.MapPath)}");
        SEnvir.Log($"Client version file: {Path.GetFullPath(Config.VersionPath)}{(Config.ClientHash == null ? " (missing)" : "")}");
    }

    private static void AddTab(TabControl tabs, string name, Control control)
    {
        TabPage page = new(name) { UseVisualStyleBackColor = true };
        page.Controls.Add(control);
        tabs.TabPages.Add(page);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        _timer.Start();
        UpdateWindow();

        if (_startNow) StartServer();
    }

    #region Start and stop

    private void StartServer()
    {
        if (SEnvir.Phase is EnvirPhase.Starting or EnvirPhase.Running or EnvirPhase.Stopping) return;

        List<string> problems = HostConfig.FindProblems();

        if (problems.Count > 0)
        {
            foreach (string problem in problems) SEnvir.Log("Can't start: " + problem);
            MessageBox.Show(this, "The server can't start yet:\n\n" + string.Join("\n", problems), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (_hasRun)
        {
            Program.Relaunch();
            _closeWhenStopped = true;
            Close();
            return;
        }

        _hasRun = true;
        SEnvir.StartServer();
        UpdateWindow();
    }

    private void StopServer(bool restart)
    {
        if (SEnvir.Phase is not (EnvirPhase.Starting or EnvirPhase.Running)) return;

        if (SEnvir.Connections.Count > 0 && MessageBox.Show(this, $"{SEnvir.Connections.Count} connected. {(restart ? "Restart" : "Stop")} the server?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        _restartWhenStopped = restart;
        SEnvir.RequestStop();
        UpdateWindow();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);

        if (SEnvir.Phase is not (EnvirPhase.Starting or EnvirPhase.Running or EnvirPhase.Stopping)) return;

        if (e.CloseReason == CloseReason.WindowsShutDown)
        {
            //Windows only waits a few seconds, so there is no time to ask.
            SEnvir.RequestStop();
            while (SEnvir.Phase is EnvirPhase.Starting or EnvirPhase.Running or EnvirPhase.Stopping) Thread.Sleep(20);
            return;
        }

        e.Cancel = true;

        if (_closeWhenStopped) return;

        if (SEnvir.Phase == EnvirPhase.Running && MessageBox.Show(this, "Stop the server and close?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        _closeWhenStopped = true;
        SEnvir.RequestStop();
        UpdateWindow();
    }

    #endregion

    private void UpdateWindow()
    {
        _log.Pull();
        _chat.Pull();

        if (File.Exists(Program.StopFile)) StopFromFile();

        EnvirPhase phase = SEnvir.Phase;
        bool idle = phase is EnvirPhase.Stopped or EnvirPhase.Faulted;

        _start.Enabled = idle;
        _stop.Enabled = _restart.Enabled = phase is EnvirPhase.Starting or EnvirPhase.Running;

        _phase.Text = phase switch
        {
            EnvirPhase.Stopped when _hasRun => "Stopped, everything saved",
            EnvirPhase.Faulted => "STOPPED WITH A PROBLEM",
            _ => phase.ToString()
        };
        _phase.ForeColor = phase switch
        {
            EnvirPhase.Running => Color.Green,
            EnvirPhase.Faulted => Color.Red,
            EnvirPhase.Stopped => SystemColors.ControlText,
            _ => Color.DarkOrange
        };

        if (phase == EnvirPhase.Running && SEnvir.Fault != null)
        {
            _phase.Text = "Running, but saving failed";
            _phase.ForeColor = Color.Red;
        }

        ShowNumbers();

        EnvirPhase last = _lastPhase;
        _lastPhase = phase;

        //Some settings can only be changed while the server is stopped.
        if (last != phase) _config.Refresh();

        if (!idle || last == phase) return;

        //It has only just stopped.
        if (phase == EnvirPhase.Faulted)
        {
            _restartWhenStopped = false;

            //A script is waiting for an answer, and a message box would keep it waiting.
            if (_stopRequest != null)
            {
                AnswerStopRequest();
                return;
            }

            _closeWhenStopped = false;
            string saved = SEnvir.FinalSaveConfirmed ? "All player progress was saved." : SEnvir.LastSaved == default ? "Nothing was saved in this run." : $"Player progress was last saved at {SEnvir.LastSaved:T}.";
            BeginInvoke(() => MessageBox.Show(this, $"The server stopped because of a problem.\n\n{SEnvir.Fault}\n\n{saved}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error));
            return;
        }

        if (_stopRequest != null)
            AnswerStopRequest();
        else if (_restartWhenStopped)
        {
            Program.Relaunch();
            BeginInvoke(Close);
        }
        else if (_closeWhenStopped)
            BeginInvoke(Close);
    }

    private void StopFromFile()
    {
        string request;

        try
        {
            request = File.ReadAllText(Program.StopFile).Trim();
            File.Delete(Program.StopFile);
        }
        catch (IOException)
        {
            return;
        }

        SEnvir.Log("A script asked the server to stop and close.");
        _stopRequest = request;
        _closeWhenStopped = true;
        _restartWhenStopped = false;

        if (SEnvir.Phase is EnvirPhase.Starting or EnvirPhase.Running) SEnvir.RequestStop();
        else if (SEnvir.Phase is EnvirPhase.Stopped or EnvirPhase.Faulted) AnswerStopRequest();
    }

    /// <summary>Tells the script how the stop went. A closed program alone could just as well have crashed.</summary>
    private void AnswerStopRequest()
    {
        bool clean = !_hasRun || SEnvir.Phase == EnvirPhase.Stopped && SEnvir.FinalSaveConfirmed;
        File.WriteAllText(Program.ReceiptFile, $"{_stopRequest}{Environment.NewLine}{(clean ? "clean" : "problem: " + SEnvir.Fault)}{Environment.NewLine}");
        BeginInvoke(Close);
    }

    private void ShowNumbers()
    {
        _status[0].Text = $"Connections: {SEnvir.Connections.Count:#,##0}";
        _status[1].Text = $"Objects: {SEnvir.ActiveObjects.Count:#,##0} of {SEnvir.Objects.Count:#,##0}";
        _status[2].Text = $"Processed: {SEnvir.ProcessObjectCount:#,##0}";
        _status[3].Text = $"Loops: {SEnvir.LoopCount:#,##0}";
        _status[4].Text = $"Connection delay: {SEnvir.ConDelay:#,##0} ms, save delay: {SEnvir.SaveDelay:#,##0} ms";
        _status[5].Text = $"Received: {Size(SEnvir.TotalBytesReceived)} ({Size(SEnvir.DownloadSpeed)}/s)";
        _status[6].Text = $"Sent: {Size(SEnvir.TotalBytesSent)} ({Size(SEnvir.UploadSpeed)}/s)";
        _status[7].ForeColor = SEnvir.LogFault == null ? SystemColors.ControlText : Color.Red;
        _status[7].Text = SEnvir.LogFault != null ? "The log file can't be written" : SEnvir.LastSaved == default ? "Not saved yet" : $"Last saved: {SEnvir.LastSaved:T}";
    }

    private static string Size(long bytes) => bytes switch
    {
        > 1L << 30 => $"{bytes / (double)(1L << 30):#,##0.0} GB",
        > 1L << 20 => $"{bytes / (double)(1L << 20):#,##0.0} MB",
        > 1L << 10 => $"{bytes / 1024:#,##0} KB",
        _ => $"{bytes} B"
    };

    #region Settings

    private Control ConfigPage()
    {
        Panel page = new() { Dock = DockStyle.Fill };
        ToolStrip tools = new() { GripStyle = ToolStripGripStyle.Hidden };

        tools.Items.Add("Save settings", null, (_, _) => SaveConfig());
        tools.Items.Add("Undo changes", null, (_, _) => ReloadConfig());
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Reread client version", null, (_, _) => RefreshVersion());
        tools.Items.Add(_configStatus);

        page.Controls.Add(_config);
        page.Controls.Add(tools);
        ReloadConfig();
        return page;
    }

    private void ReloadConfig()
    {
        _config.SelectedObject = new ConfigObject();
        _configStatus.Text = "";
    }

    private void SaveConfig()
    {
        ConfigObject config = (ConfigObject)_config.SelectedObject;

        if (config.Blocked() is { Count: > 0 } blocked)
        {
            MessageBox.Show(this, $"Stop the server before changing: {string.Join(", ", blocked)}.\n\nNothing was saved.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (HostConfig.ChangedOutside)
        {
            MessageBox.Show(this, "Server.ini was changed by something else. Close this window and open it again to use the new settings.\n\nNothing was saved.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        switch (SEnvir.Phase)
        {
            case EnvirPhase.Stopped or EnvirPhase.Faulted:
                Done(Apply(config));
                break;

            //While people are playing, settings change between two steps of the game and never halfway through one.
            case EnvirPhase.Running when SEnvir.TryRunOnGameThread(() =>
            {
                string problem = Apply(config);
                BeginInvoke(() => Done(problem));
            }):
                _configStatus.Text = "Saving...";
                break;

            default:
                _configStatus.Text = "The server is busy. Try again in a moment. Nothing was saved.";
                break;
        }
    }

    private static string Apply(ConfigObject config)
    {
        Dictionary<System.Reflection.PropertyInfo, object> before = config.Changes().ToDictionary(x => x, x => x.GetValue(null));
        List<string> changed = config.Apply();
        if (changed.Any(x => x.EndsWith("Rate"))) SEnvir.ServerBuffChanged = true;
        if (changed.Contains(nameof(Config.VersionPath))) Config.LoadVersion();

        try
        {
            HostConfig.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            //The settings come first in a save, so they can be in the file although something after them failed.
            if (ex is not ConfigConflictException && HostConfig.TakeFileAsSaved())
            {
                SEnvir.Log($"Settings changed: {string.Join(", ", changed)}.");
                return $"The settings were saved, but another file next to them could not be written. {ex.Message}";
            }

            //What runs and what is in the file must not drift apart.
            foreach ((System.Reflection.PropertyInfo setting, object value) in before) setting.SetValue(null, value);
            if (changed.Contains(nameof(Config.VersionPath))) Config.LoadVersion();
            return $"Server.ini could not be written, so nothing was changed. {ex.Message}";
        }

        SEnvir.Log(changed.Count == 0 ? "Settings saved, nothing changed." : $"Settings changed: {string.Join(", ", changed)}.");
        return null;
    }

    private void Done(string problem)
    {
        ReloadConfig();
        _configStatus.Text = problem == null ? "Saved." : "Not saved.";
        if (problem != null) MessageBox.Show(this, problem, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void RefreshVersion()
    {
        Config.LoadVersion();
        _configStatus.Text = Config.ClientHash == null ? "The client file is missing." : $"Client version {Convert.ToHexString(Config.ClientHash)[..12]} loaded.";
        SEnvir.Log(_configStatus.Text);
    }

    #endregion

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
