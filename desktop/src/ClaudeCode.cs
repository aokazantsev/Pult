using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Pult
{
    internal sealed class ClaudeCode : IAgent
    {
        public static readonly TimeSpan HookMargin = TimeSpan.FromSeconds(5);
        private const int LastMessageLimit = 4000;
        private const string DeniedFromPhone = "Запрещено с телефона";
        private const string ChoiceTool = "AskUserQuestion";
        private const int StopStreakLimit = 1000;

        private readonly object gate;
        private readonly Broker broker;
        private readonly ThreadHub hub;
        private readonly ClaudeThreads threads;
        private readonly DesktopSessions sessions;
        private readonly TimeSpan wait;
        private readonly int pollMs;
        private readonly Dictionary<string, int> stopStreaks = new Dictionary<string, int>();
        private bool choiceDelivery = true;

        public ClaudeCode(Broker broker, DesktopSessions sessions, TimeSpan wait, int pollMs)
        {
            this.broker = broker;
            this.sessions = sessions;
            this.wait = wait;
            this.pollMs = pollMs;
            gate = broker.Gate;
            hub = broker.Hub;
            threads = new ClaudeThreads(gate, this, hub, sessions);
            broker.Attach(this);
        }

        public ClaudeThreads Threads
        {
            get { return threads; }
        }

        public bool ChoiceDelivery
        {
            get { return choiceDelivery; }
            set { choiceDelivery = value; }
        }

        public void BeginSession()
        {
            threads.Begin();
            stopStreaks.Clear();
        }

        public bool Restore(ThreadState thread, Dictionary<string, object> saved)
        {
            threads.Restore(thread, saved);
            return true;
        }

        public void EndSession()
        {
            foreach (HookRequest request in Pending())
            {
                request.NotifyPhone = false;
                if (request.Ghost) broker.Drop(request);
                Release(request, null, null, "session ended");
            }
            threads.Clear();
        }

        public void Forget(ThreadState thread)
        {
            threads.Forget(thread);
        }

        public void Sync()
        {
            threads.Sync();
        }

        public void Tick()
        {
            threads.Sync();
            foreach (HookRequest request in Pending().Where(r => r.Ghost))
            {
                TranscriptSignals signals = request.Transcript == null ? new TranscriptSignals() : TranscriptSignals.Scan(request.Transcript.ReadNew());
                if (signals.DeniedOnPc) CloseGhost(request, Outcome.ResolvedOnPc, "denied on pc");
                else if (request.Interrupted) CloseGhost(request, Outcome.ResolvedOnPc, "interrupted on pc");
                else if (DateTime.UtcNow >= request.DeadlineUtc) CloseGhost(request, Outcome.Expired, "expired");
            }
        }

        public void RouteChanged()
        {
            if (broker.Mode == ControlMode.Pc)
            {
                foreach (HookRequest request in Pending())
                {
                    if (request.Ghost) CloseGhost(request, Outcome.ResolvedOnPc, "mode pc");
                    else Release(request, null, Outcome.ResolvedOnPc, "mode pc");
                }
            }
            Monitor.PulseAll(gate);
        }

        public void Answer(PendingRequest pending, Dictionary<string, object> response)
        {
            var request = (HookRequest)pending;
            string output = request.Kind == RequestKind.Permission ? PermissionOutput(response)
                : request.Kind == RequestKind.Choice ? ChoiceOutput(request, response)
                : TextOutput(Json.String(response, "text"));
            if (output == null) return;
            if (request.Kind == RequestKind.Text) threads.NotePhoneText(request.Thread, Json.String(response, "text"), request.Id);
            Release(request, output, Outcome.Answered, "phone answer");
        }

        public void Stop()
        {
            foreach (HookRequest request in Pending())
            {
                if (request.Ghost) broker.Drop(request);
                else Release(request, null, Outcome.Expired, "desktop exit");
            }
        }

        public void FindFolders(int limit, Action<IList<string>> found)
        {
            sessions.FindFolders(limit, found);
        }

        private List<HookRequest> Pending()
        {
            return broker.PendingOf(this).Cast<HookRequest>().ToList();
        }

        public void Handle(HookEvent hookEvent, TimeSpan hookLimit, IHookChannel channel)
        {
            threads.RememberStart(hookEvent);
            ThreadState thread;
            lock (gate)
            {
                thread = threads.Admit(hookEvent);
                if (thread != null)
                {
                    threads.ApplyEvent(thread, hookEvent);
                    broker.NoteEvent();
                }
                if (hookEvent.Name == "SessionStart") AppLog.Append("thread " + Short(hookEvent.SessionId) + " " + (hookEvent.Source ?? "started") + (thread == null ? " (not in the session)" : ""));
            }
            switch (hookEvent.Name)
            {
                case "PermissionRequest":
                    HandlePermission(hookEvent, hookLimit, channel, thread);
                    return;
                case "Stop":
                    HandleStop(hookEvent, hookLimit, channel, thread);
                    return;
                case "PostToolUse":
                case "PostToolUseFailure":
                    channel.Deliver(null);
                    ResolveByToolUse(hookEvent);
                    return;
                case "Interrupt":
                    channel.Deliver(null);
                    ResolveByInterrupt(hookEvent);
                    return;
                case "StopFailure":
                    channel.Deliver(null);
                    AppLog.Append("thread " + Short(hookEvent.SessionId) + " stopped with error " + Json.String(hookEvent.Data, "error"));
                    return;
                default:
                    channel.Deliver(null);
                    return;
            }
        }

        private void HandlePermission(HookEvent hookEvent, TimeSpan hookLimit, IHookChannel channel, ThreadState thread)
        {
            bool choice = hookEvent.ToolName == ChoiceTool;
            string refusal = thread == null ? "thread not in the session" : broker.RouteRefusal();
            if (refusal == null && choice && !broker.PhoneHasChoice) refusal = "phone cannot answer questions";
            Dictionary<string, object> question = null;
            if (refusal == null && choice)
            {
                question = ChoiceMessage(hookEvent.ToolInput);
                if (question == null) refusal = "question is not readable";
            }
            if (refusal != null)
            {
                AppLog.Append((choice ? "question in " : "permission " + hookEvent.ToolName + " in ") + Short(hookEvent.SessionId) + " stays on pc: " + refusal);
                if (thread != null) hub.SetPcDialog(thread, true);
                channel.Deliver(null);
                return;
            }
            string id = PendingRequest.NewId();
            Dictionary<string, object> message;
            if (choice)
            {
                message = question;
                message["type"] = "choice_request";
                message["request_id"] = id;
                message["thread"] = thread.Id;
                message["title"] = thread.Title;
                message["answerable"] = choiceDelivery;
            }
            else
            {
                message = new Dictionary<string, object>
                {
                    { "type", "permission_request" },
                    { "request_id", id },
                    { "thread", thread.Id },
                    { "title", thread.Title },
                    { "tool", MessageRules.Cut(hookEvent.ToolName, 64) },
                    { "summary", ToolInputs.Summary(hookEvent.ToolName, hookEvent.ToolInput) }
                };
                Dictionary<string, object> input = ToolInputs.Trim(hookEvent.ToolInput);
                if (input != null) message["input"] = input;
            }
            FeedLimits.Fit(message);
            var request = new HookRequest(id, choice ? RequestKind.Choice : RequestKind.Permission, hookEvent, Deadline(hookLimit), message, thread);
            request.Summary = choice ? ChoiceSummary(message) : MessageRules.Cut(hookEvent.ToolName + ": " + (string)message["summary"], Broker.OutcomeSummaryLimit);
            if (choice && !choiceDelivery)
            {
                RegisterGhost(request);
                channel.Deliver(null);
                return;
            }
            if (Wait(request, channel) == Outcome.Answered) ResumeTurn(request);
        }

        private void HandleStop(HookEvent hookEvent, TimeSpan hookLimit, IHookChannel channel, ThreadState thread)
        {
            int streak;
            lock (gate)
            {
                if (stopStreaks.Count >= StopStreakLimit && !stopStreaks.ContainsKey(hookEvent.SessionId)) stopStreaks.Clear();
                stopStreaks.TryGetValue(hookEvent.SessionId, out streak);
                streak = hookEvent.StopHookActive ? streak + 1 : 0;
                stopStreaks[hookEvent.SessionId] = streak;
            }
            string refusal = thread == null ? "thread not in the session" : broker.RouteRefusal();
            if (refusal == null && !broker.PhoneStreamOpen) refusal = "phone stream closed";
            bool capped = false;
            if (refusal == null && streak >= hookEvent.StopBlockCap)
            {
                refusal = "continuation cap " + hookEvent.StopBlockCap + " reached";
                capped = true;
            }
            if (refusal != null)
            {
                AppLog.Append("text window for " + Short(hookEvent.SessionId) + " not opened: " + refusal);
                if (capped) hub.SetTurnNote(thread, "continuation_cap");
                channel.Deliver(null);
                return;
            }
            string id = PendingRequest.NewId();
            var message = new Dictionary<string, object>
            {
                { "type", "text_request" },
                { "request_id", id },
                { "thread", thread.Id },
                { "title", thread.Title },
                { "last_message", MessageRules.Cut(hookEvent.LastAssistantMessage ?? "", LastMessageLimit) }
            };
            FeedLimits.Fit(message);
            var request = new HookRequest(id, RequestKind.Text, hookEvent, Deadline(hookLimit), message, thread);
            request.Summary = "Окно текста";
            if (Wait(request, channel) == Outcome.Answered) ResumeTurn(request);
        }

        private void RegisterGhost(HookRequest request)
        {
            request.Ghost = true;
            lock (gate)
            {
                broker.Add(request);
                threads.Sync(request.Thread);
                request.Message["after_seq"] = request.Thread.LastSeq;
                if (!request.Interrupted) hub.SetPcDialog(request.Thread, true);
                broker.Dispatch(request, request.DeadlineUtc, delegate
                {
                    lock (gate)
                    {
                        if (broker.Drop(request))
                        {
                            request.NotifyPhone = false;
                            request.Released = true;
                            broker.SaveSession();
                        }
                    }
                });
            }
            AppLog.Append("request " + request.Id + " " + Describe(request) + ": shown without actions");
        }

        private void CloseGhost(HookRequest request, string outcome, string cause)
        {
            if (request.Released) return;
            request.Released = true;
            request.Cause = cause;
            broker.Retire(request, outcome);
            AdjustDialogMark(request, outcome);
            broker.SaveSession();
            AppLog.Append("request " + request.Id + ": " + outcome + " (" + cause + ")");
            if (request.NotifyPhone) broker.SendResolved(request.Id, outcome);
        }

        private string Wait(HookRequest request, IHookChannel channel)
        {
            lock (gate)
            {
                broker.Add(request);
                threads.Sync(request.Thread);
                request.Message["after_seq"] = request.Thread.LastSeq;
                if (request.Kind != RequestKind.Text && ClaudeThread.Of(request.Thread).DesktopApp && !request.Interrupted) hub.SetPcDialog(request.Thread, true);
                AppLog.Append("request " + request.Id + " " + Describe(request) + ": sent, wait until " + request.DeadlineUtc.ToLocalTime().ToString("HH:mm:ss"));
                broker.Dispatch(request, request.DeadlineUtc, delegate
                {
                    lock (gate)
                    {
                        if (Release(request, null, null, "relay refused")) request.NotifyPhone = false;
                    }
                });
            }
            while (true)
            {
                TranscriptSignals signals = request.Transcript == null ? new TranscriptSignals() : TranscriptSignals.Scan(request.Transcript.ReadNew());
                bool gone = channel.IsGone;
                lock (gate)
                {
                    if (!request.Released)
                    {
                        if (request.Kind != RequestKind.Text && signals.DeniedOnPc) Release(request, null, Outcome.ResolvedOnPc, "denied on pc");
                        else if (request.Kind == RequestKind.Text && signals.Enqueued) Release(request, null, Outcome.ResolvedOnPc, "input queued on pc");
                        else if (request.Kind == RequestKind.Text && !broker.PhoneStreamOpen) Release(request, null, Outcome.Expired, "phone stream closed");
                        else if (request.Interrupted) Release(request, null, Outcome.ResolvedOnPc, "interrupted on pc");
                        else if (gone) Release(request, null, Outcome.Expired, "hook gone");
                        else if (DateTime.UtcNow >= request.DeadlineUtc) Release(request, null, Outcome.Expired, "expired");
                    }
                    if (request.Released) break;
                    Monitor.Wait(gate, pollMs);
                }
            }
            string outcome = request.Outcome;
            if (!string.IsNullOrEmpty(request.Output))
            {
                lock (gate)
                {
                    request.Handed = true;
                    broker.SaveSession();
                }
                HookAck ack = channel.Deliver(request.Output);
                if (ack == HookAck.Refused) outcome = Outcome.Expired;
                else if (ack == HookAck.Lost) outcome = Outcome.Unknown;
                AppLog.Append("request " + request.Id + ": hook " + ack.ToString().ToLowerInvariant());
            }
            else
            {
                channel.Deliver(null);
            }
            lock (gate)
            {
                broker.Retire(request, outcome);
                AdjustDialogMark(request, outcome);
                broker.SaveSession();
            }
            AppLog.Append("request " + request.Id + ": " + (outcome ?? "not delivered") + " (" + request.Cause + ")");
            if (request.NotifyPhone && outcome != null) broker.SendResolved(request.Id, outcome);
            return outcome;
        }

        private void AdjustDialogMark(HookRequest request, string outcome)
        {
            if (request.Kind == RequestKind.Text) return;
            if (outcome == Outcome.Answered || request.Cause == "allowed on pc" || request.Cause == "denied on pc") hub.SetPcDialog(request.Thread, false);
            else if (request.Interrupted) return;
            else if (outcome == Outcome.Expired || request.Cause == "mode pc" || request.Cause == "relay refused" || request.Cause == "hook gone") hub.SetPcDialog(request.Thread, true);
        }

        private bool Release(HookRequest request, string output, string outcome, string cause)
        {
            if (request.Released) return false;
            request.Released = true;
            request.Output = output;
            request.Outcome = outcome;
            request.Cause = cause;
            Monitor.PulseAll(gate);
            return true;
        }

        private void ResolveByToolUse(HookEvent hookEvent)
        {
            string key = hookEvent.ToolInputKey;
            lock (gate)
            {
                HookRequest request = Pending().FirstOrDefault(r => !r.Released && r.Kind != RequestKind.Text
                    && r.SessionId == hookEvent.SessionId && r.ToolName == hookEvent.ToolName && r.ToolInputKey == key);
                if (request == null) return;
                if (request.Ghost) CloseGhost(request, Outcome.ResolvedOnPc, "allowed on pc");
                else Release(request, null, Outcome.ResolvedOnPc, "allowed on pc");
            }
        }

        private void ResolveByInterrupt(HookEvent hookEvent)
        {
            lock (gate)
            {
                foreach (HookRequest request in Pending().Where(r => !r.Released && r.SessionId == hookEvent.SessionId))
                {
                    if (request.Ghost) CloseGhost(request, Outcome.ResolvedOnPc, "interrupted on pc");
                    else Release(request, null, Outcome.ResolvedOnPc, "interrupted on pc");
                }
            }
            AppLog.Append("thread " + Short(hookEvent.SessionId) + " interrupted on pc: " + Json.String(hookEvent.Data, "reason"));
        }

        private void ResumeTurn(HookRequest request)
        {
            lock (gate)
            {
                if (!request.Interrupted) hub.SetStatus(request.Thread, "working");
            }
        }

        private DateTime Deadline(TimeSpan hookLimit)
        {
            TimeSpan limit = hookLimit - HookMargin;
            TimeSpan span = limit < wait ? limit : wait;
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            return DateTime.UtcNow + span;
        }

        public static Dictionary<string, object> ChoiceMessage(object toolInput)
        {
            var input = toolInput as Dictionary<string, object>;
            IList questions = Json.Value(input, "questions") as IList;
            if (questions == null || questions.Count < 1 || questions.Count > 4) return null;
            var list = new List<object>();
            int number = 0;
            foreach (object item in questions)
            {
                var question = item as Dictionary<string, object>;
                string text = Json.String(question, "question");
                IList options = Json.Value(question, "options") as IList;
                if (string.IsNullOrWhiteSpace(text) || options == null || options.Count < 1 || options.Count > 8) return null;
                number++;
                var entry = new Dictionary<string, object> { { "id", "q" + number.ToString(CultureInfo.InvariantCulture) } };
                string header = Json.String(question, "header");
                if (!string.IsNullOrWhiteSpace(header)) entry["header"] = MessageRules.Cut(header, 50);
                entry["question"] = MessageRules.Cut(text, 500);
                entry["multi"] = Json.Bool(question, "multiSelect");
                entry["other"] = true;
                var optionList = new List<object>();
                int optionNumber = 0;
                foreach (object optionItem in options)
                {
                    var option = optionItem as Dictionary<string, object>;
                    string label = Json.String(option, "label");
                    if (string.IsNullOrWhiteSpace(label)) return null;
                    optionNumber++;
                    var optionEntry = new Dictionary<string, object>
                    {
                        { "id", "o" + optionNumber.ToString(CultureInfo.InvariantCulture) },
                        { "label", MessageRules.Cut(label, 100) }
                    };
                    string description = Json.String(option, "description");
                    if (!string.IsNullOrWhiteSpace(description)) optionEntry["description"] = MessageRules.Cut(description, 300);
                    optionList.Add(optionEntry);
                }
                entry["options"] = optionList;
                list.Add(entry);
            }
            return new Dictionary<string, object> { { "questions", list } };
        }

        private static string ChoiceSummary(Dictionary<string, object> message)
        {
            var first = (Dictionary<string, object>)((IList)message["questions"])[0];
            return MessageRules.Cut((string)first["question"], Broker.OutcomeSummaryLimit);
        }

        private static string PermissionOutput(Dictionary<string, object> inner)
        {
            string decision = Json.String(inner, "decision");
            var verdict = new Dictionary<string, object> { { "behavior", decision } };
            if (decision == "deny")
            {
                string reason = Json.String(inner, "reason");
                verdict["message"] = string.IsNullOrEmpty(reason) ? DeniedFromPhone : reason;
            }
            return Json.Write(new Dictionary<string, object>
            {
                { "hookSpecificOutput", new Dictionary<string, object> { { "hookEventName", "PermissionRequest" }, { "decision", verdict } } }
            });
        }

        private static string ChoiceOutput(HookRequest request, Dictionary<string, object> response)
        {
            var input = request.ToolInput as Dictionary<string, object>;
            if (input == null) return null;
            Dictionary<string, object> updated = ChoiceAnswers.UpdatedInput(input, request.Message, response);
            var verdict = new Dictionary<string, object> { { "behavior", "allow" }, { "updatedInput", updated } };
            return Json.Write(new Dictionary<string, object>
            {
                { "hookSpecificOutput", new Dictionary<string, object> { { "hookEventName", "PermissionRequest" }, { "decision", verdict } } }
            });
        }

        private static string TextOutput(string text)
        {
            return Json.Write(new Dictionary<string, object> { { "decision", "block" }, { "reason", text } });
        }

        private static string Describe(HookRequest request)
        {
            return (request.Kind == RequestKind.Permission ? "permission " + request.ToolName : request.Kind == RequestKind.Choice ? "question" : "text window") + " in " + Short(request.SessionId);
        }

        private static string Short(string id)
        {
            return string.IsNullOrEmpty(id) ? "-" : id.Length > 8 ? id.Substring(0, 8) : id;
        }
    }
}
