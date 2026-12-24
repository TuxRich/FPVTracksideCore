using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Timing.Aruco;
using Timing.Chorus;
using Timing.ELRS;
using Timing.ImmersionRC;
using Timing.RaceTimer;
using Timing.RotorHazard;
using Timing.Velocidrone;
using Tools;

namespace Timing
{
    public delegate void TimingSystemDetectionEventDelegate(TimingSystemType type, int timingSystem, int frequency, DateTime time, bool isLapEnd, int peak);

    public class TimingSystemManager : IDisposable
    {
        protected bool detectionRunning;

        private Thread connector;
        private bool disposing;

        // Timers that dropped out while detecting and have come back, until they're detecting again.
        private readonly List<ITimingSystem> toRestart = new List<ITimingSystem>();
        private readonly HashSet<ITimingSystem> restartFailed = new HashSet<ITimingSystem>();

        // Held while timers are being started, so a race isn't started on one that's being started again.
        private readonly object startLocker = new object();
        private volatile int detectionNumber;
        private StartMetaData lastStartMetaData;

        public event Action<int> OnConnected;
        public event System.Action OnDisconnected;

        // A timer that dropped out while detecting is connected again, but couldn't be started. It's tried again until it
        // can be, and only then counts for OnConnected.
        public event Action<ITimingSystem> OnRestartFailed;

        public event System.Action<ITimingSystem> OnDataReceived;
        public event System.Action OnDataSent;

        public event System.Action OnInitialise;

        public event TimingSystemDetectionEventDelegate DetectionEvent;
        public event MarshallEventDelegate MarshallEvent;

        public event Action RaceStartRequest;
        public event Action RaceStopRequest;

        public ITimingSystem[] PrimeSystems { get; private set; }
        public ITimingSystem[] SplitSystems { get; private set; }
        public IRaceControlTimingSystem[] RaceControlSystems { get; private set; }

        // Switched off in their settings: made, so they can be shown and switched on, but never connected or used.
        public ITimingSystem[] DisabledSystems { get; private set; }

        private Profile profile;

        public IEnumerable<ITimingSystem> TimingSystems
        {
            get
            {
                return PrimeSystems.Union(SplitSystems);
            }
        }

        public IEnumerable<ITimingSystem> AllSystems
        {
            get
            {
                return TimingSystems.Union(RaceControlSystems.Cast<ITimingSystem>());
            }
        }

        public IEnumerable<ITimingSystem> TimingSystemsSectorOrder
        {
            get
            {
                foreach (ITimingSystem timingSystem in SplitSystems)
                    yield return timingSystem;

                foreach (ITimingSystem timingSystem in PrimeSystems)
                    yield return timingSystem;
            }
        }

        public bool Connected
        {
            get
            {
                if (!TimingSystems.Any()) return false;
                return TimingSystems.All(t => t.Connected);
            }
        }

        public int ConnectedCount
        {
            get
            {
                if (!TimingSystems.Any()) return 0;

                return TimingSystems.Where(t => t.Connected).Count();
            }
        }

        public TimingSystemSettings[] TimingSystemsSettings { get; set; }

        public int SplitsPerLap { get { return SplitSystems.Length + 1; } }

        public bool HasDummyTiming { get { return TimingSystems.All(r => r is DummyTimingSystem) && ConnectedCount > 0; } }

        public int TimingSystemCount { get { return TimingSystems.Count(); } }

        public bool HasSpectrumAnalyser { get; private set; }
        public bool IsDetecting { get { return detectionRunning; } }

        public int MaxPilots
        {
            get
            {
                if (PrimeSystems != null && PrimeSystems.Any())
                {
                    return PrimeSystems.Sum(r => r.MaxPilots);
                }
                return 0;
            }
        }

        public ListeningFrequency[] LastListeningFrequencies { get; private set; }

        public TimingSystemManager(Profile profile)
        {
            PrimeSystems = new ITimingSystem[0];
            SplitSystems = new ITimingSystem[0];
            RaceControlSystems = new IRaceControlTimingSystem[0];
            DisabledSystems = new ITimingSystem[0];
            LastListeningFrequencies = new ListeningFrequency[0];

            InitialiseTimingSystems(profile);
        }


