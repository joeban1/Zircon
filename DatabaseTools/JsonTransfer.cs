using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Library.SystemModels;
using MirDB;
using Server;

namespace Zircon.DatabaseTools;

public sealed record ImportResult(string ResultPath, IReadOnlyList<RecordChange> Changes, IReadOnlyList<string> Problems)
{
    public bool Allowed => Problems.Count == 0;
}

/// <summary>
/// JSON export and import, using the server's own converters so files stay compatible with the old editor.
///
/// Those converters remember the first session they ever saw and match records by name alone, so an import runs in its
/// own process on a scratch copy, and the result is compared before anything is kept.
/// </summary>
public static class JsonTransfer
{
    public const string ToolName = "DatabaseTool";

    public static bool CanImport(Type type) => type != typeof(MapRegion) && Profile.IsEditable(type);

    public static void Export(Session session, Type type, IReadOnlyList<DBObject> records, string path)
    {
        Call(nameof(ExportTyped), type, session, records, path);
    }

    private static void ExportTyped<T>(Session session, IReadOnlyList<DBObject> records, string path) where T : DBObject, new()
    {
        JsonSerializerOptions options = new() { WriteIndented = true, Converters = { new DBObjectArrayConverter<T>(session) } };
        File.WriteAllText(path, JsonSerializer.Serialize(records.Cast<T>().ToArray(), options));
    }

    /// <summary>Tries an import on a scratch copy of the working copy.</summary>
    public static ImportResult Try(EditorSession editor, Type type, string jsonPath)
    {
        if (editor.HasChanges) throw new EditProblem("Save or undo your changes first.");

        string scratch = Path.Combine(editor.Folder, "Import");
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        Directory.CreateDirectory(Path.Combine(scratch, "Database"));

        string result = Path.Combine(scratch, "Database", "System.db");
        File.Copy(editor.WorkingPath, result);

        string tool = Path.Combine(AppContext.BaseDirectory, ToolName + ".dll");

        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { tool, "import", scratch, type.Name, Path.GetFullPath(jsonPath) }) start.ArgumentList.Add(argument);

        using Process process = Process.Start(start);
        Task<string> errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();

        if (!process.WaitForExit(120_000))
        {
            process.Kill(true);
            throw new EditProblem("The import took too long and was stopped. Nothing was changed.");
        }

        List<string> problems = output.Split('\n').Where(x => x.StartsWith("PROBLEM ")).Select(x => x[8..].Trim()).ToList();

        if (process.ExitCode != 0 && problems.Count == 0)
            problems.Add("The import failed. " + (errors.Result.Length > 0 ? errors.Result.Split('\n')[0].Trim() : output.Trim()));

        if (problems.Count > 0) return new ImportResult(result, [], problems);

        RawDatabase before = RawDatabase.Load(editor.WorkingPath), after = RawDatabase.Load(result);
        CheckReport report = PublishCheck.Run(before, after, null);

        return new ImportResult(result, DatabaseDiff.Compare(before, after), report.Errors);
    }

    /// <summary>The part that runs in its own process. Returns what is wrong, or nothing if the result was saved.</summary>
    public static List<string> ImportInThisProcess(string folder, string typeName, string jsonPath)
    {
        if (!ReferenceCatalog.Types.TryGetValue(typeName, out Type type) || !CanImport(type))
            return [$"{typeName} can't be imported."];

        return (List<string>)Call(nameof(ImportTyped), type, folder, jsonPath);
    }

    private static List<string> ImportTyped<T>(string folder, string jsonPath) where T : DBObject, new()
    {
        string database = Path.Combine(folder, "Database", "System.db");
        RawTable before = RawDatabase.Load(database).Table(typeof(T).Name);

        Session session = new(SessionMode.System, Path.Combine(folder, "Database") + "\\", folder + "\\") { BackUp = false };
        session.Initialize(ReferenceCatalog.Assemblies);

        ImportReferenceResolver.SetDeferredResolution(true);

        JsonSerializerOptions options = new() { PropertyNameCaseInsensitive = true, Converters = { new DBObjectArrayConverter<T>(session) } };
        T[] rows = JsonSerializer.Deserialize<T[]>(File.ReadAllText(jsonPath), options);

        (_, int remaining) = ImportReferenceResolver.ResolvePendingReferences(session);

        List<string> problems = [];

        if (remaining > 0)
            problems.Add($"{remaining} link{(remaining == 1 ? " points at a record" : "s point at records")} that don't exist here.");

        foreach (IGrouping<T, T> twice in rows.GroupBy(x => x).Where(x => x.Count() > 1))
            problems.Add($"{twice.Count()} rows in the file all match {Profile.Name(twice.Key)} #{twice.Key.Index}, so they would overwrite each other.");

        Dictionary<string, List<int>> names = before.Records.GroupBy(x => ReferenceCatalog.Identity(before, x)).ToDictionary(x => x.Key, x => x.Select(r => r.Index).ToList());

        foreach (T row in rows.Distinct())
        {
            RawRecord old = before.Find(row.Index);
            if (old == null) continue;

            List<int> same = names[ReferenceCatalog.Identity(before, old)];

            if (same.Count > 1)
                problems.Add($"{Profile.Name(row)} is the name of {same.Count} records (#{string.Join(", #", same)}), so it isn't clear which one to change.");
        }

        if (problems.Count > 0) return problems.Distinct().ToList();

        session.Save(true);
        return EditorSession.Verify(session, RawDatabase.Load(database));
    }

    private static object Call(string method, Type type, params object[] arguments)
    {
        try
        {
            return typeof(JsonTransfer).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(type).Invoke(null, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
