using System.Collections;
using System.Drawing;
using Library;
using Library.SystemModels;
using MirDB;
using Server.DBModels;
using Server.Envir;
using Zircon.DatabaseTools;

//Usage: DataEditorChecks <a System.db to copy>. The file itself is only read.
if (args.Length < 1 || !File.Exists(args[0]))
{
    Console.WriteLine("DataEditorChecks <System.db>");
    return 2;
}

string source = Path.GetFullPath(args[0]);
string sourceHash = RawDatabase.HashFile(source);
string root = Directory.CreateTempSubdirectory("zircon-editor-checks-").FullName;
int passed = 0, failed = 0, folders = 0;

try
{
    (string Name, Action Check)[] checks =
    [
        ("Every table can be described", Tables),
        ("Opening and saving without edits leaves the file alone", NoOp),
        ("One edit of every kind only touches that record", EveryKind),
        ("Editing sorted and filtered rows hits the right record", Sorted),
        ("A refused edit leaves nothing behind", Refused),
        ("New records go at the end and only use one number", Adding),
        ("Undo puts everything back", Undo),
        ("Deleting one of every type is clean or refused", DeleteEverything),
        ("Deleting something that is used is refused", DeleteRefusals),
        ("Deleting a castle keeps its map", DeleteCastle),
        ("Table rules are enforced", Rules),
        ("Text goes in and comes out the same", TextRoundTrip),
        ("Region cells survive both ways of storing them", Regions),
        ("A failed save keeps a good file", FailedSave),
        ("A file changed from outside is not overwritten", ChangedOutside),
        ("JSON exports import again without changes, or are refused", Json),
        ("The publish check passes an honest edit", CheckPasses),
        ("The publish check catches lost and moved records", CheckCatches),
        ("The publish check protects every kind of player link", CheckPlayers),
        ("Changes made while a save is being written are kept", ChangesDuringSave),
        ("An import that is no longer what was shown is refused", StaleImport),
        ("An import doesn't guess which record a name means", UnclearImport),
        ("New records start with the values that were shown", ShownDefaults),
        ("The file reader notices records the server would drop", HiddenRecords)
    ];

    //Each check has its own copy of the database, so they can run side by side.
    Parallel.ForEach(checks, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) }, x => Run(x.Name, x.Check));
}
finally
{
    Directory.Delete(root, true);
}

if (RawDatabase.HashFile(source) != sourceHash)
{
    Console.WriteLine("FAIL  The source file was modified!");
    failed++;
}

Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

void Run(string name, Action check)
{
    try
    {
        check();
        Interlocked.Increment(ref passed);
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception ex)
    {
        Interlocked.Increment(ref failed);
        Console.WriteLine($"FAIL  {name}\n      {ex.Message}\n{(ex is CheckFailed ? "" : ex.StackTrace)}");
    }
}

EditorSession Fresh() => EditorSession.Create(Path.Combine(root, "w" + Interlocked.Increment(ref folders)), source, "checks");

static void True(bool value, string message)
{
    if (!value) throw new CheckFailed(message);
}

static void Same<T>(T wanted, T got, string message)
{
    if (!EqualityComparer<T>.Default.Equals(wanted, got)) throw new CheckFailed($"{message}: expected {wanted}, got {got}");
}

static void Refuses(Action action, string message)
{
    try
    {
        action();
    }
    catch (EditProblem)
    {
        return;
    }

    throw new CheckFailed(message + " was allowed");
}

static void Set(EditorSession editor, DBObject record, string field, object value) =>
    editor.Apply([new EditorSession.Edit(record, TypeModel.Of(record.GetType()).Field(field), value)]);

static List<RecordChange> SaveAndCompare(EditorSession editor)
{
    editor.Save();
    return editor.ChangesSincePull();
}

static void OnlyChanged(List<RecordChange> changes, params string[] wanted)
{
    string got = string.Join(", ", changes.Select(x => $"{x.Kind} {x.Table}#{x.Index}").Order());
    Same(string.Join(", ", wanted.Order()), got, "Changed records");
}

void Tables()
{
    EditorSession editor = Fresh();
    RawDatabase raw = RawDatabase.Load(source);

    foreach (Type type in editor.Session.GetRecordTypes(true))
    {
        TypeModel model = TypeModel.Of(type);
        RawTable table = raw.Table(type.Name);

        True(Profile.IsKnown(type), $"{type.Name} is new. Add it to Profile.cs once it has been looked at");
        Same(table.Records.Count, editor.Session.GetRecords(type).Count, $"{type.Name} records");
        Same(string.Join(",", table.Columns.Select(x => x.Name)), string.Join(",", model.StoredFields.Select(x => x.Name)), $"{type.Name} fields");

        foreach (FieldModel field in model.StoredFields)
            True(field.Editable || !model.Editable || TypeModel.IsHidden(field.Property) || Profile.IsReadOnly(type, field.Name) || field.Kind == FieldKind.Region,
                $"{field} can't be edited and isn't a known exception");

        foreach (DBObject record in editor.Session.GetRecords(type).Take(50))
            True(Profile.Name(record).Length > 0, $"{type.Name} has no name");
    }

    Same(0, EditorSession.Verify(editor.Session, raw).Count, "Fields that differ from the file");
    True(!editor.HasChanges, "Looking at the tables changed something");
}

void NoOp()
{
    EditorSession editor = Fresh();
    editor.Save();
    Same(sourceHash, RawDatabase.HashFile(editor.WorkingPath), "File hash");
    Same(0, editor.OpenChanges.Count, "Changes from opening");
}

