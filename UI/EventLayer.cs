using Composition.Input;
using Composition.Layers;
using Composition.Nodes;
using ExternalData;
using Microsoft.Xna.Framework;
using Timing.Velocidrone;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using RaceLib;
using Sound;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tools;
using UI.Nodes;
using UI.Video;
using Webb;
using System.IO;
using UI.Nodes.Rounds;
using Composition;

namespace UI
{
    public class EventLayer : CompositorLayer, IRaceControl
    {
        public EventManager EventManager { get; private set; }

        public ControlButtonsNode ControlButtons { get; private set; }

        protected VideoManager videoManager;

        protected PilotListNode pilotList;
        public MenuButton MenuButton { get; private set; }

        public SoundManager SoundManager { get; private set; }

        private Node mainContainer;
        private AnimatedRelativeNode leftContainer;
        private AnimatedRelativeNode centreContainer;

        protected EventWebServer eventWebServer;

        public ChannelsGridNode ChannelsGridNode { get; private set; }
        public RoundsNode RoundsNode { get; private set; }

        public TracksideTabbedMultiNode TabbedMultiNode { get; private set; }

        protected SceneManagerNode sceneManagerNode;

        private RaceStartNode raceStartNode;

        private TopBarNode topBar;
        private AspectNode centralAspectNode;
        private AnimatedNode rightBar;
        protected TabButtonsNode tabButtonsNode;
        private TextButtonNode pilotListButton;

        private float rightBarWidth = 0.035f;
        private float leftContainerWidth = 0.15f;

        private bool showPilotList;

        private ExternalData.RemoteNotifier RemoteNotifier;
        private ExternalData.ExtensionNotifier ExtensionNotifier;
        private WorkQueue workQueueStartStopRace;

        private SystemStatusNode systemStatusNode;
        
        private DateTime videoCheckEnd;
        private bool hasReportedNoVideo;

        public KeyboardShortcuts KeyMapper { get; private set; }

        public OBSRemoteControlManager OBSRemoteControlManager { get; private set; }

        public AutoRunner AutoRunner { get; private set; }

        public AutoCrashOut AutoCrashOut { get { return ChannelsGridNode.AutoCrashOut; } }


        public Profile Profile
        {
            get
            {
                return EventManager.Profile;
            }
        }

        public GlobalInterceptKeys GlobalInterceptKeys { get; private set; }

        public EventLayer(BaseGame game, GraphicsDevice graphicsDevice, EventManager eventManager, PlatformTools platformTools)
            : base(graphicsDevice)
        {

            try
            {
                Theme.Initialise(GraphicsDevice, platformTools.WorkingDirectory, ApplicationProfileSettings.Instance.Theme);
            }
            catch (Exception ex) 
            {
                Logger.UI.LogException(this, ex);
            }

            DirectoryInfo eventDirectory = new DirectoryInfo(Path.Combine(ApplicationProfileSettings.Instance.EventStorageDirectory.FullName, eventManager.Event.ID.ToString()));

            workQueueStartStopRace = new WorkQueue("Event Layer - Start Stop Race");

            showPilotList = true;

            EventManager = eventManager;
            EventManager.SetChannelColors(Theme.Current.ChannelColors.XNA());

            RaceStringFormatter.Instance.EventTypePractice = Translator.Get("EventTypes.Practice", "Practice");
            RaceStringFormatter.Instance.EventTypeTimeTrial = Translator.Get("EventTypes.TimeTrial", "Time Trial");
            RaceStringFormatter.Instance.EventTypeRace = Translator.Get("EventTypes.Race", "Race");
            RaceStringFormatter.Instance.EventTypeFreestyle = Translator.Get("EventTypes.Freestyle", "Freestyle");
            RaceStringFormatter.Instance.EventTypeEndurance = Translator.Get("EventTypes.Enduro", "Endurance");
            RaceStringFormatter.Instance.EventTypeCasualPractice = Translator.Get("EventTypes.CasualPractice", "Casual Practice");
            RaceStringFormatter.Instance.EventTypeGame = Translator.Get("EventTypes.Game", "Game");
            RaceStringFormatter.Instance.EventTypeTraining = Translator.Get("EventTypes.Training", "Training");
            RaceStringFormatter.Instance.Round = Translator.Get("Label.Round", "Round");

            EventManager.RaceManager.RemainingTimesToAnnounce = ApplicationProfileSettings.Instance.RemainingSecondsToAnnounce;
            EventManager.RoundManager.LuaFormatManager.ScriptTimeout = TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.LuaScriptTimeoutSeconds);

            // Init the videos into the video directories.
            VideoManagerFactory.Init(eventDirectory.FullName, eventManager.Profile);

            videoManager = VideoManagerFactory.CreateVideoManager();
            videoManager.AutoPause = true;
            videoManager.IsReviewPC = eventManager.MultiPC.IsReviewPC;
            videoManager.JoinsRecordings = true;

            VideoEventManager videoEventManager = EventManager as VideoEventManager;
            if (videoEventManager != null)
            {
                videoEventManager.VideoManager = videoManager;
            }

            SoundManager = new SoundManager(EventManager, eventManager.Profile);
            SoundManager.MuteTTS = !ApplicationProfileSettings.Instance.TextToSpeech;
            SoundManager.SillyNameChance = ApplicationProfileSettings.Instance.SillyNameChance;
            SoundManager.Units = ApplicationProfileSettings.Instance.Units;
            SoundManager.PilotAnnounceTime = TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.PilotProfileHoldLengthSeconds);
            SoundManager.SpotterMode = ApplicationProfileSettings.Instance.AnnounceSpotters;

            KeyMapper = KeyboardShortcuts.Read(Profile);

            EventManager.RaceManager.TimingSystemManager.OnConnected += (int count) =>
            {
                SoundManager.TimingSystemsConnected(count);
            };

            EventManager.RaceManager.TimingSystemManager.OnDisconnected += () =>
            {
                SoundManager.TimingSystemDisconnected();
            };

            EventManager.RaceManager.TimingSystemManager.OnRestartFailed += (timingSystem) =>
            {
                SoundManager.TimingSystemDisconnected();
                PopupOutsideRace(timingSystem.Name + " dropped out while timing. It was connected again at " + DateTime.Now.ToString("HH:mm:ss") + ", but couldn't be started straight away. Check for missing laps.");
            };

            // Always while a race is being started, so it's left until after.
            SoundManager.OnStartNotAnnounced += () =>
            {
                string message = "The start of the race at " + DateTime.Now.ToString("HH:mm:ss") + " couldn't be announced, as the PC's voice isn't working. Check its sound output.";
                PlatformTools.Invoke(() => { messagesAfterRace.Add(message); });
            };

            EventManager.RaceManager.TimingSystemManager.RaceStartRequest += () =>
            {
                PlatformTools.Invoke(() =>
                {
                    Logger.UI.Log(this, "ELRS race control", "Start requested", Logger.LogType.Notice);
                    StartRaceWithVideoCheck();
                });
            };

            EventManager.RaceManager.TimingSystemManager.RaceStopRequest += () =>
            {
                PlatformTools.Invoke(() =>
                {
                    Logger.UI.Log(this, "ELRS race control", "Stop requested", Logger.LogType.Notice);
                    if (EventManager.RaceManager.RaceRunning || EventManager.RaceManager.PreRaceStartDelay)
                    {
                        StopRace();
                    }
                });
            };

            EventManager.RaceManager.OnRaceTimeRemaining += (r, t) =>
            {
                SoundManager.TimeRemaining(r, t);
            };

            EventManager.RaceManager.OnRacePreStart += (r) =>
            {
                // Update the control buttons to to show cancel etc.
                ControlButtons.UpdateControlButtons();
            };

            EventManager.RaceManager.OnRaceTimesUp += (r) =>
            {
                SoundManager.TimesUp(r);
                OBSRemoteControlManager.Trigger(OBSRemoteControlManager.Triggers.TimesUp);
            };

            EventManager.RaceManager.OnRaceChanged += (r) =>
            {
                if (r != null)
                {
                    TabbedMultiNode.ShowLive();
                }
            };

            EventManager.OnPilotRefresh += OnPilotRefresh;
            EventManager.MultiPC.OnMessage += MultiPC_OnMessage;

