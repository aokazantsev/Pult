using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult
{
    internal sealed class PluginAgents : IAgent
    {
        public const string LostFeedNotice = "часть ленты потеряна";
        private const int CardTtlSeconds = 900;
        private const int BatchSize = 50;

        private readonly Broker broker;
        private readonly ThreadHub hub;
        private readonly object gate;
        private readonly PluginLimits limits;
        private readonly List<PluginPeer> peers = new List<PluginPeer>();
        private readonly Dictionary<string, ThreadState> threads = new Dictionary<string, ThreadState>(StringComparer.Ordinal);
        private readonly TaskBoard board;
        private long reports;
        private bool stopped;

        public PluginAgents(Broker broker, PluginLimits limits, string boardFolder)
        {
            board = new TaskBoard(peers, limits, boardFolder);
            this.broker = broker;
            this.limits = limits;
            hub = broker.Hub;
            gate = broker.Gate;
            broker.Attach(this);
        }

        public bool Open(PluginPeer peer)
        {
            lock (gate)
            {
                if (stopped) return false;
                peers.Add(peer);
                RefreshAbsent();
            }
            AppLog.Append("plugin connected: " + peer.Agent + " " + peer.AgentVersion + ", plugin " + peer.PluginVersion);
            return true;
        }

        public string Receive(PluginPeer peer, Dictionary<string, object> message)
        {
            lock (gate)
            {
                if (!peers.Contains(peer)) return "connection closed";
                switch (Json.String(message, "type"))
                {
                    case "thread":
                        return OnThread(peer, message);
                    case "entry":
                        return OnEntry(peer, message);
                    case "request":
                        return OnRequest(peer, message);
                    case "request_closed":
                        return OnRequestClosed(peer, message);
                    case "synced":
                        return OnSynced(peer);
                    case "reply":
                        return OnReply(peer, message);
                    default:
                        return "unexpected " + Json.String(message, "type");
                }
            }
        }

        public void Close(PluginPeer peer)
        {
            lock (gate)
            {
                if (!peers.Remove(peer)) return;
                foreach (PluginWait wait in peer.Waits.Values.Where(w => !w.Late).ToList()) wait.Lost();
                board.OnDisconnected(peer);
                foreach (ThreadState state in Known().Where(t => PluginThread.Of(t).Holder == peer)) Detach(state);
                RefreshAbsent();
            }
            AppLog.Append("plugin disconnected: " + peer.Agent);
        }

        public List<Dictionary<string, object>> StatusView()
        {
            lock (gate)
            {
                return peers.Select(p => new Dictionary<string, object>
                {
                    { "agent", p.Agent },
                    { "name", p.Name },
                    { "agent_version", p.AgentVersion },
                    { "plugin_version", p.PluginVersion },
                    { "can", p.CanCreate ? p.Can.Concat(new[] { PluginPeer.CanCreateTasks }).ToList() : new List<string>(p.Can) },
                    { "folder", p.Folder },
                    { "synced", p.Synced }
                }).ToList();
            }
        }

        public Dictionary<string, object> OnClientMessage(Dictionary<string, object> message)
        {
            string folder;
            lock (gate) folder = board.FolderOf(message);
            bool folderExists = TaskFolder.Exists(folder);
            lock (gate) return stopped ? null : board.Receive(message, folderExists);
        }

        public void BeginSession()
        {
            threads.Clear();
        }

        public bool Restore(ThreadState thread, Dictionary<string, object> saved)
        {
            PluginThread source = PluginThread.FromStorage(this, saved);
            if (source == null) return false;
            thread.Source = source;
            source.AbsentSince = limits.UtcNow();
            if (thread.Status == "working") thread.Status = "unknown";
            foreach (string line in StateFiles.ReadLines(KeysFile(thread)))
            {
                string key = Json.String(Json.TryParseObject(line), "key");
                if (key != null) source.Issued.Add(key);
            }
            threads[IndexOf(source.AgentId, source.Key)] = thread;
            return true;
        }

        public void EndSession()
        {
            foreach (PluginCard card in broker.PendingOf(this))
            {
                card.Released = true;
                broker.Drop(card);
            }
            foreach (PluginPeer peer in peers)
            {
                foreach (string id in peer.Waits.Where(w => w.Value.Thread != null).Select(w => w.Key).ToList()) peer.Waits.Remove(id);
            }
            foreach (ThreadState state in Known()) DropInDoubt(PluginThread.Of(state));
            threads.Clear();
        }

        public void Forget(ThreadState thread)
        {
            PluginThread source = PluginThread.Of(thread);
            threads.Remove(IndexOf(source.AgentId, source.Key));
            DropInDoubt(source);
            source.HistoryId = null;
            source.Held.Clear();
            source.Batch.Clear();
            source.BatchKeys.Clear();
            try
            {
                File.Delete(KeysFile(thread));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        public void Sync()
        {
            foreach (ThreadState state in Known()) Flush(state);
        }

        public void Tick()
        {
            DateTime now = limits.UtcNow();
            board.Tick();
            foreach (PluginPeer peer in peers)
            {
                foreach (PluginWait wait in peer.Waits.Values.Where(w => !w.Late && now >= w.DeadlineUtc).ToList())
                {
                    wait.Late = true;
                    wait.TimedOut();
                }
            }
            foreach (ThreadState state in Known())
            {
                PluginThread thread = PluginThread.Of(state);
                if (thread.AbsentSince.HasValue && !thread.Expired && now - thread.AbsentSince.Value >= limits.Absence) Expire(state);
            }
            Sync();
            RouteChanged();
        }

        public void RouteChanged()
        {
            if (!hub.Active) return;
            if (broker.Mode == ControlMode.Pc)
            {
                foreach (PluginCard card in broker.PendingOf(this).Where(c => !c.Handed)) CloseCard(card.Request, Outcome.ResolvedOnPc);
            }
            foreach (ThreadState state in Known().Where(t => PluginThread.Of(t).Holder == null))
            {
                PluginPeer peer = HeirOf(PluginThread.Of(state));
                if (peer != null) Take(state, peer);
            }
            foreach (PluginPeer peer in peers.Where(p => p.Synced)) EnterAsking(peer);
            foreach (ThreadState state in Known()) Settle(state);
        }

        public void Answer(PendingRequest request, Dictionary<string, object> response)
        {
            var card = (PluginCard)request;
            if (card.Response != null) return;
            card.Response = response;
            Settle(card.Thread);
        }

        public void Execute(PhoneCommand command)
        {
            PluginThread thread = PluginThread.Of(command.Thread);
            PluginPeer peer = thread.Holder;
            if (peer == null || !peer.Synced) peer = command.Kind == PhoneCommand.Send ? SenderOf(thread.AgentId) : null;
            if (peer == null)
            {
                broker.Complete(command, Outcome.Failed);
                return;
            }
            broker.MarkPassed(command);
            var wait = new PluginWait(command.Thread, limits.UtcNow() + limits.Reply,
                reply => broker.Complete(command, reply.ContainsKey("error") ? Outcome.Failed : Outcome.Answered),
                () => broker.Complete(command, Outcome.Unknown),
                () => broker.Complete(command, Outcome.Unknown));
            peer.Ask(command.Id, command.Kind == PhoneCommand.Send ? PluginCommands.Send(command.Id, thread.Key, command.Text) : PluginCommands.Interrupt(command.Id, thread.Key), wait);
        }

        public void Stop()
        {
            stopped = true;
            foreach (PluginPeer peer in peers)
            {
                foreach (PluginWait wait in peer.Waits.Values.Where(w => !w.Late).ToList()) wait.Lost();
                peer.Link.Close();
            }
            peers.Clear();
            foreach (PluginCard card in broker.PendingOf(this)) CloseCard(card.Request, Outcome.Expired);
        }

        public void FindFolders(int limit, Action<IList<string>> found)
        {
            lock (gate)
            {
                foreach (PluginPeer peer in peers.Where(p => p.Synced))
                {
                    string id = PluginCommands.NewId();
                    var wait = new PluginWait(null, limits.UtcNow() + limits.Reply,
                        reply => found(Json.Items(reply, "folders").Cast<string>().Where(f => !string.IsNullOrWhiteSpace(f)).Take(limit).ToList()),
                        () => { },
                        () => { });
                    peer.Ask(id, PluginCommands.Folders(id), wait);
                }
            }
        }

        private string OnThread(PluginPeer peer, Dictionary<string, object> message)
        {
            string key = Json.String(message, "thread");
            PluginReport report = peer.ReportOf(key);
            bool started = Json.String(message, "status") == "working" && (report == null || report.Status != "working");
            if (report == null)
            {
                report = new PluginReport();
                peer.Reports[key] = report;
            }
            report.Apply(message, ++reports);
            if (peer.Synced) board.OnThread(peer, key, report.Status);
            ThreadState state = Find(peer.Agent, key);
            if (state == null)
            {
                if (peer.Synced && started) Enter(peer, key);
                return null;
            }
            if (PluginThread.Of(state).Holder != peer)
            {
                Take(state, peer);
            }
            else
            {
                Apply(state, peer, report, true);
                Update(state);
            }
            Touch(state, peer);
            return null;
        }

        private string OnEntry(PluginPeer peer, Dictionary<string, object> message)
        {
            string key = Json.String(message, "thread");
            if (peer.ReportOf(key) == null) return "entry of an unnamed thread";
            ThreadState state = Find(peer.Agent, key);
            string history = Json.String(message, "history");
            if (history != null)
            {
                if (board.OnHistoryEntry(history, message)) return null;
                if (state == null || PluginThread.Of(state).HistoryId != history) return "entry of a closed history";
                Collect(state, message);
                return null;
            }
            if (!peer.Synced) return "live entry before synced";
            board.OnEntry(peer, message);
            if (state == null) state = Enter(peer, key);
            if (state == null) return null;
            Touch(state, peer);
            if (PluginThread.Of(state).HistoryId != null)
            {
                PluginThread.Of(state).Held.Add(message);
                return null;
            }
            Collect(state, message);
            Flush(state);
            return null;
        }

        private string OnRequest(PluginPeer peer, Dictionary<string, object> message)
        {
            string key = Json.String(message, "thread");
            PluginReport report = peer.ReportOf(key);
            if (report == null) return "request of an unnamed thread";
            report.Requests[Json.String(message, "request")] = message;
            if (!peer.Synced) return null;
            ThreadState state = Find(peer.Agent, key);
            if (state == null)
            {
                Enter(peer, key);
                return null;
            }
            Touch(state, peer);
            if (PluginThread.Of(state).Holder != peer) return null;
            Stand(state, message);
            Update(state);
            Settle(state);
            return null;
        }

        private string OnRequestClosed(PluginPeer peer, Dictionary<string, object> message)
        {
            string key = Json.String(message, "thread");
            string request = Json.String(message, "request");
            PluginReport report = peer.ReportOf(key);
            if (report == null) return "request of an unnamed thread";
            report.Requests.Remove(request);
            ThreadState state = Find(peer.Agent, key);
            if (state == null) return null;
            Touch(state, peer);
            PluginRequest standing;
            if (peer.Synced && PluginThread.Of(state).Holder == peer && PluginThread.Of(state).Requests.TryGetValue(request, out standing)) Finish(state, standing, Outcome.ResolvedOnPc);
            return null;
        }

        private string OnSynced(PluginPeer peer)
        {
            if (peer.Synced) return "repeated synced";
            peer.Synced = true;
            board.OnConnected(peer);
            foreach (ThreadState state in Known())
            {
                PluginThread thread = PluginThread.Of(state);
                if (thread.Holder == peer) Reconcile(state, peer);
                else if (thread.Holder == null && peer.Covers(thread.AgentId, thread.FolderPath)) Take(state, peer);
            }
            EnterAsking(peer);
            RefreshAbsent();
            return null;
        }

        private string OnReply(PluginPeer peer, Dictionary<string, object> message)
        {
            string id = Json.String(message, "id");
            PluginWait wait;
            if (!peer.Waits.TryGetValue(id, out wait)) return "reply to an unknown command";
            string problem = PluginRules.ReplyProblem(message, wait.Command);
            if (problem != null) return "reply to " + wait.Command + ": " + problem;
            peer.Waits.Remove(id);
            wait.Replied(message);
            string error = Json.String(message, "error");
            if (error != null) AppLog.Append("plugin " + peer.Agent + " refused a command: " + MessageRules.Cut(error, 64) + ", " + MessageRules.Cut(Json.String(message, "message") ?? "no message", 300));
            return null;
        }

        private void EnterAsking(PluginPeer peer)
        {
            foreach (string key in peer.Reports.Where(r => r.Value.Requests.Count > 0).Select(r => r.Key).ToList())
            {
                if (Find(peer.Agent, key) == null) Enter(peer, key);
            }
        }

        private ThreadState Enter(PluginPeer peer, string key)
        {
            PluginPeer holder = peers.Where(p => p.Agent == peer.Agent && p.ReportOf(key) != null).OrderByDescending(p => p.ReportOf(key).Order).First();
            ThreadState state = Create(holder, key, false);
            if (state == null) return null;
            Touch(state, peer);
            Settle(state);
            return state;
        }

        private ThreadState Create(PluginPeer peer, string key, bool parentOnly)
        {
            PluginReport report = peer.ReportOf(key);
            if (!hub.Active || report == null) return null;
            string marked = FolderMembership.MarkedFolderFor(report.Folder, hub.Folders);
            if (marked == null || !hub.MakeRoom()) return null;
            var thread = new PluginThread(this, peer.Agent, key) { Holder = peer, Name = peer.Name, FolderPath = report.Folder, Allowed = new List<string>(peer.Can) };
            var state = new ThreadState { Id = ThreadState.NewId(), Folder = FolderMembership.NameOf(marked), Source = thread, LastEventTicks = limits.UtcNow().Ticks };
            hub.Register(state);
            threads[IndexOf(peer.Agent, key)] = state;
            Apply(state, peer, report, !parentOnly);
            if (parentOnly) state.Status = "unknown";
            if (peer.Synced)
            {
                foreach (Dictionary<string, object> request in report.Requests.Values) Stand(state, request);
            }
            Update(state);
            hub.NoteLostState(state);
            return state;
        }

        private void Apply(ThreadState state, PluginPeer peer, PluginReport report, bool withParent)
        {
            PluginThread thread = PluginThread.Of(state);
            thread.ReportedTitle = report.Title;
            state.Title = thread.PickTitle();
            state.Status = report.Status;
            state.ErrorCode = report.Status == "error" ? MessageRules.Cut(report.Error ?? "unknown", 64) : null;
            if (report.Parent == null || report.Parent == thread.Key)
            {
                state.ParentId = null;
                return;
            }
            ThreadState parent = Find(peer.Agent, report.Parent);
            if (parent == null && withParent) parent = Create(peer, report.Parent, true);
            state.ParentId = parent == null ? null : parent.Id;
        }

        private void Take(ThreadState state, PluginPeer peer)
        {
            PluginThread thread = PluginThread.Of(state);
            thread.Holder = peer;
            thread.AbsentSince = null;
            thread.Expired = false;
            thread.Name = peer.Name;
            thread.Allowed = new List<string>(peer.Can);
            if (peer.Synced)
            {
                Reconcile(state, peer);
                return;
            }
            Apply(state, peer, peer.ReportOf(thread.Key), true);
            Update(state);
        }

        private void Reconcile(ThreadState state, PluginPeer peer)
        {
            PluginThread thread = PluginThread.Of(state);
            PluginReport report = peer.ReportOf(thread.Key);
            foreach (PluginRequest request in thread.Requests.Values.ToList())
            {
                if (report == null || !report.Requests.ContainsKey(request.Key)) Finish(state, request, request.Card != null && request.Card.Handed ? Outcome.Unknown : Outcome.Expired);
            }
            if (report != null)
            {
                Apply(state, peer, report, true);
                foreach (Dictionary<string, object> request in report.Requests.Values) Stand(state, request);
            }
            else if (state.Status == "working" || state.Status == "unknown")
            {
                state.Status = "done";
            }
            state.PcDialog = thread.Requests.Count > 0;
            Update(state);
            Settle(state);
            AskHistory(state);
        }

        private void Detach(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            foreach (PluginRequest request in thread.Requests.Values)
            {
                request.Unconfirmed = false;
                request.Refused = false;
            }
            PluginPeer heir = HeirOf(thread);
            if (heir != null)
            {
                Take(state, heir);
                return;
            }
            thread.Holder = null;
            thread.AbsentSince = limits.UtcNow();
            if (state.Status == "working") state.Status = "unknown";
            Update(state);
        }

        private void Expire(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            thread.Expired = true;
            foreach (PluginRequest request in thread.Requests.Values.ToList()) Finish(state, request, Outcome.Expired);
            state.PcDialog = false;
            thread.Allowed = AllowedWithoutHolder(thread);
            Update(state);
        }

        private void RefreshAbsent()
        {
            foreach (ThreadState state in Known())
            {
                PluginThread thread = PluginThread.Of(state);
                if (!thread.Expired) continue;
                List<string> allowed = AllowedWithoutHolder(thread);
                if (allowed.SequenceEqual(thread.Allowed)) continue;
                thread.Allowed = allowed;
                Update(state);
            }
        }

        private List<string> AllowedWithoutHolder(PluginThread thread)
        {
            var allowed = new List<string>();
            if (SenderOf(thread.AgentId) != null) allowed.Add(PluginPeer.CanSend);
            return allowed;
        }

        private PluginPeer SenderOf(string agent)
        {
            return peers.FirstOrDefault(p => p.Synced && p.Agent == agent && p.Can.Contains(PluginPeer.CanSend));
        }

        private PluginPeer HeirOf(PluginThread thread)
        {
            return peers.FirstOrDefault(p => p.Synced && p.Covers(thread.AgentId, thread.FolderPath));
        }

        private void Touch(ThreadState state, PluginPeer peer)
        {
            if (!peer.Synced) return;
            broker.NoteEvent();
            state.LastEventTicks = limits.UtcNow().Ticks;
            AskHistory(state);
        }

        private void Update(ThreadState state)
        {
            if (!IsKnown(state)) return;
            hub.Persist(state);
            hub.PushThread(state);
        }

        private void Stand(ThreadState state, Dictionary<string, object> message)
        {
            PluginThread thread = PluginThread.Of(state);
            string key = Json.String(message, "request");
            if (!thread.Requests.ContainsKey(key)) thread.Requests[key] = new PluginRequest(key, message);
            state.PcDialog = true;
        }

        private void Settle(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            if (thread.Holder == null || !thread.Holder.Synced || !IsKnown(state)) return;
            foreach (PluginRequest request in thread.Requests.Values.ToList())
            {
                if (request.Card != null)
                {
                    if (request.Card.Response != null && !request.Card.Handed) Pass(state, request);
                }
                else if (!request.Unconfirmed && !request.Refused && Answerable(request) && broker.RouteRefusal() == null)
                {
                    OpenCard(state, request);
                }
            }
        }

        private bool Answerable(PluginRequest request)
        {
            return request.Kind == "permission" || (request.Kind == "choice" && broker.PhoneHasChoice);
        }

        private void OpenCard(ThreadState state, PluginRequest request)
        {
            Flush(state);
            PluginCard card = PluginView.Card(request, state);
            request.Card = card;
            broker.Add(card);
            AppLog.Append("request " + card.Id + " " + card.KindName + " of plugin " + PluginThread.Of(state).AgentId + ": sent");
            broker.Dispatch(card, DateTime.UtcNow.AddSeconds(CardTtlSeconds), delegate
            {
                lock (gate)
                {
                    if (card.Released || card.Handed || !broker.Drop(card)) return;
                    card.Released = true;
                    request.Card = null;
                    request.Refused = true;
                    broker.SaveSession();
                    AppLog.Append("request " + card.Id + ": relay refused, stays on pc");
                }
            });
        }

        private void Pass(ThreadState state, PluginRequest request)
        {
            PluginThread thread = PluginThread.Of(state);
            PluginCard card = request.Card;
            card.Handed = true;
            broker.SaveSession();
            string id = PluginCommands.NewId();
            string reason = Json.String(card.Response, "reason");
            Dictionary<string, object> command = card.Kind == RequestKind.Choice
                ? PluginCommands.Answers(id, thread.Key, request.Key, card.Response["answers"])
                : PluginCommands.Decision(id, thread.Key, request.Key, Json.String(card.Response, "decision"), request.ReasonAllowed && !string.IsNullOrEmpty(reason) ? reason : null);
            var wait = new PluginWait(state, limits.UtcNow() + limits.Reply,
                reply => OnAnswerReply(state, request, Json.String(reply, "error")),
                delegate
                {
                    if (request.Card != card) return;
                    CloseCard(request, Outcome.Unknown);
                    request.Unconfirmed = true;
                },
                delegate
                {
                    if (request.Card == card) CloseCard(request, Outcome.Unknown);
                });
            thread.Holder.Ask(id, command, wait);
        }

        private void OnAnswerReply(ThreadState state, PluginRequest request, string error)
        {
            PluginRequest standing;
            if (!PluginThread.Of(state).Requests.TryGetValue(request.Key, out standing) || standing != request) return;
            if (error == null || error == "gone")
            {
                Finish(state, request, error == null ? Outcome.Answered : Outcome.ResolvedOnPc);
                return;
            }
            CloseCard(request, Outcome.Expired);
            request.Unconfirmed = false;
            Settle(state);
        }

        private void Finish(ThreadState state, PluginRequest request, string outcome)
        {
            PluginThread thread = PluginThread.Of(state);
            thread.Requests.Remove(request.Key);
            DropFromReports(thread, request);
            CloseCard(request, outcome);
            state.PcDialog = thread.Requests.Count > 0;
            Update(state);
        }

        private void DropInDoubt(PluginThread thread)
        {
            foreach (PluginRequest request in thread.Requests.Values.Where(r => r.InDoubt)) DropFromReports(thread, request);
        }

        private void DropFromReports(PluginThread thread, PluginRequest request)
        {
            foreach (PluginPeer peer in peers.Where(p => p.Agent == thread.AgentId))
            {
                PluginReport report = peer.ReportOf(thread.Key);
                if (report != null) report.Requests.Remove(request.Key);
            }
        }

        private void CloseCard(PluginRequest request, string outcome)
        {
            PluginCard card = request.Card;
            if (card == null) return;
            request.Card = null;
            card.Released = true;
            broker.Retire(card, outcome);
            broker.SaveSession();
            AppLog.Append("request " + card.Id + ": " + outcome);
            broker.SendResolved(card.Id, outcome);
        }

        private void AskHistory(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            PluginPeer holder = thread.Holder;
            if (holder == null || !holder.Synced || thread.HistoryAsked == holder || !IsKnown(state)) return;
            string id = PluginCommands.NewId();
            thread.HistoryAsked = holder;
            thread.HistoryId = id;
            var wait = new PluginWait(state, limits.UtcNow() + limits.History,
                reply => EndHistory(state, id, reply.ContainsKey("error") && Json.String(reply, "error") != "gone"),
                () => EndHistory(state, id, true),
                delegate
                {
                    if (thread.HistoryId != id) return;
                    thread.HistoryId = null;
                    thread.Held.Clear();
                    Flush(state);
                });
            holder.Ask(id, PluginCommands.History(id, thread.Key, FeedEntry.Seconds(hub.PairedAtUtc)), wait);
        }

        private void EndHistory(ThreadState state, string id, bool lost)
        {
            PluginThread thread = PluginThread.Of(state);
            if (thread.HistoryId != id) return;
            thread.HistoryId = null;
            if (lost) thread.Batch.Add(FeedEntry.Notice(LostFeedNotice, FeedEntry.Seconds(limits.UtcNow())));
            List<Dictionary<string, object>> held = thread.Held.ToList();
            thread.Held.Clear();
            foreach (Dictionary<string, object> message in held) Collect(state, message);
            Flush(state);
        }

        private void Collect(ThreadState state, Dictionary<string, object> message)
        {
            PluginThread thread = PluginThread.Of(state);
            string key = Json.String(message, "key");
            if (Json.Long(message, "at", 0) < FeedEntry.Seconds(hub.PairedAtUtc) || !thread.Issued.Add(key)) return;
            if (thread.FirstUser == null && Json.String(message, "kind") == "user")
            {
                thread.FirstUser = MessageRules.Cut(Json.String(message, "text"), 120);
                state.Title = thread.PickTitle();
            }
            thread.Batch.Add(PluginView.Entry(message, state.CallIds, broker.IsSentText(Json.String(message, "send"), state.Id)));
            thread.BatchKeys.Add(key);
            if (thread.Batch.Count >= BatchSize) Flush(state);
        }

        private void Flush(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            if (thread.Batch.Count == 0) return;
            List<string> keys = thread.BatchKeys.Select(k => Json.Write(new Dictionary<string, object> { { "key", k } })).ToList();
            var entries = new List<Dictionary<string, object>>(thread.Batch);
            thread.Batch.Clear();
            thread.BatchKeys.Clear();
            hub.PushThread(state);
            hub.AppendEntries(state, entries);
            if (keys.Count > 0) StateFiles.Append(KeysFile(state), keys);
        }

        private IEnumerable<ThreadState> Known()
        {
            return threads.Values.ToList().Where(IsKnown);
        }

        private bool IsKnown(ThreadState state)
        {
            PluginThread thread = PluginThread.Of(state);
            return Find(thread.AgentId, thread.Key) == state;
        }

        private ThreadState Find(string agent, string key)
        {
            ThreadState state;
            return threads.TryGetValue(IndexOf(agent, key), out state) ? state : null;
        }

        private string KeysFile(ThreadState state)
        {
            return Path.Combine(hub.SessionDirectory, "thread-" + state.Id + ".keys");
        }

        private static string IndexOf(string agent, string key)
        {
            return agent + "\n" + key;
        }
    }
}