void EveryKind()
{
    EditorSession editor = Fresh();
    List<string> wanted = [];
    HashSet<FieldKind> kinds = [];
    List<string> refused = [];
    int fields = 0;

    foreach (Type type in editor.Session.GetRecordTypes(true).Where(Profile.IsEditable))
    {
        List<DBObject> records = editor.Session.GetRecords(type);
        if (records.Count == 0) continue;

        DBObject record = records[records.Count / 2];
        bool changed = false;

        foreach (FieldModel field in TypeModel.Of(type).Fields.Where(x => x.Editable && x.Kind != FieldKind.Link))
        {
            object old = field.Get(record), value = Different(field, old);
            if (value == null) continue;

            try
            {
                editor.Apply([new EditorSession.Edit(record, field, value)]);
            }
            catch (EditProblem)
            {
                refused.Add(field.ToString()); //A rule applies to this field.
                continue;
            }

            changed = true;
            fields++;
            kinds.Add(field.Kind);
        }

        if (changed) wanted.Add($"Changed {type.Name}#{record.Index}");
    }

    OnlyChanged(SaveAndCompare(editor), [.. wanted]);
    True(fields > 200, $"Only {fields} fields were tried");
    True(refused.Count <= 3, "Refused: " + string.Join(", ", refused));
    foreach (FieldKind kind in new[] { FieldKind.Text, FieldKind.LongText, FieldKind.Integer, FieldKind.Decimal, FieldKind.Boolean, FieldKind.Choice, FieldKind.Flags, FieldKind.Time })
        True(kinds.Contains(kind), $"No {kind} field was tried");
}

static object Different(FieldModel field, object old) => field.Kind switch
{
    FieldKind.Text or FieldKind.LongText => old + "x",
    FieldKind.Boolean => !(bool)old,
    FieldKind.Integer => Convert.ToInt64(old) is var n && n < 100 ? Convert.ChangeType(n + 1, field.Type) : Convert.ChangeType(n - 1, field.Type),
    FieldKind.Decimal => Convert.ChangeType(Convert.ToDecimal(old) + 0.25m, field.Type),
    FieldKind.Time => (TimeSpan)old + TimeSpan.FromMinutes(1),
    FieldKind.Date => (DateTime)old + TimeSpan.FromDays(1),
    FieldKind.Choice or FieldKind.Flags => Enum.GetValues(field.Type).Cast<object>().FirstOrDefault(x => !x.Equals(old)),
    _ => null
};

void Sorted()
{
    EditorSession editor = Fresh();
    TypeModel model = TypeModel.Of(typeof(ItemInfo));
    RowSource rows = new(model, () => editor.Session.GetRecords(typeof(ItemInfo)));

    rows.SortBy(model.Field("ItemName"));
    rows.SortBy(model.Field("ItemName"));
    rows.SetFilter("ring");

    ItemInfo item = (ItemInfo)rows.Rows[2];
    Set(editor, item, "Price", item.Price + 7);

    List<DBObject> stored = editor.Session.GetRecords(typeof(ItemInfo));
    True(stored.Zip(stored.Skip(1)).All(x => x.First.Index < x.Second.Index), "Sorting changed the database's own order");
    foreach (DBObject record in stored) True(ReferenceEquals(record, editor.Session.FindRecord(typeof(ItemInfo), record.Index)), "Lookup by number is broken");

    OnlyChanged(SaveAndCompare(editor), $"Changed ItemInfo#{item.Index}");
}

void Refused()
{
    EditorSession editor = Fresh();
    int counter = editor.Session.GetIndexCounter(typeof(DungeonMapInfo));
    MapInfo taken = editor.Session.GetCollection<DungeonMapInfo>().Binding.FirstOrDefault()?.Map;

    if (taken != null)
        Refuses(() => editor.Add(TypeModel.Of(typeof(DungeonMapInfo)), new Dictionary<string, object> { ["Map"] = taken, ["Dungeon"] = null }), "A map in two dungeons");

    Refuses(() => editor.Add(TypeModel.Of(typeof(DungeonMapInfo)), new Dictionary<string, object>()), "A dungeon map without a map");
    Refuses(() => editor.Add(TypeModel.Of(typeof(SystemDatabaseInfo)), new Dictionary<string, object>()), "A new version record");
    Refuses(() => Set(editor, editor.Session.GetRecords(typeof(ItemInfo))[0], "Index", 5), "Changing an index");

    //One bad edit in a batch cancels the good ones.
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding[3];
    CurrencyInfo gold = editor.Session.GetCollection<CurrencyInfo>().Binding.First(x => x.Type == CurrencyType.Gold);
    int price = item.Price;
    Refuses(() => editor.Apply([
        new EditorSession.Edit(item, TypeModel.Of(typeof(ItemInfo)).Field("Price"), price + 1),
        new EditorSession.Edit(gold, TypeModel.Of(typeof(CurrencyInfo)).Field("Type"), CurrencyType.Other)]), "Changing Gold's type");
    Same(price, item.Price, "Price after a refused batch");

    Same(counter, editor.Session.GetIndexCounter(typeof(DungeonMapInfo)), "Index counter");
    True(!editor.HasChanges, "A refused edit changed something");
    editor.Save();
    Same(sourceHash, RawDatabase.HashFile(editor.WorkingPath), "File hash");
}

void Adding()
{
    EditorSession editor = Fresh();
    MonsterInfo monster = editor.Session.GetCollection<MonsterInfo>().Binding.First(x => x.Drops.Count > 2);
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding[10];
    ChildModel drops = TypeModel.Of(typeof(MonsterInfo)).Children.Single(x => x.Name == "Drops");
    int next = editor.Session.GetIndexCounter(typeof(DropInfo)) + 1, count = monster.Drops.Count, itemDrops = item.Drops.Count;

    DropInfo drop = (DropInfo)editor.Add(TypeModel.Of(typeof(DropInfo)), new Dictionary<string, object> { ["Item"] = item, ["Chance"] = 500, ["Amount"] = 1 }, drops, monster);

    Same(next, drop.Index, "New number");
    True(monster.Drops.Contains(drop) && item.Drops.Contains(drop), "The drop isn't in both lists");
    Same(count + 1, monster.Drops.Count, "Monster drops");
    Same(itemDrops + 1, item.Drops.Count, "Item drops");

    ItemInfo added = (ItemInfo)editor.Add(TypeModel.Of(typeof(ItemInfo)), new Dictionary<string, object> { ["ItemName"] = "Check Item", ["StackSize"] = 1 });
    OnlyChanged(SaveAndCompare(editor), $"Added DropInfo#{drop.Index}", $"Added ItemInfo#{added.Index}");

    EditorSession again = EditorSession.Open(editor.Folder);
    DropInfo reopened = (DropInfo)again.Session.FindRecord(typeof(DropInfo), drop.Index);
    Same(500, reopened.Chance, "Chance after reopening");
    Same(monster.Index, reopened.Monster.Index, "Monster after reopening");
}