        public void ClearTimingSystems()
        {
            Logger.TimingLog.LogCall(this);

            foreach (ITimingSystem timingSystem in AllSystems.Concat(DisabledSystems))
            {
                timingSystem.Dispose();
            }
            PrimeSystems = new ITimingSystem[0];
            SplitSystems = new ITimingSystem[0];
            RaceControlSystems = new IRaceControlTimingSystem[0];
            DisabledSystems = new ITimingSystem[0];

            HasSpectrumAnalyser = false;
        }

        public void InitialiseTimingSystems(Profile profile)
        {
            Logger.TimingLog.LogCall(this);

            if (AllSystems.Any() || DisabledSystems.Any())
            {
                ClearTimingSystems();
            }

            this.profile = profile;
            HasSpectrumAnalyser = false;

            TimingSystemsSettings = TimingSystemSettings.Read(profile);

            ITimingSystem[] created = CreateTimingSystems().ToArray();
            DisabledSystems = created.Where(r => !r.Settings.Enabled).ToArray();

            ITimingSystem[] allSystems = created.Except(DisabledSystems).ToArray();
            RaceControlSystems = allSystems.OfType<IRaceControlTimingSystem>().ToArray();
            ITimingSystem[] timingSystems = allSystems.Except(RaceControlSystems.Cast<ITimingSystem>()).ToArray();

            foreach (ITimingSystem timingSystem in timingSystems)
            {
                timingSystem.OnDetectionEvent += OnDetectionEvent;
                timingSystem.OnMarshallEvent += OnMarshallEvent;

                if (timingSystem is ITimingSystemWithRSSI)
                {
                    HasSpectrumAnalyser = true;
                }
            }

            foreach (IRaceControlTimingSystem raceControlSystem in RaceControlSystems)
            {
                raceControlSystem.OnRaceStartRequest += () => RaceStartRequest?.Invoke();
                raceControlSystem.OnRaceStopRequest += () => RaceStopRequest?.Invoke();
            }

            if (timingSystems.Length > 1)
            {
                PrimeSystems = timingSystems.Where(r => r.Settings.Role == TimingSystemRole.Primary).ToArray();
                SplitSystems = timingSystems.Where(r => r.Settings.Role == TimingSystemRole.Split).ToArray();
            }
            else
            {
                PrimeSystems = timingSystems.ToArray();
                SplitSystems = new ITimingSystem[0];
            }

            detectionRunning = false;

            OnInitialise?.Invoke();
        }

        // Switches a timer on or off, keeping its settings, then saves them and starts the timers again, as the timing
        // settings do on OK. Not while detecting: that would leave a race without its timers.
        public bool SetEnabled(ITimingSystem timingSystem, bool enabled)
        {
            if (detectionRunning || profile == null || timingSystem?.Settings == null || !TimingSystemsSettings.Contains(timingSystem.Settings))
                return false;

            Logger.TimingLog.LogCall(this, timingSystem, enabled);

            timingSystem.Settings.Enabled = enabled;
            TimingSystemSettings.Write(profile, TimingSystemsSettings);
            InitialiseTimingSystems(profile);
            return true;
        }

        private IEnumerable<ITimingSystem> CreateTimingSystems()
        {
            Logger.TimingLog.LogCall(this);
            foreach (TimingSystemSettings settings in TimingSystemsSettings)
            {
                ITimingSystem timingSystem = CreateTimingSystem(settings);
                if (timingSystem != null)
                {
                    yield return timingSystem;
                }
            }
        }

        public static ITimingSystem CreateTimingSystem(TimingSystemSettings settings)
        {
            ITimingSystem timingSystem = null;

            if (settings is LapRFSettingsEthernet)
                timingSystem = new LapRFTimingEthernet();

            else if (settings is LapRFSettingsUSB)
                timingSystem = new LapRFTimingUSB();

            else if (settings is DummySettings)
                timingSystem = new DummyTimingSystem();

            else if (settings is ELRSSettings)
                timingSystem = new ELRSTimingSystem();

            else if (settings is RotorHazardSettings)
                timingSystem = new RotorHazardTimingSystem();

            else if (settings is ChorusSettings)
                timingSystem = new ChorusTiming();

            else if (settings is VelocidroneSettings)
                timingSystem = new VelocidroneTimingSystem();

            else if (settings is ArucoTimingSettings)
                timingSystem = new ArucoTimingSystem();

            else if (settings is RaceTimerSettings)
                timingSystem = new RaceTimerTimingSystem();

            if (timingSystem != null)
            {
                timingSystem.Settings = settings;
            }

            return timingSystem;
        }

