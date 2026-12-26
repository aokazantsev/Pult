using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class TaskBoard
    {
        private const int ResultWait = 10;
        private const int HistoryWait = 30;
        private const int Absence = 60;
        private const int KeepSeconds = 7 * 24 * 3600;
        private const long FeedBytes = 16 * 1024 * 1024;

        private readonly List<PluginPeer> peers;
        private readonly PluginLimits limits;
        private readonly TaskFiles files;
        private readonly long feedBytes;
        private readonly TaskParts parts = new TaskParts();
        private readonly List<BoardTask> tasks;
        private readonly Dictionary<string, long> absentSince = new Dictionary<string, long>(StringComparer.Ordinal);

        public TaskBoard(List<PluginPeer> peers, PluginLimits limits, string folder)
            : this(peers, limits, folder, FeedBytes)
        {
        }

        public TaskBoard(List<PluginPeer> peers, PluginLimits limits, string folder, long feedBytes)
        {
            this.peers = peers;
            this.limits = limits;
            this.feedBytes = feedBytes;
            files = new TaskFiles(folder);
            tasks = files.Load(limits.UtcNow().AddSeconds(-KeepSeconds));
            foreach (BoardTask task in Unfinished())
            {
                absentSince[task.Agent] = Now;
                Reopen(task);
                DropLink(task);
            }
        }

        private long Now
        {
            get { return FeedEntry.Seconds(limits.UtcNow()); }
        }

        public string FolderOf(Dictionary<string, object> message)
        {
            if (Json.String(message, "type") != "task" || TaskRules.Check(message, "pc") != null || Find(Json.String(message, "task")) != null) return null;
            if (!message.ContainsKey("thread")) return Json.String(message, "folder");
            BoardTask last = LastOf(Json.String(message, "agent"), Json.String(message, "thread"));
            return last == null ? null : last.Folder;
        }

        public Dictionary<string, object> Receive(Dictionary<string, object> message, bool folderExists)
        {
            string name = Json.String(message, "task");
            string type = Json.String(message, "type");
            string problem = TaskRules.Check(message, "pc");
            if (problem != null)
            {
                AppLog.Append("client " + (type ?? "message") + " refused: " + problem);
                return TaskRules.IsCommand(message) && StrictJson.IsIdentifier(name) ? TaskMessages.Refused(name, "invalid", null) : null;
            }
            BoardTask task = Find(name);
            if (type == "task_part")
            {
                if (task == null) parts.Take(name, Json.Long(message, "part", 0), Json.String(message, "text"), Now);
                return null;
            }
            if (task != null) return Answer(task, message);
            return type == "task" ? Accept(message, folderExists) : TaskMessages.Unknown(name);
        }

        public void OnConnected(PluginPeer peer)
        {
            if (!peer.CanCreate) return;
            foreach (BoardTask task in tasks.Where(t => t.Agent == peer.Agent && t.OwesStop && t.IsOver)) Stop(task, peer);
            if (Able(peer.Agent).Any(p => p != peer)) return;
            absentSince.Remove(peer.Agent);
            Resume(peer.Agent, task => true);
        }

        public void OnDisconnected(PluginPeer peer)
        {
            if (!peer.Synced) return;
            if (Able(peer.Agent).Any())
            {
                Resume(peer.Agent, task => task.Links.ContainsValue(peer));
                return;
            }
            if (!absentSince.ContainsKey(peer.Agent)) absentSince[peer.Agent] = Now;
            foreach (BoardTask task in Unfinished().Where(t => t.Agent == peer.Agent)) DropLink(task);
        }

        public void OnThread(PluginPeer peer, string thread, string status)
        {
            if (status == "working" || !Able(peer.Agent).Any()) return;
            foreach (BoardTask task in tasks.Where(t => t.IsRunning && t.Agent == peer.Agent && t.Thread == thread))
            {
                if (task.IsAsking && Now < task.AskedAt + ResultWait) task.AsksAgain = true;
                else AskResult(task);
            }
        }

        public bool OnHistoryEntry(string history, Dictionary<string, object> message)
        {
            BoardTask task = tasks.FirstOrDefault(t => t.HistoryId == history);
            if (task == null) return false;
            if (task.Thread == Json.String(message, "thread")) task.Feed.Take(message);
            return true;
        }

        public void OnEntry(PluginPeer peer, Dictionary<string, object> message)
        {
            string thread = Json.String(message, "thread");
            foreach (BoardTask task in tasks.Where(t => t.Confirmed && !t.IsOver && t.Agent == peer.Agent && t.Thread == thread))
            {
                if (task.HistoryId != null)
                {
                    task.Feed.Hold(message);
                    continue;
                }
                task.Feed.Take(message);
                task.Feed.Flush();
            }
        }

        public void Tick()
        {
            parts.Tick(Now);
            foreach (BoardTask task in tasks.Where(t => t.IsOver && Now >= t.Ended.Value + KeepSeconds).ToList())
            {
                tasks.Remove(task);
                files.Forget(task.Name);
            }
            foreach (BoardTask task in Unfinished()) Tick(task);
        }

        private void Tick(BoardTask task)
        {
            if (task.HistoryId != null && Now >= task.HistoryAt + HistoryWait)
            {
                EndHistory(task, true);
                if (task.IsOver) return;
            }
            if (task.IsClosing) return;
            long absent;
            if (task.Cause != null)
            {
                if (Now >= task.LastChance) Close(task, task.Cause);
            }
            else if (Now >= task.Deadline)
            {
                EndBy(task, "timeout");
            }
            else if (absentSince.TryGetValue(task.Agent, out absent))
            {
                if (Now < absent + Absence) return;
                task.OwesStop = true;
                task.Error = "agent_lost";
                Finish(task, "failed");
            }
            else if (task.IsRunning && Now >= task.AskedAt + ResultWait)
            {
                AskResult(task);
            }
        }

        private Dictionary<string, object> Accept(Dictionary<string, object> message, bool folderExists)
        {
            string name = Json.String(message, "task");
            string text = parts.Join(name, Json.Long(message, "parts", 0));
            if (text == null) return TaskMessages.Refused(name, "parts", null);
            BoardTask task = BoardTask.From(message, text, Now);
            task.Order = tasks.Count == 0 ? 1 : tasks[tasks.Count - 1].Order + 1;
            string reason = ProblemOf(task, folderExists);
            tasks.Add(task);
            if (reason != null)
            {
                Refuse(task, reason, null);
            }
            else if (!Create(task))
            {
                task.OwesStop = false;
                Refuse(task, "create_failed", "Pult не записал задачу на диск");
            }
            AppLog.Append("task " + name + " for " + task.Agent + ": " + (task.IsRefused ? "refused, " + task.Reason : "accepted"));
            return Report(task);
        }

        private string ProblemOf(BoardTask task, bool folderExists)
        {
            if (task.IsContinuation)
            {
                BoardTask last = LastOf(task.Agent, task.Thread);
                if (last == null) return "thread";
                task.Folder = last.Folder;
                task.Mode = last.Mode;
                PluginReport report = ReportOf(task.Agent, task.Thread);
                if (!last.IsOver || last.OwesStop || (report != null && report.Status == "working")) return "busy";
            }
            if (!folderExists) return "folder";
            if (MessageRules.Size(task.CreateCommand(PluginCommands.NewId())) + 1 > PluginRules.LineBytes) return "too_large";
            if (Able(task.Agent).Any()) return null;
            return peers.Any(p => p.Synced && p.Agent == task.Agent) ? "unsupported" : "no_agent";
        }

        private Dictionary<string, object> Answer(BoardTask task, Dictionary<string, object> message)
        {
            string type = Json.String(message, "type");
            if (type == "stop_task" && !task.IsOver) EndBy(task, "stopped");
            if (!task.IsOver || task.IsRefused) return Report(task);
            if (type == "get_task_events")
            {
                long after = Json.Long(message, "after", 0);
                bool more;
                List<object> entries = files.Page(task.Name, after, TaskText.PartBytes, out more);
                return TaskMessages.Events(task.Name, after, entries, more);
            }
            return type == "get_task_result" ? AnswerPart(task, Json.Long(message, "part", 0)) : Report(task);
        }

        private Dictionary<string, object> AnswerPart(BoardTask task, long part)
        {
            long count = Math.Max(1, task.AnswerParts);
            if (part > count) return TaskMessages.Refused(task.Name, "invalid", null);
            string text = task.AnswerParts == 0 ? "" : files.ReadAnswer(task.Name, part);
            Dictionary<string, object> message = TaskMessages.Result(task.Name, part, count, text ?? "");
            if (part > 1) return message;
            if (task.Tokens != null) message["tokens"] = task.Tokens;
            ThreadState.Put(message, "model", task.AnswerModel);
            if (task.Truncated || text == null) message["truncated"] = true;
            return message;
        }

        private Dictionary<string, object> Report(BoardTask task)
        {
            if (task.IsRefused) return TaskMessages.Refused(task.Name, task.Reason, task.Note);
            if (task.IsOver) return TaskMessages.State(task.Name, task.State, Math.Max(0, task.Ended.Value - task.Accepted), task.Thread, task.Error, task.Note);
            return TaskMessages.State(task.Name, task.Cause == null && IsAsked(task) ? "waiting" : "working", Math.Max(0, Now - task.Accepted), task.Thread, null, null);
        }

        private bool IsAsked(BoardTask task)
        {
            return peers.Where(p => p.Agent == task.Agent).SelectMany(p => p.Reports).Any(r => r.Value.Requests.Count > 0 && IsUnder(task, r.Key));
        }

        private bool IsUnder(BoardTask task, string thread)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (thread != null && seen.Add(thread))
            {
                if (thread == task.Thread) return true;
                PluginReport report = ReportOf(task.Agent, thread);
                thread = report == null ? null : report.Parent;
            }
            return false;
        }

        private bool Create(BoardTask task)
        {
            task.Creates++;
            if (!files.Save(task)) return false;
            Order(task, "create", LinkFor(task), task.CreateCommand(PluginCommands.NewId()), reply => OnCreated(task, reply));
            return true;
        }

        private void OnCreated(BoardTask task, Dictionary<string, object> reply)
        {
            string error = Json.String(reply, "error");
            string note = string.IsNullOrEmpty(Json.String(reply, "message")) ? null : MessageRules.Cut(Json.String(reply, "message"), TaskRules.NoteLimit);
            if (error != null && task.Creates == 1) task.OwesStop = false;
            if (task.IsOver || task.Confirmed)
            {
                files.Save(task);
                return;
            }
            if (error == null)
            {
                task.Confirmed = true;
                task.Thread = Json.String(reply, "thread");
                task.Text = null;
                files.Save(task);
                Reopen(task);
                AskHistory(task);
                if (task.Cause == null) AskResult(task);
            }
            else if (task.Cause != null)
            {
                task.OwesStop = task.Creates > 1;
                Finish(task, task.Cause);
                if (task.OwesStop) Stop(task, LinkFor(task));
            }
            else if (task.Creates == 1)
            {
                Refuse(task, ReasonOf(error), note);
            }
            else
            {
                task.Error = "agent_lost";
                task.Note = note;
                task.OwesStop = true;
                Finish(task, "failed");
                Stop(task, LinkFor(task));
            }
        }

        private void OnResult(BoardTask task, Dictionary<string, object> reply)
        {
            if (task.IsOver || task.IsClosing) return;
            string error = Json.String(reply, "error");
            string state = Json.String(reply, "state");
            task.AskedAt = Now;
            task.IsAsking = false;
            if (error == "gone" || (error != null && task.Cause != null))
            {
                if (task.Cause == null) task.Error = "gone";
                Close(task, task.Cause ?? "failed");
                return;
            }
            if (error != null || state == "working")
            {
                if (task.Cause == null && task.AsksAgain) AskResult(task);
                return;
            }
            string text = TaskText.Join(Json.Items(reply, "text"));
            if (text.Length > 0)
            {
                List<string> pieces = TaskText.Parts(text);
                task.AnswerParts = pieces.Count;
                if (!files.SaveAnswer(task.Name, pieces)) AppLog.Append("task " + task.Name + ": its answer is not saved");
            }
            task.Tokens = Json.Object(reply, "tokens");
            task.AnswerModel = Json.String(reply, "model");
            task.Truncated = Json.Bool(reply, "truncated");
            if (task.Cause == null && state == "error")
            {
                string code = Json.String(reply, "turn_error");
                string note = Json.String(reply, "turn_message");
                task.Error = string.IsNullOrEmpty(code) ? "error" : MessageRules.Cut(code, TaskRules.ErrorLimit);
                task.Note = string.IsNullOrEmpty(note) ? null : MessageRules.Cut(note, TaskRules.NoteLimit);
            }
            bool leavesWork = task.Cause == null && state != "done";
            if (leavesWork) task.OwesStop = true;
            Close(task, task.Cause ?? (state == "error" ? "failed" : state));
            if (leavesWork) Stop(task, LinkFor(task));
        }

        private void EndBy(BoardTask task, string cause)
        {
            if (task.Cause != null || task.IsClosing) return;
            task.Cause = cause;
            task.OwesStop = true;
            if (!Able(task.Agent).Any())
            {
                Finish(task, cause);
                return;
            }
            Stop(task, LinkFor(task));
            AskResult(task);
            task.LastChance = Now + ResultWait;
        }

        private void Stop(BoardTask task, PluginPeer link)
        {
            task.OwesStop = true;
            files.Save(task);
            string id = PluginCommands.NewId();
            Order(task, "stop", link, PluginCommands.ForTask("stop", id, task.Name, task.Thread), reply =>
            {
                string error = Json.String(reply, "error");
                if (error != null && error != "gone") return;
                task.OwesStop = false;
                files.Save(task);
            });
        }

        private void AskResult(BoardTask task)
        {
            task.AskedAt = Now;
            task.IsAsking = true;
            task.AsksAgain = false;
            string id = PluginCommands.NewId();
            Order(task, "result", LinkFor(task), PluginCommands.ForTask("result", id, task.Name, task.Thread), reply => OnResult(task, reply));
        }

        private void AskHistory(BoardTask task)
        {
            string id = PluginCommands.NewId();
            task.HistoryId = id;
            task.HistoryAt = Now;
            Order(task, "history", LinkFor(task), PluginCommands.History(id, task.Thread, task.Accepted), reply =>
            {
                string error = Json.String(reply, "error");
                if (task.HistoryId == id) EndHistory(task, error != null && error != "gone");
            });
        }

        private void EndHistory(BoardTask task, bool isLost)
        {
            task.HistoryId = null;
            task.Feed.ShowHeld(isLost, Now);
            if (task.IsClosing) Finish(task, task.State);
        }

        private void Resume(string agent, Func<BoardTask, bool> test)
        {
            foreach (BoardTask task in Unfinished().Where(t => t.Agent == agent && test(t)))
            {
                if (task.Cause != null)
                {
                    Stop(task, LinkFor(task));
                    AskResult(task);
                }
                else if (!task.Confirmed)
                {
                    Create(task);
                }
                else
                {
                    AskHistory(task);
                    if (!task.IsClosing) AskResult(task);
                }
            }
        }

        private void DropLink(BoardTask task)
        {
            task.HistoryId = null;
            if (task.Feed != null) task.Feed.DropHeld();
            if (task.IsClosing) Finish(task, task.State);
            else if (task.Cause != null) Finish(task, task.Cause);
        }

        private void Close(BoardTask task, string state)
        {
            if (task.HistoryId == null)
            {
                Finish(task, state);
                return;
            }
            task.State = state;
            files.Save(task);
        }

        private void Refuse(BoardTask task, string reason, string note)
        {
            task.Reason = reason;
            task.Note = note;
            Finish(task, null);
        }

        private void Finish(BoardTask task, string state)
        {
            task.State = state;
            task.Ended = Now;
            task.Text = null;
            if (task.Feed != null) task.Feed.Flush();
            task.Feed = null;
            files.Save(task);
            AppLog.Append("task " + task.Name + " is over: " + (task.Reason ?? state));
        }

        private void Reopen(BoardTask task)
        {
            if (task.Confirmed) task.Feed = new TaskFeed(files, task.Name, task.Accepted, feedBytes);
        }

        private void Order(BoardTask task, string kind, PluginPeer link, Dictionary<string, object> command, Action<Dictionary<string, object>> replied)
        {
            task.Links[kind] = link;
            link.Ask(Json.String(command, "id"), command, new PluginWait(null, DateTime.MaxValue, replied, () => { }, () => { }) { Command = kind });
        }

        private PluginPeer LinkFor(BoardTask task)
        {
            List<PluginPeer> able = Able(task.Agent).ToList();
            PluginPeer holder = task.Thread == null ? null : HoldersOf(task.Agent, task.Thread).FirstOrDefault();
            if (holder != null && able.Contains(holder)) return holder;
            return able.FirstOrDefault(p => p.Folder != null && p.Covers(task.Agent, task.Folder)) ?? able[0];
        }

        private IEnumerable<PluginPeer> Able(string agent)
        {
            return peers.Where(p => p.Synced && p.CanCreate && p.Agent == agent);
        }

        private IEnumerable<PluginPeer> HoldersOf(string agent, string thread)
        {
            return peers.Where(p => p.Agent == agent && p.ReportOf(thread) != null).OrderByDescending(p => p.ReportOf(thread).Order);
        }

        private PluginReport ReportOf(string agent, string thread)
        {
            return HoldersOf(agent, thread).Select(p => p.ReportOf(thread)).FirstOrDefault();
        }

        private BoardTask LastOf(string agent, string thread)
        {
            return tasks.LastOrDefault(t => t.Agent == agent && t.Thread == thread && !t.IsRefused);
        }

        private BoardTask Find(string name)
        {
            return tasks.FirstOrDefault(t => t.Name == name);
        }

        private List<BoardTask> Unfinished()
        {
            return tasks.Where(t => !t.IsOver).ToList();
        }

        private static string ReasonOf(string error)
        {
            switch (error)
            {
                case "gone":
                    return "thread";
                case "busy":
                case "unsupported":
                case "model":
                    return error;
                default:
                    return "create_failed";
            }
        }
    }
}
