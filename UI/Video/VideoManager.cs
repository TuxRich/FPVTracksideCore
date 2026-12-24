using ImageServer;
using RaceLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tools;
using System.Threading;
using System.IO;
using Composition;

namespace UI.Video
{
    public class VideoManager : IDisposable
    {
        public List<VideoConfig> VideoConfigs { get; private set; }

        private List<FrameSource> frameSources;
        public IEnumerable<FrameSource> FrameSources { get { return frameSources; } }

        // How often the recording info's written while recording.
        private static readonly TimeSpan videoInfoWriteInterval = TimeSpan.FromSeconds(30);

        public int ConnectedCount
        {
            get
            {
                lock (frameSources)
                {
                    return frameSources.Where(d => d.Connected).Count();
                }
            }
        }

        public bool Connected
        {
            get
            {
                lock (frameSources)
                {
                    return frameSources.All(d => d.Connected);
                }
            }
        }

        public bool MaintainConnections { get; set; }

        private Thread videoDeviceManagerThread;
        private volatile bool runWorker;
        private List<Action> todo;

        private List<ICaptureFrameSource> recording;
        private Race race;

        // The sources that have begun recording this race. One of them found not recording has stopped part way
        // through it, and starting it again mustn't delete what it has so far. See KeepRecordedPart.
        private readonly List<ICaptureFrameSource> hasRecorded = new List<ICaptureFrameSource>();

        // The race was already being recorded, by this app before it was closed or crashed. Begins with KeepRecordedPart too.
        private bool carryOnRecording;

        // When each source began its current recording, and how many in a row have ended almost at once.
        private readonly Dictionary<ICaptureFrameSource, DateTime> recordingSince = new Dictionary<ICaptureFrameSource, DateTime>();
        private readonly Dictionary<ICaptureFrameSource, int> shortRecordings = new Dictionary<ICaptureFrameSource, int>();
        private readonly Dictionary<ICaptureFrameSource, DateTime> notRecordingSince = new Dictionary<ICaptureFrameSource, DateTime>();

        // Below this recording stops, so there's room left to save the race itself. A race can't be started below 1 GB.
        private static long minimumRecordingSpace = 500L * 1024 * 1024;

        // The race should be being recorded and isn't, or not all of it. Shown with the video status until the next race.
        public bool RecordingFailed { get; private set; }

        // What's wrong with the recording, for the user. Raised once for each problem, from the video thread.
        public event Action<string> OnRecordingProblem;

        private List<FrameSource> needsInitialize;
        private List<IDisposable> needsDispose;

        public bool RunningDevices { get { return runWorker; } }

        public bool AutoPause { get; set; }
        public bool NeedsInit
        {
            get
            {
                return needsInitialize.Count > 0;
            }
        }

        public int DeviceCount { get { return VideoConfigs.Count; } }

        // Whether a video source has been assigned to the Photo Booth in the video settings, connected or not.
        public bool HasPhotoBooth { get { return VideoConfigs.ToArray().Any(vc => vc != null && vc.VideoBounds != null && vc.HasPhotoBooth); } }

        public delegate void FrameSourceDelegate(FrameSource frameSource);
        public delegate void FrameSourcesDelegate(IEnumerable<FrameSource> frameSources);

        public event FrameSourceDelegate OnStart;

        private AutoResetEvent mutex;

        public DirectoryInfo EventDirectory { get; private set; }

        public Profile Profile { get; private set; }

        // A PC that opened the event to review it shares the events folder of the PC running the event. It never
        // clears out old recordings: they aren't its own.
        public bool IsReviewPC { get; set; }

        // For the one that records the event's races, and not those that play them back.
        public bool JoinsRecordings { get; set; }

        // Races whose recording was made in parts, to be put back into one (see RecordingParts). Those from before the event
        // was opened are looked for first.
        private readonly HashSet<string> toJoin = new HashSet<string>();
        private bool lookedForParts;
        private DateTime nextJoin = DateTime.MinValue;
        private TimeSpan joinInterval = minimumJoinInterval;
        private static readonly TimeSpan minimumJoinInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan maximumJoinInterval = TimeSpan.FromMinutes(10);

        // As well as what recording needs, so there's always enough to start the next race.
        private const long minimumJoiningSpace = 1536L * 1024 * 1024;

        private volatile bool joining;
        public bool Joining { get { return joining; } }

        public bool Finalising
        {
            get
            {
                lock (frameSources)
                {
                    return frameSources.OfType<ICaptureFrameSource>().Any(r => r.Finalising);
                }
            }
        }

        public event Action OnFinishedFinalizing;

        public VideoManager(string eventDirectory, Profile profile)
        {
            Profile = profile;
            EventDirectory = new DirectoryInfo(eventDirectory);

            todo = new List<Action>();
            mutex = new AutoResetEvent(false);
            Logger.VideoLog.LogCall(this);

            recording = new List<ICaptureFrameSource>();
            needsInitialize = new List<FrameSource>();
            needsDispose = new List<IDisposable>();

            frameSources = new List<FrameSource>();
            VideoConfigs = new List<VideoConfig>();
            AutoPause = false;
        }

        private VideoFrameWork GetFramework(FrameWork frameWork)
        {
            return VideoFrameWorks.Available.FirstOrDefault(f => f.FrameWork == frameWork);
        }

        public IEnumerable<FrameWork> GetNeedsInstall()
        {
            return VideoFrameWorks.Available.Where(f => f.NeedsInstall).Select(f => f.FrameWork);
        }

        public void Install(FrameWork frameWork)
        {
            VideoFrameWork videoFrameWork = GetFramework(frameWork);
            if (videoFrameWork != null)
            {
                videoFrameWork.Install();
            }
        }

        public void LoadCreateDevices(FrameSourcesDelegate frameSources)
        {
            LoadDevices();
            CreateFrameSource(VideoConfigs, frameSources);
        }


        public void LoadDevices()
        {
            Clear();

            MaintainConnections = true;

            VideoConfigs.Clear();
            VideoConfigs.AddRange(VideoConfig.Read(Profile));

            StartThread();
        }

