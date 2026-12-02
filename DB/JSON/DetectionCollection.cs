using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DB.JSON
{
    public class DetectionCollection : IDatabaseCollection<Detection>
    {
        private IDatabaseCollection<Race> raceCollection;

        // Every lap looks its detection up by ID, among the detections of every race in the event. With an index
        // that's one look-up each. Without, loading went through the event's detections again for every lap.
        // Only where this collection is kept for many look-ups: making the index for one would cost more than it saves.
        private bool indexed;
        private Dictionary<Guid, Detection> index;

        public DetectionCollection(IDatabaseCollection<Race> raceCollection, bool indexed = false) 
        { 
            this.raceCollection = raceCollection;
            this.indexed = indexed;
        }

        public IEnumerable<Detection> All()
        {
            return raceCollection.All().Where(r => r.Detections != null).SelectMany(r => r.Detections);
        }

        public bool Delete(Guid id)
        {
            return true;
        }

        public bool Delete(Detection obj)
        {
            return true;
        }

        public bool Delete(IEnumerable<Detection> objs)
        {
            return true;
        }

        public Detection GetCreateExternalObject(int id)
        {
            throw new NotImplementedException();
        }

        public Detection GetCreateObject(Guid id)
        {
            throw new NotImplementedException();
        }

        public Detection GetObject(Guid id)
        {
            if (indexed)
            {
                if (index == null)
                {
                    index = new Dictionary<Guid, Detection>();
                    foreach (Detection detection in All())
                    {
                        // The first with an ID is the one found without the index.
                        if (detection != null && !index.ContainsKey(detection.ID))
                        {
                            index.Add(detection.ID, detection);
                        }
                    }
                }

                Detection found;
                index.TryGetValue(id, out found);
                return found;
            }

            return All().FirstOrDefault(d => d.ID == id);
        }

        public IEnumerable<Detection> GetObjects(IEnumerable<Guid> ids)
        {
            return All().Where(d => ids.Contains(d.ID));
        }

        public bool Insert(Detection obj)
        {
            return true;
        }

        public bool Insert(IEnumerable<Detection> objs)
        {
            return true;
        }

        public bool Update(Detection obj)
        {
            return true;
        }

        public bool Update(IEnumerable<Detection> objs)
        {
            return true;
        }

        public bool Upsert(Detection obj)
        {
            return true;
        }

        public bool Upsert(IEnumerable<Detection> objs)
        {
            return true;
        }
    }
}
