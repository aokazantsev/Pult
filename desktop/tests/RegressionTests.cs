using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Pult.Tests
{
    internal static class RegressionTests
    {
        private static void Expect(bool c, string m) { MessageTests.Expect(c, m); }

        private static string Temp() { return Path.Combine(Path.GetTempPath(), "PultRegression-" + Guid.NewGuid().ToString("N")); }

        public static void P01CursorOffsetExcludesPartial()
        {
            string dir = Temp();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "c.jsonl");
            File.WriteAllText(path, "{\"a\":1}\n{\"b\":", new UTF8Encoding(false));
            TranscriptCursor cursor = TranscriptCursor.FromOffset(path, 0);
            cursor.ReadNew();
            Expect(cursor.Offset == 8, "offset stops before the partial line: " + cursor.Offset);
        }

        public static void P02FromTimeSkipsOldFileAndSeeks()
        {
            string dir = Temp();
            DateTime since = new DateTime(2026, 11, 7, 10, 0, 0, DateTimeKind.Utc);
            string old = Rig.Transcript(dir, Rig.UserLine("o1", "старое", since.AddHours(-2)));
            File.SetLastWriteTimeUtc(old, since.AddHours(-1));
            TranscriptCursor skipped = TranscriptCursor.FromTime(old, since);
            Expect(skipped.ReadNew().Count == 0, "file not written after pairing is skipped");
            var lines = new List<string>();
            string pad = new string('x', 1000);
            for (int i = 0; i < 6000; i++) lines.Add(Rig.UserLine("u" + i, pad, i < 4000 ? since.AddMinutes(-60 + i * 0.001) : since.AddSeconds(i)));
            string big = Rig.Transcript(dir, lines.ToArray());
            long firstAfter = 0;
            for (int i = 0; i < 4000; i++) firstAfter += Encoding.UTF8.GetByteCount(lines[i]) + 1;
            TranscriptCursor cursor = TranscriptCursor.FromTime(big, since);
            long offset = cursor.Offset;
            Expect(offset > 0 && offset <= firstAfter, "seek lands before the first new record and skips old ones: " + offset + " / " + firstAfter);
            byte[] bytes = File.ReadAllBytes(big);
            Expect(bytes[offset - 1] == (byte)'\n', "seek lands on a line start");
        }

        public static void P03LargePermissionRequestFits()
        {
            var rig = new Rig(5);
            rig.Start("s-big", "C:\\work\\demo", null);
            var input = new Dictionary<string, object>();
            for (int i = 0; i < 20; i++) input["k" + i] = new string('ж', 1000);
            Thread thread = rig.Hook(rig.Event("PermissionRequest", "s-big", "C:\\work\\demo", null, null, "tool_name", "Edit", "tool_input", input), new FakeChannel(HookAck.Taken));
            rig.WaitRequest("permission_request");
            rig.NoProblems();
            rig.Broker.SetMode(ControlMode.Pc);
            thread.Join(3000);
        }

        public static void P04FitKeepsIdentifiersAndFlags()
        {
            var input = new Dictionary<string, object>();
            for (int i = 0; i < 40; i++) input["k" + i] = new string('v', 500);
            string call = "c" + new string('a', 700);
            var entry = new Dictionary<string, object> { { "kind", "tool_call" }, { "at", 1L }, { "call", call }, { "tool", "Bash" }, { "input", input } };
            bool cut = FeedLimits.Fit(entry);
            Expect(cut, "cut reported");
            Expect(MessageRules.Size(entry) <= MessageRules.ItemBytes - 64, "fits with reserve: " + MessageRules.Size(entry));
            Expect((string)entry["call"] == call && (string)entry["tool"] == "Bash", "identifiers intact");
            Expect(entry.ContainsKey("truncated") && (bool)entry["truncated"], "truncated flag");
            Expect(input.Values.Cast<string>().Any(v => MessageRules.Length(v) > 2), "values halved, not wiped");
        }

        private static HookEvent Question(Rig rig, string session, string transcript, string questionText, string label)
        {
            var input = new Dictionary<string, object>
            {
                { "questions", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "question", questionText }, { "header", "Ф" }, { "multiSelect", false },
                            { "options", new object[] { new Dictionary<string, object> { { "label", label }, { "description", "a" } }, new Dictionary<string, object> { { "label", "B" }, { "description", "b" } } } }
                        }
                    }
                }
            };
            return rig.Event("PermissionRequest", session, "C:\\work\\demo", null, transcript, "tool_name", "AskUserQuestion", "tool_input", input);
        }

        public static void P05GhostClosedByPostToolUseWithAnswers()
        {
            var rig = new Rig(5);
            rig.Broker.Claude().ChoiceDelivery = false;
            rig.Start("s-g", "C:\\work\\demo", null);
            rig.Hello("choice");
            HookEvent question = Question(rig, "s-g", null, "Как?", "A");
            rig.Broker.Handle(question, TimeSpan.FromSeconds(10), new FakeChannel(HookAck.Taken));
            var withAnswers = new Dictionary<string, object>((Dictionary<string, object>)question.ToolInput);
            withAnswers["answers"] = new Dictionary<string, object> { { "Как?", "A" } };
            rig.Broker.Handle(rig.Event("PostToolUse", "s-g", "C:\\work\\demo", null, null, "tool_name", "AskUserQuestion", "tool_input", withAnswers), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Relay.Sent("resolved").Count == 1 && Json.String(rig.Relay.Sent("resolved")[0], "outcome") == Outcome.ResolvedOnPc, "PostToolUse with answers closes the card");
        }

        public static void P06GhostClosedByDenialOnTick()
        {
            var rig = new Rig(5);
            rig.Broker.Claude().ChoiceDelivery = false;
            string dir = Temp();
            string transcript = Rig.Transcript(dir, Rig.UserLine("a1", "x", DateTime.UtcNow));
            rig.Start("s-g", "C:\\work\\demo", null);
            rig.Hello("choice");
            rig.Broker.Handle(Question(rig, "s-g", transcript, "Как?", "A"), TimeSpan.FromSeconds(10), new FakeChannel(HookAck.Taken));
            Rig.Append(transcript, "{\"type\":\"user\",\"uuid\":\"d3\",\"timestamp\":\"" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"[Request interrupted by user for tool use]\"}]}}");
            rig.Broker.Tick();
            Expect(rig.Relay.Sent("resolved").Count == 1 && Json.String(rig.Relay.Sent("resolved")[0], "outcome") == Outcome.ResolvedOnPc, "denial on the PC closes the card on tick");
        }

        public static void P07LongLabelsAnsweredInFull()
        {
            var rig = new Rig(5);
            rig.Start("s-q", "C:\\work\\demo", null);
            rig.Hello("choice");
            var channel = new FakeChannel(HookAck.Taken);
            string text = new string('в', 600) + "?";
            string label = new string('м', 150);
            Thread thread = rig.Hook(Question(rig, "s-q", null, text, label), channel);
            string id = rig.WaitRequest("choice_request");
            rig.Broker.OnPhoneMessage(new Dictionary<string, object> { { "type", "choice_response" }, { "request_id", id }, { "answers", new object[] { new Dictionary<string, object> { { "question", "q1" }, { "selected", new object[] { "o1" } } } } } });
            thread.Join(3000);
            Dictionary<string, object> answers = Json.Object(Json.Object(Json.Object(Json.Object(Json.ParseObject(channel.Output), "hookSpecificOutput"), "decision"), "updatedInput"), "answers");
            Expect(Json.String(answers, text) == label, "full question text and full label: " + Json.Write(answers).Length);
        }

        public static void P08WorkingAfterAnswer()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_W", "s-w", "C:\\work\\demo", "Десктоп", null, null);
            Thread thread = rig.Hook(rig.Event("PermissionRequest", "s-w", "C:\\work\\demo", "local_W", null, "tool_name", "Bash", "tool_input", new Dictionary<string, object> { { "command", "ls" } }), new FakeChannel(HookAck.Taken));
            string id = rig.WaitRequest("permission_request");
            string before = Json.String(rig.Relay.Sent("thread").Last(), "status");
            rig.Broker.OnPhoneMessage(new Dictionary<string, object> { { "type", "permission_response" }, { "request_id", id }, { "decision", "allow" } });
            thread.Join(3000);
            Expect(Json.String(rig.Relay.Sent("thread").Last(), "status") == "working", "allowed from the phone: working (was " + before + ")");
        }

        public static void P09PhoneSentNeedsContiguity()
        {
            var rig = new Rig(5);
            string dir = Temp();
            DateTime now = DateTime.UtcNow;
            var lines = new List<string>();
            for (int i = 1; i <= 30; i++) lines.Add(Rig.UserLine("u" + i, "с " + i, now));
            string transcript = Rig.Transcript(dir, lines.ToArray());
            rig.Start("s-c", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("UserPromptSubmit", "s-c", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string threadId = Json.String(rig.Relay.Sent("thread")[0], "thread");
            rig.Relay.PhoneOpen = false;
            rig.Broker.OnPhoneMessage(new Dictionary<string, object>
            {
                { "type", "hello" }, { "protocol", new object[] { 2L } }, { "capabilities", new object[0] },
                { "feeds", new object[] { new Dictionary<string, object> { { "thread", threadId }, { "seq", 10L } } } }
            });
            rig.Relay.PhoneOpen = true;
            Rig.Append(transcript, Rig.UserLine("u31", "новое", now));
            rig.Broker.Handle(rig.Event("PostToolUse", "s-c", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Relay.Clear();
            rig.Broker.OnRelayConnected();
            var seqs = rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).Select(e => Convert.ToInt64(e["seq"])).ToList();
            Expect(seqs.Contains(11) && seqs.Contains(30), "a gap is not covered by a later accepted feed: " + string.Join(",", seqs.Select(s => s.ToString()).ToArray()));
        }

        public static void P10ParentAnnouncedBeforeRestartNotice()
        {
            var rig = new Rig(5);
            rig.Start("s-x", "C:\\work\\demo", null);
            rig.Broker.Stop();
            Directory.Delete(Path.Combine(rig.State, "state-" + rig.Pair), true);
            rig.WriteMeta("local_P", "cli-p", "C:\\work\\proj", "Оркестратор", null, null);
            rig.WriteMeta("local_C", "cli-c", "C:\\work\\proj", "Дочерний", "local_P", null);
            var fresh = new FakeRelay();
            var restarted = ClaudeBroker.Create(fresh, TimeSpan.FromSeconds(5), 20, new DesktopSessions(rig.Meta, TimeSpan.Zero), rig.State, 0, 0);
            restarted.BeginSession(rig.Pair, rig.PairedAt, rig.Folders, true);
            restarted.Handle(rig.Event("SessionStart", "cli-c", "C:\\work\\proj", "local_C", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string parent = Json.String(fresh.Sent("thread").First(t => Json.String(t, "title") == "Оркестратор"), "thread");
            List<SentMessage> log = fresh.Log;
            int threadAt = log.FindIndex(m => Json.String(m.Inner, "type") == "thread" && Json.String(m.Inner, "thread") == parent);
            int feedAt = log.FindIndex(m => Json.String(m.Inner, "type") == "feed" && Json.String(m.Inner, "thread") == parent);
            Expect(feedAt >= 0 && threadAt < feedAt, "parent thread before its restart notice: " + threadAt + " " + feedAt);
            restarted.Stop();
        }

        public static void P11TailsKeepBudgetByActualSize()
        {
            var rig = new Rig(5);
            string dir = Temp();
            DateTime now = DateTime.UtcNow;
            for (int t = 0; t < 3; t++)
            {
                var lines = new List<string>();
                for (int i = 1; i <= 50; i++) lines.Add(Rig.UserLine("u" + t + "-" + i, new string('ж', 7000), now));
                string transcript = Rig.Transcript(dir, lines.ToArray());
                rig.Start("s-b" + t, "C:\\work\\b" + t, null);
                rig.Broker.Handle(rig.Event("UserPromptSubmit", "s-b" + t, "C:\\work\\b" + t, null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            }
            rig.Relay.Clear();
            rig.Hello();
            long bytes = rig.Relay.Sent("feed").Sum(f => (long)MessageRules.Size(f));
            Expect(bytes > 0 && bytes <= TailPlan.Budget, "tails within 1 MiB by real size: " + bytes);
        }

        public static void P12HelloStreamStillGetsSnapshot()
        {
            var relay = new FakeRelay();
            var broker = ClaudeBroker.Create(relay, TimeSpan.FromSeconds(5), 20, new DesktopSessions(null), Path.GetTempPath(), 0, 300);
            broker.BeginSession("pair-" + Guid.NewGuid().ToString("N").Substring(0, 8), DateTime.UtcNow.AddHours(-1), new List<string> { "C:\\work" }, false);
            for (int i = 0; i < 15; i++)
            {
                broker.OnPhoneMessage(new Dictionary<string, object> { { "type", "hello" }, { "protocol", new object[] { 2L } }, { "capabilities", new object[0] } });
                Thread.Sleep(100);
            }
            int count = relay.Sent("snapshot").Count;
            broker.Stop();
            Expect(count >= 1, "a steady hello stream does not postpone the snapshot forever: " + count);
        }

        public static void P13AdapterSilentRecords()
        {
            string[] lines =
            {
                "{\"type\":\"user\",\"uuid\":\"h1\",\"timestamp\":\"2026-11-07T10:00:05.000Z\",\"message\":{\"role\":\"user\",\"content\":\"итог\"},\"isMeta\":true,\"origin\":{\"kind\":\"peer\",\"from\":\"local_a\",\"body\":\"итог\",\"handback\":true}}",
                "{\"type\":\"user\",\"uuid\":\"h2\",\"timestamp\":\"2026-11-07T10:00:06.000Z\",\"message\":{\"role\":\"user\",\"content\":\"задача\"},\"isMeta\":true,\"origin\":{\"kind\":\"peer\",\"from\":\"local_a\",\"body\":\"задача\",\"senderTaskId\":\"t1\"}}",
                "{\"type\":\"user\",\"uuid\":\"h3\",\"timestamp\":\"2026-11-07T10:00:07.000Z\",\"message\":{\"role\":\"user\",\"content\":\"только в транскрипте\"},\"isVisibleInTranscriptOnly\":true}"
            };
            var context = new AdapterContext { PairedAtUtc = new DateTime(2026, 11, 7, 10, 0, 0, DateTimeKind.Utc) };
            TranscriptAdapter.Parse(lines, context);
            Expect(context.Entries.Count == 0, "handback, task peer and transcript-only records are silent: " + Json.Write(context.Entries));
        }

        public static void P14ToolCallTruncatedFlag()
        {
            string line = "{\"type\":\"assistant\",\"uuid\":\"t1\",\"timestamp\":\"2026-11-07T10:00:05.000Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Write\",\"input\":{\"content\":\"" + new string('x', 5000) + "\"}}]}}";
            var context = new AdapterContext { PairedAtUtc = new DateTime(2026, 11, 7, 10, 0, 0, DateTimeKind.Utc) };
            TranscriptAdapter.Parse(new[] { line }, context);
            Expect(context.Entries.Count == 1 && context.Entries[0].ContainsKey("truncated") && (bool)context.Entries[0]["truncated"], "cut input marks the call truncated");
        }

        public static void P16SiblingFolderClaimsTranscript()
        {
            string parent = Temp();
            Directory.CreateDirectory(Path.Combine(parent, "proj"));
            Directory.CreateDirectory(Path.Combine(parent, "proj-x"));
            var marked = new List<string> { Path.Combine(parent, "proj") };
            string transcript = "C:\\u\\.claude\\projects\\" + FolderMembership.Distort(Path.Combine(parent, "proj-x")) + "\\x.jsonl";
            Expect(FolderMembership.FromTranscriptDirectory(transcript, marked) == null, "transcript of an unmarked sibling with a longer name is not taken");
            string own = "C:\\u\\.claude\\projects\\" + FolderMembership.Distort(Path.Combine(parent, "proj")) + "-sub\\x.jsonl";
            Expect(FromTranscript(own, marked) != null, "a subfolder of the marked one is still taken");
        }

        public static void P17LongTranscriptReadAcrossSyncs()
        {
            var rig = new Rig(5);
            string dir = Temp();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "long.jsonl");
            string filler = "{\"type\":\"progress\",\"uuid\":\"p\",\"data\":\"" + new string('x', 1000) + "\"}\n";
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                for (int i = 0; i < 34000; i++) writer.Write(filler);
                writer.Write(Rig.UserLine("end", "конец", DateTime.UtcNow) + "\n");
            }
            rig.Start("s-long", "C:\\work\\demo", null);
            Func<bool> found = () => rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).Any(e => Json.String(e, "text") == "конец");
            rig.Broker.Handle(rig.Event("PostToolUse", "s-long", "C:\\work\\demo", null, path), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(!found(), "one hook event reads no more than its budget");
            int passes = 1;
            while (!found() && passes < 40)
            {
                rig.Broker.Tick();
                passes++;
            }
            Expect(found(), "the record after the per-sync limit is read by later syncs");
            Expect(passes >= 17, "a tick reads no more than its budget: " + passes);
        }

        private static string FromTranscript(string path, List<string> marked) { return FolderMembership.FromTranscriptDirectory(path, marked); }

        private static List<long> FeedSeqs(Rig rig)
        {
            return rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).Select(e => Convert.ToInt64(e["seq"])).ToList();
        }

        private static string LongThread(Rig rig, string session, int count)
        {
            DateTime now = DateTime.UtcNow;
            var lines = new List<string>();
            for (int i = 1; i <= count; i++) lines.Add(Rig.UserLine(session + "-" + i, "m " + i, now));
            string transcript = Rig.Transcript(Temp(), lines.ToArray());
            rig.Start(session, "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("UserPromptSubmit", session, "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            List<Dictionary<string, object>> threads = rig.Relay.Sent("thread");
            return Json.String(threads[threads.Count - 1], "thread");
        }

        private static void PhoneHello(Rig rig, string threadId, long seq)
        {
            object feeds = threadId == null ? new object[0] : new object[] { new Dictionary<string, object> { { "thread", threadId }, { "seq", seq } } };
            rig.Broker.OnPhoneMessage(new Dictionary<string, object> { { "type", "hello" }, { "protocol", new object[] { 2L } }, { "capabilities", new object[0] }, { "feeds", feeds } });
        }

        public static void P18TailCutByKnownLimitAdvancesPhoneSent()
        {
            var rig = new Rig(5);
            string threadId = LongThread(rig, "s-k", 260);
            rig.Relay.Clear();
            PhoneHello(rig, threadId, 10);
            List<long> tail = FeedSeqs(rig);
            Expect(tail.Count == 200 && tail.First() == 61 && tail.Last() == 260, "tail is cut to the last 200: " + tail.Count);
            rig.Relay.Clear();
            rig.Broker.OnRelayConnected();
            Expect(FeedSeqs(rig).Count == 0, "accepted cut tail is not sent again: " + FeedSeqs(rig).Count);
            rig.Broker.Stop();
        }

        public static void P19TailOfThreadAbsentInHelloIsNotRepeated()
        {
            var rig = new Rig(5);
            LongThread(rig, "s-n", 60);
            rig.Relay.Clear();
            PhoneHello(rig, null, 0);
            List<long> tail = FeedSeqs(rig);
            Expect(tail.Count == 50 && tail.First() == 11, "unknown thread gets the last 50: " + tail.Count);
            rig.Relay.Clear();
            rig.Broker.OnRelayConnected();
            Expect(FeedSeqs(rig).Count == 0, "accepted tail of an unknown thread is not repeated: " + FeedSeqs(rig).Count);
            LongThread(rig, "s-m", 30);
            rig.Relay.Clear();
            rig.Broker.OnRelayConnected();
            Expect(FeedSeqs(rig).Count == 0, "thread born after hello is not repeated: " + FeedSeqs(rig).Count);
            rig.Broker.Stop();
        }

        private static string MetaFile(string dir, string local, string cli, string title, object prior)
        {
            Directory.CreateDirectory(dir);
            var map = new Dictionary<string, object> { { "sessionId", local }, { "cliSessionId", cli }, { "cwd", "C:\\work\\" + local }, { "title", title } };
            if (prior != null) map["priorCliSessionIds"] = prior;
            string path = Path.Combine(dir, local + ".json");
            File.WriteAllText(path, Json.Write(map), new UTF8Encoding(false));
            return path;
        }

        public static void P20DesktopSessionsRereadChangedFile()
        {
            string dir = Temp();
            string path = MetaFile(dir, "local_a", "cli-a", "первый", null);
            var sessions = new DesktopSessions(dir, TimeSpan.Zero);
            Expect(sessions.Find(null, "cli-a") != null, "meta found by cli id");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            MetaFile(dir, "local_a", "cli-b", "второй", new object[] { "cli-a" });
            File.SetLastWriteTimeUtc(path, stamp.AddSeconds(1));
            DesktopMeta changed = sessions.Find(null, "cli-b");
            Expect(changed != null && changed.Title == "второй", "changed file is read again");
            Expect(sessions.Find(null, "cli-a") == changed, "prior cli id still finds the thread");
            MetaFile(dir, "local_a", "cli-b", "третий", new object[] { "cli-a" });
            File.SetLastWriteTimeUtc(path, stamp.AddSeconds(2));
            sessions.Find(null, "cli-x");
            Expect(sessions.ByLocalId("local_a").Title == "третий", "same length change is seen by the write time");
        }

        public static void P21DesktopSessionsFindsByPriorCliId()
        {
            string dir = Temp();
            MetaFile(dir, "local_p", "cli-new", "т", new object[] { "cli-old", "", 5L });
            var sessions = new DesktopSessions(dir, TimeSpan.Zero);
            Expect(sessions.Find(null, "cli-old") != null, "prior cli id finds the meta");
            Expect(sessions.Find(null, "") == null, "empty prior id is not indexed");
        }

        public static void P22DesktopSessionsDropsDeletedFile()
        {
            string dir = Temp();
            MetaFile(dir, "local_x", "cli-x", "x", null);
            string gone = MetaFile(dir, "local_y", "cli-y", "y", null);
            var sessions = new DesktopSessions(dir, TimeSpan.Zero);
            Expect(sessions.Recent(10).Count == 2, "two folders");
            File.Delete(gone);
            Expect(sessions.Recent(10).Count == 1, "deleted file leaves the index");
            Expect(sessions.Find(null, "cli-y") == null, "deleted meta is not found");
        }

        public static void P23DesktopSessionsRetriesLockedAndPartialFile()
        {
            string dir = Temp();
            string path = MetaFile(dir, "local_l", "cli-l", "l", null);
            var sessions = new DesktopSessions(dir, TimeSpan.Zero);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Expect(sessions.Find(null, "cli-l") == null, "locked file is not read");
            }
            Expect(sessions.Find(null, "cli-l") != null, "unlocked file is read on the next scan");
            string partial = Path.Combine(dir, "local_q.json");
            File.WriteAllText(partial, "{\"sessionId\":", new UTF8Encoding(false));
            Expect(sessions.Find(null, "cli-q") == null, "partial file gives nothing");
            MetaFile(dir, "local_q", "cli-q", "q", null);
            File.SetLastWriteTimeUtc(partial, DateTime.UtcNow.AddSeconds(5));
            Expect(sessions.Find(null, "cli-q") != null, "completed file is read again");
        }

        public static void P24DesktopSessionsWarmIndexesBeforeFind()
        {
            string dir = Temp();
            MetaFile(dir, "local_w", "cli-w", "w", null);
            var sessions = new DesktopSessions(dir, TimeSpan.FromHours(1));
            sessions.Warm();
            Expect(sessions.ByLocalId("local_w") != null, "warm scan indexes files");
            MetaFile(dir, "local_v", "cli-v", "v", null);
            Expect(sessions.ByLocalId("local_v") == null, "no rescan inside the interval");
            var errors = new List<Exception>();
            var warm = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 50; i++) sessions.Warm();
                }
                catch (Exception error)
                {
                    lock (errors) errors.Add(error);
                }
            });
            warm.Start();
            for (int i = 0; i < 50; i++) Expect(sessions.ByLocalId("local_w") != null, "find during warm is stable");
            warm.Join();
            Expect(errors.Count == 0, "warm in parallel with find does not throw");
        }

        public static void P25ChildClaudeInsideDesktopThreadIsSeparate()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_H", "cli-1", "C:\\work\\proj", "Родитель", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string parent = Json.String(rig.Relay.Sent("thread")[0], "thread");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-child", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("SessionEnd", "cli-child", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "child agent session is a separate item: " + rig.Broker.Hub.All().Count);
            ThreadState parentState = rig.Broker.Hub.Find(parent);
            Expect(parentState.Status != "ended" && !parentState.Claude().SessionIds.Contains("cli-child"), "child end does not end the desktop thread");
            ThreadState child = rig.Broker.Hub.All().First(t => t.Id != parent);
            Expect(child.Claude().HostId == null && !child.Claude().DesktopApp, "child is a cli thread");
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-1", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.Find(parent).Status == "working", "desktop thread keeps its host after the child");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-other", "D:\\elsewhere", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "child in an unmarked folder stays on the pc");
            rig.NoProblems();
        }

        public static void P26DesktopThreadSessionChangeKeepsItem()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_H", "cli-1", "C:\\work\\proj", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string original = Json.String(rig.Relay.Sent("thread")[0], "thread");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-2", "C:\\work\\proj", "local_H", null, "source", "clear"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-2", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 1 && rig.Broker.Hub.Find(original).Claude().SessionIds.Contains("cli-2"), "clear keeps the item");
            File.WriteAllText(Path.Combine(rig.Meta, "local_H.json"), Json.Write(new Dictionary<string, object>
            {
                { "sessionId", "local_H" }, { "cliSessionId", "cli-3" }, { "cwd", "C:\\work\\proj" }, { "originCwd", "C:\\work\\proj" }, { "title", "Тред" },
                { "priorCliSessionIds", new object[] { "cli-1", "cli-2" } }
            }), new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(Path.Combine(rig.Meta, "local_H.json"), DateTime.UtcNow.AddSeconds(5));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-3", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 1 && rig.Broker.Hub.Find(original).Claude().SessionIds.Contains("cli-3"), "session confirmed by desktop metadata keeps the item without its start");
            rig.NoProblems();
        }

        public static void P27ChildBeforeItsDesktopThreadIsSeparate()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_H", "cli-1", "C:\\work\\proj", "Родитель", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-child", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-1", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("SessionEnd", "cli-child", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "child seen first and its desktop thread are two items: " + rig.Broker.Hub.All().Count);
            ThreadState parent = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-1"));
            Expect(parent.Claude().HostId == "local_H" && parent.Claude().DesktopApp && parent.Status != "ended", "desktop thread keeps its host and is not ended by the child");
            rig.WriteMeta("local_U", "cli-u", "D:\\elsewhere", "Чужая папка", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-uchild", "C:\\work\\proj", "local_U", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Any(t => t.Claude().SessionIds.Contains("cli-uchild") && t.Claude().HostId == null), "child of a desktop thread in an unmarked folder joins by its own folder");
            rig.WriteMeta("local_N", null, "C:\\work\\proj", "Новый", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-n", "C:\\work\\proj", "local_N", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Any(t => t.Claude().SessionIds.Contains("cli-n") && t.Claude().HostId == "local_N"), "first session of a new desktop thread before its metadata names it keeps the host");
            rig.NoProblems();
        }

        public static void P28ChildSecondEventBeforeParentKeepsSeparate()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_H", "cli-1", "C:\\work\\proj", "Родитель", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-child", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-child", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-1", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "two items: " + rig.Broker.Hub.All().Count);
            ThreadState child = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-child"));
            ThreadState parent = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-1"));
            Expect(child.Claude().HostId == null && !child.Claude().DesktopApp, "child's later events do not take the host");
            Expect(parent.Claude().HostId == "local_H" && parent.Claude().DesktopApp, "desktop thread keeps its host");
            rig.NoProblems();
        }

        public static void P29EvictedParentIsDroppedFromChild()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_P", "cli-p", "C:\\work\\proj", "Родитель", null, null);
            rig.WriteMeta("local_C", "cli-c", "C:\\work\\proj", "Дочерний", "local_P", null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-p", "C:\\work\\proj", "local_P", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("SessionStart", "cli-c", "C:\\work\\proj", "local_C", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState child = rig.Broker.Hub.All().First(t => t.Claude().HostId == "local_C");
            Expect(child.ParentId != null, "child points at its parent");
            rig.Broker.Handle(rig.Event("SessionEnd", "cli-p", "C:\\work\\proj", "local_P", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            for (int i = 0; rig.Broker.Hub.All().Count < ThreadHub.MaxThreads; i++) rig.Start("s-fill" + i, "C:\\work\\f" + i, null);
            rig.Start("s-over", "C:\\work\\over", null);
            Expect(rig.Broker.Hub.All().All(t => t.Claude().HostId != "local_P"), "the ended parent is dropped");
            Dictionary<string, object> last = rig.Relay.Sent("thread").Last(t => Json.String(t, "thread") == child.Id);
            Expect(!last.ContainsKey("parent"), "phone learns the child has no parent in the session");
            rig.Broker.Stop();
            Broker restarted = rig.Create(true);
            Expect(restarted.Hub.Find(child.Id).ParentId == null, "the dropped parent is not restored");
            restarted.Stop();
        }

        public static void P30LargeTextRequestFits()
        {
            foreach (string text in new[] { new string('<', 4000), string.Concat(Enumerable.Repeat("😀", 2000).ToArray()) })
            {
                var rig = new Rig(5);
                rig.Start("s-t", "C:\\work\\demo", null);
                rig.Hello();
                var channel = new FakeChannel(HookAck.Taken);
                Thread thread = rig.Hook(rig.Event("Stop", "s-t", "C:\\work\\demo", null, null, "stop_hook_active", false, "last_assistant_message", text), channel);
                rig.WaitRequest("text_request");
                Dictionary<string, object> request = rig.Relay.Sent("text_request")[0];
                Expect(MessageRules.Size(request) <= MessageRules.ItemBytes, "text request fits the item limit: " + MessageRules.Size(request));
                rig.NoProblems();
                rig.Broker.Stop();
                thread.Join(3000);
            }
        }

        public static void P31EventTitleAloneIsPersisted()
        {
            var rig = new Rig(5);
            string transcript = Rig.Transcript(Temp(), "{\"type\":\"custom-title\",\"customTitle\":\"Своё имя\"}");
            rig.Start("s-e", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("PostToolUse", "s-e", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "s-e", "C:\\work\\demo", null, transcript, "session_title", "Имя события"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string id = rig.Broker.Hub.All()[0].Id;
            rig.Broker.Stop();
            Broker restarted = rig.Create(true);
            Expect(restarted.Hub.Find(id).Claude().EventTitle == "Имя события", "event title alone is saved");
            restarted.Stop();
        }

        public static void P32TickReadsRecentThreadFirst()
        {
            var rig = new Rig(5);
            string dir = Temp();
            Directory.CreateDirectory(dir);
            string old = Path.Combine(dir, "old.jsonl");
            File.WriteAllText(old, "", new UTF8Encoding(false));
            rig.Start("s-old", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("PostToolUse", "s-old", "C:\\work\\demo", null, old), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string fresh = Rig.Transcript(dir);
            Thread.Sleep(20);
            rig.Start("s-fresh", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("PostToolUse", "s-fresh", "C:\\work\\demo", null, fresh), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            string filler = "{\"type\":\"progress\",\"uuid\":\"p\",\"data\":\"" + new string('x', 1000) + "\"}\n";
            using (var writer = new StreamWriter(old, true, new UTF8Encoding(false)))
            {
                for (int i = 0; i < 5000; i++) writer.Write(filler);
            }
            Rig.Append(fresh, Rig.UserLine("fr1", "свежее", DateTime.UtcNow));
            rig.Broker.Tick();
            bool seen = rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).Any(e => Json.String(e, "text") == "свежее");
            Expect(seen, "the thread with the latest event is read first");
            rig.Broker.Stop();
        }

        public static void P33LineLongerThanChunkIsReadWhole()
        {
            var rig = new Rig(5);
            DateTime now = DateTime.UtcNow;
            string transcript = Rig.Transcript(Temp(), Rig.UserLine("big", new string('я', 1300000), now), Rig.UserLine("end", "конец", now));
            rig.Start("s-big", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("PostToolUse", "s-big", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            for (int i = 0; i < 6; i++) rig.Broker.Tick();
            List<Dictionary<string, object>> entries = rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).ToList();
            Expect(entries.Any(e => Json.String(e, "text") == "конец"), "record after a long line is read");
            Expect(entries.Count(e => Json.String(e, "kind") == "user" && Json.Bool(e, "truncated")) == 1, "long line is one cut record");
            rig.NoProblems();
            rig.Broker.Stop();
        }

        public static void P34HostTakenByAnotherThreadStays()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_H", "cli-1", "C:\\work\\proj", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("SessionStart", "cli-y", "C:\\work\\proj", "local_H", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("SessionStart", "cli-y", "C:\\work\\proj", "local_H", null, "source", "resume"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-1", "C:\\work\\proj", "local_H", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState desktop = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-1"));
            ThreadState other = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-y"));
            Expect(desktop != other && desktop.Claude().HostId == "local_H" && other.Claude().HostId == null, "a host owned by one thread is not moved to another");
            rig.NoProblems();
        }

        public static void P35RequestAfterDowntimeGoesAfterItsContext()
        {
            var rig = new Rig(5);
            string dir = Temp();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "downtime.jsonl");
            string filler = "{\"type\":\"progress\",\"uuid\":\"p\",\"data\":\"" + new string('x', 1000) + "\"}\n";
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                for (int i = 0; i < 3000; i++) writer.Write(filler);
                writer.Write(Rig.AssistantLine("ctx", "контекст запроса", DateTime.UtcNow) + "\n");
            }
            rig.Start("s-dt", "C:\\work\\demo", null);
            rig.Hello();
            var channel = new FakeChannel(HookAck.Taken);
            Thread thread = rig.Hook(rig.Event("PermissionRequest", "s-dt", "C:\\work\\demo", null, path, "tool_name", "Bash", "tool_input", new Dictionary<string, object> { { "command", "ls" } }), channel);
            rig.WaitRequest("permission_request");
            long afterSeq = Convert.ToInt64(rig.Relay.Sent("permission_request")[0]["after_seq"]);
            Dictionary<string, object> context = rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).FirstOrDefault(e => Json.String(e, "text") == "контекст запроса");
            Expect(context != null && Convert.ToInt64(context["seq"]) == afterSeq, "the request card goes after the context written while Pult was down");
            rig.Broker.Stop();
            thread.Join(3000);
        }

        private static void MoveMeta(Rig rig, string local, string cli, string prior, string origin)
        {
            string path = Path.Combine(rig.Meta, local + ".json");
            File.WriteAllText(path, Json.Write(new Dictionary<string, object>
            {
                { "sessionId", local }, { "cliSessionId", cli }, { "cwd", origin }, { "originCwd", origin }, { "title", "Тред" },
                { "priorCliSessionIds", new object[] { prior } }
            }), new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        }

        public static void P36MovedDesktopThreadFollowsItsFolder()
        {
            var rig = new Rig(5, "C:\\work\\a", "C:\\work\\b");
            rig.WriteMeta("local_M", "cli-1", "C:\\work\\a", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\a", "local_M", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState first = rig.Broker.Hub.All().Single();
            MoveMeta(rig, "local_M", "cli-2", "cli-1", "C:\\work\\b");
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-2", "C:\\work\\b", "local_M", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "moved to another marked folder: a new item: " + rig.Broker.Hub.All().Count);
            ThreadState moved = rig.Broker.Hub.All().First(t => t.Claude().SessionIds.Contains("cli-2"));
            Expect(moved.Folder == "b" && moved.Claude().HostId == "local_M" && first.Claude().HostId == null, "new item has the new folder and the host");
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-2", "C:\\work\\b", "local_M", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2, "later events stay in the new item");
            MoveMeta(rig, "local_M", "cli-3", "cli-2", "D:\\elsewhere");
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-3", "D:\\elsewhere", "local_M", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 2 && rig.Broker.Hub.All().All(t => !t.Claude().SessionIds.Contains("cli-3")), "moved out of marked folders: stays on the pc");
            rig.NoProblems();
            rig.Broker.Stop();
            Broker restarted = rig.Create(true);
            List<ThreadState> hosted = restarted.Hub.All().Where(t => t.Claude().HostId == "local_M").ToList();
            Expect(hosted.Count == 1 && hosted[0].Folder == "b", "after a restart only the moved item keeps the host");
            restarted.Stop();
        }

        public static void P37RequestAfterLongLineGoesAfterItsContext()
        {
            var rig = new Rig(5);
            string dir = Temp();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "longline.jsonl");
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                writer.Write("{\"type\":\"progress\",\"uuid\":\"big\",\"data\":\"" + new string('x', 2600000) + "\"}\n");
                writer.Write(Rig.AssistantLine("ctx2", "контекст после длинной строки", DateTime.UtcNow) + "\n");
            }
            rig.Start("s-ll", "C:\\work\\demo", null);
            rig.Hello();
            var channel = new FakeChannel(HookAck.Taken);
            Thread thread = rig.Hook(rig.Event("PermissionRequest", "s-ll", "C:\\work\\demo", null, path, "tool_name", "Bash", "tool_input", new Dictionary<string, object> { { "command", "ls" } }), channel);
            rig.WaitRequest("permission_request");
            long afterSeq = Convert.ToInt64(rig.Relay.Sent("permission_request")[0]["after_seq"]);
            Dictionary<string, object> context = rig.Relay.Sent("feed").SelectMany(f => ((List<object>)f["entries"]).Cast<Dictionary<string, object>>()).FirstOrDefault(e => Json.String(e, "text") == "контекст после длинной строки");
            Expect(context != null && Convert.ToInt64(context["seq"]) == afterSeq, "a line longer than a chunk does not stop reading before the request");
            rig.Broker.Stop();
            thread.Join(3000);
        }

        public static void P38LostSessionStateDropsOldThreadFiles()
        {
            var rig = new Rig(5);
            rig.Start("s-old", "C:\\work\\demo", null);
            string transcript = Rig.Transcript(Temp(), Rig.UserLine("old-u", "старое", DateTime.UtcNow));
            rig.Broker.Handle(rig.Event("PostToolUse", "s-old", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Stop();
            string uuids = Path.Combine(rig.State, "state-" + rig.Pair, "uuids.txt");
            Expect(File.Exists(uuids) && File.ReadAllText(uuids).Contains("old-u"), "uuid of the old thread was saved");
            File.Delete(Path.Combine(rig.State, "state-" + rig.Pair, "session.json"));
            Broker second = rig.Create(true);
            Expect(second.Hub.All().Count == 0, "lost state starts over");
            Expect(!File.Exists(uuids) || !File.ReadAllText(uuids).Contains("old-u"), "issued uuids of the lost state are dropped");
            second.Handle(rig.Event("SessionStart", "s-new", "C:\\work\\demo", null, null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            second.Stop();
            Broker third = rig.Create(true);
            Expect(third.Hub.All().Count == 1 && third.Hub.All()[0].Claude().SessionIds.Contains("s-new"), "old thread files do not come back: " + third.Hub.All().Count);
            third.Stop();
        }

        public static void StateOfTheBuildWithoutPluginsIsRead()
        {
            var rig = new Rig(5);
            rig.Start("s-old", "C:\\work\\demo", null);
            string transcript = Rig.Transcript(Temp(), Rig.UserLine("old-u", "старое", DateTime.UtcNow));
            rig.Broker.Handle(rig.Event("PostToolUse", "s-old", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState before = rig.Broker.Hub.All().Single();
            rig.Broker.Stop();
            string directory = Path.Combine(rig.State, "state-" + rig.Pair);
            string session = Path.Combine(directory, "session.json");
            Dictionary<string, object> saved = StateFiles.Read(session);
            Expect(saved.Remove("commands"), "the only field the earlier build did not write");
            StateFiles.Write(session, saved);
            Expect(!StateFiles.Read(Directory.GetFiles(directory, "thread-*.json").Single()).ContainsKey("agent"), "a Claude Code thread is stored as before");
            Broker second = rig.Create(true);
            ThreadState after = second.Hub.All().Single();
            Expect(after.Id == before.Id && after.LastSeq >= before.LastSeq && before.LastSeq > 0 && after.Claude().SessionIds.Contains("s-old"), "thread, feed and agent session are kept");
            second.Stop();
        }

        public static void P39MoveSeenThroughResumeStart()
        {
            var rig = new Rig(5, "C:\\work\\a", "C:\\work\\b");
            rig.WriteMeta("local_R", "cli-1", "C:\\work\\a", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\a", "local_R", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            rig.Broker.Handle(rig.Event("PostToolUse", "cli-1", "C:\\work\\a", "local_R", null), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            MoveMeta(rig, "local_R", "cli-2", "cli-1", "D:\\elsewhere");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-2", "D:\\elsewhere", "local_R", null, "source", "resume"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().All(t => !t.Claude().SessionIds.Contains("cli-2")), "resumed in an unmarked folder: stays on the pc");
            MoveMeta(rig, "local_R", "cli-3", "cli-2", "C:\\work\\b");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-3", "C:\\work\\b", "local_R", null, "source", "resume"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState moved = rig.Broker.Hub.All().FirstOrDefault(t => t.Claude().SessionIds.Contains("cli-3"));
            Expect(moved != null && moved.Folder == "b" && moved.Claude().HostId == "local_R", "resumed in another marked folder: a new item with that folder");
            rig.NoProblems();
        }

        public static void P40MoveIntoMarkedFolderJoinsSession()
        {
            var rig = new Rig(5, "C:\\work\\b");
            rig.WriteMeta("local_U", "cli-1", "D:\\elsewhere", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "D:\\elsewhere", "local_U", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 0, "unmarked folder stays on the pc");
            MoveMeta(rig, "local_U", "cli-2", "cli-1", "C:\\work\\b");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-2", "C:\\work\\b", "local_U", null, "source", "resume"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState joined = rig.Broker.Hub.All().FirstOrDefault(t => t.Claude().SessionIds.Contains("cli-2"));
            Expect(joined != null && joined.Folder == "b" && joined.Claude().HostId == "local_U", "moved into a marked folder: joins the session");
            rig.NoProblems();
        }

        public static void P41SyncAfterSessionEndIsQuiet()
        {
            var rig = new Rig(5);
            string transcript = Rig.Transcript(Temp(), Rig.UserLine("q1", "первое", DateTime.UtcNow));
            rig.Start("s-q", "C:\\work\\demo", null);
            rig.Broker.Handle(rig.Event("PostToolUse", "s-q", "C:\\work\\demo", null, transcript), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            ThreadState state = rig.Broker.Hub.All()[0];
            Rig.Append(transcript, Rig.UserLine("q2", "после разрыва", DateTime.UtcNow));
            rig.Broker.EndSession();
            int feeds = rig.Relay.Sent("feed").Count;
            rig.Broker.Claude().Threads.Sync(state);
            Expect(rig.Relay.Sent("feed").Count == feeds, "a thread of an ended session is not read or sent");
        }

        public static void P42ContinuationWithoutMetadataStays()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_Z", "cli-1", "C:\\work\\proj", "Тред", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-1", "C:\\work\\proj", "local_Z", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            File.Delete(Path.Combine(rig.Meta, "local_Z.json"));
            rig.Broker.Handle(rig.Event("SessionStart", "cli-2", "C:\\work\\proj", "local_Z", null, "source", "clear"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 1 && rig.Broker.Hub.All()[0].Claude().SessionIds.Contains("cli-2"), "continuation without metadata keeps the item");
        }

        public static void P43SessionOfAnotherHostDoesNotMoveThread()
        {
            var rig = new Rig(5, "C:\\work\\a", "C:\\work\\b");
            rig.WriteMeta("local_X", "cli-x", "C:\\work\\a", "Икс", null, null);
            rig.Broker.Handle(rig.Event("SessionStart", "cli-x", "C:\\work\\a", "local_X", null, "source", "startup"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            MoveMeta(rig, "local_Y", "cli-y", "cli-2", "C:\\work\\b");
            rig.Broker.Handle(rig.Event("SessionStart", "cli-2", "C:\\work\\a", "local_X", null, "source", "resume"), TimeSpan.FromSeconds(1), new FakeChannel(HookAck.Taken));
            Expect(rig.Broker.Hub.All().Count == 1 && rig.Broker.Hub.All()[0].Claude().SessionIds.Contains("cli-2"), "metadata of another host do not move the thread");
        }

        public static void P44PhoneTextsAndCallIdsSurviveRestart()
        {
            var rig = new Rig(5);
            rig.Start("s-pt2", "C:\\work\\demo", null);
            ThreadState state = rig.Broker.Hub.All()[0];
            rig.Broker.Claude().Threads.NotePhoneText(state, "ответ с телефона", "r9");
            state.CallIds["toolu_1"] = "c1-abc";
            rig.Broker.Hub.Persist(state);
            rig.Broker.Stop();
            Broker restarted = rig.Create(true);
            ThreadState loaded = restarted.Hub.Find(state.Id);
            Expect(loaded.Claude().PhoneTexts.Count == 1 && loaded.Claude().PhoneTexts[0].RequestId == "r9", "phone texts survive a restart");
            Expect(loaded.CallIds.ContainsKey("toolu_1") && loaded.CallIds["toolu_1"] == "c1-abc", "call ids survive a restart");
            restarted.Stop();
        }

        public static void P45PairingFormOpensWithRecentFolders()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_F", "s-f", "C:\\work\\demo", "Тред", null, null);
            using (var form = new PairingForm(new AppSettings(), null, new DesktopSessions(rig.Meta, TimeSpan.Zero), null))
            {
                var list = form.Controls.OfType<System.Windows.Forms.CheckedListBox>().Single();
                Expect(list.CheckedItems.Count == 1 && (string)list.CheckedItems[0] == "C:\\work\\demo", "recent folder is listed and checked");
            }
        }
    }
}
