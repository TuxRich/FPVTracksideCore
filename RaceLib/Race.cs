using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using RaceLib.Game;
using Timing;

namespace RaceLib
{
    public enum Brackets
    {
        None,
        Winners,
        Losers,

        A, B, C, D, E, F, G,
        H, I, J, K, L, M, N,
        O, P, Q, R, S, T, U,
        V, W, X, Y, Z
    }

    public class Race : BaseObject
    {
        public delegate void OnRaceEvent(Race race);

        public List<Lap> Laps { get; set; }

        public List<Detection> Detections { get; set; }
        public List<GamePoint> GamePoints { get; set; }

        [Category("Times")]
        public DateTime Start { get; set; }
        [Category("Times")]
        public DateTime End { get; set; }

        [Category("Times")]
        public TimeSpan TotalPausedTime { get; set; }

        // When each pause began and how long it was, since the app was started. Only the total's saved.
        private readonly List<Tuple<DateTime, TimeSpan>> pauses = new List<Tuple<DateTime, TimeSpan>>();

        [System.ComponentModel.Browsable(false)]
        public List<RacePilotChannel> PilotChannels { get; set; }
       
        [System.ComponentModel.Browsable(false)]
        
        public RacePilotChannel[] PilotChannelsSafe 
        { 
            get 
            {
                lock (PilotChannels)
                {
                    return PilotChannels.ToArray();
                }
            }
        }
        public int PilotCount
        {
            get
            {
                lock (PilotChannels)
                {
                    return PilotChannels.Count;
                }
            }
        }

        [Category("Editable Details")]
        public int RaceNumber { get; set; }

        // ExternalRaceID surfaces the base ExternalID (Browsable(false)) in the
        // race editor so it can be set or corrected by hand, mirroring how Pilot
        // exposes ExternalID as MultiGP_ID. Carries the external system's race id
        // (for us a bracket_races.id) used to route a finished heat's result back.
        [Category("Editable Details")]
        [DisplayName("External Race ID")]
        public int ExternalRaceID
        {
            get
            {
                return ExternalID;
            }
            set
            {
                ExternalID = value;
            }
        }

        [System.ComponentModel.Browsable(false)]
        public Round Round { get; set; }

        [Category("Editable Details")]
        
        public int RoundNumber
        {
            get
            {
                if (Round == null)
                    return 1;

                return Round.RoundNumber;
            }
        }

        [Category("Editable Details")]
        public int TargetLaps { get; set; }

        [Category("Editable Details")]
        
        public EventTypes Type
        {
            get
            {
                if (Round == null)
                    return Event.EventType;

                return Round.EventType;
            }
        }

        [Category("Editable Details")]
        public PrimaryTimingSystemLocation PrimaryTimingSystemLocation { get; set; }

        [Category("Editable Details")]
        public bool Valid { get; set; }

        [System.ComponentModel.Browsable(false)]
        public bool AutoAssignNumbers { get; set; }

        [System.ComponentModel.Browsable(false)]
        public Event Event { get; set; }

        [System.ComponentModel.Browsable(false)]
        
        public bool Running
        {
            get
            {
                return Started && End == default(DateTime);
            }
        }

        [System.ComponentModel.Browsable(false)]
        
        public Pilot[] Pilots
        {
            get
            {
                lock (PilotChannels)
                {
                    return PilotChannels.Select(p => p.Pilot).ToArray();
                }
            }
        }
        
        [System.ComponentModel.Browsable(false)]
        
        public Channel[] Channels
        {
            get
            {
                lock (PilotChannels)
                {
                    return PilotChannels.Select(p => p.Channel).ToArray();
                }
            }
        }

        
        [Category("Pilots")]
        public string PilotNames { get { return Pilots.Names(); } }

        
        [Category("Pilots")]
        public string ChannelNames { get { return string.Join(", ", Channels.Select(c => c.UIDisplayName)); } }

        [System.ComponentModel.Browsable(false)]
        
        public bool Started
        {
            get
            {
                return Start != default(DateTime);
            }
        }

        [System.ComponentModel.Browsable(false)]
        
