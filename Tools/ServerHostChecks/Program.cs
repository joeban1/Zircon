using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Server.DBModels;
using Server.Envir;
using Zircon.DatabaseTools;

//Usage: ServerHostChecks <a System.db to copy> <folder with .map files> [folder with a built ServerHost.exe]
//The simulation can only run once per process, so every check starts this program again in its own copy of the folder.
Dictionary<string, Action> checks = new()
{
    ["Progress survives a stop and a restart"] = SaveAndRestart,
    ["A port in use is reported and stops cleanly"] = PortInUse,
    ["Stop pressed while starting is not lost"] = StopWhileStarting,
    ["A crash in the game keeps the last good save"] = Crash,
    ["A failed final save is reported, not hidden"] = FinalSaveFails,
    ["A final save that works on a second try counts"] = FinalSaveRecovers,
    ["A failed save during play is made up for"] = AutosaveFails,
    ["A mistake in a host request doesn't stop the game"] = BadRequest,
    ["A damaged database is reported"] = DamagedDatabase,
    ["A record that can't be written never costs the others"] = UnwritableRecord,
    ["A trial start finds what would stop a real one"] = TrialStart,
    ["A record that can't be written doesn't stop the game"] = UnwritableDuringPlay,
    ["A log file that can't be written doesn't stop the game"] = LogBlocked
};

if (args.Length == 3 && args[0] != "run") checks["The real window keeps its lock, saves, restarts and confirms a stop"] = null;

if (args.Length >= 3 && args[0] == "run")
{
    try
    {
        Prepare(int.Parse(args[2]));
        checks[args[1]]();
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine(ex is CheckFailed ? ex.Message : ex.ToString());
        while (SEnvir.DisplayLogs.TryDequeue(out string line)) Console.WriteLine("  | " + line);
        return 1;
    }
}

if (args.Length is not (2 or 3) || !File.Exists(args[0]) || !Directory.Exists(args[1]))
{
    Console.WriteLine("ServerHostChecks <System.db> <map folder>");
    return 2;
}

string root = Directory.CreateTempSubdirectory("zircon-host-checks-").FullName;
int failed = 0;

try
{
    Parallel.ForEach(checks.Keys.Select((name, i) => (name, i)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, check =>
    {
        string folder = Path.Combine(root, "c" + check.i);
        Directory.CreateDirectory(Path.Combine(folder, "Database"));
        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        File.Copy(args[0], Path.Combine(folder, "Database", "System.db"));
        File.WriteAllText(Path.Combine(folder, "maps.txt"), Path.GetFullPath(args[1]));

        if (checks[check.name] == null)
        {
            string problem = TryWindow(Path.GetFullPath(args[2]), folder, args[1], 17100 + check.i * 2);
            if (problem != null) Interlocked.Increment(ref failed);
            Console.WriteLine($"{(problem == null ? "PASS" : "FAIL")}  {check.name}{(problem == null ? "" : "\n" + problem)}");
            return;
        }

        ProcessStartInfo start = new(Path.Combine(folder, "ServerHostChecks.exe")) { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = root };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add(check.name);
        start.ArgumentList.Add((17100 + check.i * 2).ToString());

        using Process process = Process.Start(start);
        Task<string> output = process.StandardOutput.ReadToEndAsync();

        bool ended = process.WaitForExit(60_000);
        if (!ended) process.Kill(true);

        bool passed = ended && process.ExitCode == 0;
        if (!passed) Interlocked.Increment(ref failed);
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {check.name}{(passed ? "" : "\n" + (ended ? "" : "Took longer than a minute.\n") + output.Result)}");
    });
}
finally
{
    Directory.Delete(root, true);
}

Console.WriteLine($"{checks.Count - failed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static void Prepare(int port)
{
    //Started from another folder on purpose, like a shortcut or a scheduled task might.
    Environment.CurrentDirectory = AppContext.BaseDirectory;

    Config.IPAddress = "127.0.0.1";
    Config.Port = (ushort)port;
    Config.UserCountPort = (ushort)(port + 1);
    Config.MapPath = File.ReadAllText("maps.txt");
}

static void True(bool value, string message)
{
    if (!value) throw new CheckFailed(message);
}

static void WaitFor(Func<bool> condition, string what)
{
    Stopwatch watch = Stopwatch.StartNew();
    while (!condition())
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(40)) throw new CheckFailed($"Gave up waiting for {what}. The phase is {SEnvir.Phase}.");
        Thread.Sleep(10);
    }
}

