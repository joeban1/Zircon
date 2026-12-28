using Library.SystemModels;
using MirDB;
using Zircon.DatabaseTools;

//Exit codes: 0 fine, 1 problems found, 2 could not run.
try
{
    switch (args.FirstOrDefault())
    {
        case "info": return Info(args[1]);
        case "diff": return Diff(args[1], args[2]);
        case "check": return Check(args[1..]);
        case "import": return Import(args[1], args[2], args[3]);
    }

    Console.WriteLine("""
        DatabaseTool info  <System.db>
        DatabaseTool diff  <before> <after>
        DatabaseTool check <current System.db> <new System.db> [--players <Users.db>] [--config <Server.ini>]
        """);
    return 2;
}
catch (Exception ex)
{
    Console.WriteLine($"COULD NOT RUN: {ex.Message}");
    Console.Error.WriteLine(ex);
    return 2;
}

static int Info(string path)
{
    RawDatabase database = RawDatabase.Load(path);
    RawTable version = database.Table(DatabaseDiff.VersionTable);

    Console.WriteLine($"{path}\nsha256 {database.FileHash}");
    if (version?.Records.Count > 0) Console.WriteLine($"version {version.Value(version.Records[0], nameof(SystemDatabaseInfo.Version))}");
    foreach (RawTable table in database.Tables.Where(x => x.Records.Count > 0)) Console.WriteLine($"{table.Records.Count,7}  {table.Name}");
    return 0;
}

static int Diff(string before, string after)
{
    List<RecordChange> changes = DatabaseDiff.Compare(RawDatabase.Load(before), RawDatabase.Load(after));
    foreach (RecordChange change in changes) Console.WriteLine(change);
    Console.WriteLine($"{changes.Count} records differ.");
    return changes.Count == 0 ? 0 : 1;
}

static int Check(string[] args)
{
    string players = Option(args, "--players"), config = Option(args, "--config");

    RawDatabase current = RawDatabase.Load(args[0]), candidate = RawDatabase.Load(args[1]);
    CheckReport report = PublishCheck.Run(current, candidate, players == null ? null : RawDatabase.Load(players), config == null ? [] : ConfigLinks(config));

    if (players != null) TryLoading(args[1], players, config, report);

    foreach (string line in report.Lines()) Console.WriteLine(line);
    return report.Passed ? 0 : 1;
}

static string Option(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i < 0 ? null : args[i + 1];
}

static IEnumerable<(string, string, int)> ConfigLinks(string path)
{
    foreach (string line in File.ReadAllLines(path))
        foreach (string name in new[] { "MysteryShipRegionIndex", "LairRegionIndex" })
            if (line.StartsWith(name + "=") && int.TryParse(line[(name.Length + 1)..], out int index))
                yield return (name, nameof(MapRegion), index);
}

//The last word is the server's own loader, on copies in a temporary folder.
static void TryLoading(string system, string users, string config, CheckReport report)
{
    string folder = Directory.CreateTempSubdirectory("zircon-check-").FullName;

    try
    {
        File.Copy(system, Path.Combine(folder, "System.db"));
        File.Copy(users, Path.Combine(folder, "Users.db"));

        Session session = new(SessionMode.Users, folder + "\\", folder + "\\") { BackUp = false };
        session.Initialize(ReferenceCatalog.Assemblies);

        report.Notes.Add($"The server's own loader opened both files (version {session.SystemDatabaseVersion}).");

        if (config == null)
        {
            report.Warnings.Add("Starting the server with it was not tried, because there are no settings to start with.");
            return;
        }

        //Now everything a real start does, short of opening the network. This finds things no rule here knows about.
        string home = Path.GetDirectoryName(Path.GetFullPath(config));
        Environment.CurrentDirectory = home;

        foreach (string line in File.ReadAllLines(config))
            if (line.StartsWith("MapPath=")) Server.Envir.Config.MapPath = line[8..];

        if (!Directory.Exists(Server.Envir.Config.MapPath))
        {
            report.Errors.Add($"The maps in {Server.Envir.Config.MapPath} can't be found, so starting the server can't be tried.");
            return;
        }

        Server.Envir.SEnvir.TryStart(folder);

        List<string> missing = [.. Server.Envir.SEnvir.Logs.Where(x => x.Contains("Bad ", StringComparison.Ordinal) || x.Contains("not found", StringComparison.OrdinalIgnoreCase)).Take(5)];
        foreach (string line in missing) report.Warnings.Add("While starting: " + line);
        report.Notes.Add("A trial start of the server worked.");
    }
    catch (Exception ex)
    {
        report.Errors.Add($"The server can't start with these files: {ex.GetBaseException().Message}");
        Console.Error.WriteLine(ex);
    }
    finally
    {
        Directory.Delete(folder, true);
    }
}

static int Import(string folder, string type, string json)
{
    List<string> problems = JsonTransfer.ImportInThisProcess(folder, type, json);
    foreach (string problem in problems) Console.WriteLine("PROBLEM " + problem);
    return problems.Count == 0 ? 0 : 1;
}