        public bool Ended
        {
            get
            {
                return End != default(DateTime);
            }
        }

        [System.ComponentModel.Browsable(false)]
        public int LeadLap
        {
            get
            {
                lock (Laps)
                {
                    IEnumerable<Lap> laps = Laps.Where(l => l.Detection != null && l.Detection.Valid);
                    if (laps.Any())
                    {
                        return laps.Select(l => l.Number).Max();
                    }
                }
                return 0;
            }
        }

        
        [System.ComponentModel.Browsable(false)]
        public int RaceOrder
        {
            get
            {
                if (Round == null || Valid == false)
                {
                    return 100000;
                }

                return Round.Order + RaceNumber;
            }
        }

        
        [System.ComponentModel.Browsable(false)]
        public string RoundRaceNumber
        {
            get
            {
                return RoundNumber + "-" + RaceNumber;
            }
        }

        [System.ComponentModel.Browsable(false)]
        public int TotalLaps
        {
            get
            {
                return Laps.Count;
            }
        }

        [System.ComponentModel.Browsable(false)]
        public TimeSpan Length
        {
            get
            {
                if (Ended)
                {
                    return End - Start;
                }
                else
                {
                    return DateTime.Now - Start;
                }
            }
        }

        [System.ComponentModel.Browsable(false)]
        public bool Uploaded { get; set; }

        

        public Brackets Bracket { get; set; }

        public DateTime ScheduledStart { get; set; }

        // Multi-PC review: the revision this copy was loaded or last saved at, and the PC that saved it.
        [System.ComponentModel.Browsable(false)]
        public int Revision { get; set; }

        [System.ComponentModel.Browsable(false)]
        public string SavedBy { get; set; }

        public string RaceName
        {
            get
            {
                if (Bracket == Brackets.None)
                {
                    return RaceStringFormatter.Instance.GetEventTypeText(Type) + " " + RoundRaceNumber;
                }
                else
                {
                    return RaceStringFormatter.Instance.GetEventTypeText(Type) + " " + RoundRaceNumber + " (" + Bracket + ")";
                }
            }
        }

        public Race()
        {
            Bracket = Brackets.None;
            Valid = true;
            PrimaryTimingSystemLocation = PrimaryTimingSystemLocation.EndOfLap;
            Laps = new List<Lap>();
            PilotChannels = new List<RacePilotChannel>();
            Detections = new List<Detection>();
            GamePoints = new List<GamePoint>();
            AutoAssignNumbers = false;
            TargetLaps = 0;
        }

        public Race(Event even)
            :this()
        {
            Event = even;
            PrimaryTimingSystemLocation = even.PrimaryTimingSystemLocation;
        }

        public Race Clone()
        {
            Race clone = new Race(Event);
            clone.AutoAssignNumbers = AutoAssignNumbers;
            clone.PilotChannels = PilotChannels.Clone().ToList();
            clone.Round = Round;
            clone.Bracket = Bracket;
            clone.RaceNumber = RaceNumber;
            return clone;
        }

        // Takes on everything that's saved about the race from a copy of it reloaded from disk,
        // keeping this object as the one the rest of the app references.
        public void CopySavedState(Race saved)
        {
            LinkLaps(saved.Laps, saved.Detections);

            Laps = saved.Laps;
            Detections = saved.Detections;
            GamePoints = saved.GamePoints;
            PilotChannels = saved.PilotChannels;

            Start = saved.Start;
            End = saved.End;
            TotalPausedTime = saved.TotalPausedTime;
            RaceNumber = saved.RaceNumber;
            Round = saved.Round;
            TargetLaps = saved.TargetLaps;
            PrimaryTimingSystemLocation = saved.PrimaryTimingSystemLocation;
            Valid = saved.Valid;
            AutoAssignNumbers = saved.AutoAssignNumbers;
            Bracket = saved.Bracket;
            ExternalID = saved.ExternalID;
            Revision = saved.Revision;
            SavedBy = saved.SavedBy;
        }

        // Laps reference their race and, for quick access, the race's own detection objects.
        public void LinkLaps()
        {
            LinkLaps(Laps, Detections);
        }

