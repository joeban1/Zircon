using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Library.SystemModels;
using MirDB;
using Server;

namespace Zircon.DatabaseTools;

public sealed record ImportResult(string ResultPath, IReadOnlyList<RecordChange> Changes, IReadOnlyList<string> Problems, string BasedOn, string ResultHash)
{
    public bool Allowed => Problems.Count == 0;

    /// <summary>Removes the scratch copy, which has its own folder that nothing else uses.</summary>
    public void Discard()
    {
        string folder = Path.GetDirectoryName(Path.GetDirectoryName(ResultPath));
        if (Path.GetFileName(folder).StartsWith("import-") && Directory.Exists(folder)) Directory.Delete(folder, true);
    }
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

        string scratch = Path.Combine(editor.Folder, $"import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(scratch, "Database"));

        string result = Path.Combine(scratch, "Database", "System.db");
        File.Copy(editor.WorkingPath, result);
        string basedOn = RawDatabase.HashFile(result);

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

        if (problems.Count > 0) return Refuse(result, basedOn, problems);

        RawDatabase before = RawDatabase.Load(editor.WorkingPath), after = RawDatabase.Load(result);
        CheckReport report = PublishCheck.Run(before, after, null);
        List<RecordChange> changes = DatabaseDiff.Compare(before, after);

        problems.AddRange(report.Errors);
        problems.AddRange(FindUnclearLinks(before, after, changes));

        return problems.Count > 0 ? Refuse(result, basedOn, problems) : new ImportResult(result, changes, [], basedOn, after.FileHash);
    }

    private static ImportResult Refuse(string result, string basedOn, List<string> problems)
    {
        ImportResult refused = new(result, [], problems, basedOn, null);
        refused.Discard();
        return refused;
    }

    /// <summary>
    /// The file only holds names, and the converter takes the first record with that name. If there are more, it is a guess.
    /// </summary>
    private static IEnumerable<string> FindUnclearLinks(RawDatabase before, RawDatabase after, List<RecordChange> changes)
    {
        HashSet<(string, int)> touched = [.. changes.Where(x => x.Kind != ChangeKind.Removed).Select(x => (x.Table, x.Index))];

        foreach (LinkField link in ReferenceCatalog.Links.Where(x => !ReferenceCatalog.IsPlainNumber(x)))
        {
            RawTable owner = after.Table(link.Owner), target = after.Table(link.Target);
            if (owner == null || target == null) continue;

            foreach (RawRecord record in owner.Records.Where(x => touched.Contains((link.Owner, x.Index))))
            {
                int index = link.Read(owner, record);
                RawRecord old = before.Table(link.Owner)?.Find(record.Index);

                if (index == 0 || old != null && link.Read(before.Table(link.Owner), old) == index) continue;

                RawRecord linked = target.Find(index);
                if (linked == null) continue;

                int same = after.SameExportName(target, linked).Count;
                if (same > 1) yield return $"{link.Owner} #{record.Index} links to '{after.ExportName(target, linked)}' as its {link.Column}, but {same} records have that name.";
            }
        }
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
        RawDatabase original = RawDatabase.Load(database);
        RawTable before = original.Table(typeof(T).Name);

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

        foreach (T row in rows.Distinct())
        {
            RawRecord old = before.Find(row.Index);
            if (old == null) continue;

            IReadOnlyList<int> same = original.SameExportName(before, old);

            if (same.Count > 1)
                problems.Add($"{Profile.Name(row)} is the name of {same.Count} records (#{string.Join(", #", same)}), so it isn't clear which one to change.");
        }

        using (JsonDocument file = JsonDocument.Parse(File.ReadAllText(jsonPath)))
            FindMergedChildren(TypeModel.Of(typeof(T)), file.RootElement.EnumerateArray().ToList(), rows, problems);

        if (problems.Count > 0) return problems.Distinct().ToList();

        session.Save(true);
        return EditorSession.Verify(session, RawDatabase.Load(database));
    }

    /// <summary>
    /// The converter also matches the lists inside a record by name. Two entries that look the same become one, and the
    /// other is deleted. Then there are fewer afterwards than in the file.
    /// </summary>
    private static void FindMergedChildren(TypeModel model, IReadOnlyList<JsonElement> written, IReadOnlyList<DBObject> records, List<string> problems)
    {
        //The rows come back in the order of the file, so each can be compared with its own.
        for (int i = 0; i < written.Count; i++)
            FindMerged(model, [written[i]], [records[i]], Profile.Name(records[i]), problems);
    }

    private static void FindMerged(TypeModel model, List<JsonElement> written, List<DBObject> records, string root, List<string> problems)
    {
        foreach (ChildModel child in model.Children)
        {
            List<JsonElement> with = written.Where(x => x.TryGetProperty(child.Name, out JsonElement list) && list.ValueKind == JsonValueKind.Array).ToList();
            if (with.Count == 0) continue;

            if (with.Count != written.Count)
            {
                problems.Add($"{root}: some of its records in the file have {child.Caption} and some don't. Export it again.");
                continue;
            }

            List<JsonElement> inFile = with.SelectMany(x => x.GetProperty(child.Name).EnumerateArray()).ToList();
            List<DBObject> now = records.SelectMany(child.Get).ToList();

            if (now.Count != inFile.Count)
                problems.Add($"{root}: the file has {inFile.Count} {child.Caption}, but {now.Count} are left after importing, because some look the same. Change those by hand.");
            else if (inFile.Count > 0)
                FindMerged(TypeModel.Of(child.ChildType), inFile, now, root, problems);
        }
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
