using System.Reflection;
using System.Text.Json;
using MirDB;

namespace Zircon.DatabaseTools;

/// <summary>What the working copy was made from, so publishing can tell whether the server's file changed since.</summary>
public sealed record WorkingCopyInfo(string BaseHash, string Source, DateTime Pulled);

public sealed class EditProblem(string message) : Exception(message);

/// <summary>
/// An open working copy. All changes go through here, so the same rules apply to typing, pasting and bulk edits.
///
/// Folder layout:
///   base.db, base.json     the file as it came from the server
///   Database\System.db     the working copy
///   Versions\              every earlier save
/// </summary>
public sealed class EditorSession
{
    private const int VersionsToKeep = 200;

    public string Folder { get; }
    public string BasePath => Path.Combine(Folder, "base.db");
    public string WorkingPath => Path.Combine(Folder, "Database", "System.db");
    public string VersionsPath => Path.Combine(Folder, "Versions");

    public Session Session { get; private set; }
    public WorkingCopyInfo Info { get; }

    /// <summary>What opening the file changed by itself, for example an upgrade from an older version.</summary>
    public IReadOnlyList<RecordChange> OpenChanges { get; private set; } = [];

    public int UnsavedCount => _changed.Union(_undo.SelectMany(x => x.Select(e => (e.Record.GetType(), e.Record.Index)))).Count();
    public bool HasChanges => _changed.Count > 0 || _undo.Count > 0;
    public bool CanUndo => _undo.Count > 0;

    public event Action Changed;

    /// <summary>Changes that can't be undone any more. The others are counted from the undo list.</summary>
    private readonly HashSet<(Type, int)> _changed = [];
    private readonly Stack<List<(DBObject Record, FieldModel Field, object Old)>> _undo = new();
    private string _workingHash;

    private EditorSession(string folder)
    {
        Folder = folder;
        Info = JsonSerializer.Deserialize<WorkingCopyInfo>(File.ReadAllText(Path.Combine(folder, "base.json")));
    }

    #region Opening and saving

    /// <summary>Starts a new working copy from a System.db. Refuses to replace one with unpublished changes.</summary>
    public static EditorSession Create(string folder, string sourceFile, string description, bool replace = false)
    {
        string full = Path.GetFullPath(folder);

        if (File.Exists(Path.Combine(full, "Database", "System.db")) && !replace)
            throw new InvalidOperationException($"There is already a working copy in {full}.");

        //Read it once first, so a damaged file never becomes a working copy.
        RawDatabase raw = RawDatabase.Load(sourceFile);

        string working = Path.Combine(full, "Database", "System.db");

        if (File.Exists(working))
        {
            Directory.CreateDirectory(Path.Combine(full, "Versions"));
            File.Copy(working, Path.Combine(full, "Versions", $"{DateTime.Now:yyyyMMdd-HHmmss-fff} replaced.db"));
        }

        Directory.CreateDirectory(Path.Combine(full, "Database"));
        CopyOver(sourceFile, Path.Combine(full, "base.db"));
        CopyOver(sourceFile, Path.Combine(full, "Database", "System.db"));
        File.WriteAllText(Path.Combine(full, "base.json"), JsonSerializer.Serialize(new WorkingCopyInfo(raw.FileHash, description, DateTime.Now)));

        return Open(full);
    }

    public static EditorSession Open(string folder)
    {
        EditorSession editor = new(Path.GetFullPath(folder));

        if (!File.Exists(editor.WorkingPath))
            throw new FileNotFoundException("There is no working copy here.", editor.WorkingPath);

        editor.Load();
        return editor;
    }

    private void Load()
    {
        RawDatabase before = RawDatabase.Load(WorkingPath);

        //Opening can upgrade the file and save it straight away, so there has to be a way back first.
        string safety = KeepVersion("before-open");

        Session session = new(SessionMode.System, Path.Combine(Folder, "Database") + "\\", VersionsPath + "\\") { BackUp = false };
        session.Initialize(ReferenceCatalog.Assemblies);

        _workingHash = RawDatabase.HashFile(WorkingPath);
        OpenChanges = _workingHash == before.FileHash ? [] : DatabaseDiff.Compare(before, RawDatabase.Load(WorkingPath));

        if (_workingHash == before.FileHash) File.Delete(safety);

        Session = session;
        _changed.Clear();
        _undo.Clear();
    }