        private void LinkLaps(List<Lap> laps, List<Detection> detections)
        {
            foreach (Lap lap in laps)
            {
                lap.Race = this;

                if (lap.Detection != null)
                {
                    Detection d = detections.FirstOrDefault(da => da.ID == lap.Detection.ID);
                    if (d != null)
                    {
                        lap.Detection = d;
                    }
                }
            }
        }

        public bool HasPilot(Pilot p)
        {
            lock (PilotChannels)
            {
                if (PilotChannels.Contains(p))
                {
                    return true;
                }
            }
            

            return false;
        }


        public RacePilotChannel GetPilotChannel(Channel c)
        {
            lock (PilotChannels)
            {
                return PilotChannels.Get(c);
            }
        }

        public RacePilotChannel GetPilotChannel(Pilot p)
        {
            lock (PilotChannels)
            {
                return PilotChannels.Get(p);
            }
        }

        public bool HasLap(Pilot p)
        {
            return Laps.Any(l => l.Pilot == p && l.Detection.Valid);
        }

        public RacePilotChannel SetPilot(IDatabase db, Channel channel, Pilot p, bool force = false)
        {
            if (channel == null || p == null)
                return null;

            if (Pilots.Contains(p))
                return null;

            if (!force && Ended)
                return null;

            if (!IsFrequencyFree(channel))
                return null;

            RacePilotChannel pc = new RacePilotChannel(p, channel);
            lock (PilotChannels)
            {
                PilotChannels.Add(pc);
            }

            db.Insert(pc);
            db.Update(this);
            db.Update(p);

            return pc;
        }

        // Puts another pilot on a pilot's channel, along with the laps and sector times flown on it. In one go, as a pass of the
        // gate while there's nobody on the channel is ignored.
        public RacePilotChannel ChangePilot(IDatabase db, Pilot oldPilot, Pilot newPilot)
        {
            RacePilotChannel removed;
            RacePilotChannel added;
            lock (PilotChannels)
            {
                removed = PilotChannels.Get(oldPilot);
                if (removed == null || newPilot == null || PilotChannels.Contains(newPilot))
                    return null;

                added = new RacePilotChannel(newPilot, removed.Channel);
                PilotChannels[PilotChannels.IndexOf(removed)] = added;
            }
            GiveLaps(added.Channel, newPilot);

            db.Delete(removed);
            db.Insert(added);
            db.Update(this);
            db.Update(newPilot);

            return removed;
        }

        // The laps and sector times flown on a channel go to the pilot who's on it now.
        public void GiveLaps(Channel channel, Pilot pilot)
        {
            Detection[] detections;
            lock (Detections)
            {
                detections = Detections.ToArray();
            }

            // A lap's own as well, in case it isn't one of the race's.
            foreach (Detection detection in detections.Concat(GetLaps(l => l.Detection != null).Select(l => l.Detection)))
            {
                if (detection.Channel == channel)
                {
                    detection.Pilot = pilot;
                }
            }
        }

        public RacePilotChannel ClearChannel(IDatabase db, Channel channel)
        {
            lock (PilotChannels)
            {
                RacePilotChannel pc = PilotChannels.Get(channel);
                if (pc != null)
                {
                    PilotChannels.Remove(pc);
                    db.Delete(pc);
                    return pc;
                }
            }
            return null;
        }

        public RacePilotChannel RemovePilot(IDatabase db, Pilot pilot, bool force = false)
        {
            if (!force && Ended)
            {
                return null;
            }

            lock (PilotChannels)
            {
                RacePilotChannel pc = GetPilotChannel(pilot);
                if (pc != null)
                {
                    PilotChannels.Remove(pc);
                    db.Delete(pc);
                    db.Update(this);
                    return pc;
                }
            }
            return null;
        }

        public Channel GetChannel(Pilot pilot)
        {
            RacePilotChannel pc = GetPilotChannel(pilot);
            if (pc != null)
            {
                return pc.Channel;
            }
            return null;
        }

