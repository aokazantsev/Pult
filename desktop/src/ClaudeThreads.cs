using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult
{
    internal sealed class ClaudeThreads
    {
        private const int NegativeLimit = 1000;
        private const int StartCwdLimit = 2000;
        private const int PhoneTextLimit = 20;
        private const long EventReadBytes = TranscriptCursor.ChunkBytes;
        private const long TickReadBytes = 2 * TranscriptCursor.ChunkBytes;
        private const long RequestReadBytes = 32 * TranscriptCursor.ChunkBytes;

        private readonly object gate;
        private readonly IAgent agent;
        private readonly ThreadHub hub;
        private readonly DesktopSessions sessions;
        private readonly Dictionary<string, ThreadState> byHost = new Dictionary<string, ThreadState>(StringComparer.Ordinal);
        private readonly Dictionary<string, ThreadState> bySession = new Dictionary<string, ThreadState>(StringComparer.Ordinal);
        private readonly HashSet<string> negative = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> issued = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> startCwds = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> continued = new HashSet<string>(StringComparer.Ordinal);

        public ClaudeThreads(object gate, IAgent agent, ThreadHub hub, DesktopSessions sessions)
        {
            this.gate = gate;
            this.agent = agent;
            this.hub = hub;
            this.sessions = sessions;
        }

        private string IssuedFile
        {
            get { return Path.Combine(hub.SessionDirectory, "uuids.txt"); }
        }

        public void Begin()
        {
            Clear();
            foreach (string uuid in StateFiles.ReadLines(IssuedFile)) issued.Add(uuid);
        }

        public void Clear()
        {
            byHost.Clear();
            bySession.Clear();
            negative.Clear();
            issued.Clear();
        }

        public void Restore(ThreadState state, Dictionary<string, object> saved)
        {
            state.Source = ClaudeThread.FromStorage(agent, saved);
            Index(state);
        }

        public void Forget(ThreadState state)
        {
            ClaudeThread claude = ClaudeThread.Of(state);
            if (claude.HostId != null) byHost.Remove(claude.HostId);
            foreach (string id in claude.SessionIds) bySession.Remove(id);
        }

        private void Register(ThreadState state)
        {
            hub.Register(state);
            Index(state);
        }

        private void Index(ThreadState state)
        {
            ClaudeThread claude = ClaudeThread.Of(state);
            if (claude.HostId != null) byHost[claude.HostId] = state;
            foreach (string id in claude.SessionIds) bySession[id] = state;
        }

        private static ThreadState NewThread(string marked, ClaudeThread claude)
        {
            return new ThreadState
            {
                Id = ThreadState.NewId(),
                Folder = FolderMembership.NameOf(marked),
                Title = claude.PickTitle(),
                Source = claude,
                LastEventTicks = DateTime.UtcNow.Ticks
            };
        }

        private static string StorageWithoutFeed(ThreadState state)
        {
            return Json.Write(state.ToStorage().Where(p => p.Key != "ring" && p.Key != "last_event" && p.Key != "next_seq").ToDictionary(p => p.Key, p => p.Value));
        }

        public void RememberStart(HookEvent hookEvent)
        {
            if (hookEvent.Name != "SessionStart" || hookEvent.SessionId.Length == 0) return;
            lock (gate)
            {
                if (hookEvent.Source == "startup")
                {
                    if (string.IsNullOrEmpty(hookEvent.Cwd)) return;
                    if (startCwds.Count >= StartCwdLimit) startCwds.Clear();
                    startCwds[hookEvent.SessionId] = hookEvent.Cwd;
                    return;
                }
                if (continued.Count >= StartCwdLimit) continued.Clear();
                continued.Add(hookEvent.SessionId);
            }
        }

        public ThreadState Admit(HookEvent hookEvent)
        {
            lock (gate)
            {
                if (!hub.Active || hookEvent.SessionId.Length == 0) return null;
                string host = hookEvent.HostSessionId;
                ThreadState state;
                if (bySession.TryGetValue(hookEvent.SessionId, out state))
                {
                    ClaudeThread known = ClaudeThread.Of(state);
                    if (host != null && known.HostId == null && !byHost.ContainsKey(host) && sessions.Owns(host, hookEvent.SessionId))
                    {
                        known.HostId = host;
                        known.DesktopApp = true;
                        byHost[host] = state;
                        hub.Persist(state);
                    }
                    return state;
                }
                if (negative.Contains(hookEvent.SessionId)) return null;
                if (host != null && byHost.TryGetValue(host, out state))
                {
                    if (!ContinuesHost(host, hookEvent.SessionId))
                    {
                        host = null;
                    }
                    else
                    {
                        string moved = MovedFolder(host, hookEvent.SessionId, state);
                        if (moved == null)
                        {
                            bySession[hookEvent.SessionId] = state;
                            ClaudeThread.Of(state).SessionIds.Add(hookEvent.SessionId);
                            return state;
                        }
                        if (moved.Length == 0)
                        {
                            if (negative.Count >= NegativeLimit) negative.Clear();
                            negative.Add(hookEvent.SessionId);
                            return null;
                        }
                        ClaudeThread.Of(state).HostId = null;
                        hub.Persist(state);
                    }
                }
                DesktopMeta meta = host == null ? sessions.Find(null, hookEvent.SessionId) : HostMeta(host, hookEvent.SessionId);
                if (host != null && meta != null && !string.IsNullOrEmpty(meta.CliSessionId) && !ContinuesHost(host, hookEvent.SessionId))
                {
                    host = null;
                    meta = sessions.Find(null, hookEvent.SessionId);
                }
                if (hookEvent.HostSessionId != null && host == null) AppLog.Append("session " + hookEvent.SessionId + " runs inside desktop thread " + hookEvent.HostSessionId + ": separate thread");
                string marked = ResolveFolder(hookEvent, meta);
                if (marked == null)
                {
                    if (negative.Count >= NegativeLimit) negative.Clear();
                    negative.Add(hookEvent.SessionId);
                    return null;
                }
                if (!hub.MakeRoom()) return null;
                var claude = new ClaudeThread(agent) { HostId = host ?? (meta == null ? null : meta.LocalId), DesktopApp = host != null };
                claude.SessionIds.Add(hookEvent.SessionId);
                if (meta != null) claude.MetaTitle = meta.Title;
                state = NewThread(marked, claude);
                Register(state);
                AttachRelations(state, meta);
                hub.Persist(state);
                hub.NoteLostState(state);
                return state;
            }
        }

        public void ApplyEvent(ThreadState state, HookEvent hookEvent)
        {
            lock (gate)
            {
                ClaudeThread claude = ClaudeThread.Of(state);
                string before = StorageWithoutFeed(state);
                if (!string.IsNullOrEmpty(hookEvent.SessionTitle)) claude.EventTitle = hookEvent.SessionTitle;
                state.LastEventTicks = DateTime.UtcNow.Ticks;
                if (hookEvent.Name == "Interrupt") claude.Interruptions++;
                hookEvent.InterruptionsBefore = claude.Interruptions;
                string transcript = hookEvent.TranscriptPath;
                if (!string.IsNullOrEmpty(transcript) && !claude.Cursors.Any(c => string.Equals(c.Path, transcript, StringComparison.OrdinalIgnoreCase)))
                {
                    claude.Cursors.Add(TranscriptCursor.FromTime(transcript, hub.PairedAtUtc));
                    while (claude.Cursors.Count > ClaudeThread.MaxTranscripts) claude.Cursors.RemoveAt(0);
                }
                string status = hookEvent.ToolInterrupted ? null : StatusFor(hookEvent.Name);
                if (status != null)
                {
                    state.Status = status;
                    state.ErrorCode = status == "error" ? MessageRules.Cut(Json.String(hookEvent.Data, "error") ?? "unknown", 64) : null;
                    if (status == "working" || status == "ended") state.TurnNote = null;
                }
                if (hookEvent.Name != "Notification" && hookEvent.Name != "PermissionRequest") state.PcDialog = false;
                state.Title = claude.PickTitle();
                hub.PushThread(state);
                long budget = EventReadBytes;
                SyncLocked(state, ref budget);
                state.Title = claude.PickTitle();
                hub.PushThread(state);
                string after = StorageWithoutFeed(state);
                if (after != before) hub.Persist(state);
            }
        }

        public void Sync(ThreadState state)
        {
            lock (gate)
            {
                long budget = RequestReadBytes;
                SyncLocked(state, ref budget);
                hub.PushThread(state);
            }
        }

        public void Sync()
        {
            lock (gate)
            {
                long budget = TickReadBytes;
                foreach (ThreadState state in hub.All().Where(t => t.Source.Agent == agent).OrderByDescending(t => t.LastEventTicks))
                {
                    if (budget <= 0) break;
                    if (ClaudeThread.Of(state).Cursors.Count == 0) continue;
                    if (SyncLocked(state, ref budget)) hub.PushThread(state);
                }
            }
        }

        public void NotePhoneText(ThreadState state, string text, string requestId)
        {
            lock (gate)
            {
                List<PhoneText> texts = ClaudeThread.Of(state).PhoneTexts;
                texts.Add(new PhoneText { Text = text, RequestId = requestId });
                while (texts.Count > PhoneTextLimit) texts.RemoveAt(0);
                hub.Persist(state);
            }
        }

        private bool SyncLocked(ThreadState state, ref long budget)
        {
            ClaudeThread claude = ClaudeThread.Of(state);
            if (claude.Cursors.Count == 0 || hub.Pair == null) return false;
            var context = new AdapterContext { PairedAtUtc = hub.PairedAtUtc, Issued = issued, CallIds = state.CallIds, PhoneTexts = claude.PhoneTexts, PeerResolver = ResolvePeer };
            foreach (TranscriptCursor cursor in claude.Cursors)
            {
                while (budget > 0)
                {
                    List<string> lines = cursor.ReadNew();
                    if (cursor.LastReadBytes == 0) break;
                    budget -= cursor.LastReadBytes;
                    if (lines.Count > 0) TranscriptAdapter.Parse(lines, context);
                }
            }
            if (context.CustomTitle != null) claude.TranscriptTitle = context.CustomTitle;
            if (claude.FirstUser == null && context.FirstUserText != null) claude.FirstUser = context.FirstUserText;
            state.Title = claude.PickTitle();
            if (context.NewUuids.Count > 0) StateFiles.Append(IssuedFile, context.NewUuids);
            if (context.Entries.Count == 0)
            {
                if (context.CustomTitle == null) return false;
                hub.Persist(state);
                return true;
            }
            hub.AppendEntries(state, context.Entries);
            return true;
        }

        private string[] ResolvePeer(string localId)
        {
            ThreadState other;
            DesktopMeta meta = sessions.ByLocalId(localId);
            string title = meta == null ? null : meta.Title;
            if (byHost.TryGetValue(localId, out other)) return new[] { title ?? other.Title, other.Id };
            return new[] { title ?? "…", null };
        }

        private DesktopMeta HostMeta(string host, string sessionId)
        {
            DesktopMeta current = sessions.Find(null, sessionId);
            return current != null && current.LocalId == host ? current : sessions.ByLocalId(host);
        }

        private string MovedFolder(string host, string sessionId, ThreadState state)
        {
            DesktopMeta meta = HostMeta(host, sessionId);
            string origin = meta == null ? null : (meta.OriginCwd ?? meta.Cwd);
            if (origin == null) return null;
            string marked = FolderMembership.MarkedFolderFor(origin, hub.Folders);
            if (marked == null) return "";
            return FolderMembership.NameOf(marked) == state.Folder ? null : marked;
        }

        private bool ContinuesHost(string host, string sessionId)
        {
            return continued.Contains(sessionId) || sessions.Owns(host, sessionId);
        }

        private string ResolveFolder(HookEvent hookEvent, DesktopMeta meta)
        {
            string origin = meta == null ? null : (meta.OriginCwd ?? meta.Cwd);
            if (origin == null) startCwds.TryGetValue(hookEvent.SessionId, out origin);
            if (origin != null) return FolderMembership.MarkedFolderFor(origin, hub.Folders);
            return FolderMembership.FromTranscriptDirectory(hookEvent.TranscriptPath, hub.Folders);
        }

        private void AttachRelations(ThreadState state, DesktopMeta meta)
        {
            if (meta == null) return;
            if (!string.IsNullOrEmpty(meta.SpawnedFromLocalId))
            {
                ThreadState parent = ParentFor(meta.SpawnedFromLocalId, meta.SpawnedFromTitle);
                if (parent != null) state.ParentId = parent.Id;
            }
            if (!string.IsNullOrEmpty(meta.ForkedFromLocalId))
            {
                ThreadState source;
                byHost.TryGetValue(meta.ForkedFromLocalId, out source);
                DesktopMeta sourceMeta = sessions.ByLocalId(meta.ForkedFromLocalId);
                string title = sourceMeta != null && !string.IsNullOrWhiteSpace(sourceMeta.Title) ? sourceMeta.Title : (source == null ? null : source.Title);
                if (title != null)
                {
                    state.ForkTitle = MessageRules.Cut(title.Replace('\n', ' ').Trim(), 120);
                    if (source != null) state.ForkThreadId = source.Id;
                }
            }
        }

        private ThreadState ParentFor(string localId, string fallbackTitle)
        {
            ThreadState parent;
            if (byHost.TryGetValue(localId, out parent)) return parent;
            DesktopMeta meta = sessions.ByLocalId(localId);
            if (meta == null) return null;
            string marked = FolderMembership.MarkedFolderFor(meta.OriginCwd ?? meta.Cwd, hub.Folders);
            if (marked == null || !hub.MakeRoom()) return null;
            var claude = new ClaudeThread(agent) { HostId = localId, DesktopApp = true, MetaTitle = string.IsNullOrWhiteSpace(meta.Title) ? fallbackTitle : meta.Title };
            parent = NewThread(marked, claude);
            Register(parent);
            hub.Persist(parent);
            hub.PushThread(parent);
            hub.NoteLostState(parent);
            return parent;
        }

        public static string StatusFor(string eventName)
        {
            switch (eventName)
            {
                case "SessionStart":
                case "UserPromptSubmit":
                case "PostToolUse":
                case "PostToolUseFailure":
                    return "working";
                case "Stop":
                case "Interrupt":
                    return "done";
                case "StopFailure":
                    return "error";
                case "SessionEnd":
                    return "ended";
                default:
                    return null;
            }
        }
    }
}
