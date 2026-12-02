using Newtonsoft.Json;
using RaceLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tools;

namespace DB.JSON
{
    public class JsonDatabase : IDisposable
    {
        public int Version
        {
            get
            {
                return 1;
            }
        }

        public DirectoryInfo DataDirectory { get; private set; }
        
        public JsonCollection<Pilot> Pilots { get; private set; }
        public JsonCollection<Patreon> Patreons { get; private set; }
        public JsonCollection<Sponsor> Sponsors { get; private set; }
        public JsonCollection<Club> Clubs { get; private set; }
        public ChannelCollection Channels { get; private set; }


        public EventCollection Events { get; private set; }
        public JsonCollection<Round> Rounds { get; private set; }
        public JsonCollection<Stage> Stages { get; private set; }
        public TrackCollection Tracks { get; private set; }

        public SplitJsonCollection<Race> Races { get; private set; }
        public ResultCollection Results { get; private set; }
        public JsonCollection<FinalResult> FinalResults { get; private set; }

        public Guid EventId { get; private set; }

        public JsonDatabase(DirectoryInfo dataDirectory)
        {
            DataDirectory = dataDirectory;
            Events = new EventCollection(DataDirectory);
            Patreons = new JsonCollection<Patreon>(DataDirectory);
            Sponsors = new JsonCollection<Sponsor>(DataDirectory);
            Clubs = new JsonCollection<Club>(DataDirectory);
            Channels = new ChannelCollection();

            DirectoryInfo trackDir = new DirectoryInfo(IOTools.ResolveFromWorkingDirectory("Tracks"));
            if (!trackDir.Exists)
            {
                trackDir.Create();
            }

            Tracks = new TrackCollection(trackDir);
        }

        public JsonDatabase(DirectoryInfo dataDirectory, Guid eventId)
            :this(dataDirectory)
        {
            Init(eventId);
        }

        public void Init(Guid eventId)
        {
            this.EventId = eventId;
            if (eventId != Guid.Empty)
            {
                DirectoryInfo eventDirectory = new DirectoryInfo(Path.Combine(DataDirectory.FullName, eventId.ToString()));
                Rounds = new JsonCollection<Round>(eventDirectory);
                Stages = new JsonCollection<Stage>(eventDirectory);
                Pilots = new JsonCollection<Pilot>(eventDirectory);

                Races = new SplitJsonCollection<Race>(eventDirectory);
                Results = new ResultCollection(eventDirectory);
                FinalResults = new JsonCollection<FinalResult>(eventDirectory);
            }
        }
        public void Dispose()
        {
        }
    }

    public class JSONDatabaseConverted : JsonDatabase, ICollectionDatabase
    {
        public JSONDatabaseConverted(DirectoryInfo dataDirectory) 
            :base(dataDirectory)
        {
        }

        // The collections in use while an event's races or results are being loaded, one for each type. Null otherwise.
        private Dictionary<Type, object> loading;

        public virtual IDatabaseCollection<T> GetCollection<T>() where T : RaceLib.BaseObject, new()
        {
            if (loading == null)
                return CreateCollection<T>();

            object collection;
            if (!loading.TryGetValue(typeof(T), out collection))
            {
                collection = new LoadingCollection<T>(CreateCollection<T>());
                loading.Add(typeof(T), collection);
            }
            return (IDatabaseCollection<T>)collection;
        }

        // Races and results refer to their event, round, pilots, channels and each other by ID, and every reference
        // is looked up and converted as it's met. Left at that, loading an event converts the whole event again for
        // every race and every result, a whole race again for each of its results, and every pilot again for every
        // detection: most of the time it took to open an event with a lot of races. While one of these loads runs,
        // an object is converted the first time it's referred to and that one is used for every later reference.
        private T[] Load<T>(Func<T[]> load)
        {
            loading = new Dictionary<Type, object>();
            try
            {
                return load();
            }
            finally
            {
                loading = null;
            }
        }