void Undo()
{
    EditorSession editor = Fresh();
    RespawnInfo spawn = editor.Session.GetCollection<RespawnInfo>().Binding[5];
    MonsterInfo old = spawn.Monster, other = editor.Session.GetCollection<MonsterInfo>().Binding.First(x => x != old);
    int count = old.Respawns.Count, delay = spawn.Delay;

    Set(editor, spawn, "Monster", other);
    Set(editor, spawn, "Delay", delay + 3);
    True(!old.Respawns.Contains(spawn) && other.Respawns.Contains(spawn), "The spawn didn't move");

    editor.Undo();
    editor.Undo();
    Same(old, spawn.Monster, "Monster");
    Same(delay, spawn.Delay, "Delay");
    Same(count, old.Respawns.Count, "Respawns");
    True(!editor.CanUndo, "There is still something to undo");
    True(!editor.HasChanges && editor.UnsavedCount == 0, "Undoing everything still counts as a change");
    Same(0, SaveAndCompare(editor).Count, "Changes after undo");
}

void DeleteEverything()
{
    EditorSession editor = Fresh();
    int deleted = 0, refused = 0;
    List<string> never = [];

    foreach (Type type in editor.Session.GetRecordTypes(true).OrderBy(x => x.Name))
    {
        int start = deleted;
        List<DBObject> records = editor.Session.GetRecords(type);

        foreach (DBObject record in records.Take(60))
        {
            if (record.IsRemoved()) continue;

            DeletePlan plan = new(editor.Session, [record]);

            if (!plan.Allowed)
            {
                Refuses(() => editor.Delete(plan), $"Deleting {type.Name}");
                refused++;
                continue;
            }

            HashSet<(string, int)> gone = [.. plan.Records.Select(x => (x.GetType().Name, x.Index))];
            int before = editor.Session.GetRecordTypes(true).Sum(x => editor.Session.GetRecords(x).Count);
            editor.Delete(plan);
            Same(before - gone.Count, editor.Session.GetRecordTypes(true).Sum(x => editor.Session.GetRecords(x).Count), $"Records after deleting {type.Name}");
            deleted++;
            break;
        }

        if (records.Count > 0 && deleted == start) never.Add(type.Name);
    }

    editor.Save();
    Same(0, EditorSession.Verify(EditorSession.Open(editor.Folder).Session, RawDatabase.Load(editor.WorkingPath)).Count, "Differences after reopening");

    CheckReport report = PublishCheck.Run(RawDatabase.Load(editor.BasePath), RawDatabase.Load(editor.WorkingPath), null);
    List<string> broken = report.Errors.Where(x => !x.Contains("now empty")).ToList();
    True(broken.Count == 0, "Broken links: " + string.Join("; ", broken));
    True(refused > 0 && deleted > 30, $"{deleted} deletes were allowed and {refused} refused");
    Console.WriteLine($"      note: {deleted} types had something that could be deleted. Always in use: {string.Join(", ", never)}");
}

void DeleteRefusals()
{
    EditorSession editor = Fresh();
    Session session = editor.Session;

    DBObject[] used =
    [
        session.GetCollection<MapInfo>().Binding.First(x => x.Regions.Count > 0),
        session.GetCollection<MapRegion>().Binding.First(x => x.NPCs.Count > 0),
        session.GetCollection<MapRegion>().Binding.First(x => x.Respawns.Count > 0),
        session.GetCollection<ItemInfo>().Binding.First(x => session.GetCollection<StoreInfo>().Binding.Any(s => s.Item == x)),
        session.GetCollection<NPCPage>().Binding.First(x => session.GetCollection<NPCInfo>().Binding.Any(n => n.EntryPage == x)),
        session.GetCollection<SetInfo>().Binding.First(x => x.Items.Count > 0),
        session.GetCollection<CurrencyInfo>().Binding.First(x => x.Type == CurrencyType.Gold)
    ];

    foreach (DBObject record in used)
    {
        DeletePlan plan = new(session, [record]);
        True(!plan.Allowed, $"{Profile.Name(record)} could be deleted");
        True(plan.Blockers.All(x => x.Length > 10), "A blocker doesn't say why");
    }

    True(!editor.HasChanges, "Planning a delete changed something");
}

void DeleteCastle()
{
    EditorSession editor = Fresh();
    CastleInfo castle = editor.Session.GetCollection<CastleInfo>().Binding.FirstOrDefault(x => x.Map != null);
    if (castle == null) return;

    MapInfo map = castle.Map;
    int regions = map.Regions.Count;
    DeletePlan plan = new(editor.Session, [castle]);

    //A quest or anything else may still use it, which is a fair reason to refuse.
    if (!plan.Allowed) return;

    editor.Delete(plan);
    True(!map.IsRemoved(), "The map was deleted with the castle");
    Same(regions, map.Regions.Count, "Regions on the map");
    True(!map.Castles.Contains(castle), "The map still lists the castle");
}