        public virtual void Dispose()
        {
            disposing = true;
            if (connector != null)
            {
                connector.Join();
                connector = null;
            }

            if (detectionRunning)
            {
                EndDetection(EndDetectionType.Normal);
            }

            Disconnect();
        }

        private void MaintainConnection()
        {
            bool lastLoopState = false;
            while (!disposing)
            {
                try
                {
                    // used to be sleep 1000, but this closes with dispose faster.
                    for (int i = 0; i < 10 && !disposing; i++)
                    {
                        Thread.Sleep(100);
                    }

                    if (!AllSystems.Any() || disposing)
                        continue;

                    int newlyConnected = 0;

                    foreach (ITimingSystem timingSystem in AllSystems)
                    {
                        if (!timingSystem.Connected && !disposing)
                        {
                            if (timingSystem.Connect())
                            {
                                bool detecting = detectionRunning;
                                Logger.TimingLog.Log(this, "Connected", timingSystem, Logger.LogType.Notice);

                                if (!(timingSystem is IRaceControlTimingSystem))
                                {
                                    lastLoopState = true;
                                    if (detecting)
                                    {
                                        lock (toRestart)
                                        {
                                            if (!toRestart.Contains(timingSystem))
                                            {
                                                toRestart.Add(timingSystem);
                                            }
                                        }
                                    }
                                    else
                                    {
                                        newlyConnected++;
                                    }
                                }

                                timingSystem.OnConnected(detecting);
                            }
                        }
                    }

                    newlyConnected += RestartDetection();

                    if (newlyConnected > 0)
                    {
                        OnConnected?.Invoke(newlyConnected);
                    }

                    bool primesConnected = PrimeSystems.All(t => t.Connected);

                    if (lastLoopState != primesConnected && !primesConnected)
                    {
                        foreach (ITimingSystem prime in PrimeSystems.Where(r => !r.Connected))
                        {
                            Logger.TimingLog.Log(this, "Disconnected", prime, Logger.LogType.Notice);
                        }
                        OnDisconnected?.Invoke();
                    }

                    lastLoopState = primesConnected;
                }
                catch (Exception e) 
                {
                    Logger.TimingLog.LogException(this, e);
                }
            }
        }

        // Starts the timers that have dropped out and come back while detecting, and only those. The others never stopped,
        // and starting one again loses the laps crossed while it does: a LapRF sets its clock again, which can take seconds.
        // Returns how many are detecting again.
        private int RestartDetection()
        {
            int restarted = 0;

            ITimingSystem[] timingSystems;
            lock (toRestart)
            {
                timingSystems = toRestart.ToArray();
            }

            foreach (ITimingSystem timingSystem in timingSystems)
            {
                if (disposing)
                    break;

                bool failed = false;
                lock (startLocker)
                {
                    lock (toRestart)
                    {
                        // Started with a new race in the meantime.
                        if (!toRestart.Contains(timingSystem))
                        {
                            restarted++;
                            continue;
                        }

                        // Dropped out again: it's added again when it's back.
                        if (!timingSystem.Connected)
                        {
                            toRestart.Remove(timingSystem);
                            continue;
                        }
                    }

                    int number = detectionNumber;
                    bool started = !detectionRunning || StartAgain(timingSystem);

                    // The race was over before it was started, or while it was being.
                    if (!detectionRunning || number != detectionNumber)
                    {
                        End(timingSystem, EndDetectionType.Normal);
                        started = true;
                    }

                    if (started)
                    {
                        lock (toRestart)
                        {
                            toRestart.Remove(timingSystem);
                        }
                        restartFailed.Remove(timingSystem);
                        restarted++;
                    }
                    else
                    {
                        failed = restartFailed.Add(timingSystem);
                    }
                }

                if (failed)
                {
                    Logger.TimingLog.Log(this, "Connected again, but couldn't be started. Trying again until it can be", timingSystem, Logger.LogType.Error);
                    OnRestartFailed?.Invoke(timingSystem);
                }
            }
            return restarted;
        }