static bool Ended() => SEnvir.Phase is EnvirPhase.Stopped or EnvirPhase.Faulted;
static bool Listening()
{
    try
    {
        using TcpClient client = new();
        client.Connect(IPAddress.Loopback, Config.Port);
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}

static void Start()
{
    SEnvir.StartServer();
    WaitFor(() => SEnvir.Phase == EnvirPhase.Running || Ended(), "the server to run");
    True(SEnvir.Phase == EnvirPhase.Running, $"It didn't start: {SEnvir.Fault}");
}

static void Stop()
{
    SEnvir.RequestStop();
    WaitFor(Ended, "the server to stop");
}

static void OnGameThread(Action action)
{
    using ManualResetEventSlim done = new();
    Exception problem = null;
    True(SEnvir.TryRunOnGameThread(() =>
    {
        try { action(); }
        catch (Exception ex) { problem = ex; }
        finally { done.Set(); }
    }), "The game didn't take a request");
    True(done.Wait(10_000), "The game never ran a request");
    if (problem != null) throw problem;
}

static void AddAccount(string name) => OnGameThread(() =>
{
    AccountInfo account = SEnvir.AccountInfoList.CreateNewObject();
    account.EMailAddress = name;
    account.Password = [];
});

static string[] SavedAccounts()
{
    if (!File.Exists(@"Database\Users.db")) return [];
    RawTable table = RawDatabase.Load(@"Database\Users.db").Table(nameof(AccountInfo));
    return table.Records.Select(x => (string)table.Value(x, nameof(AccountInfo.EMailAddress))).ToArray();
}

static void SaveAndRestart()
{
    Start();
    True(Listening(), "It says it is running but nobody can connect");
    AddAccount("one@example.com");
    Stop();

    True(SEnvir.Phase == EnvirPhase.Stopped && SEnvir.FinalSaveConfirmed && SEnvir.Fault == null, $"The stop wasn't clean: {SEnvir.Fault}");
    True(SavedAccounts().SequenceEqual(["one@example.com"]), "The account wasn't saved");
    True(!Listening(), "It still accepts connections");

    //Twice more in the same process, as the console host and old window do.
    for (int i = 0; i < 2; i++)
    {
        Start();
        OnGameThread(() => True(SEnvir.AccountInfoList.Binding.Any(x => x.EMailAddress == "one@example.com"), "The account is gone after a restart"));
        AddAccount($"again{i}@example.com");
        Stop();
        True(SEnvir.FinalSaveConfirmed, "A later stop wasn't clean");
    }

    True(SavedAccounts().Length == 3, "Later accounts weren't saved");
}

static void PortInUse()
{
    TcpListener other = new(IPAddress.Loopback, Config.Port);
    other.Start();
    SEnvir.StartServer();
    WaitFor(Ended, "it to give up");
    other.Stop();
    True(SEnvir.Phase == EnvirPhase.Faulted, "It didn't report a problem");
    True(SEnvir.Fault.Contains("Network"), $"The reason is unclear: {SEnvir.Fault}");

    //The old code would now claim the network had started.
    Start();
    True(Listening(), "It doesn't listen after a second try");
    Stop();
    True(SEnvir.Phase == EnvirPhase.Stopped, "The second run didn't stop cleanly");
}

static void StopWhileStarting()
{
    SEnvir.StartServer();
    SEnvir.RequestStop();
    WaitFor(Ended, "it to stop");
    True(SEnvir.Phase == EnvirPhase.Stopped, $"It didn't stop cleanly: {SEnvir.Fault}");
    True(!Listening() && !SEnvir.Started, "It started anyway");
}

static void Crash()
{
    Start();
    AddAccount("safe@example.com");
    Stop();

    Start();
    AddAccount("unsaved@example.com");
    SEnvir.NewConnections.Enqueue(null);
    WaitFor(Ended, "the crash to be handled");
    True(SEnvir.Phase == EnvirPhase.Faulted && SEnvir.Fault.Contains("crashed"), $"The crash wasn't reported: {SEnvir.Fault}");
    True(!SEnvir.FinalSaveConfirmed, "It claims a clean save after a crash");
    True(SavedAccounts().SequenceEqual(["safe@example.com"]), "The last good save was damaged");
}

static void FinalSaveFails()
{
    Start();
    AddAccount("first@example.com");
    Stop();

    Start();
    AddAccount("second@example.com");
    Directory.CreateDirectory(@"Database\Users.db.TMP");
    Stop();
    True(SEnvir.Phase == EnvirPhase.Faulted && !SEnvir.FinalSaveConfirmed, "A failed save looks like a clean stop");
    True(SEnvir.Fault.Contains("Saving"), $"The reason is unclear: {SEnvir.Fault}");
    True(SavedAccounts().SequenceEqual(["first@example.com"]), "The previous save was damaged");
}

static void FinalSaveRecovers()
{
    Start();
    AddAccount("late@example.com");
    Directory.CreateDirectory(@"Database\Users.db.TMP");
    SEnvir.RequestStop();
    WaitFor(() => SEnvir.Fault != null, "the first save to fail");
    Directory.Delete(@"Database\Users.db.TMP");
    WaitFor(Ended, "it to stop");
    True(SEnvir.Phase == EnvirPhase.Stopped && SEnvir.FinalSaveConfirmed, $"It gave up too early: {SEnvir.Fault}");
    True(SavedAccounts().SequenceEqual(["late@example.com"]), "The account is missing");
}

static void AutosaveFails()
{
    Config.DBSaveDelay = TimeSpan.FromMilliseconds(300);
    Directory.CreateDirectory(@"Database\Users.db.TMP");
    Start();
    AddAccount("kept@example.com");
    AddAccount("removed@example.com");
    WaitFor(() => SEnvir.Fault != null, "a save to fail");
    True(SEnvir.Phase == EnvirPhase.Running, "A failed save stopped the game");

    //Deleted between a failed save and the next: it must not come back.
    OnGameThread(() => SEnvir.AccountInfoList.Binding.First(x => x.EMailAddress == "removed@example.com").Delete());
    Directory.Delete(@"Database\Users.db.TMP");
    WaitFor(() => SEnvir.LastSaved != default, "a save to work again");
    Stop();
    True(SEnvir.FinalSaveConfirmed && SEnvir.Fault == null, $"The stop wasn't clean: {SEnvir.Fault}");
    True(SavedAccounts().SequenceEqual(["kept@example.com"]), $"Saved: {string.Join(", ", SavedAccounts())}");
}

static void BadRequest()
{
    Start();
    True(SEnvir.TryRunOnGameThread(() => throw new InvalidOperationException("on purpose")), "The request was refused");
    AddAccount("after@example.com");
    True(SEnvir.Phase == EnvirPhase.Running, "The game stopped");
    Stop();
    True(!SEnvir.TryRunOnGameThread(() => { }), "A stopped server took a request");
    True(SavedAccounts().Length == 1, "The account wasn't saved");
}

static void UnwritableRecord()
{
    Start();
    for (int i = 0; i < 6; i++) AddAccount($"{i}@example.com");

    AccountInfo broken = null;
    OnGameThread(() => (broken = SEnvir.AccountInfoList.Binding[2]).Password = null);
    SEnvir.RequestStop();
    WaitFor(() => SEnvir.Fault != null, "the save to fail");
    True(SavedAccounts().Length == 0, "Half a table was written");
    broken.Password = [];
    WaitFor(Ended, "it to stop");
    True(SEnvir.FinalSaveConfirmed, $"It never recovered: {SEnvir.Fault}");
    True(SavedAccounts().Length == 6, $"Only {SavedAccounts().Length} of 6 accounts were saved");
}

static void UnwritableDuringPlay()
{
    Config.DBSaveDelay = TimeSpan.FromMilliseconds(300);
    Start();
    AddAccount("fine@example.com");
    AccountInfo broken = null;
    OnGameThread(() =>
    {
        broken = SEnvir.AccountInfoList.CreateNewObject();
        broken.EMailAddress = "broken@example.com";
        broken.Password = null;
    });
    WaitFor(() => SEnvir.Fault != null, "a save to fail");
    True(SEnvir.Phase == EnvirPhase.Running && Listening(), "The game stopped");
    OnGameThread(() => broken.Password = []);
    DateTime since = SEnvir.LastSaved;
    WaitFor(() => SEnvir.LastSaved > since, "a save to work again");
    Stop();
    True(SEnvir.FinalSaveConfirmed && SavedAccounts().Length == 2, $"Saved {SavedAccounts().Length} of 2 accounts: {SEnvir.Fault}");
}

static void LogBlocked()
{
    using FileStream blocked = new("Logs.txt", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Start();
    WaitFor(() => SEnvir.LogFault != null, "the log to be written");
    AddAccount("still@example.com");
    True(SEnvir.Phase == EnvirPhase.Running, "The game stopped");
    Stop();
    True(SEnvir.FinalSaveConfirmed && SavedAccounts().Length == 1, "The account wasn't saved");
}

static void TrialStart()
{
    string folder = Path.GetFullPath("Trial");
    Directory.CreateDirectory(folder);
    File.Copy(@"Database\System.db", Path.Combine(folder, "System.db"));
    string before = RawDatabase.HashFile(@"Database\System.db");

    SEnvir.TryStart(folder);
    True(!Listening() && SEnvir.Phase == EnvirPhase.Stopped, "A trial start left something running");

    MirDB.Session session = new(MirDB.SessionMode.System, folder + "\\", folder + "\\") { BackUp = false };
    session.Initialize(ReferenceCatalog.Assemblies);
    session.GetCollection<Library.SystemModels.SafeZoneInfo>().Binding.First(x => x.StartClass != Library.RequiredClass.None).Region = null;
    session.Save(true);

    try
    {
        SEnvir.TryStart(folder);
    }
    catch (NullReferenceException)
    {
        True(RawDatabase.HashFile(@"Database\System.db") == before, "The real database was touched");
        return;
    }

    throw new CheckFailed("A start zone without a region was not noticed");
}

/// <summary>Uses the program people will use, in its own folder, the way the deploy scripts do.</summary>
static string TryWindow(string release, string folder, string maps, int port)
{
    foreach (string file in Directory.GetFiles(release)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), true);
    Directory.CreateDirectory(Path.Combine(folder, "Config"));
    Directory.CreateDirectory(Path.Combine(folder, "Translations"));
    File.WriteAllText(Path.Combine(folder, "Config", "ExperienceList.txt"), "0");
    File.WriteAllText(Path.Combine(folder, "Server.ini"), $"[Network]\nIPAddress=127.0.0.1\nPort={port}\nUserCountPort={port + 1}\n[System]\nCheckVersion=False\nMapPath={Path.GetFullPath(maps)}\n", System.Text.Encoding.Unicode);

    MirDB.Session session = new(MirDB.SessionMode.Users, Path.Combine(folder, "Database") + "\\", folder + "\\") { BackUp = false };
    session.Initialize(ReferenceCatalog.Assemblies);
    session.Save(true);

    string exe = Path.Combine(folder, "ServerHost.exe"), lockFile = Path.Combine(folder, "host.lock"), receipt = Path.Combine(folder, "stop.receipt");
    List<Process> started = [];

    bool Free()
    {
        try
        {
            File.Open(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    bool Wait(Func<bool> condition)
    {
        for (Stopwatch watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromSeconds(25); Thread.Sleep(50))
            if (condition()) return true;
        return false;
    }

    bool Connects()
    {
        try
        {
            using TcpClient client = new();
            client.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    try
    {
        for (int round = 1; round <= 2; round++)
        {
            //From another folder, as a shortcut without a "start in" folder would.
            started.Add(Process.Start(new ProcessStartInfo(exe, "--start") { WorkingDirectory = Path.GetTempPath(), UseShellExecute = false }));
            if (!Wait(Connects)) return $"Round {round}: nobody can connect.";
            if (Free()) return $"Round {round}: it runs without holding its lock.";

            File.WriteAllText(Path.Combine(folder, "stop.request"), $"request-{round}");
            if (!Wait(() => started[^1].HasExited)) return $"Round {round}: it didn't close when asked.";
            if (!Free()) return $"Round {round}: the lock is still held.";

            string[] answer = File.Exists(receipt) ? File.ReadAllLines(receipt) : [];
            if (answer.Length < 2 || answer[0] != $"request-{round}" || answer[1] != "clean") return $"Round {round}: no clean receipt, but '{string.Join(" ", answer)}'.";
        }

        if (!File.ReadAllText(Path.Combine(folder, "Logs.txt")).Contains("Final save completed.")) return "The log doesn't mention the final save.";
        return Directory.Exists(Path.Combine(Path.GetTempPath(), "Config")) && File.Exists(Path.Combine(Path.GetTempPath(), "Errors.txt")) ? "It wrote into the folder it was started from." : null;
    }
    finally
    {
        foreach (Process process in started.Where(x => !x.HasExited)) process.Kill();
        foreach (Process process in started) process.WaitForExit();
    }
}

static void DamagedDatabase()
{
    byte[] data = File.ReadAllBytes(@"Database\System.db");
    File.WriteAllBytes(@"Database\System.db", data[..(data.Length / 2)]);
    SEnvir.StartServer();
    WaitFor(Ended, "it to give up");
    True(SEnvir.Phase == EnvirPhase.Faulted && SEnvir.Fault != null, "It didn't report a problem");
    True(!Listening(), "It accepts connections without a database");
}

sealed class CheckFailed(string message) : Exception(message);