            topBar = new TopBarNode();
            topBar.RelativeBounds = new RectangleF(0, 0, 1, 0.13f); 
            Root.AddChild(topBar);

            rightBar = new AnimatedNode();
            rightBar.SetAnimationTime(TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.ReOrderAnimationSeconds));

            centralAspectNode = new AspectNode();
            centralAspectNode.SetAspectRatio(16, 9);
            centralAspectNode.Alignment = RectangleAlignment.TopLeft;
            centralAspectNode.RelativeBounds = new RectangleF(0, 0, 1 - rightBarWidth, 1);
            Root.AddChild(centralAspectNode);
            Root.AddChild(rightBar);

            ColorNode rightSideColor = new ColorNode(Theme.Current.RightControls.Background);
            rightBar.AddChild(rightSideColor);
                        
            mainContainer = new Node();
            mainContainer.RelativeBounds = new RectangleF(0, topBar.RelativeBounds.Bottom, 1, 1 - topBar.RelativeBounds.Bottom);
            centralAspectNode.AddChild(mainContainer);

            leftContainer = new AnimatedRelativeNode();
            ColorNode leftBg = new ColorNode(Theme.Current.LeftPilotList.Background);
            leftContainer.AddChild(leftBg);

            pilotList = new PilotListNode(EventManager);
            leftContainer.AddChild(pilotList);

            pilotList.OnPilotClick += PilotList_OnPilotClick;
            pilotList.OnPilotChannelClick += PilotList_OnPilotChannelClick;
            pilotList.OnTakePhoto += TakePhoto;
            pilotList.CanTakePhoto = () => TabbedMultiNode != null && TabbedMultiNode.PhotoBoothAvailable;

            centreContainer = new AnimatedRelativeNode();
            mainContainer.AddChild(centreContainer);
            mainContainer.AddChild(leftContainer);

            Node.SplitHorizontally(leftContainer, centreContainer, leftContainerWidth);

            AutoRunner = CreateAutoRunner();

            ChannelsGridNode = new ChannelsGridNode(EventManager, videoManager);
            sceneManagerNode = CreateSceneManagerNode(EventManager, videoManager, ChannelsGridNode, topBar, AutoRunner);
            sceneManagerNode.OnSceneChange += SceneManagerNode_OnSceneChange;
            sceneManagerNode.OnVideoSettingsChange += LoadVideo;

            RoundsNode = new RoundsNode(EventManager);

            tabButtonsNode = new TabButtonsNode(Theme.Current.Tabs.Background, Theme.Current.Tabs.Foreground, Theme.Current.Hover.XNA, Theme.Current.Tabs.Text.XNA);
            pilotListButton = tabButtonsNode.AddTab("Pilots");
            pilotListButton.OnClick += TogglePilotList;
            OnPilotRefresh();

            TabbedMultiNode = CreateTabNode();
            TabbedMultiNode.OnTabChange += OnTabChange;
            centreContainer.AddChild(TabbedMultiNode);

            TabbedMultiNode.PhotoBooth.OnNewPhoto += (p) =>
            {
                pilotList.RebuildList();
            };

            topBar.Init(EventManager, TabbedMultiNode.ReplayNode);
            topBar.TabContainer.AddChild(tabButtonsNode);
            TabbedMultiNode.Init(platformTools);

            ControlButtons = new ControlButtonsNode(EventManager, ChannelsGridNode, TabbedMultiNode, AutoRunner);
            ControlButtons.RelativeBounds = new RectangleF(0, 0.0f, 1, 1);
            rightBar.AddChild(ControlButtons);

            ControlButtons.StartButton.OnClick += (mie) => { StartRaceWithVideoCheck(); };
            ControlButtons.StopButton.OnClick += (mie) => { StopRace(); };
            ControlButtons.EmergencyButton.OnClick += (mie) => { EmergencyStop(); };
            ControlButtons.ClearButton.OnClick += (mie) => { Clear(); };
            ControlButtons.NextButton.OnClick += NextButton_OnClick;
            ControlButtons.ResumeButton.OnClick += (mie) => { ResumeRace(); };
            ControlButtons.ResetButton.OnClick += (mie) => 
            {
                Popuper.PopupConfirmation("Confirm Reset Race", EventManager.RaceManager.ResetRace);
            };
            ControlButtons.WormButton.OnClick += (mie) =>
            {
                sceneManagerNode.ToggleWorm();
            };

            ControlButtons.PasteClipboard.OnClick += (mie) =>
            {
                var lines = PlatformTools.Clipboard.GetLines();
                EventManager.AddPilotsFromLines(lines);
            };

            ControlButtons.CopyResultsClipboard.OnClick += (mie) =>
            {
                PlatformTools.Clipboard.SetText(EventManager.GetResultsText(ApplicationProfileSettings.Instance.Units, ApplicationProfileSettings.Instance.ExportDecimalPlaces).ToTSV());
            };

            IRaceControl raceControl = null;
            if (ApplicationProfileSettings.Instance.HTTPServerRaceControl)
            {
                raceControl = this;
            }

            eventWebServer = new EventWebServer(EventManager, SoundManager, raceControl, Theme.Current.ChannelColors, ApplicationProfileSettings.Instance.EventStorageDirectory.FullName);

            if (ApplicationProfileSettings.Instance.HTTPServer)
            {
                eventWebServer.Start();
            }

            MenuButton = CreateMenuButton();
            MenuButton.RelativeBounds = new RectangleF(0.7f, 0, 0.3f, 0.03f);
            MenuButton.ImageNode.Tint = Theme.Current.RightControls.Text.XNA;
            rightBar.AddChild(MenuButton);


            MenuButton.BackToEventSelector += BackToEventSelector;
            MenuButton.ChannelsChanged += () =>
            {
                if (LayerStack.Game is UI.BaseGame)
                {
                    ((UI.BaseGame)LayerStack.Game).Restart(eventManager.Event);
                }
            };

            MenuButton.TimingChanged += () =>
            {
                systemStatusNode.SetupStatuses(EventManager.RaceManager.TimingSystemManager, videoManager, SoundManager, OBSRemoteControlManager, sceneManagerNode.SubtitleNode, EventManager.MultiPC);
            };

            MenuButton.VideoSettingsExited += (bool changed) =>
            {
                LoadVideo();

                if (EventManager.RaceManager.CurrentRace != null)
                {
                    Race race = EventManager.RaceManager.CurrentRace;
                    EventManager.RaceManager.ClearRace();
                    EventManager.RaceManager.SetRace(race);
                }
                sceneManagerNode.SetScene(sceneManagerNode.Scene, true);
            };
            MenuButton.ProfileSettingsSaved += () =>
            {
                TabbedMultiNode?.UpdateTabsVisible();
            };
            MenuButton.EventEditor += EventEditor;
            MenuButton.DataDeleted += () =>
            {
                pilotList.RebuildList();
                RoundsNode.Refresh();
            };

            MenuButton.Restart += (e) =>
            {
                ConfirmLeaveRace("Reload the event", () =>
                {
                    if (LayerStack.Game is UI.BaseGame)
                    {
                        ((UI.BaseGame)LayerStack.Game).Restart(e);
                    }
                });
            };

            MenuButton.OBSRemoteConfigSaved += ReloadOBSRemoteControl;
            MenuButton.AutoRunnerConfigsSaved += ReloadAutoRunnerConfig;

            float width = 0.95f;

            systemStatusNode = new SystemStatusNode();
            systemStatusNode.SetupStatuses(EventManager.RaceManager.TimingSystemManager, videoManager, SoundManager, OBSRemoteControlManager, sceneManagerNode.SubtitleNode, EventManager.MultiPC);
            systemStatusNode.RelativeBounds = new RectangleF((1 - width) / 2, MenuButton.RelativeBounds.Bottom + 0.01f, width, 1);
            rightSideColor.AddChild(systemStatusNode);

            ChannelsGridNode.OnChannelNodeCloseClick += (ChannelNodeBase cn) =>
            {
                if (cn.Pilot != null)
                {
                    TogglePilot(cn.Pilot);
                }
                else
                {
                    cn.Visible = false;
                }
            };

            // Velocidrone gate display: show gate on pilot screens when Velocidrone timer is in use
            var vdTiming = EventManager.RaceManager.TimingSystemManager.TimingSystems.OfType<VelocidroneTimingSystem>().FirstOrDefault();
            if (vdTiming != null)
            {
                vdTiming.OnGatePassed += (frequency, gate, lap, timeSec) =>
                {
                    var race = EventManager.RaceManager.CurrentRace;
                    if (race == null) return;
                    var pc = race.GetPilotChannel(frequency);
                    if (pc?.Pilot == null) return;
                    var channelNode = ChannelsGridNode.GetChannelNode(pc.Pilot);
                    if (channelNode != null)
                    {
                        void UpdateGate()
                        {
                            channelNode.SetVelocidroneGate(gate, lap);
                            RequestRedraw();
                        }
                        if (PlatformTools != null)
                            PlatformTools.Invoke(UpdateGate);
                        else
                            UpdateGate();
                    }
                };
                Tools.Logger.TimingLog.Log(this, "Velocidrone gate display enabled", Tools.Logger.LogType.Notice);
            }

            EventManager.RaceManager.OnRaceEnd += ClearVelocidroneGateDisplays;

            videoManager.OnRecordingProblem += PopupOutsideRace;
            EventManager.RaceManager.OnRaceEnd += (r) => PopupMessagesAfterRace();
            EventManager.RaceManager.OnRaceCancelled += (r, failure) => PopupMessagesAfterRace();
            EventManager.RaceManager.OnRaceChanged += (r) => ClearVelocidroneGateDisplays(r);

            RequestRedraw();

            ControlButtons.UpdateControlButtons();

            // ExtensionMode supersedes the legacy RemoteNotifier — running both at
            // once would produce duplicate, conflicting traffic on the same URL/port.
            switch (ApplicationProfileSettings.Instance.Notifier)
            {
                case ApplicationProfileSettings.NotificationTypes.LegacyMode:
                    RemoteNotifier = new RemoteNotifier(EventManager, ApplicationProfileSettings.Instance.NotificationURL, ApplicationProfileSettings.Instance.NotificationSerialPort);
                    break;
                case ApplicationProfileSettings.NotificationTypes.ExtensionMode:
                    ExtensionNotifier = new ExtensionNotifier(
                    EventManager,
                    ApplicationProfileSettings.Instance.NotificationURL,
                    ApplicationProfileSettings.Instance.NotificationSerialPort,
                    Profile,
                    ApplicationProfileSettings.Instance.EventStorageDirectory.FullName,
                    ApplicationProfileSettings.Instance.ShownDecimalPlaces);
                    break;
            }

            ReloadOBSRemoteControl();

            SoundManager.OnHighlightPilot += sceneManagerNode.FullScreen;

            GlobalInterceptKeys = GlobalInterceptKeys.Instance;

            if (GlobalInterceptKeys != null)
            {
                ShortcutKey[] globals = new ShortcutKey[] { KeyMapper.GlobalCopyResults, KeyMapper.GlobalStartStopRace, KeyMapper.GlobalNextRace, KeyMapper.GlobalPrevRace };
                GlobalInterceptKeys.AddListen(globals.GetKeys().Distinct());
                GlobalInterceptKeys.OnKeyPress += GlobalInterceptKeys_OnChange;
            }

            eventManager.RaceManager.OnHitPackLimit += RaceManager_OnHitPackLimit;

            if (eventManager.RaceManager.TimingSystemManager.HasDummyTiming)
            {
                Popuper.PopupMessage("Warning / Reminder: Dummy timer is active");
            }

            raceStartNode = new RaceStartNode();
            Root.AddChild(raceStartNode);

            EventManager.RaceManager.OnRaceStart += (race) =>
            {
                if (ApplicationProfileSettings.Instance.ShowRaceStartGraphic)
                {
                    raceStartNode.Show();
                }
            };
        }

        private void RaceManager_OnHitPackLimit(Pilot pilot, int packCount)
        {
            int limit = EventManager.Event.PackLimit;

            Popuper.PopupCombinedMessage(pilot.Name + " has hit the pack limit of " + limit);
        }

        private void MultiPC_OnMessage(string message)
        {
            PlatformTools.Invoke(() =>
            {
                Popuper.PopupCombinedMessage(message);
            });
        }

        private void ClearVelocidroneGateDisplays(Race race)
        {
            foreach (var cn in ChannelsGridNode.ChannelNodes)
                cn.ClearVelocidroneGate();
        }

        protected virtual AutoRunner CreateAutoRunner()
        {
            return new AutoRunner(this);
        }

        protected virtual SceneManagerNode CreateSceneManagerNode(EventManager eventManager, VideoManager videoManager, ChannelsGridNode channelsGridNode, TopBarNode topBarNode, AutoRunner autoRunner)
        {
            return new SceneManagerNode(eventManager, videoManager, channelsGridNode, topBarNode, autoRunner, SoundManager);
        }

        protected virtual MenuButton CreateMenuButton()
        {
            return new MenuButton(Profile, EventManager, videoManager, SoundManager, eventWebServer, TabbedMultiNode, KeyMapper, Theme.Current.Hover.XNA, Theme.Current.RightControls.Text.XNA);
        }

        protected virtual void EventEditor()
        {
            // Multi-PC review: a review PC doesn't save the event.
            if (EventManager.MultiPC.IsReviewPC)
            {
                Popuper.PopupMessage("This PC opened the event to review races. Change the event settings on the PC running the event.");
                return;
            }

            EventEditor editor = new EventEditor(EventManager.Event);
            ShowEventEditor(editor);
        }

        protected void ShowEventEditor(EventEditor editor)
        {
            LayerStack.GetLayer<PopupLayer>().Popup(editor);

            editor.OnOK += (e) =>
            {
                SimpleEvent simpleEvent = editor.Objects.FirstOrDefault();
                if (simpleEvent == null)
                    return;

                using (IDatabase db = DatabaseFactory.Open(EventManager.EventId))
                {
                    ReflectionTools.Copy(simpleEvent, EventManager.Event);
                    db.Update(EventManager.Event);
                }

                topBar.UpdateDetails();
                pilotList.RebuildList();
                ControlButtons.UpdateControlButtons();
                EventManager.LapRecordManager.UpdateAll();
            };
        }

        public virtual TracksideTabbedMultiNode CreateTabNode()
        {
            return new TracksideTabbedMultiNode(EventManager, videoManager, SoundManager, RoundsNode, sceneManagerNode, tabButtonsNode, KeyMapper);
        }

        private void TakePhoto(MouseInputEvent mie, Pilot p)
        {
            TabbedMultiNode.PhotoBooth.SetPilot(p);
            TabbedMultiNode.ShowPhotoBooth(mie);
        }

        private void PilotList_OnPilotChannelClick(MouseInputEvent mie, Pilot p)
        {
            MouseMenu mm = new MouseMenu(LayerStack.GetLayer<MenuLayer>());

            if (EventManager.Channels.Length > 8)
            {
                int g = 1;
                foreach (var cg in EventManager.Channels.GetChannelGroups())
                {
                    string name = "Channel Group " + g + " (" + string.Join(", ", cg.Select(c => c.UIDisplayName)) + ")";

                    MouseMenu subMemnu = mm.AddSubmenu(name);
                    foreach (Channel c in cg)
                    {
                        subMemnu.AddItem(c.ToString(), () => { EventManager.SetPilotChannel(p, c); });
                    }
                    g++;
                }
            }
            else
            {
                foreach (Channel c in EventManager.Channels)
                {
                    mm.AddItem(c.ToString(), () => { EventManager.SetPilotChannel(p, c); });
                }
            }

            mm.Show(mie);

            RequestLayout();
        }

        private void PilotList_OnPilotClick(MouseInputEvent mouseInputEvent, Pilot pilot)
        {
            if (TabbedMultiNode.IsOnPhotoBooth)
            {
                TabbedMultiNode.PhotoBooth.SetPilot(pilot);
                return;
            }

            var dl = LayerStack.GetLayer<DragLayer>();
            if (dl != null && dl.IsDragging)
            {
                return;
            }

            if (mouseInputEvent.Button == MouseButtons.Left && mouseInputEvent.ButtonState == ButtonStates.Released)
            {
                TogglePilot(pilot);
                pilotList.UpdatePilotChannel(pilot);
            }
        }

        private void OnPilotRefresh()
        {
            if (pilotListButton != null)
            {
                pilotListButton.Text = EventManager.Event.PilotCount + " " + Translator.Get("Label.Pilots", "Pilots");
            }
        }

        private void ReloadAutoRunnerConfig()
        {
            AutoRunner.LoadConfig(Profile);
        }

        private void NextButton_OnClick(MouseInputEvent mie)
        {
            if (EventManager.RaceManager.CurrentRace == null)
            {
                Race lastRace = EventManager.RaceManager.LastFinishedRace();
                if (lastRace != null) 
                {
                    EventManager.RaceManager.SetRace(lastRace);
                    return;
                }
            }

            // If we didn't find the last finished race, just do next race.
            NextRace(true);
        }

        public bool IsDisposed { get; private set; }

        public override void Dispose()
        {
            IsDisposed = true;

            // Not for a race to start with the event closing.
            EventManager.RaceManager.CallOffRaceStart();

            EventManager.MultiPC.OnMessage -= MultiPC_OnMessage;

            SoundManager.Dispose();
            EventManager.Dispose();
            workQueueStartStopRace.Dispose();
            videoManager.Dispose();
            sceneManagerNode.Dispose();

            eventWebServer?.Stop();
            RemoteNotifier?.Dispose();
            ExtensionNotifier?.Dispose();

            OBSRemoteControlManager?.Dispose();

            eventWebServer?.Dispose();
            GlobalInterceptKeys?.Reset();

            base.Dispose();
        }

        // Set if the app was started again to go back to this event, as the graphics driver had stopped.
        public ReopenInfo Reopened { get; set; }

        public void FinalSetup()
        {
            bool recoveredRace = false;
            Race toRecover = EventManager.RaceManager.GetRaceToRecover();

            // On a review PC a running race is being run by another PC.
            if (toRecover != null && EventManager.RaceManager.TimingSystemManager.TimingSystemCount > 0 && !EventManager.MultiPC.IsReviewPC)
            {
                if (Reopened != null && Reopened.Race == toRecover.ID)
                {
                    // It's still being flown, so without asking.
                    Task.Run(() => RecoverRaceAfterReopening(toRecover));
                }
                else
                {
                    Popuper.PopupConfirmation("Recover race?", () =>
                    {
                        recoveredRace = RecoverRace(toRecover);
                    });
                }
            }

            // It's still being flown. Not PopupOutsideRace for what there is to say, as the race hasn't been resumed yet.
            bool resuming = Reopened != null && toRecover != null && Reopened.Race == toRecover.ID;

            if (Reopened != null)
            {
                string message = "The graphics driver stopped at " + Reopened.Stopped.ToString("HH:mm:ss") + ", so the app was started again.";
                if (Reopened.Race != Guid.Empty)
                {
                    message += "\nLaps finished between then and about " + DateTime.Now.ToString("HH:mm:ss") + " weren't timed and need adding by hand.";
                    if (videoManager.VideoConfigs.Any(vc => vc.RecordVideoForReplays))
                    {
                        message += " The video from before is kept, and put back together with the rest after the race.";
                    }
                }

                if (resuming)
                {
                    messagesAfterRace.Add(message);
                }
                else
                {
                    Popuper.PopupCombinedMessage(message);
                }
            }

            if (!resuming)
            {
                WarnRecordingTime();
            }

            if (!recoveredRace)
            {
                Clear();
                TabbedMultiNode.Snap();
            }
        }
        private void ReloadOBSRemoteControl()
        {
            OBSRemoteControlManager?.Dispose();
            OBSRemoteControlManager = new OBSRemoteControlManager(sceneManagerNode, TabbedMultiNode, EventManager);

            systemStatusNode.SetupStatuses(EventManager.RaceManager.TimingSystemManager, videoManager, SoundManager, OBSRemoteControlManager, sceneManagerNode.SubtitleNode, EventManager.MultiPC);
        }

        public void ResumeRace()
        {
            Race race = EventManager.RaceManager.CurrentRace;
            if (race != null && race.Ended)
            {
                RecoverRace(race);
            }
        }

        public void NextRace(bool unfinishedOnly)
        {
            EventManager.RaceManager.NextRace(unfinishedOnly);
        }

        // Waits for the timing system, which takes a few seconds to connect after the app starts.
        private void RecoverRaceAfterReopening(Race toRecover)
        {
            try
            {
                DateTime timeout = DateTime.Now + TimeSpan.FromSeconds(60);
                while (!EventManager.RaceManager.TimingSystemManager.PrimeSystems.All(t => t.Connected) && DateTime.Now < timeout)
                {
                    if (IsDisposed)
                        return;
                    Thread.Sleep(200);
                }

                PlatformTools.Invoke(() =>
                {
                    if (IsDisposed || EventManager.RaceManager.RaceRunning)
                        return;

                    Logger.RaceLog.Log(this, "Resuming the race that was running when the graphics driver stopped", toRecover);
                    if (!RecoverRace(toRecover))
                    {
                        Popuper.PopupConfirmation("The timing system isn't ready to carry on with the race.\nRecover race?", () =>
                        {
                            RecoverRace(toRecover);
                        });
                    }
                });
            }
            catch (Exception e)
            {
                Logger.RaceLog.LogException(this, e);
            }
        }

        // A race is recorded from when it's started, so one carried on with after it had ended, or after the app was closed
        // part way through, wasn't recorded any further.
        private void CarryOnRecording(Race race)
        {
            Task.Run(() =>
            {
                // Pilots' cameras are only recorded once they're on the screen. Those that aren't by then won't be.
                DateTime timeout = DateTime.Now + TimeSpan.FromSeconds(3);
                while (!videoManager.IsReadyToRecord() && DateTime.Now < timeout)
                {
                    Thread.Sleep(50);
                }

                if (!IsDisposed && race == EventManager.RaceManager.CurrentRace && race.Running)
                {
                    videoManager.StartRecording(race, true);
                }
            });
        }

        // The graphics driver has stopped, and the app is about to be ended and started again: finishes the recordings.
        // Returns the race that's running, if one is, which is left running.
        public Guid PrepareToReopen()
        {
            EventManager.RaceManager.CallOffRaceStart();

            videoManager.FinishRecordings(TimeSpan.FromSeconds(10));

            Race race = EventManager.RaceManager.CurrentRace;
            return race != null && race.Running ? race.ID : Guid.Empty;
        }

        // How little time left to record in to warn about, each once.
        private static readonly TimeSpan[] recordingTimeWarnings = new TimeSpan[] { TimeSpan.FromHours(3), TimeSpan.FromHours(1), TimeSpan.FromMinutes(20) };
        private TimeSpan recordingTimeWarned = TimeSpan.MaxValue;

        private void WarnRecordingTime()
        {
            // It doesn't record.
            if (EventManager.MultiPC.IsReviewPC)
                return;

            TimeSpan? left = videoManager.GetRecordingTimeLeft();
            if (left == null)
                return;

            TimeSpan warning = recordingTimeWarnings.Where(t => left < t).DefaultIfEmpty(TimeSpan.MaxValue).Min();
            if (warning >= recordingTimeWarned)
                return;

            recordingTimeWarned = warning;

            string time = left < TimeSpan.FromMinutes(100) ? (int)left.Value.TotalMinutes + " minutes" : left.Value.TotalHours.ToString("0.0") + " hours";
            Popuper.PopupCombinedMessage("There's only room on the disk for about " + time + " more video. Recording stops when it's almost full.");
        }

        private readonly List<string> messagesAfterRace = new List<string>();

        // A popup takes over the mouse and the keyboard, stopping the race included, so one that comes up during a race is
        // left until it's over.
        public void PopupOutsideRace(string message)
        {
            PlatformTools.Invoke(() =>
            {
                if (EventManager.RaceManager.RaceRunning || EventManager.RaceManager.PreRaceStartDelay)
                {
                    messagesAfterRace.Add(message);
                }
                else
                {
                    Popuper.PopupCombinedMessage(message);
                }
            });
        }

        private void PopupMessagesAfterRace()
        {
            PlatformTools.Invoke(() =>
            {
                if (IsDisposed)
                    return;

                foreach (string message in messagesAfterRace.Distinct())
                {
                    Popuper.PopupCombinedMessage(message);
                }
                messagesAfterRace.Clear();

                WarnRecordingTime();
            });
        }

        private bool RecoverRace(Race toRecover)
        {
            bool recoveredRace = EventManager.RaceManager.ResumeRace(toRecover);
            if (recoveredRace)
            {
                CarryOnRecording(toRecover);
            }

            if (recoveredRace && ApplicationProfileSettings.Instance.AutoHideShowPilotList)
            {
                ShowPilotList(false);
                TabbedMultiNode.ShowLive();
                TabbedMultiNode.Snap();
                sceneManagerNode.SetScene(SceneManagerNode.Scenes.Race);
                sceneManagerNode.Snap();
                RequestLayout();
                ControlButtons.UpdateControlButtons();
            }
            return recoveredRace;
        }

        public virtual void LoadVideo()
        {
            using (AutoResetEvent waiter = new AutoResetEvent(false))
            {
                Race current = EventManager.RaceManager.CurrentRace;
                EventManager.RaceManager.ClearRace();

                videoManager.LoadCreateDevices((fs) =>
                {
                    ChannelsGridNode.InitVideoTimingSystems();
                    ChannelsGridNode.FillChannelNodes();

                    sceneManagerNode.SetupCams();
                    systemStatusNode.SetupStatuses(EventManager.RaceManager.TimingSystemManager, videoManager, SoundManager, OBSRemoteControlManager, sceneManagerNode.SubtitleNode, EventManager.MultiPC);

                    if (current != null)
                    {
                        EventManager.RaceManager.SetRace(current);
                    }

                    // Disposed already if the wait below gave up.
                    try
                    {
                        waiter.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });

                // The callback comes from the video worker thread once every device has been opened. Not waited for
                // forever: on the UI thread (after the video settings close) that would freeze the whole app.
                if (!waiter.WaitOne(TimeSpan.FromSeconds(60)))
                {
                    Logger.VideoLog.Log(this, "Loading the video devices took more than 60 s. Carrying on without them.");
                }
            }

            // The video settings say whether the Photo Booth has a camera. This leaves its tab if it no longer has.
            TabbedMultiNode.UpdatePhotoBoothVisible();

            if (TabbedMultiNode.IsOnPhotoBooth)
            {
                TabbedMultiNode.PhotoBooth.Clean();
                TabbedMultiNode.ShowPhotoBooth(null);
            }
        }

        public void VideoCheckFileCount()
        {
            videoManager?.CheckFileCount();
        }

        // The voice takes a sixth of a second to set up. That's done once this layer is in the layer stack, as a loading
        // step of its own, where it was done as the layer was added and held that up. The event's first frame is its
        // slowest to draw, and the window's thread gets on with that in the meantime.
        public void SetupSpeaker()
        {
            if (SoundManager != null)
            {
                SoundManager.SetupSpeaker(PlatformTools, ApplicationProfileSettings.Instance.Voice, ApplicationProfileSettings.Instance.TextToSpeechVolume);
            }
        }

        public override void SetLayerStack(LayerStack layerStack)
        {
            base.SetLayerStack(layerStack);
            UpdateCrop(ApplicationProfileSettings.Instance.CropContent16by9);

            EventSelectorLayer eventSelectorLayer = LayerStack.GetLayer<EventSelectorLayer>();
            if (eventSelectorLayer != null)
            {
                eventSelectorLayer.Dispose();
            }
        }

        public void UpdateCrop(bool crop)
        {
            centralAspectNode.KeepAspectRatio = crop;

            //Move stuff around for streamer mode.
            BackgroundLayer backgroundLayer = LayerStack.GetLayer<BackgroundLayer>();
            if (backgroundLayer != null)
            {
                if (crop)
                {
                    backgroundLayer.Crop(16, 9);
                }
                else
                {
                    backgroundLayer.Uncrop();
                }
            }

            if (crop)
            {
                topBar.Remove();
                centralAspectNode.AddChild(topBar);

                rightBar.RelativeBounds = new RectangleF(1 - rightBarWidth, 0, rightBarWidth, 1);
            }
            else
            {
                topBar.Remove();
                Root.AddChild(topBar);

                rightBar.RelativeBounds = new RectangleF(1 - rightBarWidth, topBar.RelativeBounds.Bottom, rightBarWidth, 1 - topBar.RelativeBounds.Bottom);
            }
        }

        protected virtual void BackToEventSelector()
        {
            ConfirmLeaveRace("Go back to the event selection", () =>
            {
                if (LayerStack.Game is UI.BaseGame)
                {
                    ((UI.BaseGame)LayerStack.Game).Restart(null);
                }
            });
        }

        // Closing the event stops the timing and the recording, so not in the middle of a race without asking.
        private void ConfirmLeaveRace(string question, Action leave)
        {
            if (EventManager.RaceManager.RaceRunning || EventManager.RaceManager.PreRaceStartDelay)
            {
                Popuper.PopupConfirmation("A race is running. Its timing and recording will stop. " + question + " anyway?", leave);
            }
            else
            {
                leave();
            }
        }

        private void TogglePilotList(object mie = null)
        {
            ShowPilotList(!showPilotList);
        }

        private void ShowPilotList(bool show)
        {
            if (show)
            {
                leftContainer.RelativeBounds = new RectangleF(0, 0, leftContainerWidth, 1);
                centreContainer.RelativeBounds = new RectangleF(leftContainerWidth, 0, 1 - leftContainerWidth, 1);
            }
            else
            {
                leftContainer.RelativeBounds = new RectangleF(-leftContainerWidth, 0, leftContainerWidth, 1);
                centreContainer.RelativeBounds = new RectangleF(0, 0, 1, 1);
            }
            showPilotList = show;
        }

        protected override void OnUpdate(GameTime gameTime)
        {
            base.OnUpdate(gameTime);
            EventManager?.Update(gameTime);
            AutoRunner?.Update();

            AutoCrashOut?.Update();

            if (ApplicationProfileSettings.Instance.AutoRaceStartVideoCheck)
            {
                UpdateAutoVideoCheck();
            }
        }

        protected void UpdateAutoVideoCheck()
        {
            if (sceneManagerNode != null) 
            {
                if (sceneManagerNode.Scene == SceneManagerNode.Scenes.VideoCheck)
                {
                    Race race = EventManager.RaceManager.CurrentRace;
                    if (race != null) 
                    {
                        bool allFine = true;
                        Channel badChannel = Channel.None;

                        foreach (Channel channel in race.Channels)
                        {
                            if (!AutoCrashOut.IsActive(channel))
                            {
                                badChannel = channel;
                                allFine = false;
                            }
                        }

                        if (allFine) 
                        {
                            sceneManagerNode.SetScene(SceneManagerNode.Scenes.PreRace);

                            if (hasReportedNoVideo)
                            {
                                SoundManager.PlayVideoOk(() => { StartRace(); });
                            }
                            else
                            {
                                StartRace();
                            }
                        }
                        else
                        {
                            if (DateTime.Now > videoCheckEnd)
                            {
                                Pilot p = race.GetPilot(badChannel);
                                if (p != null)
                                {
                                    SoundManager.PlayVideoIssuesDelayRace(p);
                                }
                                videoCheckEnd = DateTime.Now + TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.AutoRaceStartVideoCheckAnnouncementSeconds);
                                hasReportedNoVideo = true;
                            }
                        }
                    }
                }
            } 
        }

        private void GlobalInterceptKeys_OnChange()
        {
            if (GlobalInterceptKeys.Match(KeyMapper.GlobalStartStopRace))
            {
                StartStopNext();
            }

            if (GlobalInterceptKeys.Match(KeyMapper.GlobalNextRace))
            {
                NextRace(false);
            }

            if (GlobalInterceptKeys.Match(KeyMapper.GlobalPrevRace))
            {
                EventManager.RaceManager.PrevRace();
            }

            if (GlobalInterceptKeys.Match(KeyMapper.GlobalCopyResults))
            {
                PlatformTools.Clipboard.SetText(EventManager.GetResultsText(ApplicationProfileSettings.Instance.Units, ApplicationProfileSettings.Instance.ExportDecimalPlaces).ToTSV());
            }
        }

        protected override void OnDraw()
        {
            // Only draw the pilot list if its visible
            leftContainer.Visible = leftContainer.HasAnimation || leftContainer.RelativeBounds.X >= 0;

            if (videoManager != null)
            {
                videoManager.UpdateAutoPause();
            }
            base.OnDraw();
        }


        public void TogglePilot(Pilot p)
        {
            ChannelsGridNode.TogglePilotVisible(p);

            if (EventManager.RaceManager.HasPilot(p) && !EventManager.RaceManager.RaceFinished)
            {
                EventManager.RaceManager.RemovePilotFromCurrentRace(p);
            }
            else
            {
                Channel c = EventManager.GetChannel(p);

                if (InputEventFactory.AreControlKeysDown())
                {
                    Channel found = EventManager.RaceManager.GetFreeChannel(c);
                    if (found != null)
                    {
                        c = found;
                        EventManager.SetPilotChannel(p, c);
                    }
                }

                if (c != null && !EventManager.RaceManager.HasPilot(p))
                {
                    if (EventManager.RaceManager.AddPilot(c, p))
                    {
                        ChannelsGridNode.SetPilotVisible(p, true);
                        TabbedMultiNode.ShowLive();
                    }
                }
            }
        }


        public bool StartRace()
        {
            return StartRace(false);
        }

        public bool StartRace(bool ignoreMax)
        {
            if (!EventManager.RaceManager.CanRunRace)
                return false;

            if (EventManager.MultiPC.IsReviewPC)
            {
                Popuper.PopupCombinedMessage("This PC opened the event to review races, so it can't run them.");
                return false;
            }
            
            Race race = EventManager.RaceManager.CurrentRace;
            if (race == null)
                return false;

            if (EventManager.RaceManager.TimingSystemManager.MaxPilots < race.PilotCount && !ignoreMax)
            {
                string message;
                if (EventManager.RaceManager.TimingSystemManager.MaxPilots == 0)
                {
                    message = "No timing systems have been setup";
                }
                else
                {
                    message = "There are " + race.PilotCount + " pilots in the race. \nBut the Primary Timing System supports only " + EventManager.RaceManager.TimingSystemManager.MaxPilots;
                }

                Popuper.PopupConfirmation(message,
                    () => { StartRace(true); });
                return false;
            }

            if (workQueueStartStopRace.QueueLength > 0)
                return false;

            if (LowDiskSpace())
            {
                Popuper.PopupMessage("Race Start Cancelled. Low on disk space (< 1gb)");
                return false;
            }

            if (ApplicationProfileSettings.Instance.AutoHideShowPilotList)
            {
                ShowPilotList(false);
                TabbedMultiNode.ShowLive();
            }

            SoundManager.StopSound();

            videoManager.StartRecording(race);

            bool staggeredStart = ApplicationProfileSettings.Instance.TimeTrialStaggeredStart && EventManager.RaceManager.RaceType == EventTypes.TimeTrial;

            bool delayedStart = (EventManager.Event.MinStartDelay + EventManager.Event.MaxStartDelay).TotalSeconds > 0 && EventManager.RaceManager.RaceType.HasDelayedStart();

            if (staggeredStart)
            {
                TimeSpan staggeredTime = TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.StaggeredStartDelaySeconds);
                if (!EventManager.RaceManager.PreRaceStart())
                {
                    // It used to be started anyway.
                    RaceStartFailed();
                    return false;
                }

                AutoResetEvent wait = new AutoResetEvent(false);
                SoundManager.StaggeredStart(() =>
                {
                    wait.Set();
                });

                if (workQueueStartStopRace.QueueLength > 0)
                    return false;

                workQueueStartStopRace.Enqueue(() =>
                {
                    DateTime timeout = DateTime.Now + TimeSpan.FromSeconds(20);
                    while (!wait.WaitOne(50))
                    {
                        // Stopped during the announcement. StopRace has queued the tidying up behind this.
                        if (EventManager.RaceManager.RaceStartCalledOff)
                            return;

                        if (DateTime.Now > timeout)
                        {
                            RaceStartFailed();
                            return;
                        }
                    }

                    if (!EventManager.RaceManager.StartStaggered(staggeredTime, SoundManager.StaggeredPilot))
                    {
                        RaceStartFailed();
                    }
                    ControlButtons.UpdateControlButtons();
                });
            }
            else if (delayedStart)
            {
                if (workQueueStartStopRace.QueueLength > 0)
                    return false;

                bool failed = false;

                workQueueStartStopRace.Enqueue(() =>
                {
                    if (!EventManager.RaceManager.PreRaceStart())
                    {
                        failed = true;
                        RaceStartFailed();
                    }
                    ControlButtons.UpdateControlButtons();
                });

                // Trigger the sound. The actual race start will happen after it ends
                TimeSpan delay = EventManager.Event.MaxStartDelay;

                // Emit RaceStartAnnouncement at the exact instant the "Arm your
                // quads…" speech begins. RacePreStart is sent ~delay seconds
                // later (after the speech callback runs StartRaceInLessThan),
                // so receivers that need to anchor LED/strobe cues at the start
                // of the announcement subscribe to this event instead.
                //
                // Skip the emit when the StartRaceIn sound is disabled: PlaySound
                // fires its onFinished callback immediately in that case, so the
                // delayed-start timeline collapses and the event's expectedStart
                // would mislead receivers. The race-state stream (RacePreStart /
                // RaceStart) still carries authoritative timing.
                if (SoundManager.GetSound(SoundKey.StartRaceIn)?.Enabled == true)
                {
                    ExtensionNotifier?.EmitRaceStartAnnouncement(delay, race);
                }

                SoundManager.StartRaceIn(delay, () =>
                {
                    // Put in the queue so it definitely happens after preRaceStart
                    // Otherwise if audio is disabled it may happen before.
                    workQueueStartStopRace.Enqueue(() =>
                    {
                        if (failed)
                            return;

                        if (!EventManager.RaceManager.StartRace())
                        {
                            RaceStartFailed();
                        }
                        ControlButtons.UpdateControlButtons();
                    });
                });
            }
            else
            {
                if (workQueueStartStopRace.QueueLength > 0)
                    return false;

                workQueueStartStopRace.Enqueue(() =>
                {
                    if (!EventManager.RaceManager.PreRaceStart() || !EventManager.RaceManager.StartRaceInLessThan(TimeSpan.Zero, TimeSpan.Zero))
                    {
                        RaceStartFailed();
                    }
                    ControlButtons.UpdateControlButtons();
                });
            }

            ControlButtons.UpdateControlButtons();
            return true;
        }

        // The recording is started before anything that can fail. It used to be left going, into the next race.
        private void RaceStartFailed()
        {
            // First, as another race can be started as soon as this one's cancelled.
            videoManager.StopRecording();
            EventManager.RaceManager.CancelRaceStart(true);
            ControlButtons.UpdateControlButtons();
        }

        public void StopRace()
        {
            workQueueStartStopRace.Clear();

            // The queue is held up by a race that's waiting to start.
            EventManager.RaceManager.CallOffRaceStart();

            workQueueStartStopRace.Enqueue(() =>
            {
                if (EventManager.RaceManager.PreRaceStartDelay)
                {
                    // First, as another race can be started as soon as this one's cancelled.
                    videoManager.StopRecording();
                    EventManager.RaceManager.CancelRaceStart(false);
                    ControlButtons.UpdateControlButtons();
                }
                else
                {
                    EventManager.RaceManager.EndRace();
                    videoManager.StopRecording();
                }
            });
        }

        public void EmergencyStop()
        {
            SoundManager.EmergencyStop();
            StopRace();
        }

        public void Clear()
        {
            SoundManager.StopSound();   
            if (ApplicationProfileSettings.Instance.AutoHideShowPilotList)
            {
                ShowPilotList(true);
            }

            // clear the pilots in the current race..
            if ((EventManager.RaceManager.RaceFinished || EventManager.RaceManager.CanRunRace || EventManager.RaceManager.CurrentRace == null) && !EventManager.RaceManager.PreRaceStartDelay)
            {
                EventManager.RaceManager.ClearRace();
            }

            sceneManagerNode.SetScene(SceneManagerNode.Scenes.Clear);
            ControlButtons.UpdateControlButtons();
        }

        public override bool OnKeyboardInput(KeyboardInputEvent inputEvent)
        {
            if (base.OnKeyboardInput(inputEvent))
                return true;

            if (inputEvent.ButtonState == ButtonStates.Pressed)
            {
                if (!TabbedMultiNode.IsOnReplay)
                {
                    if (KeyMapper.HidePilotList.Match(inputEvent))
                    {
                        ShowPilotList(false);
                        return true;
                    }

                    if (KeyMapper.ShowPilotList.Match(inputEvent))
                    {
                        ShowPilotList(true);
                        return true;
                    }
                }
                

                if (KeyMapper.ShowMoreChannels.Match(inputEvent))
                {
                    ChannelsGridNode.IncreaseChannelVisiblity();
                    return true;
                }

                if (KeyMapper.ShowLessChannels.Match(inputEvent))
                {
                    ChannelsGridNode.DecreaseChannelVisiblity();
                    return true;
                }

                if (KeyMapper.ShowLaps.Match(inputEvent))
                {
                    ChannelsGridNode.SetLapsVisiblity(true);
                    return true;
                }

                if (KeyMapper.HideLaps.Match(inputEvent))
                {
                    ChannelsGridNode.SetLapsVisiblity(false);
                    return true;
                }

                if (KeyMapper.ReOrderChannelsNow.Match(inputEvent))
                {
                    ChannelsGridNode.Reorder(true);
                    return true;
                }

                if (KeyMapper.StartStopRace.Match(inputEvent))
                {
                    StartStopNext();
                    return true;
                }

                if (KeyMapper.ResumeRace.Match(inputEvent))
                {
                    ResumeRace();
                }

                if (KeyMapper.NextRace.Match(inputEvent))
                {
                    NextRace(false);
                    return true;
                }

                if (KeyMapper.PrevRace.Match(inputEvent))
                {
                    EventManager.RaceManager.PrevRace();
                    return true;
                }


                if (KeyMapper.ShowWorm.Match(inputEvent))
                {
                    sceneManagerNode.ToggleWorm();
                    return true;
                }

                if (KeyMapper.ScenePreRace.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive(SceneManagerNode.Scenes.PreRace);
                    return true;
                }

                if (KeyMapper.SceneRace.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive(SceneManagerNode.Scenes.Race);
                    return true;
                }

                if (KeyMapper.ScenePostRace.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive(SceneManagerNode.Scenes.RaceResults);
                    return true;
                }

                if (KeyMapper.SceneCommentators.Match(inputEvent))
                {
                    TabbedMultiNode.ShowCommentators();
                    return true;
                }

                if (KeyMapper.SceneFinishLine.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive(SceneManagerNode.Scenes.FinishLine);
                    return true;
                }

                if (KeyMapper.SceneEventStatus.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive(SceneManagerNode.Scenes.EventStatus);
                    return true;
                }

                if (KeyMapper.ShowRounds.Match(inputEvent))
                {
                    TabbedMultiNode.ShowRounds();
                    return true;
                }

                if (KeyMapper.ShowLive.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLive();
                    return true;
                }

                if (KeyMapper.ShowReplay.Match(inputEvent))
                {
                    if (TabbedMultiNode.ReplayAvailable)
                    {
                        TabbedMultiNode.ShowReplay();
                    }
                    return true;
                }

                if (KeyMapper.ShowLapRecords.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLapRecords();
                    return true;
                }

                if (KeyMapper.ShowLapCount.Match(inputEvent))
                {
                    TabbedMultiNode.ShowLapCount();
                    return true;
                }

                if (KeyMapper.ShowPoints.Match(inputEvent))
                {
                    TabbedMultiNode.ShowPoints();
                    return true;
                }

                if (KeyMapper.ShowPhotoBooth.Match(inputEvent))
                {
                    if (TabbedMultiNode.PhotoBoothButton.Visible)
                    {
                        TabbedMultiNode.ShowPhotoBooth();
                    }
                    return true;
                }

                if (KeyMapper.ShowTrack.Match(inputEvent))
                {
                    TabbedMultiNode.ShowTrack();
                    return true;
                }

                if (KeyMapper.ShowChannelList.Match(inputEvent))
                {
                    TabbedMultiNode.ShowPilotChannelList();
                    return true;
                }

                if (KeyMapper.ShowRSSIAnalyser.Match(inputEvent))
                {
                    if (TabbedMultiNode.RSSIAvailable)
                    {
                        TabbedMultiNode.ShowAnalyser();
                    }
                    return true;
                }

                if (KeyMapper.ShowPatreons.Match(inputEvent))
                {
                    TabbedMultiNode.ShowPatreons();
                    return true;
                }

                Race race = EventManager.RaceManager.CurrentRace;
                if (KeyMapper.AnnounceRace.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.AnnounceRace(race, true);
                }

                if (KeyMapper.AnnounceRaceResults.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.AnnounceResults(race);
                }

                if (KeyMapper.HurryUpEveryone.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.HurryUpEveryone();
                }

                if (KeyMapper.UntilRaceStart.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlayTimeUntilNextRace(AutoRunner.NextRaceStartTime - DateTime.Now);
                }

                if (KeyMapper.TimeRemaining.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.TimeRemaining(race, EventManager.RaceManager.RemainingTime);
                }

                if (KeyMapper.RaceOver.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.RaceOver();
                }

                if (KeyMapper.Custom1.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlaySound(SoundKey.Custom1);
                }

                if (KeyMapper.Custom2.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlaySound(SoundKey.Custom2);
                }

                if (KeyMapper.Custom3.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlaySound(SoundKey.Custom3);
                }

                if (KeyMapper.Custom4.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlaySound(SoundKey.Custom4);
                }

                if (KeyMapper.Custom5.Match(inputEvent))
                {
                    SoundManager.StopSound();
                    SoundManager.PlaySound(SoundKey.Custom5);
                }

                if (KeyMapper.EnableTTSAudio.Match(inputEvent))
                {
                    systemStatusNode.MuteTTS.SetMute(false);
                    return true;
                }

                if (KeyMapper.DisableTTSAudio.Match(inputEvent))
                {
                    systemStatusNode.MuteTTS.SetMute(true);
                    return true;
                }

                if (KeyMapper.EnableWAVAudio.Match(inputEvent))
                {
                    systemStatusNode.MuteWAV.SetMute(false);
                    return true;
                }

                if (KeyMapper.DisableWAVAudio.Match(inputEvent))
                {
                    systemStatusNode.MuteWAV.SetMute(true);
                    return true;
                }

                if (KeyMapper.OBSPauseNotifications.Match(inputEvent) && OBSRemoteControlManager.Active)
                {
                    OBSRemoteControlManager.Active = false;
                    return true;
                }

                if (KeyMapper.OBSResumeNotifications.Match(inputEvent) && !OBSRemoteControlManager.Active)
                {
                    OBSRemoteControlManager.Active = true;
                    return true;
                }

                if (KeyMapper.StopSound.Match(inputEvent))
                {
                    SoundManager.StopSound();
                }

                if (KeyMapper.Flag.Match(inputEvent))
                {
                    if (EventManager != null)
                    {
                        EventManager.AddFlag();
                    }
                    SoundManager.PlaySound(SoundKey.Flag);
                }

                if (KeyMapper.ClearRace.Match(inputEvent))
                {
                    Clear();
                }

                if (race != null)
                {
                    int channelGroupId = 0;
                    foreach (ShortcutKey shortcut in KeyMapper.AddLapChannelGroup)
                    {
                        if (shortcut.Match(inputEvent))
                        {
                            Channel[][] channelGroups = EventManager.Channels.GetChannelGroups().ToArray();
                            if (channelGroups.Length > channelGroupId)
                            {
                                Channel[] group = channelGroups[channelGroupId];

                                PilotChannel pc = race.PilotChannelsSafe.FirstOrDefault(p => group.Contains(p.Channel));
                                if (pc != null)
                                {
                                    DateTime time = DateTime.Now;

                                    if (TabbedMultiNode.IsOnReplay)
                                    {
                                        time = TabbedMultiNode.ReplayNode.CurrentTime;
                                    }

                                    if (race.Type.HasLaps())
                                    {
                                        EventManager.RaceManager.AddManualLap(pc.Pilot, time);
                                    }
                                    else
                                    {
                                        EventManager.GameManager.AddGamePoint(pc.Pilot, pc.Channel, time);
                                    }
                                }
                            }
                        }
                        channelGroupId++;
                    }

                    channelGroupId = 0;
                    foreach (ShortcutKey shortcut in KeyMapper.RemoveLapChannelGroup)
                    {
                        if (shortcut.Match(inputEvent))
                        {
                            Channel[][] channelGroups = EventManager.Channels.GetChannelGroups().ToArray();
                            if (channelGroups.Length > channelGroupId)
                            {
                                Channel[] group = channelGroups[channelGroupId];

                                PilotChannel pc = race.PilotChannelsSafe.FirstOrDefault(p => group.Contains(p.Channel));
                                if (pc != null)
                                {
                                    Lap[] laps = race.GetValidLaps(pc.Pilot, true);
                                    if (laps.Any())
                                    {
                                        Lap last = laps.LastOrDefault();
                                        EventManager.RaceManager.DisqualifyLap(last);
                                    }
                                }
                            }
                        }
                        channelGroupId++;
                    }
                }


                int channelGroup = 0;
                foreach (ShortcutKey shortcut in KeyMapper.ToggleView)
                {
                    if (shortcut.Match(inputEvent))
                    {
                        Channel[] channels = EventManager.GetChannelGroup(channelGroup).ToArray();
                        if (TabbedMultiNode.IsOnReplay)
                        {
                            TabbedMultiNode.ReplayNode.ToggleChannelVisible(channels);
                        }
                        else
                        {
                            ChannelsGridNode.ToggleCrashedOut(channels);
                        }
                        return true;
                    }
                    channelGroup++;
                }

                channelGroup = 0;
                foreach (ShortcutKey shortcut in KeyMapper.FullScreenView)
                {
                    if (shortcut.Match(inputEvent))
                    {
                        Channel[] channels = EventManager.GetChannelGroup(channelGroup).ToArray();
                        if (TabbedMultiNode.IsOnReplay)
                        {
                            TabbedMultiNode.ReplayNode.ToggleFullScreen(channels);
                        }
                        else
                        {
                            ToggleFullScreen(channels);
                        }
                        return true;
                    }
                    channelGroup++;
                }

                switch (inputEvent.Key)
                {
                    case Keys.V:
                        if (InputEventFactory.AreControlKeysDown())
                        {
                            if (ControlButtons.PasteClipboard.Visible)
                            {
                                var lines = PlatformTools.Clipboard.GetLines();
                                EventManager.AddPilotsFromLines(lines);
                            }
                        }
                        return true;

                    case Keys.C:
                        if (InputEventFactory.AreControlKeysDown())
                        {
                            if (ControlButtons.CopyResultsClipboard.Visible)
                            {
                                PlatformTools.Clipboard.SetText(EventManager.GetResultsText(ApplicationProfileSettings.Instance.Units, ApplicationProfileSettings.Instance.ExportDecimalPlaces).ToTSV());
                            }
                        }
                        return true;
                }


            }
            return false;
        }

        private void ToggleFullScreen(Channel[] channels)
        {
            ChannelNodeBase node = ChannelsGridNode.GetPilotNode(channels);
            if (node == null)
                return;

            // With no race running, fullscreen is a scene of its own; mid-race it's done within the grid.
            if (sceneManagerNode.FullScreenNode == node)
            {
                sceneManagerNode.UnFullScreen();
            }
            else if (ChannelsGridNode.IsFullScreenOn(node))
            {
                ChannelsGridNode.ExitFullScreen();
            }
            else
            {
                ChannelsGridNode.FullScreen(node);
            }
        }

        private void StartStopNext()
        {
            if (TabbedMultiNode.IsOnLive)
            {
                if (ControlButtons.StopButton.Visible)
                {
                    StopRace();
                }
                else if (ControlButtons.StartButton.Visible)
                {
                    if (sceneManagerNode.Scene == SceneManagerNode.Scenes.PreRace && ApplicationProfileSettings.Instance.AutoRaceStartVideoCheck)
                    {
                        VideoCheck();
                    }
                    else
                    { 
                        StartRace();
                    }
                }
                else if (sceneManagerNode.Scene == SceneManagerNode.Scenes.RaceResults)
                {
                    NextRace(false);
                }
            }
        }


        private void StartRaceWithVideoCheck()
        {
            if (sceneManagerNode.Scene == SceneManagerNode.Scenes.PreRace && ApplicationProfileSettings.Instance.AutoRaceStartVideoCheck)
            {
                VideoCheck();
            }
            else
            {
                StartRace();
            }
        }


        private void VideoCheck()
        {
            if (sceneManagerNode == null)
                return;

            videoCheckEnd = DateTime.Now + TimeSpan.FromSeconds(ApplicationProfileSettings.Instance.AutoRaceStartVideoCheckAnnouncementSeconds);
            hasReportedNoVideo = false;
            sceneManagerNode.SetScene(SceneManagerNode.Scenes.VideoCheck);
            SoundManager.PlayEnableVideo();
        }

        private void OnTabChange(string tab, Node s)
        {
            if (ControlButtons == null)
                return;

            ControlButtons.UpdateControlButtons(); 
            if (ApplicationProfileSettings.Instance.AutoHideShowPilotList)
            {
                if (TabbedMultiNode.IsOnLive)
                {
                    ShowPilotList(!EventManager.RaceManager.HasPilots);
                }
                else if (TabbedMultiNode.IsOnPhotoBooth || TabbedMultiNode.IsOnRounds)
                {
                    ShowPilotList(true);
                }
                else
                { 
                    ShowPilotList(false);
                }
            }

            UpdateTopBar();
            ControlButtons.UpdateControlButtons();
        }

        private void SceneManagerNode_OnSceneChange(SceneManagerNode.Scenes scene)
        {
            UpdateTopBar();
        }

        private void UpdateTopBar()
        {
            // for fullscreen scene, just keep previous layout.
            if (sceneManagerNode.Scene == SceneManagerNode.Scenes.Fullscreen)
                return;

            // ignoring tabs 
            float topBarBottom = 0.1f;

            if (TabbedMultiNode != null)
            {
                float topBarHeight = topBar.RelativeBounds.Height;

                if (TabbedMultiNode.Showing == sceneManagerNode && sceneManagerNode.Scene == SceneManagerNode.Scenes.Race)
                {
                    // shrunken
                    topBarBottom = topBarBottom / 2;

                    topBar.LogoOnBottomLine(true);
                    topBar.RelativeBounds = new RectangleF(0, -topBarBottom, 1, topBarHeight);
                }
                else
                {
                    // including tabs
                    topBarBottom = topBarHeight;
                    topBar.LogoOnBottomLine(false);
                    topBar.RelativeBounds = new RectangleF(0, 0, 1, topBarHeight);
                }
            }

            bool crop = centralAspectNode.KeepAspectRatio;
            if (!crop)
            {
                rightBar.RelativeBounds = new RectangleF(1 - rightBarWidth, topBarBottom, rightBarWidth, 1 - topBarBottom);
            }

            mainContainer.RelativeBounds = new RectangleF(0, topBarBottom, 1, 1 - topBarBottom);
        }

        private bool LowDiskSpace()
        {
            long lowSpace = 1024 * 1024 * 1024; //1gb

            DriveInfo drive = new DriveInfo(IOTools.WorkingDirectory.FullName);
            try
            {
                if (drive.AvailableFreeSpace < lowSpace)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }

            // The events, and so the recordings, may be on another disk.
            long? eventsSpace = videoManager.GetFreeSpace();
            return eventsSpace != null && eventsSpace < lowSpace;
        }
    }
}
