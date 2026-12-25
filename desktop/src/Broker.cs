using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Pult
{
    internal sealed class Broker : IRelayListener, IFolderSource
    {
        public const int RecentOutcomesLimit = 50;
        public const int ResolvedTtlSeconds = 900;
        public const int DefaultSnapshotDelayMs = 1000;
        public const int DefaultTickMs = 1000;
        private const int ClosedOutcomesLimit = 500;
        public const int OutcomeSummaryLimit = 120;

        private readonly object gate = new object();
        private readonly IRelay relay;
        private readonly int snapshotDelayMs;
        private readonly ThreadHub hub;
        private readonly List<IAgent> agents = new List<IAgent>();
        private readonly List<PendingRequest> pending = new List<PendingRequest>();
        private readonly Dictionary<string, string> closedOutcomes = new Dictionary<string, string>();
        private readonly Queue<string> closedOrder = new Queue<string>();
        private readonly List<Dictionary<string, object>> recentOutcomes = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, long> helloFeeds = new Dictionary<string, long>();
        private readonly List<string> helloCapabilities = new List<string>();
        private readonly Timer tick;
        private Timer snapshotTimer;
        private bool snapshotPending;
        private ControlMode mode = ControlMode.Phone;
        private bool stopped;
        private long lastEventTicks = DateTime.UtcNow.Ticks;

        public Broker(IRelay relay, string stateRoot, int tickMs, int snapshotDelayMs)
        {
            this.relay = relay;
            this.snapshotDelayMs = snapshotDelayMs;
            hub = new ThreadHub(gate, relay, stateRoot);
            hub.HasOpenRequest = HasOpenRequestFor;
            if (tickMs > 0) tick = new Timer(state => Tick(), null, tickMs, tickMs);
        }

        public object Gate
        {
            get { return gate; }
        }

        public IList<IAgent> Agents
        {
            get
            {
                lock (gate) return agents.ToList();
            }
        }

        public void Attach(IAgent agent)
        {
            lock (gate) agents.Add(agent);
        }

        public ThreadHub Hub
        {
            get { return hub; }
        }

        public ControlMode Mode
        {
            get
            {
                lock (gate) return mode;
            }
        }

        public int OpenRequests
        {
            get
            {
                lock (gate) return pending.Count(r => !r.Released);
            }
        }

        public DateTime LastEventUtc
        {
            get { return new DateTime(Interlocked.Read(ref lastEventTicks), DateTimeKind.Utc); }
        }

        public Dictionary<string, object> StatusView()
        {
            lock (gate)
            {
                var threads = new List<Dictionary<string, object>>();
                if (hub.Active)
                {
                    foreach (ThreadState state in hub.All().OrderBy(t => t.LastEventTicks)) threads.Add(hub.Describe(state, true));
                }
                var requests = new List<Dictionary<string, object>>();
                foreach (PendingRequest request in pending)
                {
                    if (request.Released) continue;
                    requests.Add(new Dictionary<string, object>
                    {
                        { "id", request.Id },
                        { "kind", request.KindName },
                        { "thread", request.Thread == null ? null : request.Thread.Id },
                        { "tool", request.ToolName },
                        { "answerable", !request.Ghost },
                        { "handed_to_hook", request.Handed },
                        { "seconds_left", Math.Max(0, (int)(request.DeadlineUtc - DateTime.UtcNow).TotalSeconds) }
                    });
                }
                return new Dictionary<string, object> { { "mode", ModeName(mode) }, { "threads", threads }, { "requests", requests } };
            }
        }

        public void NoteEvent()
        {
            Interlocked.Exchange(ref lastEventTicks, DateTime.UtcNow.Ticks);
        }

        public void BeginSession(string pair, DateTime pairedAtUtc, IList<string> folders, bool restored)
        {
            lock (gate)
            {
                hub.Begin(pair, pairedAtUtc, folders, restored);
                closedOutcomes.Clear();
                closedOrder.Clear();
                recentOutcomes.Clear();
                helloFeeds.Clear();
                helloCapabilities.Clear();
                foreach (IAgent agent in agents) agent.BeginSession();
                hub.RestoreThreads(agents);
                if (restored) LoadSession();
                SaveSession();
                foreach (IAgent agent in agents) agent.RouteChanged();
            }
            NoteEvent();
        }

        public void EndSession()
        {
            lock (gate)
            {
                foreach (IAgent agent in agents) agent.EndSession();
                hub.End();
                closedOutcomes.Clear();
                closedOrder.Clear();
                recentOutcomes.Clear();
                helloFeeds.Clear();
                helloCapabilities.Clear();
            }
        }

        public void SetMode(ControlMode value)
        {
            lock (gate)
            {
                if (mode == value) return;
                mode = value;
                AppLog.Append("mode: " + ModeName(value));
                foreach (IAgent agent in agents) agent.RouteChanged();
            }
            relay.SendLive(ModeMessage(value));
        }

        public void Stop()
        {
            lock (gate)
            {
                stopped = true;
                foreach (IAgent agent in agents) agent.Stop();
                if (tick != null) tick.Dispose();
                if (snapshotTimer != null) snapshotTimer.Dispose();
            }
        }

        public void Tick()
        {
            lock (gate)
            {
                if (stopped) return;
                foreach (IAgent agent in agents) agent.Tick();
            }
        }

        public void FindFolders(int limit, Action<IList<string>> found)
        {
            foreach (IAgent agent in Agents) agent.FindFolders(limit, found);
        }

        public void OnRelayConnected()
        {
            relay.SendLive(ModeMessage(Mode));
            QueueSnapshot();
        }

        public void OnPhoneStreamChanged()
        {
            lock (gate)
            {
                foreach (IAgent agent in agents) agent.RouteChanged();
            }
        }

        public void OnPhoneMessage(Dictionary<string, object> inner)
        {
            string type = Json.String(inner, "type");
            string requestId = Json.String(inner, "request_id");
            switch (type)
            {
                case "hello":
                    OnHello(inner);
                    return;
                case "permission_response":
                    Answer(requestId, RequestKind.Permission, inner);
                    return;
                case "choice_response":
                    Answer(requestId, RequestKind.Choice, inner);
                    return;
                case "text_response":
                    Answer(requestId, RequestKind.Text, inner);
                    return;
                default:
                    if (requestId != null) Answer(requestId, null, null);
                    return;
            }
        }

        private void OnHello(Dictionary<string, object> inner)
        {
            lock (gate)
            {
                helloCapabilities.Clear();
                foreach (object capability in Json.Items(inner, "capabilities")) helloCapabilities.Add((string)capability);
                helloFeeds.Clear();
                foreach (object item in Json.Items(inner, "feeds"))
                {
                    var feed = (Dictionary<string, object>)item;
                    helloFeeds[Json.String(feed, "thread")] = Convert.ToInt64(feed["seq"], CultureInfo.InvariantCulture);
                }
                foreach (ThreadState state in hub.All())
                {
                    long seq;
                    state.PhoneSent = helloFeeds.TryGetValue(state.Id, out seq) ? seq : 0;
                }
                SaveSession();
            }
            ScheduleSnapshot();
        }

        private void ScheduleSnapshot()
        {
            if (snapshotDelayMs <= 0)
            {
                QueueSnapshot();
                return;
            }
            lock (gate)
            {
                if (stopped || snapshotPending) return;
                snapshotPending = true;
                if (snapshotTimer == null) snapshotTimer = new Timer(state => SnapshotDue(), null, Timeout.Infinite, Timeout.Infinite);
                snapshotTimer.Change(snapshotDelayMs, Timeout.Infinite);
            }
        }

        private void SnapshotDue()
        {
            lock (gate) snapshotPending = false;
            QueueSnapshot();
        }

        public void QueueSnapshot()
        {
            lock (gate)
            {
                if (stopped || !hub.Active) return;
                foreach (IAgent agent in agents) agent.Sync();
                var requests = new List<Dictionary<string, object>>();
                foreach (PendingRequest request in pending)
                {
                    if (!request.Released) requests.Add(new Dictionary<string, object>(request.Message));
                }
                hub.QueueSnapshot(ModeName(mode), requests, new List<Dictionary<string, object>>(recentOutcomes), new Dictionary<string, long>(helloFeeds));
            }
        }

        public bool PhoneHasChoice
        {
            get
            {
                lock (gate) return helloCapabilities.Contains("choice");
            }
        }

        private bool HasOpenRequestFor(string threadId)
        {
            lock (gate) return pending.Any(r => !r.Released && r.Thread != null && r.Thread.Id == threadId);
        }

        public string RouteRefusal()
        {
            lock (gate)
            {
                if (stopped) return "desktop exiting";
                if (mode == ControlMode.Pc) return "mode pc";
            }
            if (!relay.Configured) return "relay not configured";
            if (!relay.PhoneCompatible) return "phone incompatible";
            return null;
        }

        private void Answer(string requestId, RequestKind? kind, Dictionary<string, object> response)
        {
            string closed = null;
            lock (gate)
            {
                PendingRequest request = pending.FirstOrDefault(r => r.Id == requestId);
                if (request != null && request.Ghost)
                {
                    AppLog.Append("phone answer for request " + requestId + " without actions rejected");
                    return;
                }
                if (request != null && !request.Released && kind.HasValue && request.Kind == kind.Value)
                {
                    string problem = AnswerProblem(request, response);
                    if (problem == null) request.Agent.Answer(request, response);
                    else AppLog.Append("phone answer for " + requestId + " rejected: " + problem);
                    return;
                }
                if (request != null) return;
                if (requestId == null || !closedOutcomes.TryGetValue(requestId, out closed)) closed = Outcome.Expired;
            }
            AppLog.Append("phone answer for closed request " + requestId + ": " + closed);
            if (requestId != null) SendResolved(requestId, closed);
        }

        private static string AnswerProblem(PendingRequest request, Dictionary<string, object> response)
        {
            switch (request.Kind)
            {
                case RequestKind.Permission:
                    string decision = Json.String(response, "decision");
                    return decision == "allow" || decision == "deny" ? null : "bad decision";
                case RequestKind.Choice:
                    return ChoiceAnswers.Validate(request.Message, response);
                default:
                    string text = Json.String(response, "text");
                    return string.IsNullOrEmpty(text) || MessageRules.IsBlank(text) ? "empty text" : null;
            }
        }

        public void Add(PendingRequest request)
        {
            pending.Add(request);
        }

        public bool Drop(PendingRequest request)
        {
            return pending.Remove(request);
        }

        public List<PendingRequest> PendingOf(IAgent agent)
        {
            return pending.Where(r => r.Agent == agent).ToList();
        }

        public void Dispatch(PendingRequest request, DateTime expiresAtUtc, Action rejected)
        {
            SaveSession();
            relay.Send(request.Message, expiresAtUtc, rejected);
        }

        public void Retire(PendingRequest request, string outcome)
        {
            pending.Remove(request);
            request.Outcome = outcome;
            if (outcome == null) return;
            if (request.NotifyPhone) RememberClosed(request);
            else closedOutcomes[request.Id] = outcome;
        }

        public bool PhoneStreamOpen
        {
            get { return relay.PhoneStreamOpen; }
        }

        public void SendResolved(string id, string outcome)
        {
            relay.Send(ResolvedMessage(id, outcome), DateTime.UtcNow.AddSeconds(ResolvedTtlSeconds), delegate { });
        }

        private void RememberClosed(PendingRequest request)
        {
            closedOutcomes[request.Id] = request.Outcome;
            closedOrder.Enqueue(request.Id);
            while (closedOrder.Count > ClosedOutcomesLimit) closedOutcomes.Remove(closedOrder.Dequeue());
            if (request.Thread == null) return;
            recentOutcomes.Add(new Dictionary<string, object>
            {
                { "request_id", request.Id },
                { "kind", request.KindName },
                { "thread", request.Thread.Id },
                { "after_seq", Convert.ToInt64(request.Message["after_seq"], CultureInfo.InvariantCulture) },
                { "summary", MessageRules.Cut(request.Summary ?? "", OutcomeSummaryLimit) },
                { "outcome", request.Outcome }
            });
            while (recentOutcomes.Count > RecentOutcomesLimit) recentOutcomes.RemoveAt(0);
        }

        public void SaveSession()
        {
            if (!hub.Active) return;
            var open = new List<object>();
            foreach (PendingRequest request in pending)
            {
                if (request.Thread == null) continue;
                open.Add(new Dictionary<string, object>
                {
                    { "id", request.Id },
                    { "kind", request.KindName },
                    { "thread", request.Thread.Id },
                    { "after_seq", Convert.ToInt64(request.Message["after_seq"], CultureInfo.InvariantCulture) },
                    { "summary", MessageRules.Cut(request.Summary ?? "", OutcomeSummaryLimit) },
                    { "handed", request.Handed }
                });
            }
            var closed = new Dictionary<string, object>();
            foreach (KeyValuePair<string, string> pair in closedOutcomes) closed[pair.Key] = pair.Value;
            var feeds = new Dictionary<string, object>();
            foreach (KeyValuePair<string, long> pair in helloFeeds) feeds[pair.Key] = pair.Value;
            var session = new Dictionary<string, object>
            {
                { "pair", hub.Pair },
                { "requests", open },
                { "outcomes", new List<object>(recentOutcomes) },
                { "closed", closed },
                { "hello", new Dictionary<string, object> { { "capabilities", new List<object>(helloCapabilities) }, { "feeds", feeds } } }
            };
            StateFiles.Write(hub.SessionFile, session);
        }

        private void LoadSession()
        {
            Dictionary<string, object> session = StateFiles.Read(hub.SessionFile);
            if (session == null) return;
            Dictionary<string, object> closed = Json.Object(session, "closed");
            if (closed != null)
            {
                foreach (KeyValuePair<string, object> pair in closed)
                {
                    var outcome = pair.Value as string;
                    if (outcome == null) continue;
                    closedOutcomes[pair.Key] = outcome;
                    closedOrder.Enqueue(pair.Key);
                }
            }
            foreach (object item in Json.Items(session, "outcomes"))
            {
                var record = item as Dictionary<string, object>;
                if (record != null) recentOutcomes.Add(record);
            }
            Dictionary<string, object> hello = Json.Object(session, "hello");
            foreach (object capability in Json.Items(hello, "capabilities"))
            {
                var text = capability as string;
                if (text != null) helloCapabilities.Add(text);
            }
            Dictionary<string, object> feeds = Json.Object(hello, "feeds");
            if (feeds != null)
            {
                foreach (KeyValuePair<string, object> pair in feeds) helloFeeds[pair.Key] = Convert.ToInt64(pair.Value, CultureInfo.InvariantCulture);
            }
            foreach (object item in Json.Items(session, "requests"))
            {
                var saved = item as Dictionary<string, object>;
                if (saved == null) continue;
                string id = Json.String(saved, "id");
                string outcome = Json.Bool(saved, "handed") ? Outcome.Unknown : Outcome.Expired;
                string kind = Json.String(saved, "kind");
                ThreadState thread = hub.Find(Json.String(saved, "thread"));
                if (thread == null || !StrictJson.IsIdentifier(id)) continue;
                closedOutcomes[id] = outcome;
                closedOrder.Enqueue(id);
                recentOutcomes.Add(new Dictionary<string, object>
                {
                    { "request_id", id },
                    { "kind", kind },
                    { "thread", thread.Id },
                    { "after_seq", Json.Long(saved, "after_seq", 0) },
                    { "summary", Json.String(saved, "summary") ?? "" },
                    { "outcome", outcome }
                });
                if (outcome == Outcome.Expired && kind != "text") hub.SetPcDialog(thread, true);
                SendResolved(id, outcome);
                AppLog.Append("request " + id + " closed after restart: " + outcome);
            }
            while (recentOutcomes.Count > RecentOutcomesLimit) recentOutcomes.RemoveAt(0);
            while (closedOrder.Count > ClosedOutcomesLimit) closedOutcomes.Remove(closedOrder.Dequeue());
        }

        private static Dictionary<string, object> ResolvedMessage(string id, string outcome)
        {
            return new Dictionary<string, object> { { "type", "resolved" }, { "request_id", id }, { "outcome", outcome } };
        }

        private static Dictionary<string, object> ModeMessage(ControlMode value)
        {
            return new Dictionary<string, object> { { "type", "mode" }, { "mode", ModeName(value) } };
        }

        private static string ModeName(ControlMode value)
        {
            return value == ControlMode.Pc ? "pc" : "phone";
        }
    }
}
