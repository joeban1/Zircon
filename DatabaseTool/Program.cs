using System.ComponentModel;
using System.Reflection;
using Library;
using Library.SystemModels;
using MirDB;
using Server.Envir;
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
        case "format": return Format(args[1], args[2]);
    }

    Console.WriteLine("""
        DatabaseTool info  <System.db>
        DatabaseTool diff  <before> <after>
        DatabaseTool check <current System.db> <new System.db> [--players <Users.db>] [--config <Server.ini>] [--strict]
        DatabaseTool format <written by the program that will use it> <file to give it>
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
    CheckReport report = PublishCheck.Run(current, candidate, players == null ? null : RawDatabase.Load(players), config == null ? [] : ConfigLinks(config), args.Contains("--strict"));

    if (players != null) TryStarting(args.Contains("--strict") ? null : args[0], args[1], players, config, report);

    foreach (string line in report.Lines()) Console.WriteLine(line);
    return report.Passed ? 0 : 1;
}

//A program writes every table and field it knows into its files, also the empty ones. So an old file shows what the program
//that wrote it can read, and anything else in the new one would be lost.
static int Format(string known, string offered)
{
    RawDatabase program = RawDatabase.Load(known), file = RawDatabase.Load(offered);
    List<string> problems = [];

    foreach (RawTable table in file.Tables.Where(x => x.Records.Count > 0))
    {
        RawTable same = program.Tables.FirstOrDefault(x => x.TypeName == table.TypeName);

        if (same == null) problems.Add($"It doesn't know the table {table.Name} ({table.Records.Count} records).");
        else
            problems.AddRange(table.Columns.Where(x => same.Columns.FirstOrDefault(y => y.Name == x.Name)?.Type != x.Type).Select(x => $"It doesn't know the field {table.Name}.{x.Name}, or stores it differently."));
    }

    foreach (string problem in problems) Console.WriteLine("  ERROR  " + problem);
    Console.WriteLine(problems.Count == 0 ? "RESULT: SAME FORMAT" : "RESULT: DIFFERENT FORMAT");
    return problems.Count == 0 ? 0 : 1;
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

//The last word is the server itself. It starts on copies in a temporary folder, with the real settings and maps, and does
//everything a real start does short of opening the network. This finds things no rule here knows about.
//Without a current database nothing is excused as having been that way before.
static void TryStarting(string current, string candidate, string users, string config, CheckReport report)
{
    if (config == null)
    {
        report.Warnings.Add("Starting the server with it was not tried, because there are no settings to start with.");
        return;
    }

    LoadSettings(config);

    if (!Directory.Exists(Config.MapPath))
    {
        report.Errors.Add($"The maps in {Config.MapPath} can't be found, so starting the server can't be tried.");
        return;
    }

    Trial trial;

    try
    {
        trial = Trial.Run(candidate, users, config);
    }
    catch (Exception ex)
    {
        report.Errors.Add($"The server can't start with these files: {ex.GetBaseException().Message}");
        Console.Error.WriteLine(ex);
        return;
    }

    report.Notes.Add("A trial start of the server worked.");

    if (trial.Removed.Count == 0 && trial.NowhereToStart.Count == 0) return;

    //Something is off. It only counts if it isn't already so today.
    Trial today = current == null ? new Trial([], []) : Trial.Run(current, users, config);

    foreach (IGrouping<string, (string Table, int Index)> lost in trial.Removed.Except(today.Removed).GroupBy(x => x.Table))
        report.Errors.Add($"Starting the server with it takes {lost.Count()} {lost.Key} away from the players (#{string.Join(", #", lost.Take(8).Select(x => x.Index))}).");

    foreach (MirClass name in trial.NowhereToStart.Except(today.NowhereToStart))
        report.Errors.Add($"A new {name} would have nowhere to start. That needs a safe zone for the class with a usable bind region.");
}

//Read by hand, because the normal way reads and writes next to this program.
static void LoadSettings(string path)
{
    Dictionary<string, PropertyInfo> settings = typeof(Config).GetProperties(BindingFlags.Public | BindingFlags.Static).ToDictionary(x => x.Name);

    foreach (string line in File.ReadAllLines(path))
    {
        int equals = line.IndexOf('=');
        if (equals <= 0 || !settings.TryGetValue(line[..equals], out PropertyInfo setting)) continue;

        try
        {
            setting.SetValue(null, TypeDescriptor.GetConverter(setting.PropertyType).ConvertFromString(line[(equals + 1)..]));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            //The server keeps its default for a value it can't read, and so does this.
        }
    }

    Config.MapPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), Config.MapPath ?? ""));
}

static int Import(string folder, string type, string json)
{
    List<string> problems = JsonTransfer.ImportInThisProcess(folder, type, json);
    foreach (string problem in problems) Console.WriteLine("PROBLEM " + problem);
    return problems.Count == 0 ? 0 : 1;
}

internal sealed record Trial(HashSet<(string Table, int Index)> Removed, HashSet<MirClass> NowhereToStart)
{
    public static Trial Run(string system, string users, string config)
    {
        string folder = Directory.CreateTempSubdirectory("zircon-trial-").FullName, home = Environment.CurrentDirectory;

        try
        {
            string database = Path.Combine(folder, "Database"), experience = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config)), "Config", "ExperienceList.txt");
            Directory.CreateDirectory(database);
            Directory.CreateDirectory(Path.Combine(folder, "Config"));
            File.Copy(system, Path.Combine(database, "System.db"));
            File.Copy(users, Path.Combine(database, "Users.db"));
            if (File.Exists(experience)) File.Copy(experience, Path.Combine(folder, "Config", "ExperienceList.txt"));

            //Anything the server writes while starting ends up in the temporary folder.
            Environment.CurrentDirectory = folder;

            RawDatabase players = RawDatabase.Load(Path.Combine(database, "Users.db"));
            HashSet<(string, int)> removed = [.. players.Tables.SelectMany(x => x.Records.Select(r => (x.Name, r.Index)))];

            //An item can stay in the table and still be gone, if it no longer belongs to anybody.
            LinkField[] owners = ReferenceCatalog.Links.Where(x => ReferenceCatalog.IsPlayerData(ReferenceCatalog.Types[x.Owner]) && ReferenceCatalog.IsPlayerData(ReferenceCatalog.Types[x.Target])).ToArray();
            HashSet<MirClass> nowhere = [];

            SEnvir.TryStart(database, () =>
            {
                foreach (Type type in SEnvir.Session.GetRecordTypes(false))
                    foreach (DBObject record in SEnvir.Session.GetRecords(type))
                        if (!record.IsTemporary) removed.Remove((type.Name, record.Index));

                foreach (LinkField link in owners)
                {
                    RawTable table = players.Table(link.Owner), target = players.Table(link.Target);
                    if (table == null || target == null) continue;

                    PropertyInfo property = ReferenceCatalog.Types[link.Owner].GetProperty(link.Column);

                    foreach (DBObject record in SEnvir.Session.GetRecords(property.ReflectedType))
                        if (table.Find(record.Index) is { } stored && link.Read(table, stored) is var index and > 0 && target.Find(index) != null && property.GetValue(record) == null)
                            removed.Add((link.Name, record.Index));
                }

                foreach ((MirClass name, RequiredClass flag) in new[] { (MirClass.Warrior, RequiredClass.Warrior), (MirClass.Wizard, RequiredClass.Wizard), (MirClass.Taoist, RequiredClass.Taoist), (MirClass.Assassin, RequiredClass.Assassin) })
                    if (!SEnvir.SafeZoneInfoList.Binding.Any(x => (x.StartClass & flag) == flag && x.ValidBindPoints.Count > 0)) nowhere.Add(name);
            });

            return new Trial(removed, nowhere);
        }
        finally
        {
            Environment.CurrentDirectory = home;
            Directory.Delete(folder, true);
        }
    }
}
