using ImageServer;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Serialization;
using Tools;

namespace UI.Video
{
    // A race whose recording was started again part way through, e.g. as the race was resumed, has what was recorded before
    // that kept as 0.part1.mp4, 0.part2.mp4 and so on, beside the last, 0.mp4 (see VideoManager.KeepRecordedPart). A replay
    // only shows 0.mp4. This puts them back into one, which becomes 0.mp4. It can be interrupted anywhere, by the app being
    // closed too: nothing recorded is lost, and the next time finishes it.
    public static class RecordingParts
    {
        public enum Result
        {
            // There's nothing left to join.
            Joined,

            // Some of them weren't recorded alike. They're left as they were.
            CantBeJoined,

            // Stopped, or a file is in use, or there isn't the room. Can be tried again.
            NotNow
        }

        private const string joinedInfo = ".recordinfo.joined.xml";

        private static readonly Regex partName = new Regex(@"^(.+)\.part(\d+)$", RegexOptions.IgnoreCase);

        private static readonly object locker = new object();

        public static string GetPartFilename(string noExtension, int part, string extension)
        {
            return noExtension + ".part" + part + extension;
        }

        // Not as .recordinfo.xml, which is what a replay looks for.
        public static string GetPartInfoFilename(string partFilename)
        {
            return Path.ChangeExtension(partFilename, ".recordinfo.xml.kept");
        }

        // The race is being flown again from the start, and what's kept from before isn't part of that. It's still kept.
        // recording is without an extension.
        public static void SetAside(string recording)
        {
            try
            {
                DirectoryInfo raceDirectory = new DirectoryInfo(Path.GetDirectoryName(recording));
                if (!raceDirectory.Exists)
                    return;

                foreach (Part part in GetParts(raceDirectory).Where(p => Path.GetFileName(p.Recording) == Path.GetFileName(recording)))
                {
                    File.Move(part.InfoFilename, part.InfoFilename + ".old", true);
                }

                foreach (FileInfo info in raceDirectory.GetFiles(Path.GetFileName(recording) + ".part*" + joinedInfo))
                {
                    info.Delete();
                }
            }
            catch (Exception e)
            {
                // The race is still to be recorded.
                Logger.VideoLog.LogException("Setting aside what was recorded of " + recording, e);
            }
        }

        public static bool NeedsJoining(DirectoryInfo raceDirectory)
        {
            try
            {
                raceDirectory.Refresh();
                return raceDirectory.Exists && (GetParts(raceDirectory).Any() || raceDirectory.GetFiles("*" + joinedInfo).Any());
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException("Looking for parts of recordings in " + raceDirectory.FullName, e);
                return false;
            }
        }

        // minimumSpace is how much is to be left free on the disk: what's recorded is there twice while it's being joined.
        public static Result Join(DirectoryInfo raceDirectory, long minimumSpace, Func<bool> stop)
        {
            lock (locker)
            {
                try
                {
                    if (stop())
                        return Result.NotNow;

                    FinishReplacing(raceDirectory);

                    Result result = Result.Joined;
                    foreach (IGrouping<string, Part> parts in GetParts(raceDirectory).GroupBy(p => p.Recording))
                    {
                        // The first has the second added to it and becomes the second, which has the third added to it,
                        // and so on.
                        Part[] files = parts.OrderBy(p => p.Number).Append(new Part(parts.Key + ".mp4")).ToArray();
                        for (int i = 0; i + 1 < files.Length; i++)
                        {
                            Result joined = Join(files[i], files[i + 1], minimumSpace, stop);
                            if (joined == Result.NotNow)
                                return joined;

                            if (joined == Result.CantBeJoined)
                            {
                                result = joined;
                            }
                        }
                    }
                    return result;
                }
                catch (Exception e)
                {
                    // e.g. it's open in a replay.
                    Logger.VideoLog.LogException("Joining the recordings in " + raceDirectory.FullName, e);
                    return Result.NotNow;
                }
            }
        }

        private static Result Join(Part first, Part second, long minimumSpace, Func<bool> stop)
        {
            RecodingInfo firstInfo = Read(first.InfoFilename);
            if (firstInfo == null)
                return Result.CantBeJoined;

            // Nothing was recorded after the first, so it's all there is.
            FileInfo secondFile = new FileInfo(second.Filename);
            if (!secondFile.Exists || secondFile.Length == 0)
            {
                Write(first.JoinedInfoFilename, firstInfo);
                Replace(first, second);
                return Result.Joined;
            }

            RecodingInfo secondInfo = Read(second.InfoFilename);
            if (secondInfo == null || !Match(firstInfo, secondInfo))
                return Result.CantBeJoined;

            Mp4Repair.RepairIfUnfinished(first.Filename, firstInfo.FrameTimes);
            Mp4Repair.RepairIfUnfinished(second.Filename, secondInfo.FrameTimes);

            if (GetFreeSpace(secondFile.DirectoryName) - secondFile.Length < minimumSpace)
            {
                Logger.VideoLog.LogStatic("Not enough room on the disk to join recordings", first.Filename, second.Filename);
                return Result.NotNow;
            }

            Mp4Join.Result result = Mp4Join.Append(first.Filename, second.Filename, stop, (seam) =>
            {
                secondInfo.FrameTimes = Join(firstInfo.FrameTimes, secondInfo.FrameTimes, seam);
                Write(first.JoinedInfoFilename, secondInfo);
            });

            if (result == Mp4Join.Result.CantBeJoined)
                return Result.CantBeJoined;

            // Recording may be about to start again, with the same files. The first's recognised as having the second next time.
            if (result == Mp4Join.Result.NotNow || stop())
                return Result.NotNow;

            Replace(first, second);
            return Result.Joined;
        }