void Rules()
{
    EditorSession editor = Fresh();
    Session session = editor.Session;
    IList<MapRegion> regions = session.GetCollection<MapRegion>().Binding;
    MapRegion RegionFor(RegionType type) => (MapRegion)editor.Add(TypeModel.Of(typeof(MapRegion)), new Dictionary<string, object> { ["Map"] = regions[0].Map, ["Description"] = type.ToString(), ["RegionType"] = type });
    MapRegion npcRegion = RegionFor(RegionType.Npc), spawnRegion = RegionFor(RegionType.Spawn);

    Refuses(() => Set(editor, session.GetCollection<RespawnInfo>().Binding[0], "Region", npcRegion), "A spawn in an NPC region");
    Refuses(() => Set(editor, session.GetCollection<NPCInfo>().Binding[0], "Region", spawnRegion), "An NPC in a spawn region");
    Refuses(() => Set(editor, session.GetCollection<MovementInfo>().Binding[0], "SourceRegion", npcRegion), "A movement from an NPC region");
    Refuses(() => Set(editor, session.GetCollection<CurrencyInfo>().Binding[0], "DropItem", session.GetCollection<ItemInfo>().Binding.First(x => x.ItemType == ItemType.Weapon)), "A weapon as a currency");

    if (session.GetCollection<MineInfo>().Binding.FirstOrDefault(x => x.Map != null) is { } mine)
        Refuses(() => Set(editor, mine, "Region", regions.First(x => x.Map != mine.Map)), "A mining region on another map");

    //Crafting: five different ingredients at most, per design.
    TypeModel recipes = TypeModel.Of(typeof(CraftingRecipeInfo)), ingredients = TypeModel.Of(typeof(CraftingIngredientInfo));
    ChildModel design = recipes.Children.Single(x => x.Name == "Design1Ingredients"), second = recipes.Children.Single(x => x.Name == "Design2Ingredients");
    Set(editor, session.GetCollection<RespawnInfo>().Binding[0], "Region", spawnRegion);
    CraftingRecipeInfo recipe = (CraftingRecipeInfo)editor.Add(recipes, new Dictionary<string, object> { ["Description"] = "Check" });
    List<ItemInfo> items = session.GetCollection<ItemInfo>().Binding.Take(6).ToList();

    editor.AddAll(ingredients, items.Take(4).Select(x => new Dictionary<string, object> { ["Item"] = x }).ToList(), design, recipe);
    Refuses(() => editor.Add(ingredients, new Dictionary<string, object> { ["Item"] = items[0] }, design, recipe), "The same ingredient twice");
    Refuses(() => editor.AddAll(ingredients, [new Dictionary<string, object> { ["Item"] = items[4] }, new Dictionary<string, object> { ["Item"] = items[5] }], design, recipe), "Six ingredients");
    Same(4, recipe.Design1Ingredients.Count, "Ingredients after refusals");
    editor.Add(ingredients, new Dictionary<string, object> { ["Item"] = items[0] }, second, recipe);
    Refuses(() => Set(editor, recipe.Design1Ingredients[1], "Item", items[0]), "Changing an ingredient into a duplicate");

    //Every link that is in the database now has to pass its own rule, or people couldn't edit those rows.
    List<string> broken = [];
    foreach (Type type in session.GetRecordTypes(true).Where(Profile.IsEditable))
        foreach (DBObject record in session.GetRecords(type))
        {
            foreach (FieldModel field in TypeModel.Of(type).StoredFields.Where(x => x.Kind == FieldKind.Link))
                if (field.Get(record) is DBObject target && Profile.LinkProblem(type, field.Name, target, x => type.GetProperty(x)?.GetValue(record)) is { } problem)
                    broken.Add($"{type.Name} #{record.Index}: {problem}");

            if (Profile.RecordProblem(session, type, record, x => type.GetProperty(x)?.GetValue(record)) is { } recordProblem)
                broken.Add($"{type.Name} #{record.Index}: {recordProblem}");
        }

    if (broken.Count > 0) Console.WriteLine($"      note: {broken.Count} existing records don't follow the rules, for example {broken[0]}");
}

void TextRoundTrip()
{
    EditorSession editor = Fresh();
    int values = 0;

    foreach (Type type in editor.Session.GetRecordTypes(true).Where(Profile.IsEditable))
    {
        List<DBObject> records = editor.Session.GetRecords(type);

        foreach (FieldModel field in TypeModel.Of(type).Fields.Where(x => x.Editable))
            foreach (DBObject record in records.Where((_, i) => i % Math.Max(1, records.Count / 12) == 0))
            {
                object value = field.Get(record);
                string text = FieldText.FormatForCopy(editor.Session, field, value);
                True(FieldText.TryParse(editor.Session, field, text, out object back, out string problem), $"{field} #{record.Index} '{text}': {problem}");
                True(Equals(value, back) || value == null && Equals(back, "") || value is decimal or double or float && Math.Abs(Convert.ToDecimal(value) - Convert.ToDecimal(back)) < 0.0001m, $"{field} #{record.Index} '{text}' came back as '{back}'");
                values++;
            }
    }

    True(values > 2000, $"Only {values} values were tried");

    FieldModel price = TypeModel.Of(typeof(ItemInfo)).Field("Price"), monster = TypeModel.Of(typeof(DropInfo)).Field("Monster"), rate = TypeModel.Of(typeof(NPCGood)).Field("Rate");
    True(!FieldText.TryParse(editor.Session, price, "12.5", out _, out _), "12.5 was accepted as a whole number");
    True(!FieldText.TryParse(editor.Session, price, "99999999999", out _, out _), "A number that is too big was accepted");
    True(FieldText.TryParse(editor.Session, rate, "150%", out object percent, out _) && (decimal)percent == 1.5m, "150% isn't 1.5");

    if (editor.Session.GetCollection<MonsterInfo>().Binding.GroupBy(x => x.MonsterName).FirstOrDefault(x => x.Count() > 1) is { } twins)
    {
        True(!FieldText.TryParse(editor.Session, monster, twins.Key, out _, out string problem) && problem.Contains('#'), "A name used twice was accepted");
        True(FieldText.TryParse(editor.Session, monster, $"{twins.Key} [#{twins.Last().Index}]", out object exact, out _) && exact == twins.Last(), "The number didn't pick the right one");
    }
}

