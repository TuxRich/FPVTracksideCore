using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Tools;
using static ImageServer.Mp4Repair;

namespace ImageServer
{
    // Puts a race's recording back into one file when it was made in two, e.g. as the race was resumed. The second's video is
    // added to the end of the first as it is, without encoding it again, with an index (the moov box) for the two of them.
    // The first can't be harmed by being interrupted: until everything's been added, read back and compared, it still has its
    // own index and plays as it did. Then that's crossed out, by changing its type, which leaves the new one.
    public static class Mp4Join
    {
        public enum Result
        {
            Joined,

            // They weren't recorded alike, e.g. at another resolution.
            CantBeJoined,

            // Still being written, in use, or stopped. Can be tried again.
            NotNow
        }

        // Where the second starts in the joined video.
        public struct Seam
        {
            public int Frames;
            public double Seconds;
            public double LastFrameSeconds;
        }

        // What's added starts with this in a free box, which players skip, followed by which file it's from.
        private static readonly byte[] marker = Encoding.ASCII.GetBytes("FPVTrackside joined ");

        private const int bufferSize = 4 * 1024 * 1024;
        private const long flushEvery = 64 * 1024 * 1024;

        // The second file is left as it was. beforeFinishing is called once it's certain the join will work, just before the
        // first becomes the two of them. Stopping it leaves the first as it was.
        public static Result Append(string firstFilename, string secondFilename, Func<bool> stop, Action<Seam> beforeFinishing)
        {
            try
            {
                using (FileStream first = new FileStream(firstFilename, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1))
                using (FileStream second = new FileStream(secondFilename, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
                {
                    RemoveUnfinishedJoin(first);

                    Track a = ReadTrack(first);
                    Track b = ReadTrack(second);
                    if (a == null || b == null)
                    {
                        // One that was never finished is repaired first.
                        bool unfinished = (a == null && IsUnfinished(first, out _)) || (b == null && IsUnfinished(second, out _));
                        return unfinished ? Result.NotNow : Result.CantBeJoined;
                    }

                    byte[] source = GetSource(second, b);
                    if (IsJoined(first, source))
                    {
                        // It was stopped before it took the second's place.
                        beforeFinishing(GetSeam(a, b.Sizes.Length, b.Duration * (double)a.Timescale / b.Timescale));
                        return Result.Joined;
                    }

                    if (!Match(a, b))
                    {
                        Logger.VideoLog.LogStatic("Recordings can't be joined: they weren't recorded alike", firstFilename, secondFilename);
                        return Result.CantBeJoined;
                    }

                    long end = first.Length;
                    bool finished = false;
                    try
                    {
                        if (!Add(first, a, second, b, source, stop))
                            return Result.NotNow;

                        beforeFinishing(GetSeam(a, 0, 0));

                        first.Position = a.Moov.Position + 4;
                        first.Write(Encoding.ASCII.GetBytes("free"), 0, 4);
                        finished = true;
                        first.Flush(true);
                    }
                    finally
                    {
                        // Only what this added.
                        if (!finished)
                        {
                            first.SetLength(end);
                        }
                    }

                    Logger.VideoLog.LogStatic("Joined recordings", firstFilename, secondFilename, a.Sizes.Length + " + " + b.Sizes.Length + " frames");
                    return Result.Joined;
                }
            }
            catch (IOException e)
            {
                // e.g. one of them is open in a replay, or the disk is full.
                Logger.VideoLog.LogException("Joining " + firstFilename + " and " + secondFilename, e);
                return Result.NotNow;
            }
            catch (UnauthorizedAccessException e)
            {
                Logger.VideoLog.LogException("Joining " + firstFilename + " and " + secondFilename, e);
                return Result.NotNow;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException("Joining " + firstFilename + " and " + secondFilename, e);
                return Result.CantBeJoined;
            }
        }

        // Without the last frames, that are the second's.
        private static Seam GetSeam(Track first, int withoutFrames, double withoutDuration)
        {
            int frames = first.Sizes.Length - withoutFrames;

            uint lastDuration = 0;
            long count = 0;
            foreach (KeyValuePair<uint, uint> run in first.Durations)
            {
                lastDuration = run.Value;
                count += run.Key;
                if (count >= frames)
                    break;
            }

            double duration = first.Duration - withoutDuration;
            return new Seam()
            {
                Frames = frames,
                Seconds = duration / first.Timescale,
                LastFrameSeconds = (duration - lastDuration) / first.Timescale
            };
        }

        private static bool Add(FileStream first, Track a, FileStream second, Track b, byte[] source, Func<bool> stop)
        {
            long start = first.Length;

            BoxWriter head = new BoxWriter();
            head.Begin("free");
            head.Bytes(marker);
            head.Bytes(source);
            head.End();

            long bytes = b.Sizes.Sum(s => (long)s);
            head.U32(1);
            head.Type("mdat");
            head.U64((ulong)(bytes + 16));

            byte[] header = head.ToArray();
            first.Position = start;
            first.Write(header, 0, header.Length);

            // Where each of the second's chunks goes.
            long position = start + header.Length;
            long unflushed = 0;
            long[] offsets = new long[b.Chunks.Length];
            byte[] buffer = new byte[bufferSize];
            for (int i = 0; i < b.Chunks.Length; i++)
            {
                offsets[i] = position;
                for (long done = 0; done < b.Chunks[i].Size;)
                {
                    if (stop())
                        return false;

                    int count = (int)Math.Min(buffer.Length, b.Chunks[i].Size - done);
                    Read(second, b.Chunks[i].Offset + done, buffer, count);
                    first.Position = position;
                    first.Write(buffer, 0, count);
                    done += count;
                    position += count;

                    // A little at a time, so there's never much to wait for when it's stopped.
                    unflushed += count;
                    if (unflushed >= flushEvery)
                    {
                        first.Flush(true);
                        unflushed = 0;
                    }
                }
            }

            byte[] moov = CreateMoov(a, b, offsets);
            first.Position = position;
            first.Write(moov, 0, moov.Length);
            first.Flush(true);

            return IsSame(first, start, header, second, b, offsets, position, moov, stop);
        }

        // The second file is deleted after this.
        private static bool IsSame(FileStream first, long start, byte[] header, FileStream second, Track b, long[] offsets, long moovPosition, byte[] moov, Func<bool> stop)
        {
            bool same = first.Length == moovPosition + moov.Length
                && ReadBytes(first, start, header.Length).AsSpan().SequenceEqual(header)
                && ReadBytes(first, moovPosition, moov.Length).AsSpan().SequenceEqual(moov);

            byte[] added = new byte[bufferSize];
            byte[] original = new byte[bufferSize];
            for (int i = 0; i < b.Chunks.Length && same; i++)
            {
                for (long done = 0; done < b.Chunks[i].Size && same;)
                {
                    if (stop())
                        return false;

                    int count = (int)Math.Min(added.Length, b.Chunks[i].Size - done);
                    Read(first, offsets[i] + done, added, count);
                    Read(second, b.Chunks[i].Offset + done, original, count);
                    same = added.AsSpan(0, count).SequenceEqual(original.AsSpan(0, count));
                    done += count;
                }
            }

            if (!same)
                throw new IOException("What was added to the recording isn't what was read back from it");

            return true;
        }

        private static byte[] GetSource(FileStream second, Track b)
        {
            BoxWriter w = new BoxWriter();
            w.U64((ulong)second.Length);
            w.Bytes(SHA256.HashData(b.MoovBytes));
            return w.ToArray();
        }

        private static bool IsMarker(FileStream stream, Box box)
        {
            return box.Type == "free" && box.Size == box.HeaderSize + marker.Length + 8 + SHA256.HashSizeInBytes && box.End <= stream.Length
                && ReadBytes(stream, box.Position + box.HeaderSize, marker.Length).AsSpan().SequenceEqual(marker);
        }

        // With the index of the two of them the only one, as it's only that when it's finished.
        private static bool IsJoined(FileStream first, byte[] source)
        {
            bool joined = false;
            foreach (Box box in ReadBoxes(first, 0, first.Length))
            {
                if (box.Type == "moov")
                    return joined;

                if (IsMarker(first, box))
                {
                    joined = ReadBytes(first, box.End - source.Length, source.Length).AsSpan().SequenceEqual(source);
                }
            }
            return false;
        }

        // What was added by one that was interrupted, e.g. as the app was closed, comes after the index that's still in use.
        private static void RemoveUnfinishedJoin(FileStream first)
        {
            bool indexed = false;
            foreach (Box box in ReadBoxes(first, 0, first.Length))
            {
                if (box.Type == "moov")
                {
                    indexed = true;
                }
                else if (indexed && IsMarker(first, box))
                {
                    Logger.VideoLog.LogStatic("Removing what an interrupted join added", first.Name, (first.Length - box.Position) + " bytes");
                    first.SetLength(box.Position);
                    return;
                }
            }
        }

        private static IEnumerable<Box> ReadBoxes(FileStream stream, long start, long end)
        {
            long position = start;
            Box box;
            while (ReadBox(stream, position, end, out box))
            {
                yield return box;

                if (box.End >= end)
                    break;

                position = box.End;
            }
        }

        private struct Chunk
        {
            public long Offset;
            public long Size;
            public int Samples;
        }

        // A recording's one video track, and where its samples are.
        private class Track
        {
            public Box Moov;
            public byte[] MoovBytes;

            public uint Timescale;
            public uint MovieTimescale;

            // Runs of samples (Key) of the same duration (Value).
            public List<KeyValuePair<uint, uint>> Durations = new List<KeyValuePair<uint, uint>>();
            public long Duration;

            public int[] Sizes;
            public Chunk[] Chunks;

            // Null if they all are.
            public int[] KeyFrames;

            public H264Parameters Parameters;
        }

        // Null if it isn't a finished recording, as the app makes them. Throws if it's not one this can add to.
        private static Track ReadTrack(FileStream stream)
        {
            Track track = new Track();
            bool found = false;
            long end = 0;
            foreach (Box box in ReadBoxes(stream, 0, stream.Length))
            {
                end = box.End;

                // Up to the end of the file, whatever's added to it.
                if (ReadUInt32(ReadBytes(stream, box.Position, 4), 0) == 0)
                    return null;

                if (box.Type == "moov" && !found)
                {
                    track.Moov = box;
                    found = true;
                }
            }

            if (!found || end != stream.Length || track.Moov.Size > 256 * 1024 * 1024)
                return null;

            byte[] moov = ReadBytes(stream, track.Moov.Position, (int)track.Moov.Size);
            track.MoovBytes = moov;

            int[] tracks = Children(moov, track.Moov.HeaderSize, moov.Length).Where(b => TypeAt(moov, b) == "trak").ToArray();
            if (tracks.Length != 1 || Find(moov, "moov/mvex") >= 0 || Find(moov, "moov/trak/edts") >= 0 || Find(moov, stbl + "/ctts") >= 0)
                throw new NotSupportedException("Not a recording of one video track, one frame after another");

            int hdlr = Require(moov, "moov/trak/mdia/hdlr");
            if (Encoding.ASCII.GetString(moov, hdlr + 16, 4) != "vide")
                throw new NotSupportedException("Not video");

            track.MovieTimescale = ReadUInt32(moov, TimescaleAt(moov, Require(moov, "moov/mvhd")));
            track.Timescale = ReadUInt32(moov, TimescaleAt(moov, Require(moov, "moov/trak/mdia/mdhd")));

            int stsd = Require(moov, stbl + "/stsd");
            string entry = TypeAt(moov, stsd + 16);
            if (ReadUInt32(moov, stsd + 12) != 1 || (entry != "avc1" && entry != "avc3"))
                throw new NotSupportedException("Not H.264");

            int avcC = Children(moov, stsd + 16 + 86, End(moov, stsd + 16)).Where(b => TypeAt(moov, b) == "avcC").DefaultIfEmpty(-1).First();
            if (avcC < 0)
                throw new NotSupportedException("No H.264 parameter sets");
            track.Parameters = H264Parameters.FromAvcC(moov.AsSpan(avcC + 8, End(moov, avcC) - avcC - 8).ToArray());

            int stts = Require(moov, stbl + "/stts");
            long samples = 0;
            for (int i = 0; i < ReadUInt32(moov, stts + 12); i++)
            {
                KeyValuePair<uint, uint> run = new KeyValuePair<uint, uint>(ReadUInt32(moov, stts + 16 + i * 8), ReadUInt32(moov, stts + 20 + i * 8));
                track.Durations.Add(run);
                track.Duration += (long)run.Key * run.Value;
                samples += run.Key;
            }

            int stsz = Require(moov, stbl + "/stsz");
            int size = (int)ReadUInt32(moov, stsz + 12);
            track.Sizes = new int[ReadUInt32(moov, stsz + 16)];
            for (int i = 0; i < track.Sizes.Length; i++)
            {
                track.Sizes[i] = size != 0 ? size : (int)ReadUInt32(moov, stsz + 20 + i * 4);
            }

            if (track.Sizes.Length == 0 || samples != track.Sizes.Length || track.Timescale == 0 || track.MovieTimescale == 0)
                throw new NotSupportedException("Its index doesn't add up");

            int stss = Find(moov, stbl + "/stss");
            if (stss >= 0)
            {
                track.KeyFrames = new int[ReadUInt32(moov, stss + 12)];
                for (int i = 0; i < track.KeyFrames.Length; i++)
                {
                    track.KeyFrames[i] = (int)ReadUInt32(moov, stss + 16 + i * 4);
                }
            }

            track.Chunks = ReadChunks(moov, track.Sizes, stream.Length);
            return track;
        }

        private static Chunk[] ReadChunks(byte[] moov, int[] sizes, long fileLength)
        {
            int stco = Find(moov, stbl + "/stco");
            int co64 = Find(moov, stbl + "/co64");
            int table = stco >= 0 ? stco : co64;
            if (table < 0)
                throw new NotSupportedException("No chunk offsets");

            Chunk[] chunks = new Chunk[ReadUInt32(moov, table + 12)];

            int stsc = Require(moov, stbl + "/stsc");
            int runs = (int)ReadUInt32(moov, stsc + 12);
            int run = -1;
            int sample = 0;
            for (int i = 0; i < chunks.Length; i++)
            {
                while (run + 1 < runs && ReadUInt32(moov, stsc + 16 + (run + 1) * 12) <= i + 1)
                {
                    run++;
                }

                if (run < 0 || ReadUInt32(moov, stsc + 24 + run * 12) != 1)
                    throw new NotSupportedException("Its index doesn't add up");

                chunks[i].Offset = stco >= 0 ? ReadUInt32(moov, stco + 16 + i * 4) : (long)ReadUInt64(moov, co64 + 16 + i * 8);
                chunks[i].Samples = (int)ReadUInt32(moov, stsc + 20 + run * 12);
                for (int s = 0; s < chunks[i].Samples; s++)
                {
                    chunks[i].Size += sizes[sample++];
                }

                if (chunks[i].Offset + chunks[i].Size > fileLength)
                    throw new NotSupportedException("Some of its video is missing");
            }

            if (sample != sizes.Length)
                throw new NotSupportedException("Its index doesn't add up");

            return chunks;
        }

        // Decoded with the same parameter sets, and starting with a key frame.
        private static bool Match(Track a, Track b)
        {
            return a.Parameters != null && b.Parameters != null
                && IsSame(a.Parameters.Sps, b.Parameters.Sps)
                && IsSame(a.Parameters.Pps, b.Parameters.Pps)
                && (b.KeyFrames == null || b.KeyFrames.FirstOrDefault() == 1);
        }

        // A repaired recording's can have zeros after it that aren't part of it.
        private static bool IsSame(byte[] a, byte[] b)
        {
            return a.AsSpan().TrimEnd((byte)0).SequenceEqual(b.AsSpan().TrimEnd((byte)0));
        }

        // The first's, with the second's samples added to its tables.
        private static byte[] CreateMoov(Track a, Track b, long[] offsets)
        {
            // In the first's timescale, each frame rounded from where it is so that it doesn't add up.
            List<KeyValuePair<uint, uint>> durations = new List<KeyValuePair<uint, uint>>(a.Durations);
            long time = 0;
            long written = 0;
            foreach (KeyValuePair<uint, uint> run in b.Durations)
            {
                for (uint i = 0; i < run.Key; i++)
                {
                    time += run.Value;
                    long until = (long)Math.Round(time * (decimal)a.Timescale / b.Timescale);
                    AddDuration(durations, (uint)(until - written));
                    written = until;
                }
            }

            long duration = a.Duration + written;
            long movieDuration = (long)(duration * (decimal)a.MovieTimescale / a.Timescale);
            if (duration > uint.MaxValue || movieDuration > uint.MaxValue)
                throw new NotSupportedException("Too long together");

            BoxWriter w = new BoxWriter();
            Copy(w, a.MoovBytes, 0, "", (path, box) =>
            {
                switch (path)
                {
                    case "moov/mvhd":
                    case "moov/trak/tkhd":
                    case "moov/trak/mdia/mdhd":
                        WriteWithDuration(w, a.MoovBytes, box, path.EndsWith("mdhd") ? duration : movieDuration);
                        return true;

                    case stbl + "/stts":
                        w.Begin("stts", 0, 0);
                        w.U32((uint)durations.Count);
                        foreach (KeyValuePair<uint, uint> run in durations)
                        {
                            w.U32(run.Key);
                            w.U32(run.Value);
                        }
                        w.End();
                        return true;

                    case stbl + "/stsz":
                        w.Begin("stsz", 0, 0);
                        w.U32(0); // sizes vary
                        w.U32((uint)(a.Sizes.Length + b.Sizes.Length));
                        foreach (int size in a.Sizes.Concat(b.Sizes))
                        {
                            w.U32((uint)size);
                        }
                        w.End();
                        return true;

                    // The rest are together, as not every recording has key frames listed.
                    case stbl + "/stss":
                    case stbl + "/stco":
                    case stbl + "/co64":
                        return true;

                    case stbl + "/stsc":
                        WriteChunks(w, a, b, offsets);
                        return true;
                }
                return false;
            });
            return w.ToArray();
        }

        private static void WriteChunks(BoxWriter w, Track a, Track b, long[] offsets)
        {
            if (a.KeyFrames != null || b.KeyFrames != null)
            {
                IEnumerable<int> first = a.KeyFrames ?? Enumerable.Range(1, a.Sizes.Length);
                IEnumerable<int> second = b.KeyFrames ?? Enumerable.Range(1, b.Sizes.Length);
                int[] keyFrames = first.Concat(second.Select(k => k + a.Sizes.Length)).ToArray();

                w.Begin("stss", 0, 0);
                w.U32((uint)keyFrames.Length);
                foreach (int keyFrame in keyFrames)
                {
                    w.U32((uint)keyFrame);
                }
                w.End();
            }

            int[] samples = a.Chunks.Concat(b.Chunks).Select(c => c.Samples).ToArray();
            int[] starts = Enumerable.Range(0, samples.Length).Where(i => i == 0 || samples[i] != samples[i - 1]).ToArray();
            w.Begin("stsc", 0, 0);
            w.U32((uint)starts.Length);
            foreach (int start in starts)
            {
                w.U32((uint)start + 1); // first chunk
                w.U32((uint)samples[start]);
                w.U32(1); // sample description
            }
            w.End();

            w.Begin("co64", 0, 0);
            w.U32((uint)samples.Length);
            foreach (long offset in a.Chunks.Select(c => c.Offset).Concat(offsets))
            {
                w.U64((ulong)offset);
            }
            w.End();
        }

        private static void AddDuration(List<KeyValuePair<uint, uint>> durations, uint duration)
        {
            if (durations.Count > 0 && durations[durations.Count - 1].Value == duration)
            {
                durations[durations.Count - 1] = new KeyValuePair<uint, uint>(durations[durations.Count - 1].Key + 1, duration);
            }
            else
            {
                durations.Add(new KeyValuePair<uint, uint>(1, duration));
            }
        }

        private const string stbl = "moov/trak/mdia/minf/stbl";

        // Copies a box, but for those in it that write writes itself.
        private static void Copy(BoxWriter w, byte[] data, int box, string parent, Func<string, int, bool> write)
        {
            string path = parent + TypeAt(data, box);
            if (write(path, box))
                return;

            if (stbl.StartsWith(path))
            {
                w.Begin(TypeAt(data, box));
                foreach (int child in Children(data, box + 8, End(data, box)))
                {
                    Copy(w, data, child, path + "/", write);
                }
                w.End();
            }
            else
            {
                w.Bytes(data.AsSpan(box, End(data, box) - box).ToArray());
            }
        }

        private static void WriteWithDuration(BoxWriter w, byte[] data, int box, long duration)
        {
            byte[] bytes = data.AsSpan(box, End(data, box) - box).ToArray();
            bool wide = bytes[8] == 1;

            // After the times, and the timescale or the track's number, which has 4 bytes after it.
            int at = 12 + (wide ? 16 : 8) + (TypeAt(data, box) == "tkhd" ? 8 : 4);
            BoxWriter value = new BoxWriter();
            value.Duration(wide ? 1 : 0, (ulong)duration);
            value.ToArray().CopyTo(bytes, at);
            w.Bytes(bytes);
        }

        // In mvhd and mdhd, after the version, flags and two times.
        private static int TimescaleAt(byte[] data, int box)
        {
            return box + 12 + (data[box + 8] == 1 ? 16 : 8);
        }

        private static string TypeAt(byte[] data, int box)
        {
            return Encoding.ASCII.GetString(data, box + 4, 4);
        }

        private static int End(byte[] data, int box)
        {
            return box + (int)ReadUInt32(data, box);
        }

        // Where each box in this range starts. None of an index's are big enough to have a 64 bit size.
        private static IEnumerable<int> Children(byte[] data, int start, int end)
        {
            for (int box = start; box + 8 <= end;)
            {
                uint size = ReadUInt32(data, box);
                if (size < 8 || size > end - box)
                    throw new NotSupportedException("Its index doesn't add up");

                yield return box;
                box += (int)size;
            }
        }

        // -1 if there isn't one.
        private static int Find(byte[] moov, string path)
        {
            string[] types = path.Split('/');
            int box = 0;
            if (TypeAt(moov, 0) != types[0] || ReadUInt32(moov, 0) != moov.Length)
                throw new NotSupportedException("Its index doesn't add up");

            foreach (string type in types.Skip(1))
            {
                box = Children(moov, box + 8, End(moov, box)).Where(b => TypeAt(moov, b) == type).DefaultIfEmpty(-1).First();
                if (box < 0)
                    return -1;
            }
            return box;
        }

        private static int Require(byte[] moov, string path)
        {
            int box = Find(moov, path);
            if (box < 0)
                throw new NotSupportedException("No " + path);
            return box;
        }

        private static void Read(FileStream stream, long position, byte[] buffer, int count)
        {
            for (int read = 0; read < count;)
            {
                int got = RandomAccess.Read(stream.SafeFileHandle, buffer.AsSpan(read, count - read), position + read);
                if (got <= 0)
                    throw new EndOfStreamException();
                read += got;
            }
        }
    }
}