    /// <summary>Throws away everything since the last save.</summary>
    public void Reload()
    {
        Load();
        Changed?.Invoke();
    }

    /// <summary>
    /// Saves, reads the file back and compares it with what is in memory. If anything is off, the previous file is put
    /// back and an exception says why.
    /// </summary>
    public void Save()
    {
        if (!HasChanges) return;

        if (RawDatabase.HashFile(WorkingPath) != _workingHash)
            throw new EditProblem("The working copy was changed by something else since it was opened. Nothing was saved.");

        string previous = KeepVersion("save");

        try
        {
            Session.Save(true);

            List<string> problems = Verify(Session, RawDatabase.Load(WorkingPath));

            if (problems.Count > 0)
                throw new InvalidDataException("The saved file doesn't match: " + string.Join(" ", problems.Take(5)));
        }
        catch (Exception ex)
        {
            File.Copy(previous, WorkingPath, true);

            //If the session thinks it has saved, another Save would do nothing, so it can't be kept.
            if (Session.HasUnsavedChanges())
                throw new EditProblem($"Saving failed. The previous version was put back and your changes are still here, so you can try again. {ex.Message}");

            Reload();
            throw new EditProblem($"Saving failed. The previous version was put back and reopened, so changes since then are gone. {ex.Message}");
        }

        _workingHash = RawDatabase.HashFile(WorkingPath);
        _changed.Clear();
        _undo.Clear();
        Changed?.Invoke();
    }

    /// <summary>Compares every stored field of every record in memory with the bytes in the file.</summary>
    public static List<string> Verify(Session session, RawDatabase raw)
    {
        List<string> problems = [];

        foreach (Type type in session.GetRecordTypes(true))
        {
            TypeModel model = TypeModel.Of(type);
            RawTable table = raw.Table(type.Name);
            List<DBObject> records = session.GetRecords(type);

            if (table == null)
            {
                problems.Add($"{type.Name} is missing.");
                continue;
            }

            if (table.Records.Count != records.Count)
                problems.Add($"{type.Name} has {table.Records.Count} records in the file and {records.Count} in memory.");

            if (table.Counter != session.GetIndexCounter(type))
                problems.Add($"{type.Name} has the wrong index counter.");

            foreach (DBObject record in records)
            {
                RawRecord stored = table.Find(record.Index);

                if (stored == null)
                {
                    problems.Add($"{type.Name} #{record.Index} is not in the file.");
                    continue;
                }

                foreach (FieldModel field in model.StoredFields)
                {
                    object value = field.Get(record);
                    string memory = field.Kind == FieldKind.Link ? ((value as DBObject)?.Index ?? 0).ToString() : RawDatabase.ValueText(value);

                    if (!SameValue(field, memory, RawDatabase.ValueText(table.Value(stored, field.Name))))
                        problems.Add($"{type.Name} #{record.Index} {field.Name} is different in the file.");
                }
            }
        }

        return problems;
    }

    private static bool SameValue(FieldModel field, string memory, string file)
    {
        if (memory == file) return true;

        //Cells are stored in whole bytes, so the length can be rounded up.
        return field.Type == typeof(System.Collections.BitArray) && memory[(memory.IndexOf(':') + 1)..] == file[(file.IndexOf(':') + 1)..];
    }

    private string KeepVersion(string reason)
    {
        Directory.CreateDirectory(VersionsPath);

        string path;
        int attempt = 0;
        do path = Path.Combine(VersionsPath, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}{(attempt++ == 0 ? "" : "-" + attempt)} {reason}.db");
        while (File.Exists(path));

        File.Copy(WorkingPath, path);

        if (RawDatabase.HashFile(path) != RawDatabase.HashFile(WorkingPath))
            throw new IOException("The backup of the working copy doesn't match it. Nothing was changed.");

        foreach (FileInfo old in new DirectoryInfo(VersionsPath).GetFiles("*.db").OrderByDescending(x => x.Name).Skip(VersionsToKeep))
            old.Delete();

        return path;
    }

    private static void CopyOver(string source, string target)
    {
        string temporary = target + ".new";
        File.Copy(source, temporary, true);
        File.Move(temporary, target, true);
    }