void Regions()
{
    EditorSession editor = Fresh();
    MapRegion a = editor.Session.GetCollection<MapRegion>().Binding[3], b = editor.Session.GetCollection<MapRegion>().Binding[4];

    //37 isn't a multiple of 8, so the last byte is only partly used.
    BitArray bits = new(37 * 5);
    for (int i = 0; i < bits.Length; i += 3) bits[i] = true;
    Point[] points = [new Point(3, 4), new Point(10, 20), new Point(0, 0)];

    editor.SetRegion(a, bits, null, bits.Cast<bool>().Count(x => x));
    editor.SetRegion(b, null, points, points.Length);
    OnlyChanged(SaveAndCompare(editor), $"Changed MapRegion#{a.Index}", $"Changed MapRegion#{b.Index}");

    Session again = EditorSession.Open(editor.Folder).Session;
    MapRegion a2 = (MapRegion)again.FindRecord(typeof(MapRegion), a.Index), b2 = (MapRegion)again.FindRecord(typeof(MapRegion), b.Index);
    for (int i = 0; i < bits.Length; i++) Same(bits[i], a2.BitRegion[i], $"Cell {i}");
    True(b2.BitRegion == null && a2.PointRegion == null, "Both kinds were stored");
    True(points.SequenceEqual(b2.PointRegion), "Points changed");
    True(a2.GetPoints(37).SetEquals(Enumerable.Range(0, bits.Length).Where(x => x % 3 == 0).Select(x => new Point(x % 37, x / 37))), "The game would see other cells");
}

void FailedSave()
{
    EditorSession editor = Fresh();
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding[1];
    int price = item.Price + 11;
    Set(editor, item, "Price", price);

    //A folder in the way of the temporary file makes the write fail, much like a full disk.
    string blocked = editor.WorkingPath + ".TMP";
    Directory.CreateDirectory(blocked);
    Refuses(editor.Save, "Saving over a blocked file");
    Same(sourceHash, RawDatabase.HashFile(editor.WorkingPath), "File after a failed save");
    True(editor.HasChanges, "The edit was forgotten");

    Directory.Delete(blocked);
    OnlyChanged(SaveAndCompare(editor), $"Changed ItemInfo#{item.Index}");
    Same(price, ((ItemInfo)EditorSession.Open(editor.Folder).Session.FindRecord(typeof(ItemInfo), item.Index)).Price, "Price after trying again");
}

void ChangedOutside()
{
    EditorSession one = Fresh(), two = EditorSession.Open(one.Folder);
    Set(one, one.Session.GetRecords(typeof(ItemInfo))[1], "Price", 12345);
    Set(two, two.Session.GetRecords(typeof(ItemInfo))[2], "Price", 54321);
    one.Save();
    Refuses(two.Save, "Overwriting another save");
    OnlyChanged(one.ChangesSincePull(), $"Changed ItemInfo#{one.Session.GetRecords(typeof(ItemInfo))[1].Index}");
}

void Json()
{
    int imported = 0;
    EditorSession editor = Fresh();

    foreach (Type type in new[] { typeof(ItemInfo), typeof(MonsterInfo), typeof(StoreInfo), typeof(MapInfo) })
    {
        string path = Path.Combine(root, type.Name + ".json");
        JsonTransfer.Export(editor.Session, type, editor.Session.GetRecords(type), path);
        ImportResult result = JsonTransfer.Try(editor, type, path);

        if (result.Allowed)
        {
            imported++;
            Same(0, result.Changes.Count, $"Changes from importing an unchanged {type.Name} export");
        }
        else
            True(result.Problems.All(x => !x.StartsWith("The import failed")), $"{type.Name}: {string.Join(" ", result.Problems)}");
    }

    True(imported >= 2, $"Only {imported} imports were allowed");

    bool twins = editor.Session.GetCollection<MonsterInfo>().Binding.GroupBy(x => x.MonsterName).Any(x => x.Count() > 1);
    if (twins) True(!JsonTransfer.Try(editor, typeof(MonsterInfo), Path.Combine(root, "MonsterInfo.json")).Allowed, "Monsters that share a name were imported");

    //A real change goes through, twice in a row, without touching the session that is open.
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding.First(x => editor.Session.GetCollection<ItemInfo>().Binding.Count(y => y.ItemName == x.ItemName) == 1);
    string json = Path.Combine(root, "one.json");

    for (int i = 1; i <= 2; i++)
    {
        item = (ItemInfo)editor.Session.FindRecord(typeof(ItemInfo), item.Index);
        JsonTransfer.Export(editor.Session, typeof(ItemInfo), [item], json);
        int price = item.Price;
        File.WriteAllText(json, File.ReadAllText(json).Replace($"\"Price\": {price}", $"\"Price\": {price + 1}"));

        ImportResult result = JsonTransfer.Try(editor, typeof(ItemInfo), json);
        True(result.Allowed, string.Join(" ", result.Problems));
        OnlyChanged([.. result.Changes], $"Changed ItemInfo#{item.Index}");
        Same(price, item.Price, "Price in the open session");
        editor.Accept(result);
        Same(price + 1, ((ItemInfo)editor.Session.FindRecord(typeof(ItemInfo), item.Index)).Price, "Price after accepting");
    }

    //The same stat twice on one item.
    EditorSession doubled = Fresh();
    ItemInfo ring = (ItemInfo)doubled.Add(TypeModel.Of(typeof(ItemInfo)), new Dictionary<string, object> { ["ItemName"] = "Doubled" });
    ChildModel stats = TypeModel.Of(typeof(ItemInfo)).Children.Single(x => x.Name == "ItemStats");
    foreach (int amount in new[] { 1, 2 }) doubled.Add(TypeModel.Of(typeof(ItemInfoStat)), new Dictionary<string, object> { ["Stat"] = Stat.MaxDC, ["Amount"] = amount }, stats, ring);
    doubled.Save();
    string doubledFile = Path.Combine(root, "doubled.json");
    JsonTransfer.Export(doubled.Session, typeof(ItemInfo), [ring], doubledFile);
    True(!JsonTransfer.Try(doubled, typeof(ItemInfo), doubledFile).Allowed, "One of two equal stats was dropped");

    //Two shop rows for two items that share a name look the same in a file.
    EditorSession twinShop = Fresh();
    ItemInfo first = (ItemInfo)twinShop.Add(TypeModel.Of(typeof(ItemInfo)), new Dictionary<string, object> { ["ItemName"] = "Twin" }), second = (ItemInfo)twinShop.Add(TypeModel.Of(typeof(ItemInfo)), new Dictionary<string, object> { ["ItemName"] = "Twin" });
    twinShop.Add(TypeModel.Of(typeof(StoreInfo)), new Dictionary<string, object> { ["Item"] = first, ["Price"] = 10 });
    StoreInfo row = (StoreInfo)twinShop.Add(TypeModel.Of(typeof(StoreInfo)), new Dictionary<string, object> { ["Item"] = second, ["Price"] = 20 });
    twinShop.Save();
    string twinFile = Path.Combine(root, "twins.json");
    JsonTransfer.Export(twinShop.Session, typeof(StoreInfo), [row], twinFile);
    File.WriteAllText(twinFile, File.ReadAllText(twinFile).Replace("\"Price\": 20", "\"Price\": 99"));
    True(!JsonTransfer.Try(twinShop, typeof(StoreInfo), twinFile).Allowed, "A price went to the first of two items with the same name");

    File.WriteAllText(json, "[{\"Item\": \"No Such Item\"}]");
    True(!JsonTransfer.Try(editor, typeof(StoreInfo), json).Allowed, "A link to nothing was imported");
    True(!JsonTransfer.CanImport(typeof(MapRegion)), "Regions can be imported although their cells aren't in the file");
}