        private IDatabaseCollection<T> CreateCollection<T>() where T : RaceLib.BaseObject, new()
        {
            if (typeof(T) == typeof(RaceLib.Patreon))
                return new ConvertedCollection<RaceLib.Patreon, Patreon>(Patreons, null) as IDatabaseCollection<T>;
            
            if (typeof(T) == typeof(RaceLib.Sponsor))
                return new ConvertedCollection<RaceLib.Sponsor, Sponsor>(Sponsors, null) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Event))
                return new ConvertedCollection<RaceLib.Event, Event>(Events, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Club))
                return new ConvertedCollection<RaceLib.Club, Club>(Clubs, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Pilot))
                return new ConvertedCollection<RaceLib.Pilot, Pilot>(Pilots, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Channel))
                return new ConvertedCollection<RaceLib.Channel, Channel>(Channels, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Race))
                return new ConvertedCollection<RaceLib.Race, Race>(Races, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Round))
                return new ConvertedCollection<RaceLib.Round, Round>(Rounds, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Stage))
                return new ConvertedCollection<RaceLib.Stage, Stage>(Stages, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Result))
                return new ConvertedCollection<RaceLib.Result, Result>(Results, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.FinalResult))
                return new ConvertedCollection<RaceLib.FinalResult, FinalResult>(FinalResults, this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Detection))
                return new ConvertedCollection<RaceLib.Detection, Detection>(new DetectionCollection(Races, loading != null), this) as IDatabaseCollection<T>;

            if (typeof(T) == typeof(RaceLib.Track))
                return new ConvertedCollection<RaceLib.Track, Track>(Tracks, this) as IDatabaseCollection<T>;

            if (typeof(RaceLib.PilotChannel).IsAssignableFrom(typeof(T)))
                return new DummyCollection<T>();

            if (typeof(T) == typeof(RaceLib.Lap))
                return new DummyCollection<T>();

            throw new NotImplementedException();
        }

        public T GetObject<T>(Guid id) where T : RaceLib.BaseObject, new()
        {
            return GetCollection<T>().GetObject(id);
        }

        IEnumerable<RaceLib.SimpleEvent> ICollectionDatabase.GetSimpleEvents()
        {
            foreach (Event even in Events.All())
            {
                yield return even.GetSimpleEvent(this);
            }
        }

        RaceLib.Event ICollectionDatabase.LoadEvent()
        {
            return Events.GetObject(EventId).Convert(this);
        }

        IEnumerable<RaceLib.Race> ICollectionDatabase.LoadRaces()
        {
            return Load(() => Races.All().Convert(this).ToArray());
        }

        IEnumerable<RaceLib.Result> ICollectionDatabase.LoadResults()
        {
            return Load(() =>
            {
                Result[] results = Results.All().ToArray();

                // Every result refers to its race, and the races' files would be read one at a time as they're met.
                // Asking for them all first reads them several at a time.
                if (results.Length > 0)
                {
                    Races.All();
                }

                return results.Convert(this).ToArray();
            });
        }

        bool ICollectionDatabase.GetSavedRaceRevision(Guid raceId, out int revision, out string savedBy)
        {
            // Reads the raw race, skipping the conversion (laps, pilots, the event...) a full load does.
            Race saved = Races.GetObject(raceId);
            if (saved == null)
            {
                revision = 0;
                savedBy = null;
                return false;
            }

            revision = saved.Revision;
            savedBy = saved.SavedBy;
            return true;
        }
    }


    public class JSONDatabaseConvertedCached : JSONDatabaseConverted
    {
        private Dictionary<Type, object> cache;

        public JSONDatabaseConvertedCached(DirectoryInfo dataDirectory) 
            : base(dataDirectory)
        {
            cache = new Dictionary<Type, object>();
        }

        public override IDatabaseCollection<T> GetCollection<T>()
        {
            object collection;
            if (!cache.TryGetValue(typeof(T), out collection))
            {
                collection = new CacheCollection<T>(base.GetCollection<T>());
                cache.Add(typeof(T), collection);
            }
            return collection as IDatabaseCollection<T>;
        }
    }
}