    /// <summary>Replaces the working copy with a finished import. The version before it is kept.</summary>
    public void Accept(ImportResult import)
    {
        if (HasChanges) throw new EditProblem("Save or undo your changes first.");
        if (!import.Allowed) throw new EditProblem(string.Join(Environment.NewLine, import.Problems));

        //What gets installed has to be exactly what was shown.
        if (RawDatabase.HashFile(WorkingPath) != import.BasedOn || _workingHash != import.BasedOn || RawDatabase.HashFile(import.ResultPath) != import.ResultHash)
            throw new EditProblem("The database changed after the import was prepared. Import the file again.");

        string previous = KeepVersion("import");
        CopyOver(import.ResultPath, WorkingPath);

        try
        {
            Reload();
        }
        catch
        {
            File.Copy(previous, WorkingPath, true);
            Load();
            throw;
        }
        finally
        {
            import.Discard();
        }
    }

    public List<RecordChange> ChangesSincePull() => DatabaseDiff.Compare(RawDatabase.Load(BasePath), RawDatabase.Load(WorkingPath));

    #endregion

    #region Editing

    public sealed record Edit(DBObject Record, FieldModel Field, object Value);

    /// <summary>Makes all of the edits, or none of them.</summary>
    public void Apply(IReadOnlyCollection<Edit> edits)
    {
        if (edits.Count == 0) return;

        foreach (IGrouping<DBObject, Edit> record in edits.GroupBy(x => x.Record))
        {
            Dictionary<string, object> values = [];
            foreach (Edit edit in record) values[edit.Field.Name] = edit.Value;

            CheckFields(TypeModel.Of(record.Key.GetType()), record.Key, values);
        }

        List<(DBObject, FieldModel, object)> undo = [];

        try
        {
            foreach (Edit edit in edits)
            {
                object old = edit.Field.Get(edit.Record);
                if (Equals(old, edit.Value)) continue;

                undo.Add((edit.Record, edit.Field, old));
                edit.Field.Property.SetValue(edit.Record, edit.Value);
            }

            //Two edits can each be fine alone and clash together, such as two rows given the same map.
            foreach (DBObject record in edits.Select(x => x.Record).Distinct())
            {
                TypeModel model = TypeModel.Of(record.GetType());
                if (Profile.RecordProblem(Session, model.Type, record, x => model.Type.GetProperty(x)?.GetValue(record)) is { } problem)
                    throw new EditProblem(problem);
            }
        }
        catch
        {
            Restore(undo);
            throw;
        }

        if (undo.Count == 0) return;

        _undo.Push(undo);
        Changed?.Invoke();
    }

    private void ForgetUndo()
    {
        foreach (List<(DBObject Record, FieldModel Field, object Old)> edits in _undo)
            foreach ((DBObject record, _, _) in edits) _changed.Add((record.GetType(), record.Index));

        _undo.Clear();
    }

    public void Undo()
    {
        if (!_undo.TryPop(out List<(DBObject Record, FieldModel Field, object Old)> edits)) return;

        Restore(edits);
        Changed?.Invoke();
    }

    private static void Restore(List<(DBObject Record, FieldModel Field, object Old)> edits)
    {
        for (int i = edits.Count - 1; i >= 0; i--)
            edits[i].Field.Property.SetValue(edits[i].Record, edits[i].Old);
    }

    /// <summary>
    /// Adds a finished record at the end of its table. Nothing is created until every value has been checked, because a
    /// half-made record can't be taken back without using up its number.
    /// </summary>
    public DBObject Add(TypeModel model, IReadOnlyDictionary<string, object> values, ChildModel childOf = null, DBObject parent = null)
    {
        return AddAll(model, [values], childOf, parent)[0];
    }

    public List<DBObject> AddAll(TypeModel model, IReadOnlyList<IReadOnlyDictionary<string, object>> rows, ChildModel childOf = null, DBObject parent = null)
    {
        if (!model.Editable) throw new EditProblem($"{model.Caption} can't be edited here.");

        List<Dictionary<string, object>> checkedRows = [];

        foreach (IReadOnlyDictionary<string, object> row in rows)
        {
            Dictionary<string, object> values = new(Defaults.For(model));
            foreach ((string name, object value) in row) values[name] = value;
            if (childOf != null) values[childOf.ParentLink.Name] = parent;

            CheckFields(model, null, values);
            checkedRows.Add(values);
        }

        CheckTogether(model, checkedRows, childOf, parent);

        List<DBObject> added = [];

        foreach (Dictionary<string, object> values in checkedRows)
        {
            DBObject record = Session.CreateRecord(model.Type);

            //The parent goes first, as other fields can depend on it.
            foreach ((string name, object value) in values.OrderBy(x => x.Key == childOf?.ParentLink.Name ? 0 : 1))
                model.Field(name).Property.SetValue(record, value);

            added.Add(record);
            _changed.Add((model.Type, record.Index));
        }

        //Undoing an edit from before this point could bring back a link the new record relies on.
        ForgetUndo();
        Changed?.Invoke();
        return added;
    }

