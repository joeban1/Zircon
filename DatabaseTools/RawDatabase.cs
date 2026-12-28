using System.Collections;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using MirDB;

namespace Zircon.DatabaseTools;

public sealed class RawColumn(string name, Type type)
{
    public string Name { get; } = name;
    public Type Type { get; } = type;
}

public sealed class RawRecord(int index, object[] values, string hash)
{
    public int Index { get; } = index;
    public object[] Values { get; } = values;
    public string Hash { get; } = hash;
}

public sealed class RawTable
{
    public required string TypeName { get; init; }
    public required IReadOnlyList<RawColumn> Columns { get; init; }
    public int Counter { get; init; }
    public List<RawRecord> Records { get; } = [];

    public string Name => TypeName[(TypeName.LastIndexOf('.') + 1)..];

    private Dictionary<string, int> _columnIndex;
    private Dictionary<int, RawRecord> _byIndex;
    private Dictionary<string, int> _identityCount;
    private int[] _identityColumns;

    public string Identity(RawRecord record)
    {
        _identityColumns ??= ReferenceCatalog.IdentityColumns(this);
        return string.Join(" | ", _identityColumns.Select(x => RawDatabase.ValueText(record.Values[x])));
    }

    /// <summary>How many records look like this. Counted once, as a check can ask for every link there is.</summary>
    public int CountIdentity(string identity)
    {
        _identityCount ??= Records.GroupBy(Identity).ToDictionary(x => x.Key, x => x.Count());
        return _identityCount.GetValueOrDefault(identity);
    }

    public int ColumnIndex(string column)
    {
        _columnIndex ??= Columns.Select((x, i) => (x.Name, i)).ToDictionary(x => x.Name, x => x.i);
        return _columnIndex.GetValueOrDefault(column, -1);
    }

    public object Value(RawRecord record, string column)
    {
        int i = ColumnIndex(column);
        return i < 0 ? null : record.Values[i];
    }

    public RawRecord Find(int index)
    {
        if (_byIndex == null)
        {
            _byIndex = new Dictionary<int, RawRecord>();
            foreach (RawRecord record in Records) _byIndex.TryAdd(record.Index, record);
        }

        return _byIndex.GetValueOrDefault(index);
    }
}

/// <summary>
/// Reads a MirDB file exactly as it is stored. The normal loader blanks links it can't resolve and skips tables and
/// fields it doesn't know, so it can't be used to find out what a change would lose.
/// </summary>
public sealed class RawDatabase
{
    public string FilePath { get; private init; }
    public string FileHash { get; private init; }
    public List<RawTable> Tables { get; } = [];

    private readonly Dictionary<string, RawTable> _byName = new();

    public RawTable Table(string name) => _byName.GetValueOrDefault(name);

    private readonly Dictionary<string, Dictionary<string, List<int>>> _exportNames = new();

    /// <summary>
    /// What a record is called in a JSON export. Links in it are names too, so two shop rows for two items with the same
    /// name can't be told apart, although their numbers differ.
    /// </summary>
    public string ExportName(RawTable table, RawRecord record, int depth = 0)
    {
        return string.Join(" | ", ReferenceCatalog.IdentityColumns(table).Select(x =>
        {
            if (record.Values[x] is not int index || index == 0 || depth > 4 || ReferenceCatalog.LinkTarget(table.Name, table.Columns[x].Name) is not { } target) return ValueText(record.Values[x]);

            RawTable targets = Table(target);
            return targets?.Find(index) is { } linked ? ExportName(targets, linked, depth + 1) : "";
        }));
    }

    /// <summary>The records that share an export name.</summary>
    public IReadOnlyList<int> SameExportName(RawTable table, RawRecord record)
    {
        if (!_exportNames.TryGetValue(table.Name, out Dictionary<string, List<int>> names))
            _exportNames[table.Name] = names = table.Records.GroupBy(x => ExportName(table, x)).ToDictionary(x => x.Key, x => x.Select(r => r.Index).ToList());

        return names[ExportName(table, record)];
    }

    public static RawDatabase Load(string path)
    {
        RawDatabase database = new() { FilePath = path, FileHash = HashFile(path) };

        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using BinaryReader reader = Library.Encryption.GetReader(file);

        int count = reader.ReadInt32();
        List<(string Name, DBValue[] Values)> mappings = new(count);

        for (int i = 0; i < count; i++)
        {
            string name = reader.ReadString();
            DBValue[] values = new DBValue[reader.ReadInt32()];

            for (int c = 0; c < values.Length; c++)
                values[c] = new DBValue(reader, null);

            mappings.Add((name, values));
        }

        foreach ((string name, DBValue[] values) in mappings)
        {
            int length = reader.ReadInt32();
            byte[] data = reader.ReadBytes(length);

            if (data.Length != length)
                throw new InvalidDataException($"{Path.GetFileName(path)} ends in the middle of {name}.");

            database.Add(ReadTable(name, values, data));
        }

        if (reader.Read(new byte[1], 0, 1) != 0)
            throw new InvalidDataException($"{Path.GetFileName(path)} has more data than it says.");

        return database;
    }

    private void Add(RawTable table)
    {
        Tables.Add(table);

        if (!_byName.TryAdd(table.Name, table))
            throw new InvalidDataException($"The table {table.Name} is stored twice.");
    }

    private static RawTable ReadTable(string name, DBValue[] values, byte[] data)
    {
        using BinaryReader reader = new(new MemoryStream(data));

        RawTable table = new()
        {
            TypeName = name,
            Columns = values.Select(x => new RawColumn(x.PropertyName, x.PropertyType)).ToArray(),
            Counter = reader.ReadInt32()
        };

        int indexColumn = Array.FindIndex(values, x => x.PropertyName == nameof(DBObject.Index));
        int count = reader.ReadInt32();

        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            byte[] raw = reader.ReadBytes(length);

            if (raw.Length != length)
                throw new InvalidDataException($"{name} ends in the middle of a record.");

            using BinaryReader record = new(new MemoryStream(raw));
            object[] fields = new object[values.Length];

            for (int c = 0; c < values.Length; c++)
                fields[c] = values[c].ReadValue(record);

            if (record.BaseStream.Position != raw.Length)
                throw new InvalidDataException($"A {name} record has unread data.");

            int index = indexColumn < 0 ? 0 : (int)fields[indexColumn];
            table.Records.Add(new RawRecord(index, fields, Convert.ToHexString(MD5.HashData(raw))));
        }

        if (reader.BaseStream.Position != data.Length)
            throw new InvalidDataException($"{name} holds more records than it says. The server would drop them.");

        return table;
    }

    public static string HashFile(string path)
    {
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    /// <summary>A value as comparable text. Two values are equal exactly when their text is.</summary>
    public static string ValueText(object value)
    {
        return value switch
        {
            null => "",
            string text => text,
            BitArray bits => bits.Length + ":" + Convert.ToHexString(BitBytes(bits)),
            Array array => array.Length + ":" + string.Join(";", array.Cast<object>().Select(ValueText)),
            Point point => point.X + "," + point.Y,
            Color color => color.ToArgb().ToString("X8"),
            Library.Stats stats => string.Join(";", stats.Values.OrderBy(x => (int)x.Key).Select(x => (int)x.Key + "=" + x.Value)),
            DateTime time => time.ToBinary().ToString(),
            TimeSpan span => span.Ticks.ToString(),
            Enum e => Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType())), CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    private static byte[] BitBytes(BitArray bits)
    {
        byte[] bytes = new byte[(bits.Length + 7) / 8];
        bits.CopyTo(bytes, 0);
        return bytes;
    }
}