        // Typically used with 'lanes'
        public Pilot GetPilot(IEnumerable<Channel> channels)
        {
            lock (PilotChannels)
            {
                RacePilotChannel pc = PilotChannels.FirstOrDefault(pac => pac.Channel != null && channels.Contains(pac.Channel));
                if (pc != null)
                {
                    return pc.Pilot;
                }
            }
            return null;
        }

        public Pilot GetPilot(Channel channel)
        {
            lock (PilotChannels)
            {
                RacePilotChannel pc = PilotChannels.FirstOrDefault(pac => pac.Channel != null && pac.Channel == channel);
                if (pc != null)
                {
                    return pc.Pilot;
                }
            }
            return null;
        }

        public RacePilotChannel GetPilotChannel(int freq)
        {
            lock (PilotChannels)
            {
                RacePilotChannel pc = PilotChannels.FirstOrDefault(pac => pac.Channel != null && pac.Channel.Frequency == freq);
                if (pc != null)
                {
                    return pc;
                }
            }
            return null;
        }

        public Pilot GetPilot(int freq)
        {
            RacePilotChannel pc = GetPilotChannel(freq);
            if (pc != null)
            {
                return pc.Pilot;
            }
            return null;
        }

        public void RemoveLap(IDatabase db, Lap lap)
        {
            lock (Laps)
            {
                Laps.Remove(lap);
            }

            lock (Detections)
            {
                Detections.Remove(lap.Detection);
            }

            db.Delete(lap);
            db.Delete(lap.Detection);
            db.Update(this);
        }

        public Lap RecordLap(IDatabase db, Detection detection)
        {
            if (!detection.IsLapEnd)
            {
                return null;
            }

            DateTime lapStart = GetRaceStartTime(detection.Pilot);

            // Manual override holeshot stuff.
            if (detection.Time < lapStart && detection.TimingSystemType == TimingSystemType.Manual)
            {
                lapStart = Start;
            }

            Lap prevLap = GetValidLaps(detection.Pilot, true).Where(l => l.Detection.Time < detection.Time).OrderBy(l => l.End).LastOrDefault();
            if (prevLap != null)
            {
                lapStart = prevLap.End;
            }

            // ignore impossibly short laps
            if ((detection.Time - lapStart).TotalMilliseconds < 1 && detection.TimingSystemType != TimingSystemType.Manual)
            {
                detection.Valid = false;
            }

            Lap lap = new Lap(this, lapStart, detection);
            lock (Laps)
            {
                Laps.Add(lap);
            }

            db.Insert(detection);
            lock (Detections)
            {
                Detections.Add(detection);
            }
            db.Insert(lap);
            db.Update(this);

            return lap;
        }

        // In the order they were flown. Laps has them in the order they were added, and one the timer missed can be added
        // by hand once later ones are in.
        public Lap[] GetValidLaps(Pilot pilot, bool includeHoleshot)
        {
            if (!Valid)
                return new Lap[0];

            lock (Laps)
            {
                if (includeHoleshot)
                {
                    return Laps.Where(l => l.Pilot == pilot && l.Detection != null && l.Detection.Valid).OrderBy(l => l.End).ToArray();
                }
                else
                {
                    return Laps.Where(l => l.Pilot == pilot && l.Detection != null && l.Detection.Valid && !l.Detection.IsHoleshot).OrderBy(l => l.End).ToArray();
                }
            }
        }

        public bool ClearPilots(IDatabase db)
        {
            if (Ended)
                return false;

            PilotChannel[] toDelete = PilotChannelsSafe;
            PilotChannels.Clear();
            foreach (var channel in toDelete)
            {
                db.Delete(channel);
            }
            return true;
        }

        public Lap GetLastValidLap(Pilot p)
        {
            lock (Laps)
            {
                return Laps.Where(l => l.Pilot == p && l.Detection.Valid && l.Detection.LapNumber <= TargetLaps).OrderByDescending(l => l.End).FirstOrDefault();
            }
        }

        public Detection[] GetValidDetections(Pilot pilot)
        {
            lock (Detections)
            {
                return Detections.Where(d => d.Pilot == pilot && d.Valid).ToArray();
            }
        }