        private bool StartAgain(ITimingSystem timingSystem)
        {
            Logger.TimingLog.LogCall(this, timingSystem);
            try
            {
                // Its share of the channels, as SetListeningFrequencies gave it.
                IEnumerable<ListeningFrequency> frequencies = LastListeningFrequencies;
                int index = Array.IndexOf(PrimeSystems, timingSystem);
                if (index >= 0)
                {
                    frequencies = LastListeningFrequencies.Split(PrimeSystems.Length).ElementAtOrDefault(index);
                }

                OnDataSent?.Invoke();
                if (frequencies != null && !timingSystem.SetListeningFrequencies(frequencies))
                    return false;

                DateTime now = DateTime.Now;
                if (!timingSystem.StartDetection(ref now, lastStartMetaData))
                    return false;

                OnDataReceived?.Invoke(timingSystem);
                return true;
            }
            catch (Exception e)
            {
                Logger.TimingLog.LogException(this, e);
                return false;
            }
        }

        // Connected, but not detecting with the others yet.
        public bool IsRestarting(ITimingSystem timingSystem)
        {
            lock (toRestart)
            {
                return toRestart.Contains(timingSystem);
            }
        }

        public bool StartDetection(ref DateTime start)
        {
            return StartDetection(ref start, new StartMetaData(Guid.Empty, 0, 0, "", ""));
        }

        public bool StartDetection(ref DateTime start, StartMetaData startMetaData)
        {
            Logger.TimingLog.LogCall(this);

            if (PrimeSystems == null || !PrimeSystems.Any())
                return false;

            lock (startLocker)
            {
                return StartAll(ref start, startMetaData);
            }
        }

        private bool StartAll(ref DateTime start, StartMetaData startMetaData)
        {
            // All of them are started here.
            lock (toRestart)
            {
                toRestart.Clear();
            }
            restartFailed.Clear();

            lastStartMetaData = startMetaData;
            detectionNumber++;
            detectionRunning = true;
            OnDataSent?.Invoke();

            bool startedDetection = true;
            foreach (ITimingSystem prime in PrimeSystems)
            {
                try
                {
                    startedDetection &= prime.StartDetection(ref start, startMetaData);
                    if (startedDetection)
                    {
                        OnDataReceived?.Invoke(prime);
                    }
                }
                catch (Exception e) 
                {
                    Logger.TimingLog.LogException(this, e);
                    startedDetection = false;
                }
            }

            DateTime auxStart = start;

            if (startedDetection)
            {
                foreach (ITimingSystem aux in SplitSystems)
                {
                    try
                    {
                        if (aux.StartDetection(ref auxStart, startMetaData))
                        {
                            OnDataReceived?.Invoke(aux);
                        }
                    }
                    catch (Exception e) 
                    {
                        Logger.TimingLog.LogException(this, e);
                    }
                }
                return true;
            }
            else
            {
                foreach (ITimingSystem ts in TimingSystems)
                {
                    try
                    {
                        ts.EndDetection(EndDetectionType.Abort);
                    }
                    catch (Exception e)
                    {
                        Logger.TimingLog.LogException(this, e);
                        startedDetection = false;
                    }
                }

                detectionRunning = false;
                return false;
            }
        }

        public void EndDetection(EndDetectionType type)
        {
            Logger.TimingLog.LogCall(this);

            detectionRunning = false;
            OnDataSent?.Invoke();

            foreach (ITimingSystem timingSystem in TimingSystems)
            {
                End(timingSystem, type);
            }
        }

        private void End(ITimingSystem timingSystem, EndDetectionType type)
        {
            try
            {
                if (timingSystem.EndDetection(type))
                {
                    OnDataReceived?.Invoke(timingSystem);
                }
            }
            catch (Exception e)
            {
                Logger.TimingLog.LogException(this, e);
            }
        }

        public void Connect()
        {
            if (connector == null)
            {
                connector = new Thread(MaintainConnection);
                connector.Name = "Maintain Connection";
                connector.Start();
            }
        }

        public void SetEventMetaData(EventMetaData eventMetaData)
        {
            foreach (IEventAware timingSystem in AllSystems.OfType<IEventAware>())
            {
                timingSystem.SetEventMetaData(eventMetaData);
            }
        }

        public void RaceReset(Guid raceId)
        {
            foreach (IRaceResetAware timingSystem in AllSystems.OfType<IRaceResetAware>())
            {
                timingSystem.RaceReset(raceId);
            }
        }

        public void Disconnect()
        {
            OnDataSent?.Invoke();
            foreach (ITimingSystem timingSystem in AllSystems)
            {
                try
                {
                    if (timingSystem.Disconnect())
                    {
                        OnDataReceived?.Invoke(timingSystem);
                    }
                }
                catch (Exception e)
                {
                    Logger.TimingLog.LogException(this, e);
                }
            }
        }

