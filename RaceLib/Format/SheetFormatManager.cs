using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Spreadsheets;
using Tools;

namespace RaceLib.Format
{
    public class SheetFormatManager : IDisposable
    {
        public RoundManager RoundManager { get; private set; }
        public EventManager EventManager { get; private set; }
        public RaceManager RaceManager { get; private set; }

        private List<RoundSheetFormat> roundSheetFormats;

        // Every spreadsheet in the formats folder is opened, to read its name and how many pilots it's for. That took a
        // quarter of a second on the window's thread when an event was opened, before any of it began to load. They're
        // read on another thread while the event loads, and whatever asks for them first waits for that to finish.
        private Task<List<SheetFile>> sheetsTask;

        public IEnumerable<SheetFile> Sheets
        {
            get
            {
                return sheetsTask.Result;
            }
        }

        private RoundSheetFormat[] roundSheetFormatsSafe
        {
            get
            {
                lock (roundSheetFormats)
                {
                    return roundSheetFormats.ToArray();
                }
            }
        }

        public SheetFormatManager(RoundManager roundManager)
            :this(roundManager, new DirectoryInfo(IOTools.ResolveFromWorkingDirectory("formats")))
        {
        }

        public SheetFormatManager(RoundManager roundManager, DirectoryInfo directory)
        {
            RoundManager = roundManager;
            EventManager = roundManager.EventManager;
            RaceManager = EventManager.RaceManager;

            EventManager.OnPilotRefresh += EventManager_OnPilot;
            RaceManager.OnPilotAdded += OnCurrentRacePilotChange;
            RaceManager.OnPilotRemoved += OnCurrentRacePilotChange;

            roundSheetFormats = new List<RoundSheetFormat>();

            sheetsTask = Task.Run(() =>
            {
                try
                {
                    return GetSheetFiles(directory).ToList();
                }
                catch (Exception e)
                {
                    Logger.AllLog.LogException(this, e);
                    return new List<SheetFile>();
                }
            });
        }

        public bool CanAddFormat(Round round)
        {
            if (!Sheets.Any())
                return false;

            Round next = RoundManager.NextRound(round);
            if (next != null && next.Stage != null)
            {
                if (next.Stage.HasSheetFormat)
                    return false;

                if (RaceManager.GetRaces(next).Any())
                    return false;
            }

            return true;
        }

        public void Clear()
        {
            lock (roundSheetFormats)
            {
                foreach (var format in roundSheetFormats)
                {
                    format.Dispose();
                }
                roundSheetFormats.Clear();
            }
        }

        public void Load()
        {
            List<Stage> alreadyLoaded = new List<Stage>();

            foreach (Round r in RoundManager.RoundsWhere(r => r.Stage != null).OrderBy(r => r.Order))
            {
                if (alreadyLoaded.Contains(r.Stage))
                    continue;

                alreadyLoaded.Add(r.Stage);

                if (r.Stage.HasSheetFormat)
                {
                    LoadSheet(r.Stage, null, false, r);
                }
            }
        }

        public void Dispose()
        {
            EventManager.OnPilotRefresh -= EventManager_OnPilot;
            RaceManager.OnPilotAdded -= OnCurrentRacePilotChange;
            RaceManager.OnPilotRemoved -= OnCurrentRacePilotChange;
            Clear();
        }

        private IEnumerable<SheetFile> GetSheetFiles(DirectoryInfo directory)
        {
            if (directory.Exists)
            {
                foreach (FileInfo fileInfo in directory.GetFiles("*.xlsx"))
                {
                    if (fileInfo.Name.StartsWith("~"))
                        continue;

                    SheetFile sheetFile = null;
                    try
                    {
                        sheetFile = new SheetFile(fileInfo);
                    }
                    catch (Exception e)
                    {
                        Logger.AllLog.LogException(this, e);
                    }

                    if (sheetFile != null && sheetFile.HasSheet)
                    {
                        yield return sheetFile;
                    }
                }
            }
        }

        private void EventManager_OnPilot()
        {
            var formats = roundSheetFormatsSafe;
            foreach (var format in formats)
            {
                format.RefreshPilots();
            }
        }

        // A pilot put into or taken out of the open race, e.g. from the pilot list. Without the sheet knowing, the change
        // is undone when the next result comes in.
        private void OnCurrentRacePilotChange(PilotChannel pilotChannel)
        {
            Race race = RaceManager.CurrentRace;
            if (race == null || race.Round == null || race.Ended)
                return;

            GetRoundSheetFormat(race.Round)?.SyncRace(race);
        }