        public Detection GetLastValidDetection(Pilot pilot)
        {
            lock (Detections)
            {
                return Detections.Where(d => d.Pilot == pilot && d.Valid).OrderByDescending(d => d.RaceSector).FirstOrDefault();
            }
        }

        public Detection[] GetDetections(Func<Detection, bool> predicate)
        {
            lock (Detections)
            {
                return Detections.Where(d => predicate(d)).ToArray();
            }
        }


        public Lap GetHoleshot(Pilot pilot)
        {
            if (PrimaryTimingSystemLocation == PrimaryTimingSystemLocation.EndOfLap)
                return null;

            lock (Laps)
            {
                return Laps.FirstOrDefault(l => l.Pilot == pilot && l.Detection.IsHoleshot);
            }
        }

        public int GetValidLapsCount(Pilot pilot, bool includeHoleshot)
        {
            lock (Laps)
            {
                IEnumerable<Lap> laps = Laps.Where(l => l.Pilot == pilot && l.Detection.Valid).Distinct();
                if (!includeHoleshot)
                {
                    laps = laps.Where(l => !l.Detection.IsHoleshot);
                }

                return laps.Count();
            }
        }

        public Lap[] GetValidLapsLast(Pilot pilot, int lapCount)
        {
            Lap[] laps = GetValidLaps(pilot, false);

            if (laps.Length < lapCount)
            {
                return laps;
            }

            return laps.Skip(laps.Length - lapCount).ToArray();
        }

        public Lap[] GetValidLapsInRace(Pilot pilot)
        {
            lock (Laps)
            {
                IEnumerable<Lap> laps = Laps.Where(l => l.Pilot == pilot && l.Detection.Valid && !l.Detection.IsHoleshot);

                if (Type == EventTypes.Race)
                {
                    laps = laps.Where(l => l.Number <= TargetLaps);
                }

                return laps.OrderBy(l => l.End).ToArray();
            }
        }

        public Lap[] GetLaps(Func<Lap, bool> predicate)
        {
            lock (Laps)
            {
                return Laps.Where(predicate).ToArray();
            }
        }

        // The split timing systems this race has times from. RaceManager.GetSplitTimingSystems has the
        // ones every race is divided into sectors by.
        public int[] GetSplitTimingSystems()
        {
            // Without laps (e.g. games) the detections aren't lap ends, but aren't splits either.
            if (!Type.HasLaps())
                return new int[0];

            lock (Detections)
            {
                return Detections.Where(d => !d.IsLapEnd).Select(d => d.TimingSystemIndex).Distinct().OrderBy(i => i).ToArray();
            }
        }

        // The sectors the split timing systems divide each lap into. None without laps.
        public int GetSectorCount(int[] splitTimingSystems)
        {
            if (!Type.HasLaps())
                return 0;

            return splitTimingSystems.Length + 1;
        }

        // splitTimingSystems end each sector but the last, which ends with the lap.
        public SectorTime[] GetSectorTimes(Pilot pilot, int[] splitTimingSystems, int sector, bool includeInvalid = false)
        {
            Detection[] detections;
            lock (Detections)
            {
                detections = Detections.Where(d => d.Pilot == pilot).ToArray();
            }

            return GetSectorTimes(pilot, splitTimingSystems, sector, detections, d => d.Time, d => d.Valid, includeInvalid);
        }