        public void StartThread()
        {
            if (videoDeviceManagerThread == null)
            {
                runWorker = true;
                videoDeviceManagerThread = new Thread(WorkerThread);
                videoDeviceManagerThread.Name = "Video Device Manager";
                videoDeviceManagerThread.Start();
            }
        }

        public void WriteCurrentDeviceConfig()
        {
            WriteDeviceConfig(Profile, VideoConfigs);
        }

        public static void WriteDeviceConfig(Profile profile, IEnumerable<VideoConfig> vcs)
        {
            VideoConfig.Write(profile,vcs.ToArray());
        }

        public void Dispose()
        {
            StopDevices();
        }

        private void DoOnWorkerThread(Action a)
        {
            lock (todo)
            {
                todo.Add(a);
            }
            mutex.Set();
        }

        private void DisposeOnWorkerThread(IDisposable disposable)
        {
            lock (needsDispose)
            {
                needsDispose.Add(disposable);
            }
            mutex.Set();
        }

        public void StopDevices()
        {
            // Triggers all devices to stop.
            Clear();

            runWorker = false;
            mutex.Set();

            if (videoDeviceManagerThread != null)
            {
                if (!videoDeviceManagerThread.Join(30000))
                {
                    try
                    {
#pragma warning disable SYSLIB0006 // Type or member is obsolete
                        videoDeviceManagerThread.Abort();
#pragma warning restore SYSLIB0006 // Type or member is obsolete
                    }
                    catch
                    {
                    }
                }
                videoDeviceManagerThread.Join();
                videoDeviceManagerThread = null;
            }
        }

        private void Clear()
        {
            Logger.VideoLog.LogCall(this);
            mutex.Set();
            lock (frameSources)
            {
                foreach (var source in frameSources)
                {
                    DisposeOnWorkerThread(source);
                }
                frameSources.Clear();
            }
            mutex.Set();
        }

        public void ClearRestart()
        {
            StopDevices();
            StartThread();
        }

        public IEnumerable<VideoConfig> GetAvailableVideoSources()
        {
            foreach (VideoFrameWork videoFramework in VideoFrameWorks.Available)
            {
                foreach (VideoConfig videoConfig in videoFramework.GetVideoConfigs())
                {
                    yield return videoConfig;
                }
            }
        }

        public IEnumerable<string> GetAvailableAudioSources()
        {
            foreach (VideoFrameWork videoFramework in VideoFrameWorks.Available)
            {
                foreach (string audioSource in videoFramework.GetAudioSources())
                {
                    yield return audioSource;
                }
            }
        }

        public bool GetStatus(VideoConfig videoConfig, out bool connected, out bool recording, out int height, out float fps, out FrameSource.States state)
        {
            connected = false;
            recording = false;
            height = 0;
            fps = 0;
            state = FrameSource.States.Stopped;

            FrameSource frameSource = GetFrameSource(videoConfig);
            if (frameSource != null)
            {
                state = frameSource.State;
                connected = frameSource.Connected;
                recording = frameSource.Recording;
                height = frameSource.FrameHeight;
                fps = frameSource.MeasuredFps;
                return true;
            }

            return false;
        }

        public bool ValidDevice(VideoConfig vc)
        {
            string[] whitelist = new string[]
            {
                 // OBS Virtual Camera (the old plugin one)
                "@device:sw:{860BB310-5D01-11D0-BD3B-00A0C911CE86}\\{27B05C2D-93DC-474A-A5DA-9BBA34CB2A9C}",
                "@device:sw:{860BB310-5D01-11D0-BD3B-00A0C911CE86}\\{27B05C2D-93DC-474A-A5DA-9BBA34CB2A9D}",
                "@device:sw:{860BB310-5D01-11D0-BD3B-00A0C911CE86}\\{27B05C2D-93DC-474A-A5DA-9BBA34CB2A9E}",
                "@device:sw:{860BB310-5D01-11D0-BD3B-00A0C911CE86}\\{27B05C2D-93DC-474A-A5DA-9BBA34CB2A9F}"
            };

            string[] blacklist = new string[]
            {
            };

            if (whitelist.Contains(vc.DirectShowPath))
            {
                return true;
            }

            if (blacklist.Contains(vc.DirectShowPath))
            {
                return false;
            }

            return true;
        }

        public IEnumerable<FrameSource> GetFrameSources()
        {
            foreach (VideoConfig vs in VideoConfigs)
            {
                FrameSource source = GetFrameSource(vs);
                if (source != null)
                {
                    yield return source;
                }
            }
        }

        public FrameSource GetFrameSource(VideoConfig vs)
        {
            lock (frameSources)
            {
                return frameSources.FirstOrDefault(dsss => dsss.VideoConfig == vs);
            }
        }

        private FrameSource CreateFrameSource(VideoConfig videoConfig)
        {
            if (videoConfig.DeviceName == "Static Image")
            {
                return new StaticFrameSource(videoConfig);
            }

            FrameSource source = null;
            lock (frameSources)
            {
                if (videoConfig.FilePath != null)
                {
                    try
                    {
                        if (videoConfig.FilePath.EndsWith("jpg") || videoConfig.FilePath.EndsWith("png"))
                        {
                            source = new StaticFrameSource(videoConfig);
                        }
                        else
                        {
                            IEnumerable<FrameWork> available = VideoFrameWorks.Available.Select(x => x.FrameWork);
                            FrameWork recordingFrameWork = videoConfig.FrameWork;

                            // DS can be viewed just fine in the better MF.
                            if (recordingFrameWork == FrameWork.DirectShow)
                                recordingFrameWork = FrameWork.MediaFoundation;

                            // just use the first available if the recording one isn't ok.
                            if (!available.Contains(recordingFrameWork) && available.Any())
                            {
                                recordingFrameWork = available.FirstOrDefault();
                            }

                            VideoFrameWork framework = VideoFrameWorks.GetFramework(recordingFrameWork);
                            if (framework != null)
                            {
                                source = framework.CreateFrameSource(videoConfig);
                            }
                        }

                        if (source == null)
                        {
                            throw new Exception("Invalid video/image format");
                        }
                    }
                    catch (Exception e)
                    {
                        // Failed to read the file
                        Logger.VideoLog.LogException(this, e);
                        return null;
                    }
                }
                else
                {
                    try
                    {
                        foreach (VideoFrameWork frameWork in VideoFrameWorks.Available)
                        {
                            if (videoConfig.FrameWork == frameWork.FrameWork)
                            {
                                source = frameWork.CreateFrameSource(videoConfig);
                            }
                        }
                    }
                    catch (System.Runtime.InteropServices.COMException e)
                    {
                        // Failed to load the camera..
                        Logger.VideoLog.LogException(this, e);
                        return null;
                    }
                }

                if (source != null)
                {
                    frameSources.Add(source);
                }
            }

            if (source != null)
            {
                Initialize(source);
            }

            return source;
        }