void CheckPasses()
{
    EditorSession editor = Fresh();
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding[7];
    Set(editor, item, "ItemName", item.ItemName + " Renamed");
    editor.Save();

    CheckReport report = PublishCheck.Run(RawDatabase.Load(editor.BasePath), RawDatabase.Load(editor.WorkingPath), null);
    True(report.Passed, string.Join("; ", report.Errors.Take(3)));
}

void CheckCatches()
{
    //A table under a name the server can't place. Its short name still looks right.
    string renamed = Path.Combine(root, "renamed.db");
    byte[] data = File.ReadAllBytes(source), name = System.Text.Encoding.UTF8.GetBytes("Library.SystemModels.QuestInfo");
    int at = data.AsSpan().IndexOf([(byte)name.Length, .. name]);
    True(at > 0, "The table name wasn't found");
    data[at + 1] = (byte)'l';
    File.WriteAllBytes(renamed, data);
    True(PublishCheck.Run(RawDatabase.Load(source), RawDatabase.Load(renamed), null).Errors.Any(x => x.Contains("QuestInfo")), "A table the server would skip got through");

    //The things the old editor could do.
    EditorSession inserted = Fresh();
    inserted.Session.InsertObjectAfter<ItemInfo>(20);
    inserted.Session.Save(true);
    using (PlayerFile players = PlayerFile.Create(root, inserted.BasePath, ref folders))
    {
        CheckReport moved = PublishCheck.Run(RawDatabase.Load(inserted.BasePath), RawDatabase.Load(inserted.WorkingPath), RawDatabase.Load(players.Path));
        True(moved.Errors.Any(x => x.Contains("CharacterBeltLink") && x.Contains("is now")), "Insert Row moved a belt slot unnoticed: " + string.Join("; ", moved.Errors.Take(3)));
    }

    EditorSession raw = Fresh();
    SetInfo set = raw.Session.GetCollection<SetInfo>().Binding.First(x => x.Items.Count > 0);
    set.Delete();
    raw.Session.Save(true);
    True(!PublishCheck.Run(RawDatabase.Load(raw.BasePath), RawDatabase.Load(raw.WorkingPath), null).Passed, "A dangling set link got through");

    EditorSession currency = Fresh();
    currency.Session.GetCollection<CurrencyInfo>().Binding.First(x => x.Type == CurrencyType.Gold).Type = CurrencyType.Other;
    currency.Session.Save(true);
    True(PublishCheck.Run(RawDatabase.Load(currency.BasePath), RawDatabase.Load(currency.WorkingPath), null).Errors.Any(x => x.Contains("Gold")), "A server without Gold got through");

    EditorSession swapped = Fresh();
    CurrencyInfo game = swapped.Session.GetCollection<CurrencyInfo>().Binding.First(x => x.Type == CurrencyType.GameGold), hunt = swapped.Session.GetCollection<CurrencyInfo>().Binding.First(x => x.Type == CurrencyType.HuntGold);
    (game.Type, hunt.Type) = (hunt.Type, game.Type);
    swapped.Session.Save(true);
    True(PublishCheck.Run(RawDatabase.Load(swapped.BasePath), RawDatabase.Load(swapped.WorkingPath), null).Errors.Count(x => x.Contains("balances")) == 2, "Swapped currencies got through");
}

void ChangesDuringSave()
{
    //The server writes its file on another thread while the game goes on.
    EditorSession editor = Fresh();
    Session session = editor.Session;
    StoreInfo gone = session.GetCollection<StoreInfo>().Binding[0], kept = session.GetCollection<StoreInfo>().Binding[1];
    kept.Price += 5;
    session.Save(false);

    gone.Delete();
    StoreInfo added = session.GetCollection<StoreInfo>().CreateNewObject();
    session.Commit();
    OnlyChanged(editor.ChangesSincePull(), $"Changed StoreInfo#{kept.Index}");

    True(session.HasUnsavedChanges(), "What happened during the save was forgotten");
    session.Save(false);
    session.Commit();
    OnlyChanged(editor.ChangesSincePull(), $"Changed StoreInfo#{kept.Index}", $"Removed StoreInfo#{gone.Index}", $"Added StoreInfo#{added.Index}");
}

void StaleImport()
{
    EditorSession editor = Fresh();
    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding.First(x => editor.Session.GetCollection<ItemInfo>().Binding.Count(y => y.ItemName == x.ItemName) == 1);
    string json = Path.Combine(root, "stale.json");
    JsonTransfer.Export(editor.Session, typeof(ItemInfo), [item], json);
    File.WriteAllText(json, File.ReadAllText(json).Replace($"\"Price\": {item.Price}", $"\"Price\": {item.Price + 1}"));

    ImportResult result = JsonTransfer.Try(editor, typeof(ItemInfo), json);
    True(result.Allowed, string.Join(" ", result.Problems));
    Set(editor, item, "Weight", item.Weight + 1);
    editor.Save();
    Refuses(() => editor.Accept(result), "An import based on an older version");
    Same(1, editor.ChangesSincePull().Count, "Changes after the refusal");
}