        // The first is both of them now, and takes the second's place in one step.
        private static void Replace(Part first, Part second)
        {
            if (File.Exists(second.Filename) && new FileInfo(second.Filename).Length > 0)
            {
                // Recordings are told apart by when they ended, see VideoManager.CheckFileCount.
                File.SetLastWriteTimeUtc(first.Filename, File.GetLastWriteTimeUtc(second.Filename));
            }

            File.Move(first.Filename, second.Filename, true);
            ReplaceInfo(first, second);
        }

        private static void ReplaceInfo(Part first, Part second)
        {
            File.Move(first.JoinedInfoFilename, second.InfoFilename, true);
            File.Delete(first.InfoFilename);
            File.Delete(Mp4Repair.GetParameterSetsFilename(first.Filename));
        }

        // For one that was interrupted.
        private static void FinishReplacing(DirectoryInfo raceDirectory)
        {
            foreach (FileInfo file in raceDirectory.GetFiles("*" + joinedInfo))
            {
                Part first = new Part(file.FullName.Substring(0, file.FullName.Length - joinedInfo.Length) + ".mp4");
                if (first.Number == 0)
                    continue;

                Part second = GetParts(raceDirectory).Where(p => p.Recording == first.Recording && p.Number > first.Number).OrderBy(p => p.Number).FirstOrDefault()
                    ?? new Part(first.Recording + ".mp4");

                if (!File.Exists(first.Filename) && File.Exists(second.Filename))
                {
                    ReplaceInfo(first, second);
                }
                else
                {
                    // It's still to be joined, or to take the second's place, and that writes this again.
                    file.Delete();
                }
            }
        }

        // Where the second's frames are in the joined video. The race's clock goes on in between, and the video doesn't, so the
        // last frame before that has its time too (see FrameTimeExt).
        private static FrameTime[] Join(FrameTime[] first, FrameTime[] second, Mp4Join.Seam seam)
        {
            List<FrameTime> joined = first.Where(f => f.Seconds < seam.LastFrameSeconds).ToList();
            joined.Add(new FrameTime()
            {
                Frame = seam.Frames,
                Seconds = seam.LastFrameSeconds,
                Time = first.GetRealTime(TimeSpan.FromSeconds(seam.LastFrameSeconds), TimeSpan.Zero)
            });
            joined.AddRange(second.Select(f => new FrameTime() { Frame = f.Frame + seam.Frames, Seconds = f.Seconds + seam.Seconds, Time = f.Time }));
            return joined.ToArray();
        }

        // One after the other, with the pilots in the same places.
        private static bool Match(RecodingInfo first, RecodingInfo second)
        {
            return first.FrameTimes.Max(f => f.Time) < second.FrameTimes.Min(f => f.Time)
                && first.FlipMirrored == second.FlipMirrored
                && first.ChannelBounds != null && second.ChannelBounds != null
                && first.ChannelBounds.Select(b => b.RelativeSourceBounds).SequenceEqual(second.ChannelBounds.Select(b => b.RelativeSourceBounds));
        }

        private static long GetFreeSpace(string directory)
        {
            try
            {
                return new DriveInfo(directory).AvailableFreeSpace;
            }
            catch (ArgumentException)
            {
                // It can't be told for a network folder. Running out leaves what's recorded as it was.
                return long.MaxValue;
            }
        }

        private static RecodingInfo Read(string filename)
        {
            if (!File.Exists(filename))
                return null;

            // Not with IOTools, which goes by the extension.
            using (FileStream stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                try
                {
                    RecodingInfo info = (new XmlSerializer(typeof(RecodingInfo[])).Deserialize(stream) as RecodingInfo[])?.FirstOrDefault();
                    return info?.FrameTimes != null && info.FrameTimes.Any() ? info : null;
                }
                catch (InvalidOperationException e)
                {
                    Logger.VideoLog.LogException("Reading " + filename, e);
                    return null;
                }
            }
        }

        // On the disk before the video that needs it is.
        private static void Write(string filename, RecodingInfo info)
        {
            using (FileStream stream = new FileStream(filename, FileMode.Create, FileAccess.Write))
            {
                new XmlSerializer(typeof(RecodingInfo[])).Serialize(stream, new RecodingInfo[] { info });
                stream.Flush(true);
            }
        }

        private static IEnumerable<Part> GetParts(DirectoryInfo raceDirectory)
        {
            return raceDirectory.GetFiles("*.mp4").Select(f => new Part(f.FullName)).Where(p => p.Number > 0 && File.Exists(p.InfoFilename)).ToArray();
        }

        private class Part
        {
            public string Filename { get; private set; }

            // Without the part or extension, e.g. the path to 0 for 0.part1.mp4.
            public string Recording { get; private set; }

            // 0 for the last, which isn't numbered.
            public int Number { get; private set; }

            public string InfoFilename { get { return Number > 0 ? GetPartInfoFilename(Filename) : Path.ChangeExtension(Filename, ".recordinfo.xml"); } }

            // The recording info for it and the next, until it's taken that one's place.
            public string JoinedInfoFilename { get { return Path.ChangeExtension(Filename, joinedInfo); } }

            public Part(string filename)
            {
                Filename = filename;
                Recording = Path.ChangeExtension(filename, null);

                Match match = partName.Match(Recording);
                if (match.Success && int.TryParse(match.Groups[2].Value, out int number))
                {
                    Recording = match.Groups[1].Value;
                    Number = number;
                }
            }
        }
    }
}
