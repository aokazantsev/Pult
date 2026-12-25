using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult
{
    internal sealed class ThreadHub
    {
        public const int MaxThreads = 100;
        public const string RestartNotice = "Pult на ПК перезапущен, часть ленты потеряна";

        private readonly object gate;
        private readonly IRelay relay;
        private readonly string stateRoot;
        private readonly Dictionary<string, ThreadState> byId = new Dictionary<string, ThreadState>(StringComparer.Ordinal);
        private bool active;
        private string pair;
        private DateTime pairedAtUtc;
        private List<string> folders = new List<string>();
        private bool stateLost;
        private bool restoring;

        public ThreadHub(object gate, IRelay relay, string stateRoot)
        {
            this.gate = gate;
            this.relay = relay;
            this.stateRoot = stateRoot;
        }

        public Func<string, bool> HasOpenRequest = id => false;

        public bool Active
        {
            get
            {
                lock (gate) return active;
            }
        }

        public string Pair
        {
            get
            {
                lock (gate) return pair;
            }
        }

        public DateTime PairedAtUtc
        {
            get
            {
                lock (gate) return pairedAtUtc;
            }
        }

        public IList<string> Folders
        {
            get
            {
                lock (gate) return folders;
            }
        }

        public string SessionDirectory
        {
            get { return pair == null ? null : Path.Combine(stateRoot, "state-" + pair); }
        }

        public string SessionFile
        {
            get { return Path.Combine(SessionDirectory, "session.json"); }
        }

        public void Begin(string pairId, DateTime pairedAt, IList<string> marked, bool restored)
        {
            lock (gate)
            {
                Clear();
                active = true;
                pair = pairId;
                pairedAtUtc = pairedAt;
                folders = new List<string>(marked);
                stateLost = false;
                restoring = restored;
                if (!restored) return;
                Dictionary<string, object> session = StateFiles.Read(SessionFile);
                if (session == null)
                {
                    stateLost = true;
                    AppLog.Append("session state of " + pairId + " is missing: threads start over");
                    DropThreadFiles();
                    restoring = false;
                }
            }
        }

        public void RestoreThreads(IList<IAgent> agents)
        {
            lock (gate)
            {
                if (!restoring) return;
                foreach (string file in Directory.GetFiles(SessionDirectory, "thread-*.json"))
                {
                    Dictionary<string, object> saved = StateFiles.Read(file);
                    ThreadState state = ThreadState.FromStorage(saved);
                    if (state == null) continue;
                    foreach (IAgent agent in agents)
                    {
                        if (!agent.Restore(state, saved)) continue;
                        Register(state);
                        break;
                    }
                }
                restoring = false;
            }
        }

        public void NoteLostState(ThreadState state)
        {
            lock (gate)
            {
                if (!stateLost) return;
                PushThread(state);
                AppendEntries(state, new List<Dictionary<string, object>> { FeedEntry.Notice(RestartNotice, FeedEntry.Seconds(DateTime.UtcNow)) });
            }
        }

        private void DropThreadFiles()
        {
            if (!Directory.Exists(SessionDirectory)) return;
            foreach (string file in Directory.GetFiles(SessionDirectory, "thread-*").Concat(new[] { Path.Combine(SessionDirectory, "uuids.txt") }))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        public void End()
        {
            lock (gate)
            {
                string directory = SessionDirectory;
                Clear();
                active = false;
                pair = null;
                if (directory != null) StateFiles.DeleteDirectory(directory);
            }
        }

        public ThreadState Find(string threadId)
        {
            lock (gate)
            {
                ThreadState state;
                return threadId != null && byId.TryGetValue(threadId, out state) ? state : null;
            }
        }

        public List<ThreadState> All()
        {
            lock (gate) return byId.Values.ToList();
        }

        public void SetPcDialog(ThreadState state, bool value)
        {
            lock (gate)
            {
                if (state.PcDialog == value) return;
                state.PcDialog = value;
                Persist(state);
                PushThread(state);
            }
        }

        public void SetStatus(ThreadState state, string status)
        {
            lock (gate)
            {
                if (state.Status == status) return;
                state.Status = status;
                if (status == "working") state.TurnNote = null;
                Persist(state);
                PushThread(state);
            }
        }

        public void SetTurnNote(ThreadState state, string note)
        {
            lock (gate)
            {
                if (state.TurnNote == note) return;
                state.TurnNote = note;
                Persist(state);
                PushThread(state);
            }
        }

        public Dictionary<string, object> Describe(ThreadState state, bool withLastSeq)
        {
            var description = new Dictionary<string, object>
            {
                { "thread", state.Id },
                { "title", state.Title },
                { "folder", state.Folder },
                { "status", state.Status },
                { "pc_dialog", state.PcDialog }
            };
            if (state.Status == "error" && state.ErrorCode != null) description["error"] = state.ErrorCode;
            if (state.ParentId != null) description["parent"] = state.ParentId;
            if (state.ForkTitle != null)
            {
                var fork = new Dictionary<string, object> { { "title", state.ForkTitle } };
                if (state.ForkThreadId != null) fork["thread"] = state.ForkThreadId;
                description["fork_of"] = fork;
            }
            if (state.TurnNote != null) description["turn_note"] = state.TurnNote;
            if (state.Source.AgentName != null)
            {
                description["agent"] = state.Source.AgentName;
                description["can"] = state.Source.Can.Cast<object>().ToArray();
            }
            if (withLastSeq) description["last_seq"] = state.LastSeq;
            return description;
        }

        public void QueueSnapshot(string mode, List<Dictionary<string, object>> requests, List<Dictionary<string, object>> outcomes, IDictionary<string, long> helloFeeds)
        {
            lock (gate)
            {
                if (!active) return;
                string snapshotId = "s-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                var parts = new List<Dictionary<string, object>>();
                var current = NewPart(snapshotId, 1, mode);
                foreach (ThreadState state in byId.Values.OrderByDescending(t => t.LastEventTicks)) current = AddToPart(parts, current, snapshotId, "threads", Describe(state, true));
                foreach (Dictionary<string, object> request in requests) current = AddToPart(parts, current, snapshotId, "requests", request);
                foreach (Dictionary<string, object> outcome in outcomes) current = AddToPart(parts, current, snapshotId, "outcomes", outcome);
                parts.Add(current);
                for (int i = 0; i < parts.Count; i++) parts[i]["last"] = i == parts.Count - 1;
                foreach (Dictionary<string, object> part in parts) relay.SendLive(part);
                foreach (ThreadState state in byId.Values) state.LastSentDescription = Json.Write(Describe(state, false));
                QueueTails(helloFeeds);
            }
        }

        private void QueueTails(IDictionary<string, long> helloFeeds)
        {
            var known = new Dictionary<string, long>();
            foreach (ThreadState state in byId.Values)
            {
                long seq;
                if (helloFeeds.TryGetValue(state.Id, out seq)) known[state.Id] = Math.Max(seq, state.PhoneSent);
                else if (state.PhoneSent > 0) known[state.Id] = state.PhoneSent;
            }
            var plan = new List<TailThread>();
            foreach (ThreadState state in byId.Values) plan.Add(new TailThread { Thread = state.Id, LastSeq = state.LastSeq, OpenRequest = HasOpenRequest(state.Id), LastEvent = state.LastEventTicks });
            Dictionary<string, long[]> ranges = TailPlan.Compute(known, plan, (thread, first, last) => TailCost(byId[thread.Thread], first, last));
            foreach (TailThread thread in plan.OrderBy(t => t.OpenRequest ? 0 : 1).ThenByDescending(t => t.LastEvent))
            {
                long[] range = ranges[thread.Thread];
                if (range == null) continue;
                ThreadState state = byId[thread.Thread];
                if (range[0] - 1 > state.PhoneSent) state.PhoneSent = range[0] - 1;
                var entries = state.Ring.Where(e => Seq(e) >= range[0] && Seq(e) <= range[1]).ToList();
                if (entries.Count > 0) SendFeed(state, entries);
            }
        }

        private static long TailCost(ThreadState state, long first, long last)
        {
            long bytes = 0;
            int entries = 0;
            foreach (Dictionary<string, object> entry in state.Ring)
            {
                long seq = Seq(entry);
                if (seq < first || seq > last) continue;
                bytes += MessageRules.Size(entry) + 1;
                entries++;
            }
            long missing = (last - first + 1) - entries;
            if (missing > 0) bytes += missing * MessageRules.ItemBytes;
            long messages = bytes / MessageRules.MessageBytes + 1;
            return bytes + messages * FeedHeaderBytes;
        }

        private const int FeedHeaderBytes = 200;

        private static Dictionary<string, object> NewPart(string snapshotId, int number, string mode)
        {
            var part = new Dictionary<string, object> { { "type", "snapshot" }, { "snapshot", snapshotId }, { "part", (long)number } };
            if (number == 1) part["mode"] = mode;
            part["last"] = false;
            return part;
        }

        private static Dictionary<string, object> AddToPart(List<Dictionary<string, object>> parts, Dictionary<string, object> current, string snapshotId, string field, Dictionary<string, object> item)
        {
            object existing;
            var list = current.TryGetValue(field, out existing) ? (List<object>)existing : null;
            if (list == null)
            {
                list = new List<object>();
                current[field] = list;
            }
            list.Add(item);
            if (MessageRules.Size(current) <= MessageRules.MessageBytes) return current;
            list.RemoveAt(list.Count - 1);
            if (list.Count == 0) current.Remove(field);
            bool onlyHeader = !current.ContainsKey("threads") && !current.ContainsKey("requests") && !current.ContainsKey("outcomes");
            if (onlyHeader)
            {
                list = new List<object>();
                current[field] = list;
                list.Add(item);
                return current;
            }
            parts.Add(current);
            Dictionary<string, object> next = NewPart(snapshotId, parts.Count + 1, null);
            next[field] = new List<object> { item };
            return next;
        }

        private static long Seq(Dictionary<string, object> entry)
        {
            return Convert.ToInt64(entry["seq"]);
        }

        public void AppendEntries(ThreadState state, List<Dictionary<string, object>> entries)
        {
            foreach (Dictionary<string, object> entry in entries)
            {
                entry["seq"] = state.NextSeq++;
                state.Ring.Add(entry);
            }
            while (state.Ring.Count > ThreadState.RingSize) state.Ring.RemoveAt(0);
            Persist(state);
            SendFeed(state, entries);
        }

        private void SendFeed(ThreadState state, List<Dictionary<string, object>> entries)
        {
            var batch = new List<object>();
            int bytes = 200;
            foreach (Dictionary<string, object> entry in entries)
            {
                int size = MessageRules.Size(entry) + 1;
                if (batch.Count > 0 && bytes + size > MessageRules.MessageBytes) bytes = Flush(state, batch);
                batch.Add(entry);
                bytes += size;
            }
            if (batch.Count > 0) Flush(state, batch);
        }

        private int Flush(ThreadState state, List<object> batch)
        {
            long first = Convert.ToInt64(((Dictionary<string, object>)batch[0])["seq"]);
            long last = Convert.ToInt64(((Dictionary<string, object>)batch[batch.Count - 1])["seq"]);
            var message = new Dictionary<string, object> { { "type", "feed" }, { "thread", state.Id }, { "entries", new List<object>(batch) } };
            ThreadState target = state;
            relay.SendLive(message, delegate
            {
                lock (gate)
                {
                    if (relay.PhoneStreamOpen && first <= target.PhoneSent + 1 && last > target.PhoneSent) target.PhoneSent = last;
                }
            });
            batch.Clear();
            return 200;
        }

        public void PushThread(ThreadState state)
        {
            string description = Json.Write(Describe(state, false));
            if (description == state.LastSentDescription) return;
            state.LastSentDescription = description;
            var message = Describe(state, false);
            message["type"] = "thread";
            relay.SendLive(message);
        }

        public void Persist(ThreadState state)
        {
            if (!active || pair == null) return;
            StateFiles.Write(Path.Combine(SessionDirectory, "thread-" + state.Id + ".json"), state.ToStorage());
        }

        public void Register(ThreadState state)
        {
            byId[state.Id] = state;
        }

        private void Clear()
        {
            byId.Clear();
        }

        public bool MakeRoom()
        {
            if (byId.Count < MaxThreads) return true;
            ThreadState victim = byId.Values.Where(t => t.Status == "ended" && !HasOpenRequest(t.Id)).OrderBy(t => t.LastEventTicks).FirstOrDefault();
            if (victim == null) victim = byId.Values.Where(t => !HasOpenRequest(t.Id)).OrderBy(t => t.LastEventTicks).FirstOrDefault();
            if (victim == null) return false;
            Remove(victim);
            return true;
        }

        private void Remove(ThreadState victim)
        {
            byId.Remove(victim.Id);
            victim.Source.Agent.Forget(victim);
            foreach (ThreadState other in byId.Values)
            {
                if (other.ParentId != victim.Id && other.ForkThreadId != victim.Id) continue;
                if (other.ParentId == victim.Id) other.ParentId = null;
                if (other.ForkThreadId == victim.Id) other.ForkThreadId = null;
                Persist(other);
                PushThread(other);
            }
            try
            {
                File.Delete(Path.Combine(SessionDirectory, "thread-" + victim.Id + ".json"));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            AppLog.Append("thread " + victim.Id + " dropped: more than " + MaxThreads + " threads");
        }
    }
}