void UnclearImport()
{
    EditorSession editor = Fresh();
    IGrouping<string, MonsterInfo> twins = editor.Session.GetCollection<MonsterInfo>().Binding.GroupBy(x => x.MonsterName).FirstOrDefault(x => x.Count() > 1);
    if (twins == null) return;

    string json = Path.Combine(root, "unclear.json");
    JsonTransfer.Export(editor.Session, typeof(CastleInfo), editor.Session.GetRecords(typeof(CastleInfo)).Take(1).ToList(), json);

    CastleInfo castle = editor.Session.GetCollection<CastleInfo>().Binding[0];
    string text = File.ReadAllText(json), before = castle.Monster == null ? "\"Monster\": null" : $"\"Monster\": \"{castle.Monster.MonsterName}\"";
    True(text.Contains(before), "The export looks different from what this check expects");
    File.WriteAllText(json, text.Replace(before, $"\"Monster\": \"{twins.Key}\""));

    ImportResult result = JsonTransfer.Try(editor, typeof(CastleInfo), json);
    True(!result.Allowed && result.Problems.Any(x => x.Contains(twins.Key)), "A monster was picked by guessing: " + string.Join(" ", result.Problems));
    True(!Directory.EnumerateDirectories(editor.Folder, "import-*").Any(), "A refused import left its files behind");
}

void ShownDefaults()
{
    EditorSession editor = Fresh();
    int checkedFields = 0;

    foreach (Type type in editor.Session.GetRecordTypes(true).Where(Profile.IsEditable))
    {
        TypeModel model = TypeModel.Of(type);
        IReadOnlyDictionary<string, object> shown = Defaults.For(model);
        DBObject record;

        try
        {
            record = editor.Add(model, new Dictionary<string, object>());
        }
        catch (EditProblem)
        {
            continue; //Some need a value first, such as a dungeon map.
        }

        foreach ((string name, object value) in shown)
        {
            True(Equals(value, model.Field(name).Get(record)), $"{type.Name}.{name} was shown as {value} but became {model.Field(name).Get(record)}");
            checkedFields++;
        }
    }

    ItemInfo item = editor.Session.GetCollection<ItemInfo>().Binding[^1];
    True(item.StackSize == 1 && item.SellRate == 0.5m && item.CanTrade, "A new item doesn't get the game's own starting values");
    True(checkedFields > 200, $"Only {checkedFields} fields were compared");
    Refuses(() => editor.Add(TypeModel.Of(typeof(CurrencyInfo)), new Dictionary<string, object> { ["Name"] = "Second Gold" }), "A second Gold currency by leaving the type alone");
}

void HiddenRecords()
{
    byte[] data = File.ReadAllBytes(source);
    string copy = Path.Combine(root, "hidden.db");

    //One record less than there is. The normal loader accepts that without a word.
    RawTable table = RawDatabase.Load(source).Table(nameof(StoreInfo));
    byte[] header = [.. BitConverter.GetBytes(table.Counter), .. BitConverter.GetBytes(table.Records.Count)];
    int at = data.AsSpan().IndexOf(header);
    True(at > 0, "The table wasn't found");
    BitConverter.GetBytes(table.Records.Count - 1).CopyTo(data, at + 4);
    File.WriteAllBytes(copy, data);

    try
    {
        RawDatabase.Load(copy);
    }
    catch (InvalidDataException)
    {
        return;
    }

    throw new CheckFailed("A record went missing unnoticed");
}

void CheckPlayers()
{
    EditorSession editor = Fresh();
    using PlayerFile players = PlayerFile.Create(root, editor.BasePath, ref folders);
    RawDatabase before = RawDatabase.Load(editor.BasePath), users = RawDatabase.Load(players.Path);

    //An item that was already broken is excused for a publish, but not for a server that gets the data for the first time.
    EditorSession gone = Fresh();
    int lostItem = players.Links.First(x => x.Link == "UserItem.Info").Index;
    object items = gone.Session.GetCollection(typeof(ItemInfo));
    ((IList)items.GetType().GetField("Binding").GetValue(items)).Remove(gone.Session.FindRecord(typeof(ItemInfo), lostItem));
    gone.Session.BumpSystemVersion();
    gone.Session.Save(true);
    RawDatabase without = RawDatabase.Load(gone.WorkingPath);
    True(!PublishCheck.Run(without, without, users).Errors.Any(x => x.Contains("UserItem.Info")), "An old problem was blamed on this change");
    True(PublishCheck.Run(without, without, users, null, true).Errors.Any(x => x.Contains("UserItem.Info")), "A new server would have dropped a player's item");

    CheckReport untouched = PublishCheck.Run(before, before, users);
    True(untouched.Passed, "An unchanged database failed: " + string.Join("; ", untouched.Errors.Take(3)));

    //Written down by hand, so a link that disappears from the catalog is noticed here.
    foreach (string known in new[] { "UserItem.Info", "UserQuest.QuestInfo", "UserQuestTask.Task", "UserMagic.Info", "UserCurrency.Info", "UserCompanion.Info", "UserDiscipline.Info", "CharacterInfo.BindPoint", "CharacterInfo.CurrentMap", "UserMilestone.Info", "UserConquest.Castle", "GuildInfo.Castle", "UserDrop.Item", "CharacterBeltLink.LinkInfoIndex", "AutoPotionLink.LinkInfoIndex", "BuffInfo.ItemIndex", "AuctionHistoryInfo.Info", "UserItemStat.Amount", "CharacterInfo.Fame" })
        True(players.Links.Any(x => x.Link == known) || players.Skipped.Contains(known), $"{known} is not covered");

    Console.WriteLine($"      note: {players.Links.Count} kinds of player link tried{(players.Skipped.Count == 0 ? "" : ", no game data to try " + string.Join(", ", players.Skipped))}.");

    //Remove the targets straight from their table, behind the editor's back. One copy per kind of target is enough.
    foreach (IGrouping<Type, (string Link, Type Target, int Index)> kind in players.Links.GroupBy(x => x.Target))
    {
        Type target = kind.Key;
        EditorSession broken = Fresh();
        object collection = broken.Session.GetCollection(target);
        IList binding = (IList)collection.GetType().GetField("Binding").GetValue(collection);
        foreach (int index in kind.Select(x => x.Index).Distinct()) binding.Remove(broken.Session.FindRecord(target, index));
        broken.Session.BumpSystemVersion();
        broken.Session.Save(true);

        CheckReport report = PublishCheck.Run(before, RawDatabase.Load(broken.WorkingPath), users);
        foreach ((string link, _, _) in kind)
            True(report.Errors.Any(x => x.Contains(link) && x.Contains("no longer exists")), $"{link} lost its {target.Name} unnoticed");
    }
}