        public void RemoveFrameSource(VideoConfig videoConfig)
        {
            lock (frameSources)
            {
                FrameSource[] toRemove = frameSources.Where(fs => fs.VideoConfig == videoConfig).ToArray();

                foreach (FrameSource source in toRemove)
                {
                    DisposeOnWorkerThread(source);
                    frameSources.Remove(source);
                }
            }
        }

        public bool HasReplay(Race currentRace)
        {
            if (currentRace != null)
            {
                return GetRecordings(currentRace).Any();
            }
            return false;
        }

        public IEnumerable<ChannelVideoInfo> CreateChannelVideoInfos()
        {
            return CreateChannelVideoInfos(VideoConfigs);
        }

        public IEnumerable<ChannelVideoInfo> CreateChannelVideoInfos(IEnumerable<VideoConfig> videoSources)
        {
            List<ChannelVideoInfo> channelVideoInfos = new List<ChannelVideoInfo>();
            foreach (VideoConfig videoConfig in videoSources)
            {
                foreach (VideoBounds videoBounds in videoConfig.VideoBounds)
                {
                    FrameSource source = null;
                    try
                    {
                        source = GetFrameSource(videoConfig);
                    }
                    catch (System.Runtime.InteropServices.COMException e)
                    {
                        // Failed to load the camera..
                        Logger.VideoLog.LogException(this, e);
                    }
                    if (source != null)
                    {
                        Channel channel = videoBounds.GetChannel();
                        if (channel == null)
                        {
                            channel = Channel.None;
                        }

                        ChannelVideoInfo cvi = new ChannelVideoInfo(videoBounds, channel, source);
                        channelVideoInfos.Add(cvi);
                    }
                }
            }

            return channelVideoInfos;
        }


        public void StartRecording(Race race, bool carryOn = false)
        {
            this.race = race;
            RecordingFailed = false;
            lock (recording)
            {
                hasRecorded.Clear();
                recordingSince.Clear();
                shortRecordings.Clear();
                notRecordingSince.Clear();
                carryOnRecording = carryOn;
                foreach (ICaptureFrameSource source in frameSources.OfType<ICaptureFrameSource>().Where(r => r.VideoConfig.RecordVideoForReplays))
                {
                    // if all feeds on this source are FPV, only record if they're visible..
                    if (source.VideoConfig.VideoBounds.All(r => r.SourceType == SourceTypes.FPVFeed))
                    {
                        if (source.IsVisible)
                        {
                            recording.Add(source);
                        }
                    }
                    else
                    {
                        // record
                        recording.Add(source);
                    }
                }
            }
            mutex.Set();
        }

        public Mode PickMode(VideoConfig videoConfig, IEnumerable<Mode> modes)
        {
            VideoFrameWork videoFrameWork = GetFramework(videoConfig.FrameWork);
            if (videoFrameWork != null)
            {
                return videoFrameWork.PickMode(modes);
            }
            return modes.FirstOrDefault();
        }

        // Pilots' cameras are only recorded while they're on the screen.
        public bool IsReadyToRecord()
        {
            lock (frameSources)
            {
                ICaptureFrameSource[] sources = frameSources.OfType<ICaptureFrameSource>().Where(r => r.VideoConfig.RecordVideoForReplays).ToArray();
                return sources.Any() && sources.All(r => r.IsVisible || !r.VideoConfig.VideoBounds.All(b => b.SourceType == SourceTypes.FPVFeed));
            }
        }

        public void StopRecording()
        {
            lock (recording)
            {
                recording.Clear();
                hasRecorded.Clear();
            }
            mutex.Set();
        }

        // Finishes off the recordings and waits for that, but no longer than the time given.
        public void FinishRecordings(TimeSpan timeLimit)
        {
            Func<bool> finished = () =>
            {
                lock (frameSources)
                {
                    return !frameSources.OfType<ICaptureFrameSource>().Any(r => r.Recording || r.Finalising);
                }
            };

            if (finished())
                return;

            DateTime start = DateTime.Now;
            StopRecording();

            while (!finished() && DateTime.Now - start < timeLimit / 2)
            {
                Thread.Sleep(50);
            }

            if (!finished())
            {
                // A recording is finished with the next frame from the camera, and none are coming. Closing the camera
                // finishes it too.
                Task closing = Task.Run(StopDevices);
                closing.Wait(timeLimit / 2);
            }

            Logger.VideoLog.Log(this, "Finish recordings", (finished() ? "Finished" : "Gave up") + " after " + (DateTime.Now - start));
        }

        private string GetRecordingFilename(Race race, FrameSource source)
        {
            int index = frameSources.IndexOf(source);
            return Path.Combine(EventDirectory.FullName, race.ID.ToString(), index.ToString());
        }

        // A recording that stopped part way through the race is about to be started again, which begins its file
        // afresh. What's recorded so far is kept alongside under another name, 0.mp4 as 0.part1.mp4, where it used to
        // be deleted. They're put back into one after the race. False if it couldn't be moved, when the recording mustn't start.
        private bool KeepRecordedPart(ICaptureFrameSource source)
        {
            try
            {
                if (string.IsNullOrEmpty(source.Filename))
                    return true;

                return KeepRecordedPart(new FileInfo(IOTools.ResolveFromWorkingDirectory(source.Filename)));
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                return false;
            }
        }