        // Works from the given detections and their times and validity, so an editor can show its unsaved changes.
        public SectorTime[] GetSectorTimes(Pilot pilot, int[] splitTimingSystems, int sector, IEnumerable<Detection> detections, Func<Detection, DateTime> getTime, Func<Detection, bool> getValid, bool includeInvalid)
        {
            int sectorCount = GetSectorCount(splitTimingSystems);
            if (sector < 1 || sector > sectorCount)
                return new SectorTime[0];

            bool lastSector = sector == sectorCount;
            int timingSystem = lastSector ? 0 : splitTimingSystems[sector - 1];

            List<SectorTime> sectorTimes = new List<SectorTime>();

            // Each sector starts at the pilot's previous valid detection, wherever that was.
            DateTime start = GetHandicappedStart(pilot);
            int lapNumber = 1;
            bool beforeHoleshot = PrimaryTimingSystemLocation == PrimaryTimingSystemLocation.Holeshot;

            foreach (Detection detection in detections.OrderBy(getTime))
            {
                DateTime time = getTime(detection);
                bool valid = getValid(detection);

                // The holeshot starts the first lap rather than ending a sector.
                bool holeshot = beforeHoleshot && valid && detection.IsLapEnd;

                bool endsSector;
                if (lastSector)
                {
                    endsSector = detection.IsLapEnd && !holeshot;
                }
                else
                {
                    endsSector = !detection.IsLapEnd && detection.TimingSystemIndex == timingSystem;
                }

                if (endsSector && (valid || includeInvalid))
                {
                    sectorTimes.Add(new SectorTime(this, detection, start, time, valid, sector, lapNumber));
                }

                if (valid)
                {
                    start = time;

                    if (holeshot)
                    {
                        beforeHoleshot = false;
                    }
                    else if (detection.IsLapEnd)
                    {
                        lapNumber++;
                    }
                }
            }

            return sectorTimes.ToArray();
        }

        public Split GetSplit(Detection detection)
        {
            Detection[] detections;

            lock (Detections)
            {
                detections = Detections.Where(d => d.Pilot == detection.Pilot && d.Valid).ToArray();
            }

            DateTime from = GetRaceStartTime(detection.Pilot);
            foreach (Detection d in detections)
            {
                if (d == detection)
                {
                    TimeSpan time = detection.Time - from;
                    if (time > TimeSpan.Zero)
                    {
                        return new Split(this, detection, time);
                    }
                }
                from = d.Time;
            }

            return null;
        }

        public IEnumerable<Split> GetSplits(Pilot pilot)
        {
            Detection[] detections;

            lock (Detections)
            {
                detections = Detections.Where(d => d.Pilot == pilot && d.Valid).ToArray();
            }

            DateTime from = GetRaceStartTime(pilot);
            foreach (Detection detection in detections)
            {
                TimeSpan time = detection.Time - from;
                if (time > TimeSpan.Zero)
                {
                    yield return new Split(this, detection, time);
                }

                from = detection.Time;
            }
        }


        public void ResetRace(IDatabase db)
        {
            lock (Laps)
            {
                Laps.Clear();
            }

            lock (Detections)
            {
                foreach (Detection d in Detections)
                {
                    d.Valid = false;
                    d.ValidityType = Detection.ValidityTypes.ManualOverride;
                }
                Detections.Clear();
            }

            lock (GamePoints)
            {
                GamePoints.Clear();
            }

            Start = default(DateTime);
            End = default(DateTime);

            db.Update(this);
        }

        public void AddPause(DateTime from, DateTime to)
        {
            lock (pauses)
            {
                pauses.Add(new Tuple<DateTime, TimeSpan>(from, to - from));
                TotalPausedTime += to - from;
            }
        }

        // How far into the race that was, by the race clock, which stops while it's paused.
        public TimeSpan GetElapsedTime(DateTime time)
        {
            lock (pauses)
            {
                TimeSpan elapsed = time - Start - TotalPausedTime;
                foreach (Tuple<DateTime, TimeSpan> pause in pauses)
                {
                    // Not one that came after it.
                    if (pause.Item1 >= time)
                    {
                        elapsed += pause.Item2;
                    }
                }
                return elapsed;
            }
        }

        public DateTime GetHandicappedStart(Pilot p)
        {
            if (p != null)
            {
                RacePilotChannel pc = GetPilotChannel(p);
                if (pc != null && pc.HandicapOffset > TimeSpan.Zero)
                    return Start + pc.HandicapOffset;
            }
            return Start;
        }

