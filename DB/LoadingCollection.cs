using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DB
{
    // A collection as it's used while an event's races or results are loaded. An object asked for by its ID is
    // converted the first time, and that one is handed back each time it's asked for again.
    public class LoadingCollection<T> : IDatabaseCollection<T> where T : RaceLib.BaseObject, new()
    {
        private IDatabaseCollection<T> original;
        private Dictionary<Guid, T> converted;

        public LoadingCollection(IDatabaseCollection<T> original)
        {
            this.original = original;
            converted = new Dictionary<Guid, T>();
        }

        public T GetObject(Guid id)
        {
            T t;
            if (converted.TryGetValue(id, out t))
                return t;

            t = original.GetObject(id);

            // One that isn't there is looked for again next time, as a load can add what it found missing (a race's round).
            if (t != null)
            {
                converted.Add(id, t);
            }
            return t;
        }

        public IEnumerable<T> All()
        {
            return original.All();
        }

        public IEnumerable<T> GetObjects(IEnumerable<Guid> ids)
        {
            return original.GetObjects(ids);
        }

        public T GetCreateObject(Guid id)
        {
            return original.GetCreateObject(id);
        }

        public T GetCreateExternalObject(int id)
        {
            return original.GetCreateExternalObject(id);
        }

        // Anything written is read afresh afterwards.
        public bool Update(T obj)
        {
            converted.Clear();
            return original.Update(obj);
        }

        public bool Update(IEnumerable<T> objs)
        {
            converted.Clear();
            return original.Update(objs);
        }

        public bool Insert(T obj)
        {
            converted.Clear();
            return original.Insert(obj);
        }

        public bool Insert(IEnumerable<T> objs)
        {
            converted.Clear();
            return original.Insert(objs);
        }

        public bool Upsert(T obj)
        {
            converted.Clear();
            return original.Upsert(obj);
        }

        public bool Upsert(IEnumerable<T> objs)
        {
            converted.Clear();
            return original.Upsert(objs);
        }

        public bool Delete(Guid id)
        {
            converted.Clear();
            return original.Delete(id);
        }

        public bool Delete(T obj)
        {
            converted.Clear();
            return original.Delete(obj);
        }

        public bool Delete(IEnumerable<T> objs)
        {
            converted.Clear();
            return original.Delete(objs);
        }
    }
}