sealed class CheckFailed(string message) : Exception(message);

/// <summary>A small made-up Users.db with one of every kind of link to game data.</summary>
sealed class PlayerFile : IDisposable
{
    public string Path { get; private init; }
    public List<(string Link, Type Target, int Index)> Links { get; } = [];
    public List<string> Skipped { get; } = [];

    private static readonly object Shared = new();

    public static PlayerFile Create(string root, string systemDb, ref int folders)
    {
        //New accounts look things up through the server's shared lists, so only one can be made at a time.
        lock (Shared) return Make(root, systemDb, ref folders);
    }

    private static PlayerFile Make(string root, string systemDb, ref int folders)
    {
        string folder = System.IO.Path.Combine(root, "p" + Interlocked.Increment(ref folders));
        Directory.CreateDirectory(folder);
        File.Copy(systemDb, System.IO.Path.Combine(folder, "System.db"));

        Session session = new(SessionMode.Users, folder + "\\", folder + "\\") { BackUp = false };
        session.Initialize(ReferenceCatalog.Assemblies);

        SEnvir.BuffInfoList = session.GetCollection<BuffInfo>();
        SEnvir.CurrencyInfoList = session.GetCollection<CurrencyInfo>();
        SEnvir.UserCurrencyList = session.GetCollection<UserCurrency>();
        SEnvir.Random = new Random();

        PlayerFile file = new() { Path = System.IO.Path.Combine(folder, "Users.db") };

        AccountInfo account = session.GetCollection<AccountInfo>().CreateNewObject();
        account.EMailAddress = "check@example.com";
        account.Password = [];
        CharacterInfo character = session.GetCollection<CharacterInfo>().CreateNewObject();
        character.CharacterName = "Check";
        character.Account = account;

        //Far enough along that an inserted row moves them.
        ItemInfo Item(int i) => session.GetCollection<ItemInfo>().Binding[60 + i];

        T Made<T>() where T : DBObject, new() => session.GetCollection<T>().CreateNewObject();
        void Note(string link, DBObject target) => file.Links.Add((link, target.GetType(), target.Index));

        UserItem item = Made<UserItem>();
        item.Info = Item(0);
        item.Character = character;
        Note("UserItem.Info", item.Info);

        CharacterBeltLink belt = Made<CharacterBeltLink>();
        belt.Character = character;
        belt.LinkInfoIndex = Item(1).Index;
        belt.LinkItemIndex = -1;
        Note("CharacterBeltLink.LinkInfoIndex", Item(1));

        AutoPotionLink potion = Made<AutoPotionLink>();
        potion.Character = character;
        potion.LinkInfoIndex = Item(2).Index;
        Note("AutoPotionLink.LinkInfoIndex", Item(2));

        BuffInfo buff = Made<BuffInfo>();
        buff.Character = character;
        buff.ItemIndex = Item(3).Index;
        Note("BuffInfo.ItemIndex", Item(3));

        AuctionHistoryInfo history = Made<AuctionHistoryInfo>();
        history.Info = Item(4).Index;
        Note("AuctionHistoryInfo.Info", Item(4));

        UserItemStat part = Made<UserItemStat>();
        part.Item = item;
        part.Stat = Stat.ItemIndex;
        part.Amount = Item(5).Index;
        Note("UserItemStat.Amount", Item(5));

        UserQuest quest = Made<UserQuest>();
        quest.Character = character;
        quest.QuestInfo = session.GetCollection<QuestInfo>().Binding[1];
        Note("UserQuest.QuestInfo", quest.QuestInfo);

        UserMagic magic = Made<UserMagic>();
        magic.Character = character;
        magic.Info = session.GetCollection<MagicInfo>().Binding[1];
        Note("UserMagic.Info", magic.Info);

        if (session.GetCollection<FameInfo>().Binding.FirstOrDefault() is { } fame)
        {
            character.Fame = fame.Index;
            Note("CharacterInfo.Fame", fame);
        }

        if (session.GetCollection<SafeZoneInfo>().Binding.FirstOrDefault() is { } zone)
        {
            character.BindPoint = zone;
            Note("CharacterInfo.BindPoint", zone);
        }

        //And one record for every other link the player tables have, straight from the list the check itself uses.
        foreach (LinkField link in ReferenceCatalog.LinksToGameData.Where(x => !ReferenceCatalog.IsPlainNumber(x) && ReferenceCatalog.IsPlayerData(ReferenceCatalog.Types[x.Owner])))
        {
            if (file.Links.Any(x => x.Link == link.Name)) continue;

            Type owner = ReferenceCatalog.Types[link.Owner], targetType = ReferenceCatalog.Types[link.Target];
            List<DBObject> targets = session.GetRecords(targetType);

            if (targets.Count == 0)
            {
                file.Skipped.Add(link.Name);
                continue;
            }

            DBObject record = owner == typeof(AccountInfo) ? account : owner == typeof(CharacterInfo) ? character : session.CreateRecord(owner);
            foreach (System.Reflection.PropertyInfo bytes in owner.GetProperties().Where(x => x.PropertyType == typeof(byte[]) && x.CanWrite && x.GetValue(record) == null)) bytes.SetValue(record, Array.Empty<byte>());

            owner.GetProperty(link.Column).SetValue(record, targets[targets.Count / 2]);
            Note(link.Name, targets[targets.Count / 2]);
        }

        session.Save(true);
        return file;
    }

    public void Dispose() { }
}
