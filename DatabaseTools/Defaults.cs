using System.Collections.Concurrent;
using MirDB;

namespace Zircon.DatabaseTools;

/// <summary>
/// The values a new record really starts with. Some types set their own, such as a sell rate of 50% for items, so
/// showing zeros in the "New" window would be wrong.
/// </summary>
public static class Defaults
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyDictionary<string, object>> Cache = new();
    private static readonly Lazy<Session> Empty = new(() =>
    {
        //Never saved, so nothing is written. The folder only has to exist while the session opens.
        string folder = Directory.CreateTempSubdirectory("zircon-defaults-").FullName;

        try
        {
            Session session = new(SessionMode.System, folder + "\\", folder + "\\") { BackUp = false };
            session.Initialize(ReferenceCatalog.Assemblies);
            return session;
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    public static IReadOnlyDictionary<string, object> For(TypeModel model) => Cache.GetOrAdd(model.Type, _ =>
    {
        lock (Empty)
        {
            DBObject record = Empty.Value.CreateRecord(model.Type);
            return model.StoredFields.Where(x => x.Kind != FieldKind.Link && x.Kind != FieldKind.Region && x.Editable).ToDictionary(x => x.Name, x => x.Get(record));
        }
    });
}