        // What was recorded of the race before the app was closed, e.g. as the graphics driver had stopped.
        private bool KeepEarlierRecording(ICaptureFrameSource source)
        {
            try
            {
                FileInfo recording = new FileInfo(GetRecordingFilename(race, (FrameSource)source));
                if (!recording.Directory.Exists)
                    return true;

                string[] extensions = VideoFrameWorks.Available.SelectMany(f => f.GetFileExtensions()).Distinct().ToArray();
                foreach (FileInfo video in recording.Directory.GetFiles(recording.Name + ".*"))
                {
                    if (video.NoExtension() == recording.FullName && extensions.Any(x => x.EndsWith(video.Extension, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!KeepRecordedPart(video))
                            return false;
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                return false;
            }
        }

        private bool KeepRecordedPart(FileInfo video)
        {
            try
            {
                if (!video.Exists || video.Length == 0)
                    return true;

                string noExtension = video.NoExtension();

                int part = 1;
                while (File.Exists(RecordingParts.GetPartFilename(noExtension, part, video.Extension)))
                {
                    part++;
                }

                FileInfo info = GetRecordingInfoFileName(video);
                FrameTime[] frameTimes = new FrameTime[0];
                if (info.Exists)
                {
                    try
                    {
                        frameTimes = IOTools.ReadSingle<RecodingInfo>(info.Directory.FullName, info.Name)?.FrameTimes ?? frameTimes;
                    }
                    catch (Exception e)
                    {
                        Logger.VideoLog.LogException(this, e);
                    }
                }

                string parameterSets = Mp4Repair.GetParameterSetsFilename(video.FullName);

                string keptAs = RecordingParts.GetPartFilename(noExtension, part, video.Extension);
                File.Move(video.FullName, keptAs);
                Logger.VideoLog.Log(this, "Recording stopped part way through the race. Kept what there is as", keptAs);

                // Needed to repair it, if it was never finished. A replay does that when it opens a recording, but not this.
                if (File.Exists(parameterSets))
                {
                    File.Move(parameterSets, Mp4Repair.GetParameterSetsFilename(keptAs), true);
                }
                Task.Run(() => RepairKeptPart(keptAs, frameTimes));

                if (info.Exists)
                {
                    File.Move(info.FullName, RecordingParts.GetPartInfoFilename(keptAs), true);
                }
                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                return false;
            }
        }

        private static void RepairKeptPart(string filename, FrameTime[] frameTimes)
        {
            // One written to a moment ago is left alone, as it may still be being written.
            Thread.Sleep(Mp4Repair.MinimumAge + TimeSpan.FromSeconds(5));
            Mp4Repair.RepairIfUnfinished(filename, frameTimes);
        }

        // Null if it can't be told.
        public long? GetFreeSpace()
        {
            try
            {
                return new DriveInfo(EventDirectory.FullName).AvailableFreeSpace;
            }
            catch (Exception)
            {
                // Can't be told, e.g. a network folder.
                return null;
            }
        }

        // As GetRecordingTimeLeft, from the last time the video thread looked.
        public TimeSpan? RecordingTimeLeft
        {
            get
            {
                double seconds = recordingSecondsLeft;
                return double.IsNaN(seconds) ? null : TimeSpan.FromSeconds(seconds);
            }
        }
        private double recordingSecondsLeft = double.NaN;

        // How much longer the cameras set to record can record for before the disk is full. Null if none are, or it can't
        // be told.
        public TimeSpan? GetRecordingTimeLeft()
        {
            // As the encoders are set, see H264Encoder.GetBitRate.
            double bytesPerSecond = VideoConfigs.ToArray().Where(vc => vc != null && vc.RecordVideoForReplays)
                .Sum(vc => vc.RecordResolution * 16.0 / 9 * vc.RecordResolution * vc.RecordFrameRate * 12000000 / (1280 * 720 * 30) / 8);

            long? free = GetFreeSpace();
            if (free == null || bytesPerSecond <= 0)
                return null;

            return TimeSpan.FromSeconds(Math.Max(0, free.Value - minimumRecordingSpace) / bytesPerSecond);
        }

        private void RecordingProblem(string problem)
        {
            Logger.VideoLog.Log(this, problem, "", Logger.LogType.Error);
            RecordingFailed = true;
            OnRecordingProblem?.Invoke(problem);
        }

        // Call with recording locked.
        private void CheckRecording()
        {
            if (!recording.Any())
                return;

            long? free = GetFreeSpace();
            if (free != null && free < minimumRecordingSpace)
            {
                recording.Clear();
                hasRecorded.Clear();
                RecordingProblem("Recording was stopped because the disk is almost full. What was recorded before that is kept.\nMake some room on " + EventDirectory.Root + " before the next race.");
                return;
            }

            foreach (ICaptureFrameSource source in recording.ToArray())
            {
                string name = source.VideoConfig.DeviceName;
                DateTime since;

                if (source.Recording)
                {
                    notRecordingSince.Remove(source);
                    if (!recordingSince.ContainsKey(source))
                    {
                        recordingSince.Add(source, DateTime.Now);
                    }
                }
                else if (recordingSince.TryGetValue(source, out since))
                {
                    // It stopped by itself. It's about to be started again, but not forever if that doesn't last either.
                    recordingSince.Remove(source);

                    int inARow = 0;
                    if (DateTime.Now - since < TimeSpan.FromSeconds(30))
                    {
                        shortRecordings.TryGetValue(source, out inARow);
                        inARow++;
                    }
                    shortRecordings[source] = inARow;

                    if (inARow >= 3)
                    {
                        recording.Remove(source);
                        RecordingProblem("The recording of " + name + " keeps failing, so the rest of the race isn't being recorded.");
                    }
                    else if (!RecordingFailed)
                    {
                        RecordingProblem("The recording of " + name + " stopped part way through the race and was started again. The part before that is kept, and put back together with the rest after the race.");
                    }
                }
                else if (!notRecordingSince.TryGetValue(source, out since))
                {
                    notRecordingSince.Add(source, DateTime.Now);
                }
                else if (DateTime.Now - since > TimeSpan.FromSeconds(10) && !RecordingFailed && ((FrameSource)source).Connected)
                {
                    RecordingProblem(name + " isn't being recorded: the recording couldn't be started.");
                }
            }
        }

        public void LoadRecordings(Race race, FrameSourcesDelegate frameSourcesDelegate)
        {
            MaintainConnections = false;

            VideoConfigs.Clear();
            VideoConfigs.AddRange(GetRecordings(race));
            CreateFrameSource(VideoConfigs, frameSourcesDelegate);
            StartThread();
        }

        public IEnumerable<VideoConfig> GetRecordings(Race race)
        {
            DirectoryInfo raceDirectory = new DirectoryInfo(Path.Combine(EventDirectory.FullName, race.ID.ToString()));
            if (raceDirectory.Exists)
            {
                foreach (FileInfo file in raceDirectory.GetFiles("*.recordinfo.xml"))
                {
                    RecodingInfo videoInfo = null;
                    try
                    {
                        videoInfo = IOTools.ReadSingle<RecodingInfo>(raceDirectory.FullName, file.Name);
                    }
                    catch (Exception ex)
                    {
                        Logger.VideoLog.LogException(this, ex);
                    }

                    if (videoInfo != null)
                    {
                        // Extract just the filename, handling both Windows and Mac path separators
                        string filename = videoInfo.FilePath;
                        int lastSlash = Math.Max(filename.LastIndexOf('/'), filename.LastIndexOf('\\'));
                        if (lastSlash >= 0)
                        {
                            filename = filename.Substring(lastSlash + 1);
                        }

                        // The video file should be in the race directory
                        string resolvedPath = Path.Combine(raceDirectory.FullName, filename);
                        if (File.Exists(resolvedPath))
                        {
                            videoInfo.FilePath = resolvedPath;
                            yield return videoInfo.GetVideoConfig();
                        }
                    }
                }
            }
        }

        private FileInfo GetRecordingInfoFileName(FileInfo videoFile)
        {
            string noExtension = videoFile.NoExtension();
            return new FileInfo(noExtension + ".recordinfo.xml");
        }

        public void CreateFrameSource(IEnumerable<VideoConfig> videoConfigs, FrameSourcesDelegate frameSourcesDelegate)
        {
            DoOnWorkerThread(() =>
            {
                List<FrameSource> list = new List<FrameSource>();
                try
                {
                    IEnumerable<VideoConfig> toCreate = videoConfigs;
                    bool hasDuplicates = videoConfigs
                        .Where(v => IsOrdinalMatchable(v))
                        .GroupBy(v => v.DeviceName?.Trim(), StringComparer.OrdinalIgnoreCase)
                        .Any(g => g.Count() > 1);
                    if (hasDuplicates)
                    {
                        toCreate = AssignDuplicateDevices(videoConfigs);
                    }

                    foreach (var videoConfig in toCreate)
                    {
                        // A source that can't be made mustn't stop the others being made.
                        try
                        {
                            RemoveFrameSource(videoConfig);
                            FrameSource fs = CreateFrameSource(videoConfig);
                            list.Add(fs);
                        }
                        catch (Exception e)
                        {
                            Logger.VideoLog.LogException(this, e);
                        }
                    }
                }
                finally
                {
                    // Always called: EventLayer.LoadVideo waits for it.
                    if (frameSourcesDelegate != null)
                    {
                        frameSourcesDelegate(list);
                    }
                }
            });
        }

        private IEnumerable<VideoConfig> AssignDuplicateDevices(IEnumerable<VideoConfig> videoConfigs)
        {
            VideoConfig[] configs = videoConfigs.ToArray();

            // Recompute from scratch every time: clear any previous runtime resolution.
            foreach (VideoConfig vc in configs)
            {
                vc.RuntimeDevicePath = null;
            }

            List<VideoConfig> live;
            try
            {
                live = GetAvailableVideoSources().ToList();
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                return configs;
            }

            HashSet<string> claimed = new HashSet<string>();

            // Pass 1: configs whose saved path matches a connected device claim that device.
            foreach (VideoConfig config in configs)
            {
                if (!IsOrdinalMatchable(config))
                    continue;

                string savedPath = StoredDevicePath(config);
                VideoConfig match = live.FirstOrDefault(l => l.FrameWork == config.FrameWork
                    && !string.IsNullOrEmpty(savedPath) && StoredDevicePath(l) == savedPath);
                if (match != null)
                {
                    claimed.Add(DeviceKey(match));
                }
            }

            // Pass 2: configs whose saved path no longer matches get the next unclaimed same-name device.
            foreach (VideoConfig config in configs)
            {
                if (!IsOrdinalMatchable(config))
                    continue;

                string savedPath = StoredDevicePath(config);
                bool alreadyConnected = !string.IsNullOrEmpty(savedPath)
                    && live.Any(l => l.FrameWork == config.FrameWork && StoredDevicePath(l) == savedPath);
                if (alreadyConnected)
                    continue;

                VideoConfig candidate = live.FirstOrDefault(l => l.FrameWork == config.FrameWork
                    && string.Equals(l.DeviceName == null ? null : l.DeviceName.Trim(), config.DeviceName == null ? null : config.DeviceName.Trim(), StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(StoredDevicePath(l))
                    && !claimed.Contains(DeviceKey(l)));

                if (candidate != null)
                {
                    claimed.Add(DeviceKey(candidate));
                    config.RuntimeDevicePath = StoredDevicePath(candidate);
                    Logger.VideoLog.Log(this, "Duplicate UVC: assigned '" + config.DeviceName + "' to " + config.RuntimeDevicePath);
                }
            }

            return configs;
        }

        private static bool IsOrdinalMatchable(VideoConfig config)
        {
            return config != null
                && string.IsNullOrEmpty(config.FilePath)
                && (config.FrameWork == FrameWork.DirectShow || config.FrameWork == FrameWork.MediaFoundation);
        }

        private static string StoredDevicePath(VideoConfig config)
        {
            switch (config.FrameWork)
            {
                case FrameWork.DirectShow: return config.DirectShowPath;
                case FrameWork.MediaFoundation: return config.MediaFoundationPath;
                default: return null;
            }
        }

        private static string DeviceKey(VideoConfig config)
        {
            return config.FrameWork + "|" + StoredDevicePath(config);
        }

        public void Initialize(FrameSource frameSource)
        {
            lock (needsInitialize)
            {
                if (!needsInitialize.Contains(frameSource))
                {
                    needsInitialize.Add(frameSource);
                }
            }

            mutex.Set();
        }

        // Deletes the oldest recordings, of any event, beyond the number set to keep.
        public void CheckFileCount()
        {
            try
            {
                if (IsReviewPC)
                    return;

                // 0 keeps every recording. It used to keep none: all of them were deleted, in every event.
                int maxCount = ApplicationProfileSettings.Instance.VideosToKeep;
                if (maxCount <= 0)
                    return;

                EventDirectory.Refresh();

                FileInfo[] files = AllEventAllVideoFiles().ToArray();

                int toDelete = files.Count() - maxCount;

                if (toDelete > 0)
                {
                    IEnumerable<FileInfo> delete = files.OrderBy(r => r.LastWriteTime).Take(toDelete);
                    foreach (FileInfo file in delete)
                    {
                        file.Delete();
                        Logger.VideoLog.Log(this, "Deleted an old recording, to keep " + maxCount, file.FullName);

                        FileInfo xmlconfig = GetRecordingInfoFileName(file);
                        if (xmlconfig.Exists)
                        {
                            xmlconfig.Delete();
                        }

                        FileInfo parameterSets = new FileInfo(Mp4Repair.GetParameterSetsFilename(file.FullName));
                        if (parameterSets.Exists)
                        {
                            parameterSets.Delete();
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
            }
        }

        private IEnumerable<FileInfo> AllEventAllVideoFiles()
        {
            if (EventDirectory == null)
                yield break;

            DirectoryInfo parentDirectory = EventDirectory.Parent;

            string[] fileExtensions = VideoFrameWorks.Available.SelectMany(f => f.GetFileExtensions()).Distinct().ToArray();
            foreach (DirectoryInfo eventDir in parentDirectory.EnumerateDirectories())
            {
                foreach (DirectoryInfo raceDir in eventDir.EnumerateDirectories())
                {
                    foreach (string extension in fileExtensions)
                    {
                        foreach (FileInfo fileInfo in raceDir.GetFiles("*" + extension))
                        {
                            yield return fileInfo;
                        }
                    }
                }
            }
        }

        public void UpdateAutoPause()
        {
            if (!AutoPause)
                return;

            lock (frameSources)
            {
                foreach (FrameSource frameSource in frameSources)
                {
                    //apply the previous frames visiblity
                    if (frameSource.IsVisible != frameSource.DrawnThisGraphicsFrame)
                    {
                        frameSource.IsVisible = frameSource.DrawnThisGraphicsFrame;
                        mutex.Set();
                    }

                    // Clears the draw flag
                    frameSource.DrawnThisGraphicsFrame = false;
                }
            }
        }

        // Call from the worker thread.
        private void RecordingFinished()
        {
            Race race = this.race;
            if (race == null || EventDirectory == null)
                return;

            DirectoryInfo raceDirectory = new DirectoryInfo(Path.Combine(EventDirectory.FullName, race.ID.ToString()));
            if (RecordingParts.NeedsJoining(raceDirectory))
            {
                lock (toJoin)
                {
                    toJoin.Add(raceDirectory.FullName);
                    joinInterval = minimumJoinInterval;
                    nextJoin = DateTime.MinValue;
                }
            }
        }

        // While nothing's being recorded, which has the disk to itself. Call from the worker thread.
        private void JoinRecordings()
        {
            if (Joining)
            {
                // Only for as long as it takes to stop, so what's to be recorded can begin.
                if (IsRecordingWanted())
                {
                    SpinWait.SpinUntil(() => !Joining, 500);

                    if (Joining)
                    {
                        mutex.Set();
                    }
                }
                return;
            }

            if (EventDirectory == null || IsRecordingWanted())
                return;

            lock (toJoin)
            {
                if (DateTime.Now < nextJoin || (lookedForParts && !toJoin.Any()))
                    return;
            }

            lock (frameSources)
            {
                if (frameSources.OfType<ICaptureFrameSource>().Any(r => r.Recording || r.Finalising))
                    return;
            }

            joining = true;
            Task.Run(() =>
            {
                try
                {
                    string[] raceDirectories = new string[0];
                    EventDirectory.Refresh();
                    if (!lookedForParts && EventDirectory.Exists)
                    {
                        raceDirectories = EventDirectory.GetDirectories().Where(RecordingParts.NeedsJoining).Select(d => d.FullName).ToArray();
                    }

                    lock (toJoin)
                    {
                        lookedForParts = true;
                        toJoin.UnionWith(raceDirectories);
                        raceDirectories = toJoin.ToArray();
                    }

                    foreach (string raceDirectory in raceDirectories)
                    {
                        RecordingParts.Result result = RecordingParts.Join(new DirectoryInfo(raceDirectory), minimumJoiningSpace, () => !runWorker || IsRecordingWanted());
                        if (result != RecordingParts.Result.NotNow)
                        {
                            lock (toJoin)
                            {
                                toJoin.Remove(raceDirectory);
                            }
                        }

                        if (result == RecordingParts.Result.CantBeJoined && race != null && Path.GetFileName(raceDirectory) == race.ID.ToString())
                        {
                            OnRecordingProblem?.Invoke("The race's recording is in parts that couldn't be put back together. The replay only shows the last of them. The rest is kept in the race's folder.");
                        }
                    }
                }
                catch (Exception e)
                {
                    Logger.VideoLog.LogException(this, e);
                }
                finally
                {
                    // Less and less often, e.g. for one that's open in a replay or with the disk almost full.
                    lock (toJoin)
                    {
                        nextJoin = DateTime.Now + joinInterval;
                        joinInterval = TimeSpan.FromTicks(Math.Min(joinInterval.Ticks * 2, maximumJoinInterval.Ticks));
                    }
                    joining = false;
                }

                OnFinishedFinalizing?.Invoke();
                mutex.Set();
            });
        }

        private bool IsRecordingWanted()
        {
            return recording.Count > 0;
        }

        private void WorkerThread()
        {
            bool someFinalising = false;

            List<FrameSource> needsVideoInfoWrite = new List<FrameSource>();
            DateTime nextVideoInfoWrite = DateTime.Now + videoInfoWriteInterval;
            while (runWorker)
            {
                try
                {
                    // Wait for a set on the mutex or just every X ms
                    if (!mutex.WaitOne(someFinalising ? 500 : 4000))
                    {
                        
                    }

                    if (!runWorker)
                        break;

                    recordingSecondsLeft = GetRecordingTimeLeft()?.TotalSeconds ?? double.NaN;

                    if (someFinalising)
                    {
                        if (!Finalising)
                        {
                            someFinalising = false;
                            RecordingFinished();
                            OnFinishedFinalizing?.Invoke();
                        }
                    }

                    if (JoinsRecordings && !IsReviewPC)
                    {
                        JoinRecordings();
                    }

                    bool doCountClean = false;
                    lock (recording)
                    {
                        try
                        {
                            CheckRecording();

                            foreach (ICaptureFrameSource source in recording)
                            {
                                if (!source.Recording)
                                {
                                    // The last one is still being finished off.
                                    if ((hasRecorded.Contains(source) || carryOnRecording) && source.Finalising)
                                    {
                                        continue;
                                    }

                                    // What there is of this race is being joined. It's been told to stop.
                                    if (Joining)
                                    {
                                        continue;
                                    }

                                    FrameSource frameSource = source as FrameSource;
                                    if (frameSource != null)
                                    {
                                        if (frameSource.State == FrameSource.States.Paused)
                                        {
                                            frameSource.Unpause();
                                        }
                                    }
                                    
                                    // Not if what's recorded so far can't be put aside. It's tried again next time round.
                                    if (hasRecorded.Contains(source) && !KeepRecordedPart(source))
                                    {
                                        continue;
                                    }

                                    if (carryOnRecording && !hasRecorded.Contains(source) && !KeepEarlierRecording(source))
                                    {
                                        continue;
                                    }

                                    string filename = GetRecordingFilename(race, (FrameSource)source);
                                    if (!carryOnRecording && !hasRecorded.Contains(source))
                                    {
                                        RecordingParts.SetAside(filename);
                                    }

                                    source.StartRecording(filename);
                                    doCountClean = true;

                                    if (source.Recording)
                                    {
                                        // Noted here, as it can end again before CheckRecording next looks.
                                        recordingSince[source] = DateTime.Now;

                                        if (!hasRecorded.Contains(source))
                                        {
                                            hasRecorded.Add(source);
                                        }
                                    }

                                    needsVideoInfoWrite.Add((FrameSource)source);
                                }

                                source.RecordNextFrameTime = true;
                            }

                            // While recording too, so a recording that's never finished, e.g. because the app was
                            // closed, still has its frame times when it's repaired (see Mp4Repair).
                            if (DateTime.Now >= nextVideoInfoWrite)
                            {
                                nextVideoInfoWrite = DateTime.Now + videoInfoWriteInterval;
                                foreach (ICaptureFrameSource source in recording)
                                {
                                    if (source.Recording && !needsVideoInfoWrite.Contains((FrameSource)source))
                                    {
                                        needsVideoInfoWrite.Add((FrameSource)source);
                                    }
                                }
                            }

                            if (!recording.Any())
                            {
                                ICaptureFrameSource[] stopRecording;

                                lock (frameSources)
                                {
                                    stopRecording = frameSources.OfType<ICaptureFrameSource>().Where(r => !r.ManualRecording).ToArray();
                                }

                                foreach (ICaptureFrameSource source in stopRecording)
                                {
                                    if (source.Recording)
                                    {
                                        source.StopRecording();
                                        someFinalising = true;
                                        needsVideoInfoWrite.Add((FrameSource)source);
                                    }
                                }
                            }
                        }
                        catch (Exception e)
                        {
                            Logger.VideoLog.LogException(this, e);
                        }
                    }

                    if (needsVideoInfoWrite.Any())
                    {
                        ICaptureFrameSource[] sources = needsVideoInfoWrite.OfType<ICaptureFrameSource>().Where(r => r.VideoConfig.RecordVideoForReplays).ToArray();
                        foreach (ICaptureFrameSource source in sources)
                        {
                            try
                            {
                                if (source.FrameTimes != null && source.FrameTimes.Any())
                                {
                                    RecodingInfo vi = new RecodingInfo(source);
                                    // FilePath is stored relative to the working directory, so it
                                    // has to be resolved before the .recordinfo.xml is placed
                                    // next to the video file.
                                    FileInfo videoFile = new FileInfo(IOTools.ResolveFromWorkingDirectory(vi.FilePath));
                                    FileInfo recordingInfo = GetRecordingInfoFileName(videoFile);

                                    // Written alongside then swapped in, so it's never left half written, which
                                    // would lose the recording from the replays.
                                    string written = Path.ChangeExtension(recordingInfo.FullName, ".tmp.xml");
                                    IOTools.Write(recordingInfo.Directory.FullName, Path.GetFileName(written), vi);
                                    File.Move(written, recordingInfo.FullName, true);
                                    needsVideoInfoWrite.Remove((FrameSource)source);
                                }
                            }
                            catch (Exception e)
                            {
                                Logger.VideoLog.LogException(this, e);
                            }
                        }
                    }

                    FrameSource[] initalizeNow = new FrameSource[0];
                    
                    lock (needsInitialize)
                    {
                        lock (frameSources)
                        {
                            if (MaintainConnections)
                            {
                                needsInitialize.AddRange(frameSources.Where(r => !r.Connected));
                            }
                        }

                        initalizeNow = needsInitialize.Distinct().ToArray();
                        needsInitialize.Clear();
                    }

                    foreach (FrameSource frameSource in initalizeNow)
                    {
                        try
                        {
                            if (frameSource.State != FrameSource.States.Stopped)
                            {
                                frameSource.Stop();
                            }

                            frameSource.CleanUp();

                            bool result = false;
                            bool shouldStart = false;
                            lock (frameSources)
                            {
                                shouldStart = frameSources.Contains(frameSource);
                            }

                            if (shouldStart)
                            {
                                result = frameSource.Start();
                            }

                            if (result)
                            {
                                OnStart?.Invoke(frameSource);

                                // A recording that carried on across the reconnect has the frame times either side of
                                // the gap to save.
                                ICaptureFrameSource captureFrameSource = frameSource as ICaptureFrameSource;
                                if (captureFrameSource != null && captureFrameSource.Recording && !needsVideoInfoWrite.Contains(frameSource))
                                {
                                    needsVideoInfoWrite.Add(frameSource);
                                }
                            }
                        }
                        catch (Exception e)
                        {
                            Logger.VideoLog.LogException(this, e);
                        }
                    }

                    if (AutoPause && !initalizeNow.Any())
                    {
                        FrameSource[] toPause;
                        FrameSource[] toResume;
                        lock (frameSources)
                        {
                            toPause = frameSources.Where(r => !r.IsVisible && r.State == FrameSource.States.Running && r.VideoConfig.Pauseable && !r.Recording).ToArray();
                            toResume = frameSources.Where(r => r.IsVisible && r.State == FrameSource.States.Paused).ToArray();
                        }

                        foreach (FrameSource fs in toPause)
                        {
                            fs.Pause();
                        }

                        foreach (FrameSource fs in toResume)
                        {
                            fs.Unpause();
                        }
                    }

                    if (doCountClean)
                    {
                        CheckFileCount();
                    }

                    // Run any clean up tasks..
                    WorkerThreadCleanupTasks();

                }
                catch (Exception e)
                {
                    Logger.VideoLog.LogException(this, e);
                }
            }

            try
            {
                // Remove any zombies sitting around..
                Clear();

                // Run the clean up tasks one last time...
                WorkerThreadCleanupTasks();
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
            }
        }

        private void WorkerThreadCleanupTasks()
        {
            lock (needsDispose)
            {
                // We want to do the join in parallel, so stop all teh worker threads in these first.
                foreach (TextureFrameSource textureFrameSource in needsDispose.OfType<TextureFrameSource>())
                {
                    textureFrameSource.StopProcessing();
                }

                foreach (IDisposable fs in needsDispose)
                {
                    fs.Dispose();
                }
                needsDispose.Clear();
            }

            // Each action on its own: one that fails mustn't stop the rest, or run again next time round. The list
            // isn't held while they run, so another thread can queue the next one meanwhile.
            Action[] actions;
            lock (todo)
            {
                actions = todo.ToArray();
                todo.Clear();
            }

            foreach (var action in actions)
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    Logger.VideoLog.LogException(this, e);
                }
            }
        }

        public void GetModes(VideoConfig vs, bool forceAll, Action<ModesResult> callback)
        {
            DoOnWorkerThread(() =>
            {
                ModesResult result = new ModesResult();
                result.Modes = new Mode[0];
                result.RebootRequired = false;

                try
                {
                    List<Mode> modes = new List<Mode>();

                    // RTMP sources have a static mode list — skip the forceAll loop which would
                    // try DirectShow/MediaFoundation against a URL they can't handle.
                    if (vs.IsRTMP)
                    {
                        VideoFrameWork ffmpeg = VideoFrameWorks.GetFramework(FrameWork.FFmpeg);
                        if (ffmpeg != null)
                        {
                            FrameSource source = ffmpeg.CreateFrameSource(vs);
                            if (source != null)
                            {
                                modes.AddRange(source.GetModes());
                                source.Dispose();
                            }
                        }
                    }
                    else
                    {
                        IHasModes frameSource = GetFrameSource(vs) as IHasModes;
                        if (frameSource != null && !forceAll)
                        {
                            modes.AddRange(frameSource.GetModes());
                        }
                        else
                        {
                            // Clear the video mode so it's not a problem getting new modes if the current one doesnt work?
                            VideoConfig clone = vs.Clone();
                            clone.VideoMode = new Mode();

                            foreach (VideoFrameWork frameWork in VideoFrameWorks.Available)
                            {
                                FrameSource source = null;
                                try
                                {
                                    // Create a temporary instance just to get the modes...
                                    source = frameWork.CreateFrameSource(clone);
                                    if (source == null)
                                        break;

                                    modes.AddRange(source.GetModes());
                                    if (source.RebootRequired)
                                    {
                                        result.RebootRequired = true;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.VideoLog.LogException(this, ex);
                                }
                                finally
                                {
                                    source?.Dispose();
                                }
                            }
                        }
                    }

                    result.Modes = modes.Distinct().ToArray();
                    callback(result);
                }
                catch (Exception ex) 
                {
                    Logger.VideoLog.LogException(this, ex);

                    callback(result);
                }
            });
        }

        public struct ModesResult
        {
            public Mode[] Modes { get; set; }
            public bool RebootRequired { get; set; }
        }
    }

    public static class VideoManagerFactory
    {
        private static string directory;
        private static Profile profile;

        public static void Init(string di, Profile p)
        {
            directory = di;
            profile = p;
        }

        public static VideoManager CreateVideoManager()
        {
            return new VideoManager(directory, profile);
        }
    }
}
