using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Composition;
using Composition.Input;
using Composition.Layers;
using Composition.Nodes;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using RaceLib;
using Tools;

namespace UI.Nodes.Rounds
{
    public class EventPointsNode : EventPilotListNode<PilotPointsNode>
    {
        public EventPointsNode(RoundsNode roundsNode, EventManager ev, Round round)
            : base(roundsNode, ev, round)
        {
            Refresh();
            EventManager.ResultManager.RaceResultsChanged += PointsManager_RaceResultsChanged;
        }

        public override void Refresh()
        {
            SetHeading("Points");
            base.Refresh();
        }

        protected override void UpdateButtons()
        {
            canAddTimes = true;
            base.UpdateButtons();
        }


        public override void Dispose()
        {
            EventManager.ResultManager.RaceResultsChanged -= PointsManager_RaceResultsChanged;
            base.Dispose();
        }

        private void PointsManager_RaceResultsChanged(Race obj)
        {
            Refresh();
        }

        protected override void Recalculate()
        {
            EventManager.ResultManager.Recalculate(Round);
            EventManager.ResultManager.ReCalculateRaces(Round);
            RequestLayout();
        }

        public override string[][] MakeTable()
        {
            List<string[]> output = new List<string[]>();
            foreach (PilotPointsNode pn in PilotNodes.OrderBy(pn => pn.Bounds.X).ThenBy(pn => pn.Bounds.Y))
            {
                List<string> line = new List<string>();
                if (pn.Pilot != null)
                {
                    line.Add(pn.Pilot.Name);
                    foreach (TextNode tn in pn.ResultNodes)
                    {
                        line.Add(tn.Text);
                    }
                    line.Add(pn.TotalPoints.ToString());
                    output.Add(line.ToArray());
                }
            }
            return output.ToArray();
        }

        public override void UpdateNodes()
        {
            IEnumerable<Race> races = EventManager.ResultManager.GetRoundPointRaces(Round);
            IEnumerable<Pilot> pilots = races.SelectMany(r => r.Pilots).Where(p => !p.PracticePilot).Distinct();

            SetSubHeadingRounds(races);

            if (!PilotNodes.Any(pcn => pcn.Heading))
            {
                PilotPointsNode headingNode = new PilotPointsNode(EventManager, null);
                contentContainer.AddChild(headingNode);
            }

            foreach (Pilot pilot in pilots)
            {
                PilotPointsNode pn = PilotNodes.FirstOrDefault(pan => pan.Pilot == pilot);
                if (pn == null)
                {
                    pn = new PilotPointsNode(EventManager, pilot);
                    pn.ResultEdited += ResultEdited;
                    contentContainer.AddChild(pn);
                }
            }

            foreach (PilotPointsNode pcn in PilotNodes.ToArray())
            {
                if (pcn.Heading)
                {
                    continue;
                }

                if (!pilots.Contains(pcn.Pilot))
                {
                    pcn.Dispose();
                }
            }

            Round[] rounds = races.Select(r => r.Round).Distinct().ToArray();

            bool roundPositionRollover = rounds.Any(r => r.StageType == StageTypes.Final);
            if (Round.Stage != null && Round.Stage.PointSummary != null)
            {
                roundPositionRollover &= Round.Stage.PointSummary.RoundPositionRollover;
            }

            if (EventManager.ResultManager.GetRollOverRound(rounds.FirstOrDefault()) == null)
            {
                roundPositionRollover = false;
            }

            foreach (PilotPointsNode sn in PilotNodes)
            {
                if (sn.Heading)
                {
                    sn.MakeHeadings(rounds, roundPositionRollover);
                }
                else
                {
                    Pilot p = sn.Pilot;

                    IEnumerable<Race> pilotRaces = races.Where(r => r.HasPilot(p));
                    if (races.Any())
                    {
                        List<Result> results = EventManager.ResultManager.GetCreateResults(pilotRaces, p, roundPositionRollover).ToList();

                        bool dropWorstRound = false;
                        if (Round.Stage != null && Round.Stage.PointSummary != null)
                        {
                            dropWorstRound = Round.Stage.PointSummary.DropWorstRound;
                        }

                        int totalPoints = EventManager.ResultManager.GetPointsTotal(results, dropWorstRound);

                        Brackets bracket = pilotRaces.First().Bracket;
                        sn.UpdateScoreText(rounds, bracket, results.ToArray(), totalPoints, roundPositionRollover);
                    }
                }
            }
        }

        private void ResultEdited(Result obj)
        {
            Refresh();
            RequestLayout();
        }