        public DateTime GetRaceStartTime(Pilot p)
        {
            DateTime baseStart = GetHandicappedStart(p);

            if (PrimaryTimingSystemLocation == PrimaryTimingSystemLocation.Holeshot)
            {
                Lap lap = GetHoleshot(p);
                if (lap != null && lap.End >= baseStart)
                {
                    return lap.End;
                }
            }

            return baseStart;
        }
        public void ReCalculateLaps(IDatabase db, Pilot pilot)
        {
            int i = 0;

            bool hasHadHoleshot = false;

            if (PrimaryTimingSystemLocation == PrimaryTimingSystemLocation.EndOfLap)
                hasHadHoleshot = true;

            IEnumerable<Detection> detections = GetValidDetections(pilot).OrderBy(l => l.Time);
            foreach (Detection d in detections)
            {
                if (d.IsLapEnd && hasHadHoleshot)
                {
                    i++;
                }

                if (d.LapNumber != i)
                {
                    d.LapNumber = i;
                }

                if (d.IsLapEnd)
                {
                    hasHadHoleshot = true;
                }
            }

            IEnumerable<Lap> laps = GetValidLaps(pilot, true).OrderBy(l => l.End);
            DateTime lapStart = Start;
            foreach (Lap l in laps)
            {
                l.Start = lapStart;
                lapStart = l.End;
            }
            db.Update(this);
        }

        public bool IsFrequencyFree(Channel c)
        {
            if (c == null)
                return false;

            IEnumerable<Channel> interferring = c.GetInterferringChannels(Channels);
            return !interferring.Any();
        }

        public IEnumerable<Channel> GetFreeFrequencies(IEnumerable<Channel> frequencyOptions)
        {
            foreach (Channel fchanne in frequencyOptions)
            {
                if (IsFrequencyFree(fchanne))
                {
                    yield return fchanne;
                }
            }
        }

        public void SwapPilots(IDatabase db, Pilot pilot, Pilot otherPilot)
        {
            Channel channel = GetChannel(pilot);
            Channel otherChannel = GetChannel(otherPilot);

            RemovePilot(db, pilot);
            RemovePilot(db, otherPilot);

            SetPilot(db, otherChannel, pilot);
            SetPilot(db, channel, otherPilot);
        }

        public bool SwapPilots(IDatabase db, Pilot newPilot, Channel newChannel, Race oldRace)
        {
            RacePilotChannel existingPilotChannel = GetPilotChannel(newChannel.Frequency);
            Pilot existingPilot = null;
            RacePilotChannel oldPilotChannel = oldRace.GetPilotChannel(newPilot);
            Channel oldChannel = Channel.None;

            if (existingPilotChannel != null)
            {
                if (existingPilotChannel.Pilot != null)
                    existingPilot = existingPilotChannel.Pilot;
            }

            if (oldPilotChannel != null)
            {
                if (oldPilotChannel.Channel != null)
                    oldChannel = oldPilotChannel.Channel;
            }


            if (existingPilot == newPilot)
                existingPilot = null;

            if (newPilot == null)
                return false;

            if (oldRace != null && !oldRace.Ended)
            {
                oldRace.RemovePilot(db, newPilot);
            }
            
            if (existingPilot != null)
            {
                RemovePilot(db, existingPilot);
            }

            if (oldRace != null && existingPilot != null && oldChannel != Channel.None)
            {
                oldRace.SetPilot(db, oldChannel, existingPilot);
            }

            return SetPilot(db, newChannel, newPilot) != null;
        }

        public void RefreshPilots(IEnumerable<Pilot> editedPilots)
        {
            if (editedPilots == null)
                return;
            lock (PilotChannels)
            {
                foreach (PilotChannel pc in PilotChannels)
                {
                    if (pc.Pilot == null)
                        continue;

                    Pilot p = editedPilots.GetObject(pc.Pilot.ID);
                    if (p != null)
                    {
                        pc.Pilot = p;
                    }
                }
            }
        }

        public GamePoint[] GetValidGamePoints(Func<GamePoint, bool> predicate)
        {
            lock (GamePoints)
            {
                return GamePoints.Where(g => predicate(g) && g.Valid).ToArray();
            }
        }

