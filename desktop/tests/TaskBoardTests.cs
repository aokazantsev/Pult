using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal static class TaskBoardTests
    {
        public static void SavesBeforeSending()
        {
            var bench = new TaskBench();
            var onDisk = new List<string>();
            PluginPeer peer = bench.Connect("a", "dsh", null, "create");
            Action<Dictionary<string, object>> sending = PluginRig.LinkOf(peer).Sending;
            PluginRig.LinkOf(peer).Sending = command =>
            {
                BoardTask task = bench.OnDisk("k1");
                onDisk.Add(Json.String(command, "type") + " " + (task == null ? "nothing" : task.Creates + " " + task.OwesStop + " " + task.Cause));
                sending(command);
            };
            bench.Begin("k1");
            bench.Client("type", "stop_task", "task", "k1");
            Same("create 1 False |history 1 False |result 1 False |stop 1 True stopped|result 1 True stopped", string.Join("|", onDisk.ToArray()), "the record is written before the command");
            bench.Rig.Finish();
        }

        public static void DiskFailureStartsNothing()
        {
            var bench = new TaskBench();
            File.WriteAllText(bench.BoardFolder, "a file in place of the folder");
            bench.Connect("a", "dsh", null, "create");
            Dictionary<string, object> answer = bench.Give("k1");
            Same("create_failed", Json.String(answer, "reason"), "the task is refused");
            Same(0, bench.Commands.Count, "commands to the agent");
            Same("refused create_failed", bench.StateOf("k1"), "the refusal stays");
            bench.Rig.Finish();
        }

        public static void DamagedRecordDoesNotDisturb()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            bench.Begin("k2");
            string damaged = bench.PathOf("k1", ".json");
            File.WriteAllText(damaged, File.ReadAllText(damaged).Substring(0, 40));
            File.WriteAllText(bench.PathOf("k3", ".json"), "{\"task\":\"k3\",\"agent\":5}");
            File.WriteAllText(bench.PathOf("k4", ".json"), "[]");
            File.WriteAllText(bench.PathOf("k5", ".json.tmp"), "{");
            bench.Restart();
            Same("unknown", bench.StateOf("k1"), "the damaged task");
            Same("unknown", bench.StateOf("k3"), "the task of a wrong form");
            Same("working", bench.StateOf("k2"), "the good task");
            bench.Connect("b", "dsh", null, "create");
            bench.Reply("history", "k2");
            bench.Reply("result", "k2", "state", "done", "text", new object[] { "Готово" });
            Same("done", bench.StateOf("k2"), "the good task goes on");
            bench.Rig.Finish();
        }

        public static void KeepsSevenDays()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            bench.Rig.Entry(bench.Peer("a"), "s-k1", "m1", null);
            bench.Finish("k1", "Готово");
            Same(3, Directory.GetFiles(bench.BoardFolder).Length, "record, answer and feed");
            bench.Rig.Pass(7 * 24 * 3600 - 1);
            bench.Restart();
            Same("done", bench.StateOf("k1"), "the last second of seven days");
            Same(1, bench.Events("k1").Count, "the feed after a restart");
            bench.Rig.Pass(1);
            Same("unknown", bench.StateOf("k1"), "after seven days");
            Same(0, Directory.GetFiles(bench.BoardFolder).Length, "files after seven days");

            string stray = bench.PathOf("k9", ".feed");
            File.WriteAllText(stray, "{}");
            File.SetLastWriteTimeUtc(stray, bench.Rig.Now.AddDays(-8));
            bench.Restart();
            Same(false, File.Exists(stray), "an old file without a record is deleted");
            bench.Rig.Finish();
        }

        public static void TornFeedGoesOn()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            bench.Reply("history", "k1");
            bench.Rig.Entry(bench.Peer("a"), "s-k1", "m1", null);
            File.AppendAllText(bench.PathOf("k1", ".feed"), "{\"key\":\"m2\",\"entry\":{\"kind\"");
            bench.Restart();
            bench.Connect("b", "dsh", null, "create");
            bench.Rig.Thread(bench.Peer("b"), "s-k1", "working");
            string history = Json.String(bench.Commands.Last(c => Json.String(c, "type") == "history"), "id");
            foreach (string key in new[] { "m1", "m2" }) bench.Rig.Entry(bench.Peer("b"), "s-k1", key, history);
            bench.Finish("k1", "Готово");
            Same("m1,m2", bench.Texts("k1"), "the torn line is written again, the whole one is not");
            bench.Rig.Finish();
        }

        public static void FeedIsCut()
        {
            string folder = Path.Combine(Path.GetTempPath(), "PultFeed-" + Guid.NewGuid().ToString("N"));
            var files = new TaskFiles(folder);
            var feed = new TaskFeed(files, "k1", 1000, 400);
            for (int i = 0; i < 20; i++) feed.Take(Entry("m" + i));
            feed.Flush();
            bool more;
            List<object> entries = files.Page("k1", 0, 47000, out more);
            Same(TaskFeed.CutNotice, Json.String((Dictionary<string, object>)entries.Last(), "text"), "the last entry");
            Same(true, entries.Count > 2 && entries.Count < 10, "entries before the notice: " + entries.Count);
            var reopened = new TaskFeed(files, "k1", 1000, 400);
            reopened.Take(Entry("other"));
            reopened.ShowHeld(true, 1000);
            Same(entries.Count, files.Page("k1", 0, 47000, out more).Count, "nothing follows the notice after a restart");
            Directory.Delete(folder, true);
        }

        public static void PagesFollowEachOther()
        {
            string folder = Path.Combine(Path.GetTempPath(), "PultFeed-" + Guid.NewGuid().ToString("N"));
            var files = new TaskFiles(folder);
            var feed = new TaskFeed(files, "k1", 1000, 1000000);
            for (int i = 0; i < 40; i++) feed.Take(Entry("запись " + i));
            feed.Flush();
            var other = new TaskFeed(files, "k2", 1000, 1000000);
            other.Take(Entry("другая"));
            other.Flush();
            bool more = true;
            long after = 0;
            while (more)
            {
                List<object> page = files.Page("k1", after, 500, out more);
                bool ignored;
                if (after % 3 == 0) Same(1, files.Page("k2", 0, 500, out ignored).Count, "the other feed");
                foreach (Dictionary<string, object> entry in page)
                {
                    Same(++after, Json.Long(entry, "seq", 0), "numbers in a row");
                    Same("запись " + (after - 1), Json.String(entry, "text"), "the entry of the number");
                }
            }
            Same(40L, after, "all entries");
            Same("запись 7", Json.String((Dictionary<string, object>)files.Page("k1", 7, 500, out more)[0], "text"), "a page from any place");
            Same(0, files.Page("k1", 99, 500, out more).Count, "past the end");
            Directory.Delete(folder, true);
        }

        public static void RefusalSurvivesRestart()
        {
            var bench = new TaskBench();
            Same("no_agent", Json.String(bench.Give("k1"), "reason"), "nobody to give the task to");
            bench.Restart();
            bench.Connect("a", "dsh", null, "create");
            Same("refused no_agent", bench.StateOf("k1"), "the refusal after a restart");
            Same("no_agent", Json.String(bench.Give("k1"), "reason"), "the same number starts nothing");
            Same(0, bench.Commands.Count, "commands to the agent");
            bench.Rig.Finish();
        }

        public static void HistoryOfAnotherThreadIsSkipped()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            string history = Json.String(bench.Commands.Last(c => Json.String(c, "type") == "history"), "id");
            bench.Rig.Thread(bench.Peer("a"), "private", "working");
            bench.Rig.Entry(bench.Peer("a"), "private", "secret", history);
            bench.Rig.Entry(bench.Peer("a"), "s-k1", "own", history);
            bench.Finish("k1", "Готово");
            Same("own", bench.Texts("k1"), "entries of the thread of the task only");
            bench.Rig.Finish();
        }

        public static void TasksAtOnce()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            bench.Begin("k2");
            bench.Begin("k3");
            bench.Rig.Entry(bench.Peer("a"), "s-k2", "two", null);
            bench.Rig.Entry(bench.Peer("a"), "s-k1", "one", null);
            bench.Client("type", "stop_task", "task", "k3");
            bench.Finish("k2", "второй");
            Same("working done working", bench.StateOf("k1") + " " + bench.StateOf("k2") + " " + bench.StateOf("k3"), "each task ends by itself");
            bench.Finish("k1", "первый");
            bench.Finish("k3", "третий");
            Same("done done stopped", bench.StateOf("k1") + " " + bench.StateOf("k2") + " " + bench.StateOf("k3"), "all tasks are over");
            Same("one|two|", bench.Texts("k1") + "|" + bench.Texts("k2") + "|" + bench.Texts("k3"), "feeds are not mixed");
            Same("первый второй третий", string.Join(" ", new[] { "k1", "k2", "k3" }.Select(bench.Answer).ToArray()), "answers are not mixed");
            bench.Rig.Finish();
        }

        public static void PhoneSeesTheThreadAsBefore()
        {
            var bench = new TaskBench();
            bench.Rig.PairedAt = bench.Rig.Now;
            bench.Rig.Start(false);
            PluginPeer peer = bench.Connect("a", "dsh", null, "send", "create");
            Same("send", string.Join(",", peer.Can.ToArray()), "the phone does not know about create");
            bench.Begin("k1");
            bench.Reply("history", "k1");
            bench.Rig.Entry(peer, "s-k1", "m1", null);
            bench.Rig.Pass(1);
            Same(true, bench.Rig.Find("s-k1") != null, "the thread of the task is in the session");
            Same(1, bench.Rig.Feed().Count(e => Json.String(e, "text") == "m1"), "the phone gets the entry");
            int commands = bench.Commands.Count;
            foreach (string type in new[] { "get_task", "stop_task", "get_task_events" }) bench.Rig.Broker.OnPhoneMessage(PluginRig.Map("type", type, "task", "k1", "after", 0L));
            Same(commands, bench.Commands.Count, "the phone does not command tasks");
            Same(0, bench.Rig.Relay.Sent("task_state").Count + bench.Rig.Relay.Sent("task_events").Count, "the phone gets no answers about tasks");
            Same("working", bench.StateOf("k1"), "the task goes on");
            bench.Finish("k1", "Готово");
            Same("m1", bench.Texts("k1"), "the client gets the entry too");
            bench.Rig.Broker.EndSession();
            Same("done", bench.StateOf("k1"), "the end of the phone pair does not touch tasks");
            bench.Begin("k2");
            bench.Finish("k2", "Готово");
            Same("done", bench.StateOf("k2"), "tasks work without a phone");
            bench.Rig.Finish();
        }

        public static void WrongRepliesAreIgnored()
        {
            var bench = new TaskBench();
            bench.Connect("a", "dsh", null, "create");
            bench.Give("k1");
            string create = Json.String(bench.Commands.Last(), "id");
            Same(true, bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", create) != null, "create without a thread");
            Same(null, bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", create, "thread", "s1"), "the right reply is still awaited");
            string result = Json.String(bench.Commands.Last(), "id");
            Same(true, bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", result, "state", "ready", "text", new object[0]) != null, "unknown state");
            Same(true, bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", result, "state", "done") != null, "done without a text");
            Same("working", bench.StateOf("k1"), "wrong replies do not end the task");
            Same(null, bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", result, "error", "gone"), "the refusal has no form");
            bench.Rig.Say(bench.Peer("a"), "type", "reply", "id", Json.String(bench.Commands.Last(c => Json.String(c, "type") == "history"), "id"));
            Same("failed", bench.StateOf("k1"), "the thread is gone");
            bench.Rig.Finish();
        }

        public static void LostAnswerIsTruncated()
        {
            var bench = new TaskBench();
            bench.Begin("k1");
            bench.Finish("k1", "Готово");
            Same("Готово", bench.Answer("k1"), "the answer");
            File.Delete(bench.PathOf("k1", ".answer"));
            Dictionary<string, object> part = bench.Client("type", "get_task_result", "task", "k1", "part", 1);
            Same(" True", Json.String(part, "text") + " " + Json.Bool(part, "truncated"), "a lost answer is empty and truncated");
            bench.Rig.Finish();
        }

        public static void FolderIsChecked()
        {
            string folder = Path.GetTempPath();
            Same(true, TaskFolder.Exists(folder) && TaskFolder.Exists(folder.Replace('\\', '/')), "a full path");
            foreach (string bad in new[] { null, "", ".", "Windows", "\\Windows", "C:", "C:Windows", Path.Combine(folder, Guid.NewGuid().ToString("N")), "\\\\?", "C:\\a|b" })
            {
                Same(false, TaskFolder.Exists(bad), "folder " + bad);
            }
        }

        public static void ClientDoesNotReachForeignThreads()
        {
            var bench = new TaskBench();
            PluginPeer peer = bench.Connect("a", "dsh", null, "create");
            bench.Rig.Thread(peer, "private", "done");
            Same("thread", Json.String(bench.Give("k1", "thread", "private"), "reason"), "a thread of a person");
            bench.Begin("k2");
            bench.Finish("k2", "Готово");
            bench.Connect("o", "opencode", null, "create");
            Same("thread", Json.String(bench.Give("k3", "thread", "s-k2", "agent", "opencode"), "reason"), "a thread of another agent");
            bench.Rig.Thread(peer, "s-k2", "done");
            Same("working", Json.String(bench.Give("k4", "thread", "s-k2"), "state"), "its own thread");
            bench.Rig.Finish();
        }

        private static Dictionary<string, object> Entry(string key)
        {
            return PluginRig.Map("type", "entry", "thread", "s1", "key", key, "at", 1000L, "kind", "assistant", "text", key);
        }

        private static void Same(object expected, object actual, string what)
        {
            if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
