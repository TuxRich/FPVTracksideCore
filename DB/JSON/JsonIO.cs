using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tools;

namespace DB.JSON
{
    public class JsonIO<T> where T : DatabaseObject
    {
        public const int FailureDelayMs = 1000;
        public const int FailureMaxDelay = 10 * FailureDelayMs;
        public const int QuickRetriesMs = 200;

        private static JsonSerializerSettings Settings = new JsonSerializerSettings()
        {
            Formatting = Formatting.Indented,
            DateFormatString = "yyyy/MM/dd H:mm:ss.FFF"
        };


        private Dictionary<string, T[]> cache;

        // Files that are there but couldn't be read, so what's written next is without what was in them.
        private HashSet<string> unreadable;

        public JsonIO()
        {
            cache = new Dictionary<string, T[]>();
            unreadable = new HashSet<string>();
        }

        public T[] Read(string filename)
        {
            lock (cache)
            {
                if (cache.TryGetValue(filename, out T[] result))
                {
                    return result;
                }
            }
            if (!File.Exists(filename))
                return new T[0];

            Exception problem = null;

            int failDelay = 0;
            while (failDelay < FailureMaxDelay)
            {
                try
                {
                    string json = JsonFile.Read(filename);
#if DEBUG
                    Logger.Input.Log(null, filename);
#endif
                    T[] result = JsonConvert.DeserializeObject<T[]>(json, Settings);
                    if (result == null)
                    {
                        throw new JsonException("The file is empty");
                    }

                    lock (cache)
                    {
                        cache[filename] = result;
                        unreadable.Remove(filename);
                    }

                    return result;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    problem = e;
                    failDelay += FailureSleep(failDelay);
                }
                catch (Exception e)
                {
                    problem = e;

                    // It's damaged, unless another PC is part way through writing it.
                    if (failDelay >= QuickRetriesMs || DateTime.Now - File.GetLastWriteTime(filename) > TimeSpan.FromSeconds(5))
                        break;

                    failDelay += FailureSleep(failDelay);
                }
            }

            lock (cache)
            {
                unreadable.Add(filename);
            }
            JsonFile.Problem(filename, Path.GetFileName(filename) + " couldn't be read, so what's in it is missing. If it's saved again, a copy of the unreadable file is kept next to it.", problem);

            return new T[0];
        }

        public int Write(string filename, IEnumerable<T> objs)
        {
            int count = 0;
            string json;
            T[] array = null;
            try
            {
                array = objs.Where(o => o != null).ToArray();
                json = JsonConvert.SerializeObject(array, Settings);
                count = array.Length;
            }
            catch (Exception e)
            {
                lock (cache)
                {
                    cache.Remove(filename);
                }
                JsonFile.Problem(filename, "Couldn't save " + Path.GetFileName(filename), e);
                return 0;
            }

            Exception problem = null;

            int failDelay = 0;
            while (failDelay < FailureMaxDelay)
            {
                try
                {
                    bool keep;
                    lock (cache)
                    {
                        keep = unreadable.Contains(filename);
                    }

                    if (keep)
                    {
                        JsonFile.KeepUnreadable(filename);
                    }

                    JsonFile.Write(filename, json);

                    lock (cache)
                    {
                        cache[filename] = array;
                        unreadable.Remove(filename);
                    }

                    return count;
                }
                catch (Exception e)
                {
                    problem = e;
                    failDelay += FailureSleep(failDelay);
                }
            }
            lock (cache)
            {
                cache.Remove(filename);
            }
            JsonFile.Problem(filename, "Couldn't save " + Path.GetFileName(filename), problem);
            return 0;
        }

        private int FailureSleep(int failDelay)
        {
            // Something else reading the file, e.g. a web page asking for it, is done with it in moments.
            if (failDelay < QuickRetriesMs)
            {
                Thread.Sleep(20);
                return 20;
            }

            int randomSleep = (new Random()).Next(FailureDelayMs);
            Thread.Sleep(randomSleep);
            return randomSleep;
        }
    }
}