        public SheetFile GetSheetFile(string filename)
        {
            SheetFile sheetFile = Sheets.FirstOrDefault(r => r.FileInfo.Name == filename);
            if (sheetFile != null)
            {
                if (sheetFile.FileInfo.Exists)
                {
                    return sheetFile;
                }
            }

            return null;
        }

        // Returns true if the given sheet file contains a standings block.
        // Detection: scans the first row for a header starting with "Standing" (matches "Standing" and "Standings").
        public bool SheetHasStandings(string filename)
        {
            if (string.IsNullOrEmpty(filename)) return false;
            SheetFile sheetFile = GetSheetFile(filename);
            if (sheetFile == null) return false;

            try
            {
                Spreadsheets.SheetFormat sf = new Spreadsheets.SheetFormat(sheetFile.FileInfo);
                int rows, cols;
                sf.GetSize(out rows, out cols);
                for (int c = 1; c <= cols; c++)
                {
                    string header = sf.GetCellText(1, c);
                    if (string.IsNullOrEmpty(header)) continue;
                    if (header.Trim().StartsWith("standing", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // ignore errors and report no standings
            }

            return false;
        }

        public RoundSheetFormat GetRoundSheetFormat(Round round)
        {
            lock (roundSheetFormats)
            {
                return roundSheetFormats.FirstOrDefault(r => r.HasRound(round));
            }
        }


        public void LoadSheet(Stage stage, Pilot[] assignedPilots, bool generate, Round callingRound = null)
        {
            if (stage != null && stage.HasSheetFormat)
            {
                Round[] stageRounds = EventManager.RoundManager.GetStageRounds(stage).ToArray();

                int offset = 0;
                if (stageRounds.Any())
                {
                    offset = stageRounds.OrderBy(r => r.Order).FirstOrDefault().RoundNumber - 1;
                }
                else if (callingRound != null && !EventManager.RaceManager.GetRaces(callingRound).Any() && callingRound.Stage?.PastedResults == null)
                {
                    // First time this stage is generated: the sheet's own "round 1" needs to land
                    // on the round the caller is actually filling (callingRound), not one past
                    // whatever round happens to be last - callingRound itself is frequently that
                    // "last" round (e.g. a fresh event's auto-created Round 1), which previously
                    // made GetLastRound() below push the whole sheet one round too far forward.
                    // Only do this when callingRound is actually empty though - if it already has
                    // races (eg leftover from an earlier stage/attempt), don't dump the bracket's
                    // results-sync pass onto unrelated races; fall through and start fresh after it.
                    // Nor onto a round holding pasted results, which never has races.
                    offset = callingRound.RoundNumber - 1;
                }
                else
                {
                    // Start after the event's existing race rounds (0 if there are none). Including rounds already in
                    // other stages, otherwise the sheet's rounds reuse their round numbers and land in those rounds.
                    offset = EventManager.RaceManager.GetMaxRoundNumber(EventTypes.Race);
                }

                SheetFile sheetFile = GetSheetFile(stage.SheetFormatFilename);
                if (sheetFile == null)
                {
                    Logger.AllLog.Log(this, $"Sheet file '{stage.SheetFormatFilename}' not found for stage '{stage.Name}'."); 
                    return; // skip loading this sheet
                }
                RoundSheetFormat sheetFormat = new RoundSheetFormat(stage, this, sheetFile.FileInfo, offset);
                sheetFormat.CreatePilotMap(assignedPilots);

                foreach (Round round in sheetFormat.Rounds)
                {
                    IEnumerable<Race> races = RaceManager.GetRaces(round);
                    foreach (Race race in races.Where(r => r.Ended))
                    {
                        sheetFormat.SetResult(race);
                    }

                    foreach (Race race in races)
                    {
                        sheetFormat.SyncRace(race);
                    }
                }

                if (generate)
                {
                    sheetFormat.GenerateRounds();
                }

                lock (roundSheetFormats)
                {
                    roundSheetFormats.Add(sheetFormat);
                }
            }
        }

        public void OnRaceResultChange(Race race)
        {
            var formats = roundSheetFormatsSafe;
            foreach (var format in formats)
            {
                if (format.HasRound(race.Round))
                {
                    format.SetResult(race);
                    format.GenerateRounds();
                }
            }
        }

        public class SheetFile
        {
            public int Channels { get; private set; }
            public int Pilots { get; private set; }
            public string Name { get; private set; }
            public bool HasSheet { get; private set; }

            public FileInfo FileInfo { get; private set; }

            public SheetFile(FileInfo fileInfo)
            {
                FileInfo = fileInfo;
                
                SheetFormat sheetFormat = new SheetFormat(FileInfo);
                Pilots = sheetFormat.GetPilots().Count();
                Channels = sheetFormat.Channels;
                Name = sheetFormat.Name;
                HasSheet = sheetFormat.HasSheet;
            }
        }
    }

    public class RoundSheetFormat : IDisposable
    {
        // Which pilot each name in the sheet stands for. The results in the sheet, and so who goes through, are by name:
        // once races have been flown a name has to carry on standing for the same pilot.
        private Dictionary<string, Pilot> pilotMap;

        // The names taken out of a race by hand, by race. Whoever is put in the race instead takes one over.
        private Dictionary<Guid, List<string>> takenOut;

        // The name each pilot flew a race under, by race and pilot. Someone replaced later on has given their name up, but
        // the results of the races they flew are still under it.
        private Dictionary<(Guid, Guid), string> flownAs;

        // The event's pilots when the names were given out. See PlaceLatePilots.
        private HashSet<Guid> knownPilots;
        
        public SheetFormatManager SheetFormatManager { get; private set; }

        public Stage Stage { get; private set; }
        public List<Round> Rounds { get; private set; }
        public SheetFormat SheetFormat { get; private set; }

        public Action OnGenerate;

        public string Name
        {
            get
            {
                return SheetFormat.Name;
            }
        }

        public int Offset { get; private set; }

        public int ChannelCount
        {
            get
            {
                if (SheetFormat != null)
                {
                    return SheetFormat.Channels;
                }
                return 0;
            }
        }

        public RoundSheetFormat(Stage stage, SheetFormatManager sheetFormatManager, FileInfo file, int offset)
        {
            Offset = offset;
            SheetFormatManager = sheetFormatManager;
            Stage = stage;
            Rounds = new List<Round>();
            SheetFormat = new SheetFormat(file);
            pilotMap = new Dictionary<string, Pilot>(SheetNameComparer.Instance);
            takenOut = new Dictionary<Guid, List<string>>();
            flownAs = new Dictionary<(Guid, Guid), string>();
            knownPilots = new HashSet<Guid>();
        }

        public void Dispose()
        {
            SheetFormat.Dispose();
        }

        private Round GetFirstRound()
        {
            return SheetFormatManager.RoundManager.GetStageRounds(Stage).FirstOrDefault();
        }

        public bool HasRound(Round round)
        {
            lock (Rounds)
            {
                return Rounds.Contains(round);
            }
        }

        // The event's pilots have changed, e.g. one was edited or added. This used to make the whole map again from the
        // order of the pilots in the first round's races, which isn't the order the bracket was made in, so names already
        // given results came to stand for someone else and the wrong pilots went through.
        public void RefreshPilots()
        {
            Round first;
            lock (Rounds)
            {
                first = Rounds.FirstOrDefault();
            }

            // No races made from the sheet yet, so no names in use.
            if (first == null || !SheetFormatManager.RaceManager.GetRaces(first).Any(r => r.Pilots.Any()))
            {
                CreatePilotMap(null);
                return;
            }

            // An edited pilot is a new object with the same ID.
            foreach (Pilot pilot in SheetFormatManager.EventManager.Event.Pilots)
            {
                string name = GetPilotSheetName(pilot);
                if (!string.IsNullOrEmpty(name))
                {
                    pilotMap[name] = pilot;
                }
            }
        }

        // Pilots added to the event since the bracket was made are given the places left empty in the first round, in races
        // that haven't been flown. Only once the bracket is next made from the sheet, so that a pilot added to stand in for
        // another has been put in their race by then.
        private void PlaceLatePilots()
        {
            Pilot[] eventPilots = SheetFormatManager.EventManager.Event.Pilots.ToArray();

            Pilot[] late = eventPilots.Where(p => !knownPilots.Contains(p.ID) && string.IsNullOrEmpty(GetPilotSheetName(p))).ToArray();
            knownPilots.UnionWith(eventPilots.Select(p => p.ID));
            if (!late.Any())
                return;

            Round first;
            lock (Rounds)
            {
                first = Rounds.FirstOrDefault();
            }
            if (first == null)
                return;

            string eventType = first.EventType.ToString();
            string[] free = SheetFormatManager.RaceManager.GetRaces(first)
                .Where(r => !r.Started)
                .OrderBy(r => r.RaceNumber)
                .SelectMany(r => SheetFormat.GetRaceNames(eventType, first.RoundNumber - Offset, r.RaceNumber) ?? new string[0])
                .Where(n => SheetFormat.IsPilot(n) && (!pilotMap.TryGetValue(n, out Pilot holder) || !eventPilots.Contains(holder)))
                .ToArray();

            for (int i = 0; i < late.Length && i < free.Length; i++)
            {
                pilotMap[free[i]] = late[i];
            }
        }

        // Matches the names in the first round of the sheet to the pilots in its races, race by race. Going through them
        // all in one line instead put every pilot after a race with an empty place under the wrong name.
        private void MatchFirstRound(Round round, List<string> names, List<Pilot> pilots)
        {
            string eventType = round.EventType.ToString();
            foreach (Race race in SheetFormatManager.RaceManager.GetRaces(round).OrderBy(r => r.RaceNumber))
            {
                string[] rows = SheetFormat.GetRaceNames(eventType, round.RoundNumber - Offset, race.RaceNumber);
                if (rows == null)
                    continue;

                List<Pilot> unmatched = race.Pilots.Where(p => p != null).ToList();

                // Each row is a channel in a sheet that sets them, so a pilot is matched to the one they're on.
                if (SheetFormat.LockChannels)
                {
                    foreach (Pilot pilot in unmatched.ToArray())
                    {
                        int row = SheetFormatManager.EventManager.GetChannelGroupIndex(race.GetChannel(pilot));
                        if (row >= 0 && row < rows.Length && SheetFormat.IsPilot(rows[row]) && !names.Contains(rows[row], SheetNameComparer.Instance))
                        {
                            names.Add(rows[row]);
                            pilots.Add(pilot);
                            unmatched.Remove(pilot);
                        }
                    }
                }

                string[] left = rows.Where(n => SheetFormat.IsPilot(n) && !names.Contains(n, SheetNameComparer.Instance)).ToArray();
                for (int i = 0; i < left.Length && i < unmatched.Count; i++)
                {
                    names.Add(left[i]);
                    pilots.Add(unmatched[i]);
                }
            }
        }

        public void CreatePilotMap(Pilot[] assignedPilots)
        {
            pilotMap.Clear();
            knownPilots.UnionWith(SheetFormatManager.EventManager.Event.Pilots.Select(p => p.ID));

            string[] sheetPilots = null;
            bool usingFirstRoundSlots = false;

            Round round = GetCreateRounds().FirstOrDefault();

            // If we don't have assigned pilots, we're probably generating from first-round sheet slots.
            if (assignedPilots == null || !assignedPilots.Any())
            {
                List<string> matchedNames = new List<string>();
                List<Pilot> matchedPilots = new List<Pilot>();
                if (round != null)
                {
                    MatchFirstRound(round, matchedNames, matchedPilots);
                }

                assignedPilots = matchedPilots.ToArray();
                sheetPilots = matchedNames.Concat(SheetFormat.GetFirstRoundPilots().Except(matchedNames, SheetNameComparer.Instance)).ToArray();
                usingFirstRoundSlots = true;
            }
            else
            {
                sheetPilots = SheetFormat.GetPilots().ToArray();
                usingFirstRoundSlots = false;
            }

            if (assignedPilots == null || !assignedPilots.Any())
            {
                assignedPilots = SheetFormatManager.EventManager.Event.Pilots.ToArray();
            }

            int length = Math.Min(assignedPilots.Length, sheetPilots.Length);

            int i;
            for (i = 0; i < length; i++)
            {
                if (!pilotMap.ContainsKey(sheetPilots[i]))
                {
                    pilotMap.Add(sheetPilots[i], assignedPilots[i]);
                }
            }

            // Fill remaining sheet slots:
            // 1) Prefer any unused real pilots from the event.
            // 2) If still short AND we are filling first-round slots, create fake pilots to exactly fill the deficit.
            char baseLetter = 'A';
            for (; i < sheetPilots.Length; i++)
            {
                if (pilotMap.ContainsKey(sheetPilots[i]))
                    continue;

                Pilot nextReal = SheetFormatManager.EventManager.Event.Pilots
                    .Where(p => !pilotMap.ContainsValue(p)).FirstOrDefault();

                if (nextReal != null)
                {
                    pilotMap.Add(sheetPilots[i], nextReal);
                    continue;
                }

                // Only create fake pilots for the first round
                if (!usingFirstRoundSlots)
                {
                    // Do not create fake pilots for non-first rounds.
                    break;
                }

                int missingIndex = i - length; // 0-based within missing region
                char letter = (char)(baseLetter + (missingIndex % 26));
                int repeat = missingIndex / 26;
                string suffix = repeat == 0 ? "" : (repeat + 1).ToString();
                string fakeName = $"{letter} missing pilot{suffix}";

                Pilot fakePilot = null;
                try
                {
                    fakePilot = new Pilot() { Name = fakeName };

                    // DO NOT add fake pilots to the global Event.Pilots collection.
                    // Keeping them local prevents placeholders leaking into later rounds.
                    // This avoids persisted fake pilots and unexpected side-effects.
                }
                catch
                {
                    fakePilot = null;
                }

                if (fakePilot != null)
                {
                    pilotMap.Add(sheetPilots[i], fakePilot);
                }
                else
                {
                    // Cannot create more pilots - stop attempting to fill further
                    break;
                }
            }
        }

        public bool GetPilotMapped(string text, out Pilot pilot)
        {
            return pilotMap.TryGetValue(text, out pilot);
        }

        public IEnumerable<Round> GetCreateRounds()
        {
            string[] rounds = SheetFormat.GetRounds().ToArray();

            lock (Rounds)
            {
                Rounds.Clear();

                foreach (string round in rounds)
                {
                    Round r = GetCreateRound(round);
                    if (r != null)
                    {
                        Rounds.Add(r);
                    }
                }
                return Rounds.ToArray();
            }

        }

        public Round GetCreateRound(string name)
        {
            string[] splits = name.Split(' ');

            EventTypes eventType = EventTypes.Race;
            int round = -1;

            foreach (string s in splits)
            {
                EventTypes t = GetEventType(s);
                if (t >= 0)
                {
                    eventType = t;
                }
                int i;
                if (int.TryParse(s, out i))
                {
                    round = i;
                }
            }

            if (round > 0)
            {
                Round first = GetFirstRound();

                if (first != null && round == 1 && first.EventType != eventType)
                {
                    using (IDatabase db = DatabaseFactory.Open(SheetFormatManager.EventManager.EventId))
                    {
                        first.EventType = eventType;
                        db.Update(first);
                    }
                }

                return SheetFormatManager.RoundManager.GetCreateRound(round + Offset, eventType, Stage);
            }

            return null;
        }

        public void GenerateRounds()
        {
            Round[] rounds = GetCreateRounds().ToArray();

            PlaceLatePilots();

            foreach (Round round in rounds)
            {
                var races = SheetFormatManager.RaceManager.GetRaces(round);
                if (!races.All(r => r.Ended) || !races.Any())
                {
                    GenerateRound(round);
                }
            }
            OnGenerate?.Invoke();
        }

        public void GenerateSingleRound(Round round)
        {
            GenerateRound(round);
            OnGenerate?.Invoke();
        }

        private void GenerateRound(Round round)
        {
            int count = 0;

            var brackets = Enum.GetValues(typeof(Brackets)).OfType<Brackets>().Where(e => e >= Brackets.A && e <= Brackets.Z).ToArray();

            SheetRace[] sfRaces = SheetFormat.GetRaces(round.EventType.ToString(), round.RoundNumber - Offset).ToArray();
            foreach (SheetRace sfRace in sfRaces)
            {
                Race race = GetCreateRace(round, sfRace);
                if (SheetFormat.CreateBrackets && count < brackets.Length)
                {
                    race.Bracket = brackets[count];
                }
                count++;
            }
        }

        private Race GetCreateRace(Round round, SheetRace srace)
        {
            Race race = SheetFormatManager.RaceManager.GetCreateRace(round, srace.Number);
            if (race.Started)
            {
                return race;
            }

            // Build tentative assignments while preferring pilots' last channels.
            // On duplicates we will move the higher-ranked pilot (lower index = higher rank) to an available candidate channel.
            var assigned = new Dictionary<Channel, (Pilot pilot, int rankIndex, Channel[] candidates)>();
            var pilotsProcessed = new HashSet<Pilot>();

            Channel[] GetCandidates(int channelSlot)
            {
                return SheetFormatManager.EventManager.GetChannelGroup(channelSlot)?.ToArray() ?? Array.Empty<Channel>();
            }

            var pilotChannels = srace.PilotChannels ?? new SheetPilotChannel[0];

            for (int idx = 0; idx < pilotChannels.Length; idx++)
            {
                var pc = pilotChannels[idx];
                Pilot pilot = GetPilot(pc.PilotSheetName);
                if (pilot == null)
                    continue;

                // prevent assigning same pilot twice
                if (pilotsProcessed.Contains(pilot))
                    continue;
                pilotsProcessed.Add(pilot);

                Channel currentChannel = SheetFormatManager.EventManager.GetChannel(pilot);
                Channel[] candidates = GetCandidates(pc.ChannelSlot);
                if (!candidates.Any())
                    continue;

                // preferred channel: try to match band type of current channel first
                Channel preferred = null;
                if (currentChannel != null)
                {
                    preferred = candidates.FirstOrDefault(c => c.Band.GetBandType() == currentChannel.Band.GetBandType());
                }
                if (preferred == null)
                {
                    preferred = candidates.FirstOrDefault();
                }
                if (preferred == null)
                    continue;

                if (!assigned.ContainsKey(preferred))
                {
                    assigned[preferred] = (pilot, idx, candidates);
                    continue;
                }

                var existing = assigned[preferred];

                // Determine which pilot is higher ranked (lower idx)
                bool currentIsHigherRank = idx < existing.rankIndex;
                // Per request: move the higher-ranked pilot when duplicates occur
                if (currentIsHigherRank)
                {
                    // Attempt to move current pilot to another available candidate
                    bool movedCurrent = false;
                    foreach (var alt in candidates)
                    {
                        if (alt == preferred) continue;
                        if (!assigned.ContainsKey(alt))
                        {
                            assigned[alt] = (pilot, idx, candidates);
                            movedCurrent = true;
                            break;
                        }
                    }
                    if (!movedCurrent)
                    {
                        // couldn't move current; try to move existing instead (as fallback)
                        bool movedExisting = false;
                        foreach (var alt in existing.candidates)
                        {
                            if (alt == preferred) continue;
                            if (!assigned.ContainsKey(alt))
                            {
                                assigned.Remove(preferred);
                                assigned[alt] = (existing.pilot, existing.rankIndex, existing.candidates);
                                assigned[preferred] = (pilot, idx, candidates);
                                movedExisting = true;
                                break;
                            }
                        }
                        if (!movedExisting)
                        {
                            // neither can be moved - keep existing as-is and skip assigning current
                            // (this means current gets no channel in this pass)
                        }
                    }
                }
                else
                {
                    // existing pilot is higher ranked -> move existing pilot to an alternative if possible
                    bool movedExisting = false;
                    foreach (var alt in existing.candidates)
                    {
                        if (alt == preferred) continue;
                        if (!assigned.ContainsKey(alt))
                        {
                            assigned.Remove(preferred);
                            assigned[alt] = (existing.pilot, existing.rankIndex, existing.candidates);
                            assigned[preferred] = (pilot, idx, candidates);
                            movedExisting = true;
                            break;
                        }
                    }
                    if (!movedExisting)
                    {
                        // couldn't move existing; try to move current to another candidate
                        bool movedCurrent = false;
                        foreach (var alt in candidates)
                        {
                            if (alt == preferred) continue;
                            if (!assigned.ContainsKey(alt))
                            {
                                assigned[alt] = (pilot, idx, candidates);
                                movedCurrent = true;
                                break;
                            }
                        }
                        if (!movedCurrent)
                        {
                            // neither can be moved - skip current
                        }
                    }
                }
            }

            var toSet = new List<Tuple<Pilot, Channel>>();
            foreach (var kvp in assigned)
            {
                toSet.Add(new Tuple<Pilot, Channel>(kvp.Value.pilot, kvp.Key));
            }

            bool optimiseChannels = !SheetFormat.LockChannels;
            SheetFormatManager.EventManager.RaceManager.SetRacePilots(race, toSet, optimiseChannels);

            string sheetSlots = string.Join(", ", pilotChannels.Select(pc => pc.ToString()));
            string finalChannels = string.Join(", ", race.PilotChannelsSafe.Select(pc => pc.Pilot?.Name + "=" + pc.Channel?.GetBandChannelText()));
            Logger.Sheets.Log(this, $"{race} LockChannels={SheetFormat.LockChannels} Sheet [{sheetSlots}] Final [{finalChannels}]");

            return race;
        }

        public void SetResult(Race race)
        {
            // Whoever is in the race, before giving them results.
            SyncRace(race);

            List<SheetResult> sheetResults = new List<SheetResult>();

            Result[] orderedResults = SheetFormatManager.EventManager.ResultManager.GetOrderedResults(race).ToArray();

            // Calcualte position rather than using results as this does DNF better.
            int position = 1;
            foreach (Result result in orderedResults)
            {
                Channel channel = race.GetChannel(result.Pilot);
                if (channel == null)
                    continue;

                int channelGroup = SheetFormatManager.EventManager.GetChannelGroupIndex(channel);
                string pilotSheetName = GetPilotSheetName(race, result.Pilot);

                if (!string.IsNullOrEmpty(pilotSheetName))
                {
                    if (race.Ended)
                    {
                        flownAs[(race.ID, result.Pilot.ID)] = pilotSheetName;
                    }

                    SheetResult sr = new SheetResult(pilotSheetName, result.Pilot.Name, channelGroup, position);
                    sheetResults.Add(sr);
                    position++;
                }
            }
            SheetFormat.SetResults(race.Round.EventType.ToString(), race.RoundNumber - Offset, race.RaceNumber, sheetResults);
        }

        private Pilot GetPilot(string pilotRef)
        {
            Pilot p;
            if (pilotMap.TryGetValue(pilotRef, out p))
            {
                return p;
            }
            return null;
        }

        private string GetPilotSheetName(Race race, Pilot pilot)
        {
            string name;
            if (race.Ended && flownAs.TryGetValue((race.ID, pilot.ID), out name))
            {
                return name;
            }
            return GetPilotSheetName(pilot);
        }

        private string GetPilotSheetName(Pilot pilot)
        {
            foreach (var kvp in pilotMap)
            {
                if (pilot == kvp.Value)
                {
                    return kvp.Key;
                }
            }
            return "";
        }

        public EventTypes GetEventType(string eventtypestring)
        {
            foreach (EventTypes eventType in Enum.GetValues(typeof(EventTypes)))
            {
                if (eventType.ToString().ToLower() == eventtypestring.ToLower())
                {
                    return eventType;
                }
            }

            return (EventTypes)(-1);
        }
        public void Save(string fileName)
        {
            IEnumerable<string> eventTypes = Enum.GetValues(typeof(EventTypes)).OfType<EventTypes>().Select(r => r.ToString());

            Dictionary<string, string> pilotNameMap = pilotMap.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Name);
            SheetFormat.Save(fileName, pilotNameMap, eventTypes);
        }

        public void SwapPilots(Race race, Pilot oldPilot, Pilot newPilot)
        {
            string oldPilotSheetName = GetPilotSheetName(oldPilot);
            string newPilotSheetName = GetPilotSheetName(newPilot);

            if (!string.IsNullOrEmpty(oldPilotSheetName) && !string.IsNullOrEmpty(newPilotSheetName))
            {
                SheetFormat.SwapPilots(race.Round.EventType.ToString(), race.RoundNumber - Offset, race.RaceNumber, oldPilotSheetName, newPilotSheetName);
            }
        }

        public void SyncRace(Race race)
        {
            if (SheetFormat == null)
                return;

            Round round = race.Round;

            string eventType = race.Round.EventType.ToString();
            int roundNumber = race.RoundNumber - Offset;

            string[] rows = SheetFormat.GetRaceNames(eventType, roundNumber, race.RaceNumber);
            if (rows == null)
                return;

            List<string> removed;
            if (!takenOut.TryGetValue(race.ID, out removed))
            {
                // Not one of the sheet's races, e.g. an extra one added to the round.
                if (rows.All(n => string.IsNullOrEmpty(n)))
                    return;

                removed = new List<string>();
            }

            string[] oldPilotSheetNames = rows.Where(n => SheetFormat.IsPilot(n)).ToArray();

            // Someone who isn't in the bracket has no name in the sheet, so they'd be left out of the race when it's next
            // made from the sheet. They take over the place of whoever they're in for, from here on.
            foreach (Pilot pilot in race.Pilots.Where(p => p != null && string.IsNullOrEmpty(GetPilotSheetName(race, p))))
            {
                string free = GetFreeSheetName(race, oldPilotSheetNames.Concat(removed));
                if (free == null)
                {
                    Logger.Sheets.Log(this, $"{race}: {pilot.Name} has no place in '{Name}'");
                    continue;
                }

                Logger.Sheets.Log(this, $"{race}: {pilot.Name} takes over '{free}' in '{Name}'");
                pilotMap[free] = pilot;
            }

            string[] newPilotSheetNames = race.Pilots.Where(p => p != null).Select(p => GetPilotSheetName(race, p)).Where(n => !string.IsNullOrEmpty(n)).ToArray();

            // foreach pilot that exists in the sheet, but not in the race.
            foreach (string name in oldPilotSheetNames.Except(newPilotSheetNames, SheetNameComparer.Instance))
            {
                SheetFormat.SwapPilots(eventType, roundNumber, race.RaceNumber, name, "");
                removed.Add(name);
                takenOut[race.ID] = removed;
            }

            // foreach pilot that doesn't exist in the sheet but does in the race
            foreach (string name in newPilotSheetNames.Except(oldPilotSheetNames, SheetNameComparer.Instance))
            {
                SheetFormat.SwapPilots(eventType, roundNumber, race.RaceNumber, "", name);
                removed.RemoveAll(n => SheetNameComparer.Instance.Equals(n, name));
            }
        }

        // A name for someone put into a race who hasn't one: that of a pilot they've replaced in it (fromRace), one no
        // pilot has ever had, or in the first round, where every pilot has a race, that of anyone left without one.
        private string GetFreeSheetName(Race race, IEnumerable<string> fromRace)
        {
            Race[] roundRaces = SheetFormatManager.RaceManager.GetRaces(race.Round).ToArray();

            IEnumerable<string> names = fromRace.Concat(SheetFormat.GetPilots().Where(n => !pilotMap.ContainsKey(n)));

            bool firstRound;
            lock (Rounds)
            {
                firstRound = Rounds.FirstOrDefault() == race.Round;
            }
            if (firstRound)
            {
                names = names.Concat(SheetFormat.GetFirstRoundPilots());
            }

            foreach (string name in names)
            {
                // Not that of a pilot who's only been moved to another race of the round.
                Pilot holder;
                if (!pilotMap.TryGetValue(name, out holder) || !roundRaces.Any(r => r.HasPilot(holder)))
                {
                    return name;
                }
            }
            return null;
        }

        // Returns a StandingsResult built from a standings table present in the sheet.
        // The sheet contains a block with a header "Standing N" followed by N result header columns.
        // Each subsequent row contains in the "Standing" column the pilot sheet name (callsign) and
        // in the following N columns the associated values.
        // Rows whose sheet name maps to a known pilot outside stagePilots are skipped, so leftover
        // rows for pilots no longer part of this stage don't show up in the table.
        public StandingsResult GetStandings(Pilot[] stagePilots)
        {
            try
            {
                int totalRows, totalCols;
                SheetFormat.GetSize(out totalRows, out totalCols);

                FindStandingsColumn(totalCols, out int standingCol, out int nCols);

                if (standingCol == 0 || nCols <= 0)
                {
                    // No standings block found.
                    return new StandingsResult { Headings = null, Rows = Array.Empty<StandingsRow>() };
                }

                string[] headings = new string[nCols];
                for (int j = 1; j <= nCols; j++)
                {
                    headings[j - 1] = SheetFormat.GetCellText(1, standingCol + j) ?? "";
                }

                HashSet<Guid> stageIds = stagePilots != null && stagePilots.Any()
                    ? stagePilots.Select(p => p.ID).ToHashSet()
                    : null;

                var rows = new List<StandingsRow>();

                for (int r = 2; r <= totalRows; r++)
                {
                    string sheetName = SheetFormat.GetCellText(r, standingCol)?.Trim();
                    if (string.IsNullOrEmpty(sheetName))
                        continue;

                    GetPilotMapped(sheetName, out Pilot pilot);

                    // A row that resolves to a pilot known to be outside this stage is stale sheet data - skip it.
                    if (pilot != null && stageIds != null && !stageIds.Contains(pilot.ID))
                        continue;

                    string[] values = new string[nCols];
                    for (int j = 1; j <= nCols; j++)
                    {
                        values[j - 1] = SheetFormat.GetCellText(r, standingCol + j) ?? "";
                    }

                    rows.Add(new StandingsRow
                    {
                        Name = pilot != null ? pilot.Name : sheetName,
                        PilotId = pilot?.ID,
                        Values = values
                    });
                }

                return new StandingsResult { Headings = headings, Rows = rows.ToArray() };
            }
            catch
            {
                return new StandingsResult { Headings = null, Rows = Array.Empty<StandingsRow>() };
            }
        }

        // Locates the "Standing"/"Standings" header cell in row 1 and works out how many result
        // columns follow it: either an explicit "Standing N" count, or - if no number is given -
        // by counting contiguous non-empty header cells after it.
        private void FindStandingsColumn(int totalCols, out int standingCol, out int columnCount)
        {
            standingCol = 0;
            columnCount = 0;

            for (int c = 1; c <= totalCols; c++)
            {
                string header = SheetFormat.GetCellText(1, c)?.Trim();
                if (string.IsNullOrEmpty(header)) continue;
                if (!header.StartsWith("standing", StringComparison.OrdinalIgnoreCase)) continue;

                standingCol = c;

                string[] parts = header.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out int parsed))
                {
                    columnCount = parsed;
                    return;
                }

                int count = 0;
                for (int k = c + 1; k <= totalCols; k++)
                {
                    string h = SheetFormat.GetCellText(1, k)?.Trim();
                    if (string.IsNullOrEmpty(h)) break;
                    count++;
                }
                columnCount = count;
                return;
            }
        }
    }
}
