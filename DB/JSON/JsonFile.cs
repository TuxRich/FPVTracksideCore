using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using Tools;

namespace DB.JSON
{
    // How the event files are written, so that what's in one is never lost.
    public static class JsonFile
    {
        // Something the user should know about, e.g. a file that's damaged or couldn't be saved.
        public static event Action<string> OnProblem;

        private static readonly ConcurrentDictionary<string, object> fileLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> reported = new ConcurrentDictionary<string, DateTime>();

        // Two threads often have something to save in the same race file at once.
        private static object GetLock(string filename)
        {
            return fileLocks.GetOrAdd(filename, f => new object());
        }

        public static string Read(string filename)
        {
            lock (GetLock(filename))
            {
                return File.ReadAllText(filename);
            }
        }

        // Written alongside, then moved over the old one in a single step once it's all on the disk. It used to be written
        // straight over the old one, so a power cut or a full disk part way through left half a file, which is none.
        public static void Write(string filename, string contents)
        {
            lock (GetLock(filename))
            {
                string written = filename + ".tmp";
                using (FileStream stream = new FileStream(written, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(contents);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                File.Move(written, filename, true);
            }
        }

        // Copies a file that couldn't be read, before it's written over.
        public static void KeepUnreadable(string filename)
        {
            lock (GetLock(filename))
            {
                if (!File.Exists(filename))
                    return;

                string keptAs = filename + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(filename, keptAs, true);
                Logger.AllLog.Log("JsonFile", filename + " couldn't be read. Kept a copy of it before writing over it", keptAs);
            }
        }

        public static void Problem(string filename, string problem, Exception exception)
        {
            string message = problem;
            if (exception != null)
            {
                message += "\n" + exception.Message;
            }
            Logger.AllLog.Log("JsonFile", problem + " (" + filename + ")", exception?.ToString(), Logger.LogType.Error);

            // Once a minute for each: whatever's wrong with one save is usually wrong with all of them.
            DateTime now = DateTime.Now;
            DateTime last;
            if (reported.TryGetValue(problem, out last) && now - last < TimeSpan.FromMinutes(1))
                return;

            reported[problem] = now;
            OnProblem?.Invoke(message);
        }
    }
}