        public override IEnumerable<PilotPointsNode> Order(IEnumerable<PilotPointsNode> nodes)
        {
            return nodes.OrderByDescending(d => d.Heading)
                        .ThenBy(d => d.Bracket)
                        .ThenByDescending(d => d.TotalPoints)
                        .ThenBy(d => EventManager.LapRecordManager.GetPBTimePosition(d.Pilot));
        }

        public override void UpdatePositions(IEnumerable<PilotPointsNode> nodes)
        {
            int position = 0;
            int lastScore = 0;
            int inARow = 0;
            Brackets lastBracket = Brackets.None;


            foreach (PilotPointsNode ppn in nodes)
            {
                if (lastBracket != ppn.Bracket)
                {
                    lastBracket = ppn.Bracket;
                    position = 0;
                    inARow = 0;
                }

                if (!ppn.Heading)
                {
                    if (lastScore != ppn.TotalPoints)
                    {
                        position++;
                        position += inARow;
                        lastScore = ppn.TotalPoints;
                        inARow = 0;
                    }
                    else
                    {
                        inARow++;
                    }
                }

                ppn.Position = position;
            }
        }

        public override void EditSettings()
        {
            PointSummary pointSummary = null;
            if (Round.Stage != null)
            {
                pointSummary = Round.Stage.PointSummary;
            }

            if (pointSummary == null)
            {
                return;
            }

            ObjectEditorNode<PointSummary> editor = new ObjectEditorNode<PointSummary>(pointSummary);
            editor.Scale(0.6f);
            GetLayer<PopupLayer>().Popup(editor);
            editor.OnOK += (a) =>
            {
                SaveRound();
                EventManager.ResultManager.Recalculate(Round);
                Refresh();
            };
        }

        public override bool HasResult()
        {
            if (Stage == null)
                return false;

            return Stage.PointSummary != null;
        }
    }

    public class PilotPointsNode : EventPilotNode
    {
        public int TotalPoints { get; private set; }

        private TextNode totalScoreNode;

        public IEnumerable<ResultNode> ResultNodes { get { return roundScoreContainer.Children.OfType<ResultNode>(); } }

        public event Action<Result> ResultEdited;

        public PilotPointsNode(EventManager eventManager, Pilot pilot)
            : base(eventManager, pilot)
        {
            totalScoreNode = new TextNode("0", Theme.Current.Rounds.Text.XNA);
            totalScoreNode.Alignment = RectangleAlignment.BottomRight;
            totalScoreNode.Style.Bold = true;
            AddChild(totalScoreNode);
        }

        public void MakeHeadings(IEnumerable<Round> rounds, bool rollover)
        {
            totalScoreNode.Remove();
            roundScoreContainer.ClearDisposeChildren();

            if (rollover)
            {
                TextNode pointNode = new TextNode("RO", Theme.Current.Rounds.Text.XNA);
                pointNode.Alignment = RectangleAlignment.CenterRight;
                roundScoreContainer.AddChild(pointNode);
            }

            foreach (Round round in rounds)
            {
                string text = round.ToStringShort();
                TextNode pointNode = new TextNode(text, Theme.Current.Rounds.Text.XNA);
                pointNode.Alignment = RectangleAlignment.CenterRight;
                roundScoreContainer.AddChild(pointNode);
            }

            roundScoreContainer.AddChild(totalScoreNode);

            totalScoreNode.Text = "Total";
            positionNode.Text = "Pos.";
            int roundCount = rounds.Count() + 1;
            if (rollover)
                roundCount++;
        }

        public void UpdateScoreText(IEnumerable<Round> rounds, Brackets bracket, IEnumerable<Result> results, int total, bool rollover)
        {
            totalScoreNode.Remove();
            roundScoreContainer.ClearDisposeChildren();
            Bracket = bracket;

            HasRaced = false;
            TotalPoints = total;

            if (rollover)
            {
                Result rollOverPoints = results.FirstOrDefault(r => r.ResultType == Result.ResultTypes.RoundRollOver);
                if (rollOverPoints != null)
                {
                    ResultNode pointNode = new ResultNode(rollOverPoints);
                    pointNode.ResultEdited += PointNode_ResultEdited;
                    roundScoreContainer.AddChild(pointNode);
                }
                else
                {
                    ResultNode n = new ResultNode(null);
                    roundScoreContainer.AddChild(n);
                }
            }

            foreach (Round round in rounds)
            {
                Result point = results.FirstOrDefault(r => r.Round == round && r.ResultType == Result.ResultTypes.Race);

                if (point != null)
                {
                    HasRaced = true;
                }

                ResultNode pointNode = new ResultNode(point);
                pointNode.ResultEdited += PointNode_ResultEdited;
                roundScoreContainer.AddChild(pointNode);
            }

            int roundCount = rounds.Count() + 1;
            if (rollover)
                roundCount++;

            roundScoreContainer.AddChild(totalScoreNode);

            totalScoreNode.Text = string.Format("{0,3}", TotalPoints);
        }