    /// <summary>Rules about a whole list have to see the rows that are being added with it.</summary>
    private static void CheckTogether(TypeModel model, List<Dictionary<string, object>> rows, ChildModel childOf, DBObject parent)
    {
        if (rows.Count < 2) return;

        string unique = model.Type == typeof(Library.SystemModels.CraftingIngredientInfo) ? "Item" : model.Type == typeof(Library.SystemModels.DungeonMapInfo) ? "Map" : null;

        if (unique != null && rows.Select(x => x.GetValueOrDefault(unique)).Where(x => x != null).GroupBy(x => x).FirstOrDefault(x => x.Count() > 1) is { } twice)
            throw new EditProblem($"{Profile.Name((DBObject)twice.Key)} is in there twice.");

        if (model.Type == typeof(Library.SystemModels.CraftingIngredientInfo) && childOf != null && childOf.Get(parent).Count + rows.Count > 5)
            throw new EditProblem("A crafting design can have at most five ingredients.");

        if (model.Type == typeof(Library.SystemModels.CurrencyInfo))
            throw new EditProblem("Add currencies one at a time.");
    }

    private void CheckFields(TypeModel model, DBObject record, Dictionary<string, object> values)
    {
        object Read(string name) => values.TryGetValue(name, out object value) ? value
            : record != null ? model.Type.GetProperty(name)?.GetValue(record) : null;

        foreach ((string name, object value) in values)
        {
            FieldModel field = model.Field(name) ?? throw new EditProblem($"{model.Caption} has no field {name}.");

            if (!field.Editable) throw new EditProblem($"{field.Caption} can't be edited.");
            if (value == null && field.Type.IsValueType) throw new EditProblem($"{field.Caption} can't be empty.");
            if (value != null && !field.Type.IsInstanceOfType(value)) throw new EditProblem($"{field.Caption} can't be set to that.");

            if (value is DBObject link)
            {
                if (link.IsRemoved()) throw new EditProblem($"{Profile.Name(link)} was deleted.");
                if (Profile.LinkProblem(model.Type, name, link, Read) is { } linkProblem) throw new EditProblem(linkProblem);
            }

            if (field.Kind == FieldKind.Choice && Profile.AllowedValues(model.Type, name) is { } allowed && !allowed.Contains(value))
                throw new EditProblem($"{value} can't be used here.");
        }

        if (Profile.RecordProblem(Session, model.Type, record, Read) is { } problem) throw new EditProblem(problem);
    }

    /// <summary>Runs a delete. If it goes wrong the working copy is reopened, which loses unsaved edits but never data.</summary>
    public void Delete(DeletePlan plan)
    {
        if (!plan.Allowed) throw new EditProblem(string.Join(Environment.NewLine, plan.Blockers));

        try
        {
            plan.Run();
        }
        catch (Exception ex)
        {
            Reload();
            throw new EditProblem($"Deleting failed, so the working copy was reopened from the last save. {ex.Message}");
        }

        foreach (DBObject record in plan.Records) _changed.Add((record.GetType(), record.Index));
        ForgetUndo();
        Changed?.Invoke();
    }

    public void Run(IEnumerable<Repair> repairs)
    {
        foreach (Repair repair in repairs)
        {
            repair.Apply();
            _changed.Add((typeof(Repair), _changed.Count + 1));
        }

        ForgetUndo();
        Changed?.Invoke();
    }

    /// <summary>Stores the cells drawn in the map viewer. New arrays every time, or the change isn't noticed.</summary>
    public void SetRegion(Library.SystemModels.MapRegion region, System.Collections.BitArray bits, System.Drawing.Point[] points, int size)
    {
        region.BitRegion = bits == null ? null : new System.Collections.BitArray(bits);
        region.PointRegion = points?.ToArray();
        region.Size = size;

        _changed.Add((region.GetType(), region.Index));
        ForgetUndo();
        Changed?.Invoke();
    }

    #endregion
}