        private void OnMarshallEvent(ITimingSystem timingSystem, MarshalData marshalData)
        {
            Logger.TimingLog.LogCall(this, marshalData.RaceID, marshalData.PilotID);

            // On the timing system's own thread, as with detections.
            try
            {
                OnDataReceived?.Invoke(timingSystem);

                MarshallEvent?.Invoke(timingSystem, marshalData);
            }
            catch (Exception e)
            {
                Logger.TimingLog.LogException(this, e);
            }
        }

        protected void OnDetectionEvent(ITimingSystem timingSystem, int frequency, DateTime time, int peak)
        {
            Logger.TimingLog.LogCall(this, frequency, time.ToLogFormat(), peak);

            // This is on the timing system's own thread, which not all of them protect, and a failure handling the
            // detection would otherwise end it and crash the app. Logged with the time so the lap can be added by hand.
            try
            {
                OnDataReceived?.Invoke(timingSystem);

                int index = GetIndex(timingSystem);

                bool isLapEnd = timingSystem.Settings.Role == TimingSystemRole.Primary;
                DetectionEvent?.Invoke(timingSystem.Type, index, frequency, time, isLapEnd, peak);
            }
            catch (Exception e)
            {
                Logger.TimingLog.LogException(this, "Detection failed (" + frequency + ", " + time.ToLogFormat() + ")", e);
            }
        }


        // 0 Primary, 1,2,3 etc secondary. 
        public int GetIndex(ITimingSystem timingSystem)
        {
            int index = 0;

            foreach (ITimingSystem t in PrimeSystems)
            {
                if (t == timingSystem)
                {
                    return index;
                }
                index++;
            }

            foreach (ITimingSystem t in SplitSystems)
            {
                if (t == timingSystem)
                {
                    return index;
                }
                index++;
            }
            return index;
        }
        public bool SetListeningFrequencies(IEnumerable<ListeningFrequency> newFrequencies)
        {
            if (PrimeSystems.Length == 0)
                return false;

            try
            {
                ListeningFrequency[] ordered = newFrequencies.Distinct().OrderBy(i => i.Frequency).ToArray();

                LastListeningFrequencies = ordered;

                Logger.TimingLog.LogCall(this, string.Join(", ", ordered.Select(r => r.ToString())));

                // Split the listening frequencies into as many groups as there are primary systems...
                IEnumerable<IEnumerable<ListeningFrequency>> splits = ordered.Split(PrimeSystems.Length);

                bool setOk = true;

                int index = 0;
                foreach (IEnumerable<ListeningFrequency> split in splits)
                {
                    IEnumerable<ListeningFrequency> orderedSplit = split.OrderBy(i => i.Frequency);

                    ITimingSystem prime = PrimeSystems[index];
                    if (prime == null)
                        return false;

                    OnDataSent?.Invoke();

                    Logger.TimingLog.Log(this, prime.ToString() + ".SetFrequencies ", string.Join(", ", orderedSplit.Select(r => r.ToString())));
                    setOk &= prime.SetListeningFrequencies(orderedSplit);
                    
                    if (setOk)
                    {
                        OnDataReceived?.Invoke(prime);
                    }

                    index++;
                }

                if (setOk)
                {
                    foreach (ITimingSystem aux in SplitSystems)
                    {
                        Logger.TimingLog.Log(this, aux.ToString() + ".SetFrequencies ", string.Join(", ", ordered.Select(r => r.ToString())));
                        if (aux.SetListeningFrequencies(ordered))
                        {
                            OnDataReceived?.Invoke(aux);
                        }
                    }

                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception e)
            {
                Logger.TimingLog.LogException(this, e);
                return false;
            }
        }

        // Read on every frame the RSSI Analyser is drawn, so a timer that fails mustn't stop the others' levels. One that
        // isn't connected has none: its zeros would cover a connected timer's on the same channel.
        public IEnumerable<RSSI> GetRSSI()
        {
            List<RSSI> rssis = new List<RSSI>();
            foreach (ITimingSystemWithRSSI timingSystem in TimingSystems.OfType<ITimingSystemWithRSSI>())
            {
                try
                {
                    if (timingSystem.Connected)
                    {
                        rssis.AddRange(timingSystem.GetRSSI());
                    }
                }
                catch (Exception e)
                {
                    Logger.TimingLog.LogException(this, e);
                }
            }
            return rssis;
        }
    }
}