        protected override int GetItemWidth(Node node)
        {
            if (node != totalScoreNode && node != positionNode)
            {
                return 25;
            }

            return base.GetItemWidth(node);
        }


        private void PointNode_ResultEdited(Result obj)
        {
            ResultEdited?.Invoke(obj);
        }

        public override string ToString()
        {
            return base.ToString() + " " + Pilot.Name + " " + roundScoreContainer.ChildCount;
        }
    }

    // The other text boxes are in popups. This one's in the main window, where keys start races, so it only has the
    // keyboard while a number's being typed in it. It used to keep it, and Space and the rest went nowhere.
    public class ResultNode : TextEditNode
    {
        public Result Result { get; private set; }

        public event Action<Result> ResultEdited;

        private int original;

        public override bool LosesFocusToClicks { get { return true; } }

        private string PointsText { get { return Result == null || Result.Points == 0 ? "-" : Result.Points.ToString(); } }

        // Not once the table's been redone without it, or another tab's been opened.
        private bool IsOnScreen
        {
            get
            {
                Node child = this;
                foreach (Node parent in ParentChain)
                {
                    if (!parent.Visible || (parent is MultiNode multiNode && multiNode.Showing != child))
                        return false;
                    child = parent;
                }
                return !Disposed;
            }
        }

        public ResultNode(Result result)
            : base("", Theme.Current.Rounds.Text.XNA)
        {
            Alignment = RectangleAlignment.CenterRight;
            Result = result;

            original = result == null ? 0 : result.Points;
            CanEdit = result != null;
            Text = PointsText;

            TextChanged += ResultNode_TextChanged;

            LostFocus += ResultNode_LostFocus;
        }

        public override bool OnMouseInput(MouseInputEvent mouseInputEvent)
        {
            bool had = HasFocus;
            bool handled = base.OnMouseInput(mouseInputEvent);

            // The - shown for no points isn't a minus sign. 5 typed after it was taken for -5.
            if (HasFocus && !had && Result.Points == 0)
            {
                Text = "";
                cursorIndex = 0;
            }
            return handled;
        }

        public override bool OnKeyboardInput(KeyboardInputEvent inputEvent)
        {
            if (inputEvent.ButtonState != ButtonStates.Released)
            {
                switch (inputEvent.Key)
                {
                    // On the way to a shortcut, or a paste.
                    case Keys.LeftControl:
                    case Keys.RightControl:
                    case Keys.LeftShift:
                    case Keys.RightShift:
                    case Keys.LeftAlt:
                    case Keys.RightAlt:
                        return false;
                }

                if (!IsOnScreen || !IsEditing(inputEvent))
                {
                    HasFocus = false;
                    return false;
                }
            }
            return base.OnKeyboardInput(inputEvent);
        }

        // Up and Down aren't. They changed the points of whichever box had been clicked last.
        private static bool IsEditing(KeyboardInputEvent inputEvent)
        {
            Keys key = inputEvent.Key;
            if (inputEvent.Ctrl || inputEvent.Alt)
                return key == Keys.V && inputEvent.Ctrl;

            switch (key)
            {
                case Keys.OemMinus:
                case Keys.Subtract:
                case Keys.Back:
                case Keys.Delete:
                case Keys.Left:
                case Keys.Right:
                case Keys.Home:
                case Keys.End:
                case Keys.Enter:
                case Keys.Tab:
                    return true;
            }

            // With shift the numbers are shortcuts too.
            return !inputEvent.Shift && ((key >= Keys.D0 && key <= Keys.D9) || (key >= Keys.NumPad0 && key <= Keys.NumPad9));
        }

        public override bool OnTextInput(TextInputEventArgs inputEvent)
        {
            char c = inputEvent.Character;
            if (!IsOnScreen || !(char.IsAsciiDigit(c) || c == '-'))
                return false;

            return base.OnTextInput(inputEvent);
        }

        private void ResultNode_LostFocus(string obj)
        {
            // Left empty, or with something that isn't a number, the points are as they were.
            if (!Disposed)
                Text = PointsText;

            if (Result.Points != original)
            {
                ResultEdited?.Invoke(Result);
            }
        }

        private void ResultNode_TextChanged(string obj)
        {
            int points;
            if (int.TryParse(obj, out points))
            {
                Result.Points = points;
                Text = points.ToString();

                using (IDatabase db = DatabaseFactory.Open(Result.Event.ID))
                {
                    db.Update(Result);
                }
            }
        }
    }
}
