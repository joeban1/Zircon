using Library.MirDB;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MirDB
{
    /// <summary>
    /// The few parts of a session that a generic tool needs but the game does not.
    /// </summary>
    public static class SessionInspection
    {
        public static IReadOnlyList<Type> GetRecordTypes(this Session session, bool system)
        {
            return session.Collections.Where(x => x.Value.IsSystemData == system).Select(x => x.Key).ToList();
        }

        /// <summary>A separate list, in index order. Sorting or filtering it never touches the database.</summary>
        public static List<DBObject> GetRecords(this Session session, Type type)
        {
            return session.Collections[type].GetObjects().ToList();
        }

        public static DBObject FindRecord(this Session session, Type type, int index)
        {
            return index <= 0 ? null : session.GetObject(type, index);
        }

        public static DBObject CreateRecord(this Session session, Type type)
        {
            ADBCollection collection = session.Collections[type];

            if (collection.ReadOnly)
                throw new InvalidOperationException($"{type.Name} is read-only in this session.");

            return collection.CreateObject();
        }

        /// <summary>The highest index ever handed out for this type.</summary>
        public static int GetIndexCounter(this Session session, Type type)
        {
            return session.Collections[type].IndexCounter;
        }

        public static bool HasUnsavedChanges(this Session session)
        {
            return session.Collections.Values.Any(x => !x.ReadOnly && x.HasChanges());
        }

        public static bool IsRemoved(this DBObject ob)
        {
            return ob.IsDeleted;
        }
    }
}