        public GamePoint AddGamePoint(Pilot pilot, Channel channel, DateTime time)
        {
            if (pilot == null || channel == null)
                return null;

            GamePoint gamePoint = new GamePoint();
            gamePoint.Pilot = pilot;
            gamePoint.Channel = channel;
            gamePoint.Time = time;

            lock (GamePoints)
            {
                GamePoints.Add(gamePoint);
                return gamePoint;
            }
        }

        public void RemoveGamePoint(Channel channel)
        {
            if (channel == null)
                return;

            lock (GamePoints)
            {
                GamePoint gp = GamePoints.FirstOrDefault(g => g.Channel == channel);
                if (gp != null)
                {
                    GamePoints.Remove(gp);
                }
            }
        }

        public void ClearGamePoints()
        {
            lock (GamePoints)
            {
                GamePoints.Clear();
            }
        }

        public override string ToString()
        {
            return Type + " " + RaceNumber + " (Round " + RoundNumber +  ") with " + PilotChannels.Count + " pilots.";
        }

        public Detection GetLastDetection(Pilot pilot)
        {
            int lastValidSector = int.MaxValue;
            if (Type == EventTypes.Race)
            {
                lastValidSector = Detection.RaceSectorCalculator(TargetLaps, 0);
            }

            // The furthest round the pilot got. It used to be the last one in the list, which is the last one added, so a
            // missed lap added by hand afterwards was taken for the finish.
            lock (Detections)
            {
                return Detections.Where(d => d.Valid && d.RaceSector <= lastValidSector && d.Pilot == pilot).OrderByDescending(d => d.RaceSector).ThenByDescending(d => d.Time).FirstOrDefault();
            }
        }

        public int GetTrackPosition(Pilot pilot)
        {
            int position;
            Pilot behindWho;
            TimeSpan behind;

            GetTrackPosition(pilot, out position, out behindWho, out behind);
            return position;
        }
        public bool GetTrackPosition(Pilot pilot, out int position, out Pilot behindWho, out TimeSpan behind)
        {
            position = PilotChannels.Count;
            behindWho = null;
            behind = TimeSpan.Zero;
            Detection prevDetection = null;
            Detection latestThisPilotDetection = null;

            if (Detections.Count == 0)
            {
                return false;
            }

            int lastValidSector = int.MaxValue;
            if (Type == EventTypes.Race)
            {
                lastValidSector = Detection.RaceSectorCalculator(TargetLaps, 0);
            }

            Detection[] detections;
            lock (Detections)
            {
                detections = Detections.Where(d => d.Valid && d.RaceSector <= lastValidSector).OrderByDescending(d => d.RaceSector).ThenBy(d => d.Time).ToArray();
            }

            List<Pilot> pilotsAhead = new List<Pilot>();
            foreach (Detection detection in detections)
            {
                if (detection.Pilot == pilot)
                {
                    latestThisPilotDetection = detection;
                    break;
                }
                else
                {
                    if (!pilotsAhead.Contains(detection.Pilot))
                    {
                        pilotsAhead.Add(detection.Pilot);
                    }
                    behindWho = detection.Pilot;
                    prevDetection = detection;
                }
            }

            position = pilotsAhead.Count + 1;

            if (prevDetection == null || latestThisPilotDetection == null)
                behind = TimeSpan.Zero;
            else
                behind = latestThisPilotDetection.Time - prevDetection.Time;


            // If we're both on the same time, its a dead heat and we both share the same position
            if (behind == TimeSpan.Zero && position > 1 && latestThisPilotDetection != null)
            {
                position--;
            }

            if (Type == EventTypes.AggregateLaps)
            {
                behind = TimeSpan.Zero;
                behindWho = null;
            }

            return true;
        }

        public TimeSpan GetBestLapsTime(Pilot pilot, int consecutiveLaps)
        {
            IEnumerable<Lap> pilotLaps = GetValidLaps(pilot, false);
            IEnumerable<Lap> best = pilotLaps.BestConsecutive(consecutiveLaps);

            return best.TotalTime();
        }

        public IEnumerable<PilotTime> GetBestLapsTimes(int laps)
        {
            foreach (Pilot pilot in Pilots)
            {
                yield return new PilotTime(pilot, GetBestLapsTime(pilot, laps));
            }
        }
    }
}
