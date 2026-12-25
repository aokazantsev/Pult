using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal static class PluginTests
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static PluginPeer Synced(PluginRig rig, params string[] can)
        {
            PluginPeer peer = rig.Connect("dsh", null, can);
            rig.Say(peer, "type", "synced");
            return peer;
        }

        private static void EndHistory(PluginRig rig, PluginPeer peer)
        {
            rig.Reply(peer, Json.String(PluginRig.LinkOf(peer).Sent("history").Last(), "id"), null);
        }

        public static void FoldersAreFiltered()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Say(peer, "type", "thread", "thread", "out", "folder", "D:\\secret", "status", "working");
            Expect(rig.Broker.Hub.All().Count == 0 && rig.Relay.Sent("thread").Count == 0, "unmarked folder stays on the pc");
            rig.Say(peer, "type", "thread", "thread", "in", "folder", "d:/WORK/sub/", "status", "working");
            Expect(rig.Find("in").Folder == "work", "marked folder joins");
            rig.Finish();
        }

        public static void EntriesAreCut()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Say(peer, "type", "thread", "thread", "t", "folder", "D:\\work", "status", "working");
            EndHistory(rig, peer);
            long at = PluginRig.Unix(rig.Now);
            Expect((string)rig.Relay.Sent("thread").Last()["title"] == "…", "no title yet");
            rig.Say(peer, "type", "entry", "thread", "t", "key", "1", "at", at, "kind", "user", "text", "Первый\nвопрос" + new string('ж', 9000));
            rig.Say(peer, "type", "entry", "thread", "t", "key", "2", "at", at, "kind", "tool_call", "call", "id с пробелом", "tool", new string('t', 100), "summary", new string('s', 500), "input", PluginRig.Map("nested", PluginRig.Map("a", new object[] { 1, null }), "none", null));
            rig.Say(peer, "type", "entry", "thread", "t", "key", "3", "at", at, "kind", "tool_result", "call", "id с пробелом", "output", new string('o', 3000), "error", true);
            rig.Say(peer, "type", "entry", "thread", "t", "key", "4", "at", at, "kind", "hologram");
            rig.Say(peer, "type", "entry", "thread", "t", "key", "5", "at", at - 7200, "kind", "assistant", "text", "до сопряжения");
            rig.Say(peer, "type", "entry", "thread", "t", "key", "3", "at", at, "kind", "assistant", "text", "повтор ключа");
            List<Dictionary<string, object>> feed = rig.Feed();
            Expect(feed.Count == 4, "old and repeated entries are skipped: " + feed.Count);
            Expect(((string)feed[0]["text"]).Length == 8000 && (bool)feed[0]["truncated"], "text is cut");
            Expect(((string)rig.Relay.Sent("thread").Last()["title"]).StartsWith("Первый вопрос"), "title from the first user text");
            Expect((string)feed[1]["call"] == (string)feed[2]["call"] && StrictJson.IsIdentifier(feed[1]["call"]), "call ids are paired");
            Expect(Json.String(Json.Object(feed[1], "input"), "nested") == "{\"a\":[1,null]}", "nested input becomes text");
            Expect((string)feed[3]["kind"] == "unrecognized" && Convert.ToInt64(feed[3]["count"]) == 1, "unknown kind");
            rig.Finish();
        }

        public static void ReasonIsDropped()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Say(peer, "type", "request", "thread", "t", "request", "r", "kind", "permission", "tool", "bash", "summary", "ls", "reason_allowed", false);
            SentMessage card = rig.Relay.Log.Single(m => Json.String(m.Inner, "type") == "permission_request");
            double ttl = (card.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds;
            Expect(card.Inner["reason_allowed"].Equals(false) && ttl > 880 && ttl <= 900, "card says so and lives 900 s: " + ttl);
            rig.Phone("type", "permission_response", "request_id", card.Inner["request_id"], "decision", "deny", "reason", "потому что");
            Dictionary<string, object> answer = rig.Commands("answer").Single();
            Expect(Json.String(answer, "decision") == "deny" && !answer.ContainsKey("reason"), "decision goes without the reason");
            Dictionary<string, object> status = ((List<Dictionary<string, object>>)rig.Broker.StatusView()["requests"]).Single();
            Expect(status["seconds_left"] == null && (bool)status["handed_to_hook"], "status has no deadline");
            rig.Finish();
        }

        public static void ChoiceNeedsThePhone()
        {
            var rig = new PluginRig(true);
            rig.Phone("type", "hello", "protocol", new object[] { 2L }, "capabilities", new object[0]);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            var option = PluginRig.Map("id", "o", "label", new string('l', 200), "description", new string('d', 400));
            var question = PluginRig.Map("id", "q", "header", new string('h', 80), "question", new string('q', 700), "multi", true, "other", false, "options", new object[] { option });
            rig.Say(peer, "type", "request", "thread", "t", "request", "r", "kind", "choice", "questions", new object[] { question });
            Expect(rig.Relay.Sent("choice_request").Count == 0 && rig.Find("t").PcDialog, "an old phone gets no question");
            rig.Phone("type", "hello", "protocol", new object[] { 2L }, "capabilities", new object[] { "choice" });
            Dictionary<string, object> card = rig.Relay.Sent("choice_request").Single();
            rig.Phone("type", "choice_response", "request_id", card["request_id"], "answers", new object[] { PluginRig.Map("question", "q", "selected", new object[] { "alien" }) });
            Expect(rig.Commands("answer").Count == 0, "an alien option is rejected");
            rig.Phone("type", "choice_response", "request_id", card["request_id"], "answers", new object[] { PluginRig.Map("question", "q", "selected", new object[] { "o" }) });
            Expect(rig.Commands("answer").Single().ContainsKey("answers"), "answers go to the plugin");
            rig.Finish();
        }

        public static void RefusedCardIsNotRepeated()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Relay.RejectAll = true;
            rig.Permission(peer, "t", "r");
            rig.Pass(1);
            rig.Pass(1);
            Expect(rig.Relay.Sent("permission_request").Count == 1 && rig.Broker.OpenRequests == 0 && rig.Find("t").PcDialog, "a card refused by the server stays on the pc");
            rig.Relay.RejectAll = false;
            rig.Agents.Close(peer);
            PluginPeer next = rig.Connect("dsh", null, "send");
            rig.Thread(next, "t", "working");
            rig.Permission(next, "t", "r");
            rig.Say(next, "type", "synced");
            Expect(rig.Broker.OpenRequests == 1, "a new connection asks it again");
            rig.Finish();
        }

        public static void ParentIsShown()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = rig.Connect("dsh", null);
            rig.Thread(peer, "p", "working");
            rig.Say(peer, "type", "synced");
            rig.Say(peer, "type", "thread", "thread", "c", "folder", "D:\\work", "status", "working", "parent", "p");
            Expect(rig.Find("p").Status == "unknown" && rig.Find("c").ParentId == rig.Find("p").Id, "the parent is derived for its child");
            rig.Thread(peer, "p", "done");
            Expect(rig.Find("p").Status == "done", "own event of the parent");
            rig.Say(peer, "type", "thread", "thread", "x", "folder", "D:\\work", "status", "working", "parent", "x");
            rig.Say(peer, "type", "thread", "thread", "y", "folder", "D:\\work", "status", "working", "parent", "nobody");
            Expect(rig.Find("x").ParentId == null && rig.Find("y").ParentId == null, "no parent to show");
            rig.Finish();
        }

        public static void RepeatedPairing()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig, "send");
            rig.Thread(peer, "t", "working");
            rig.Permission(peer, "t", "r");
            string first = rig.Find("t").Id;
            string history = Json.String(rig.Commands("history").Single(), "id");
            rig.Phone("type", "send_text", "request_id", "p1", "thread", first, "text", "старое");
            rig.Broker.EndSession();
            rig.Relay.Clear();
            rig.Start(false);
            Expect(rig.Find("t") != null && rig.Find("t").Id != first, "an open request brings the thread into the new session");
            Expect(rig.Relay.Sent("permission_request").Count == 1 && rig.Commands("history").Count == 2, "a new card and a new history");
            rig.Entry(peer, "t", "old", history);
            rig.Reply(peer, "p1", null);
            Expect(rig.Feed().Count == 0 && rig.Outcomes().Count == 0, "nothing from the old session gets in");
            rig.Finish();
        }

        public static void StateSurvivesRestart()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig, "send", "interrupt");
            rig.Thread(peer, "t", "working");
            EndHistory(rig, peer);
            rig.Entry(peer, "t", "ключ\nс переводом", null);
            rig.Permission(peer, "t", "r");
            string id = rig.Find("t").Id;
            rig.Restart();
            ThreadState state = rig.Find("t");
            PluginThread thread = PluginThread.Of(state);
            Expect(state.Id == id && state.Status == "unknown" && state.PcDialog && thread.Can.Count == 2, "the thread waits for its plugin");
            Expect(thread.Issued.Contains("ключ\nс переводом") && thread.FolderPath == "D:\\work\\demo" && thread.AgentId == "dsh", "keys and folder are restored");
            rig.Pass(60);
            Expect(!state.PcDialog && thread.Can.Count == 0, "nobody came back in 60 s");
            PluginPeer back = Synced(rig, "send");
            Expect(state.Status == "done" && thread.Holder == back && thread.Can.SequenceEqual(new[] { "send" }), "a late plugin takes the thread");
            rig.Broker.Hub.MakeRoom();
            string keys = Path.Combine(rig.Broker.Hub.SessionDirectory, "thread-" + id + ".keys");
            Expect(File.Exists(keys), "keys are on the disk");
            rig.Agents.Forget(state);
            Expect(!File.Exists(keys), "keys go with the thread");
            rig.Finish();
        }

        public static void CommandsAreNotRepeated()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig, "send");
            rig.Thread(peer, "t", "done");
            rig.Entry(peer, "t", "a", null);
            string id = rig.Find("t").Id;
            rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "раз");
            rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "раз");
            Expect(rig.Commands("send").Count == 1 && rig.Outcomes().Count == 0, "a repeat is silent");
            rig.Reply(peer, "p1", null);
            Expect(rig.Say(peer, "type", "reply", "id", "p1") != null, "a second reply is skipped");
            rig.Restart();
            rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "раз");
            Expect(rig.Commands("send").Count == 1 && rig.Outcomes().SequenceEqual(new[] { "answered", "answered" }), "the recorded outcome is repeated after a restart");
            rig.Broker.QueueSnapshot();
            Dictionary<string, object> outcome = rig.Relay.Sent("snapshot").SelectMany(s => Json.Items(s, "outcomes")).Cast<Dictionary<string, object>>().Last();
            Expect(Json.String(outcome, "kind") == "send" && Json.String(outcome, "summary") == "раз", "the snapshot carries the outcome");
            rig.Finish();
        }

        public static void IdleCountsPluginEvents()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            string history = Json.String(rig.Commands("history").Single(), "id");
            DateTime before = rig.Broker.LastEventUtc;
            System.Threading.Thread.Sleep(30);
            rig.Entry(peer, "t", "h", history);
            Expect(rig.Broker.LastEventUtc == before, "history does not hold the session");
            rig.Entry(peer, "t", "live", null);
            Expect(rig.Broker.LastEventUtc > before, "a live entry does");
            rig.Finish();
        }

        public static void StopClosesCards()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Permission(peer, "t", "r1");
            rig.Phone("type", "permission_response", "request_id", rig.Relay.Sent("permission_request")[0]["request_id"], "decision", "allow");
            rig.Permission(peer, "t", "r2");
            rig.Broker.Stop();
            Expect(rig.Outcomes().SequenceEqual(new[] { "unknown", "expired" }) && PluginRig.LinkOf(peer).Closed, "exit closes cards and connections");
            Expect(!rig.Agents.Open(new PluginPeer(PluginRig.Map("agent", "dsh", "name", "x"), new FakeLink())), "nobody connects after the exit");
            rig.Finish();
        }

        public static void LateHistoryIsIgnored()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            string history = Json.String(rig.Commands("history").Single(), "id");
            rig.Pass(30);
            rig.Reply(peer, history, "failed");
            Expect(rig.Feed().Count == 1 && Json.String(rig.Feed()[0], "text") == PluginAgents.LostFeedNotice, "one mark of the lost feed");
            rig.Finish();
        }

        public static void HeldEntriesGoWithTheConnection()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Entry(peer, "t", "held", null);
            rig.Agents.Close(peer);
            EndHistory(rig, Synced(rig));
            Expect(rig.Feed().Count == 0, "the next history brings it, not the memory");
            rig.Finish();
        }

        public static void FirstAnswerWaitsForTheConnection()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Permission(peer, "t", "r");
            object card = rig.Relay.Sent("permission_request").Single()["request_id"];
            rig.Agents.Close(peer);
            rig.Phone("type", "permission_response", "request_id", card, "decision", "deny");
            rig.Phone("type", "permission_response", "request_id", card, "decision", "allow");
            PluginPeer back = rig.Connect("dsh", null);
            rig.Thread(back, "t", "working");
            rig.Permission(back, "t", "r");
            Expect(rig.Commands("answer").Count == 0, "no commands before synced");
            rig.Say(back, "type", "synced");
            Expect(Json.String(rig.Commands("answer").Single(), "decision") == "deny", "the first answer is the answer");
            rig.Finish();
        }

        public static void AnsweredRequestIsForgotten()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Permission(peer, "t", "r");
            rig.Phone("type", "permission_response", "request_id", rig.Relay.Sent("permission_request").Single()["request_id"], "decision", "allow");
            rig.Reply(peer, Json.String(rig.Commands("answer").Single(), "id"), null);
            rig.Broker.EndSession();
            rig.Start(false);
            Expect(rig.Broker.Hub.All().Count == 0 && rig.Relay.Sent("permission_request").Count == 1, "an answered request does not stand any more");
            rig.Finish();
        }

        public static void AnswerInDoubtIsNotAskedAgain()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Permission(peer, "t", "flying");
            rig.Phone("type", "permission_response", "request_id", rig.Relay.Sent("permission_request").Single()["request_id"], "decision", "allow");
            rig.Permission(peer, "t", "standing");
            rig.Broker.EndSession();
            rig.Relay.Clear();
            rig.Start(false);
            Expect(rig.Relay.Sent("permission_request").Count == 1, "only the request that surely stands gets a card in the new session");
            rig.Finish();
        }

        public static void ParentsInACircle()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            int count = ThreadHub.MaxThreads + 5;
            for (int i = 0; i < count; i++) rig.Say(peer, "type", "thread", "thread", "c" + i, "folder", "D:\\work", "status", "done", "parent", "c" + (i + 1) % count);
            rig.Thread(peer, "c0", "working");
            Expect(rig.Broker.Hub.All().Count == 1 && rig.Find("c0") != null, "no parent named this time");
            rig.Say(peer, "type", "thread", "thread", "c0", "folder", "D:\\work", "status", "working", "parent", "c1");
            Expect(rig.Broker.Hub.All().Count == 2 && rig.Find("c0").ParentId == rig.Find("c1").Id && rig.Find("c1").ParentId == null, "only the nearest parent is derived");
            rig.Finish();
        }

        public static void RefusedCardComesBackInANewSession()
        {
            var rig = new PluginRig(true);
            PluginPeer peer = Synced(rig);
            rig.Thread(peer, "t", "working");
            rig.Relay.RejectAll = true;
            rig.Permission(peer, "t", "r");
            rig.Relay.RejectAll = false;
            rig.Broker.EndSession();
            rig.Relay.Clear();
            rig.Start(false);
            Expect(rig.Relay.Sent("permission_request").Count == 1 && rig.Find("t").PcDialog, "nobody answered it, so it is asked again");
            rig.Finish();
        }

        public static void EvictedThreadKeepsTheDoubt()
        {
            PluginPeer peer;
            PluginRig rig = Full(out peer);
            rig.Permission(peer, "t0", "r");
            rig.Phone("type", "permission_response", "request_id", rig.Relay.Sent("permission_request").Single()["request_id"], "decision", "allow");
            rig.Pass(10);
            string wait = Json.String(rig.Commands("answer").Single(), "id");
            rig.Find("t0").LastEventTicks = 0;
            rig.Thread(peer, "extra", "working");
            Expect(rig.Find("t0") == null, "evicted");
            rig.Reply(peer, wait, "failed");
            rig.Entry(peer, "t0", "again", null);
            Expect(rig.Find("t0") != null && rig.Relay.Sent("permission_request").Count == 1, "the request in doubt gets no second card");
            rig.Finish();
        }

        private static PluginRig Full(out PluginPeer peer)
        {
            var rig = new PluginRig(true);
            peer = Synced(rig, "send");
            for (int i = 0; i < ThreadHub.MaxThreads; i++)
            {
                rig.Pass(1);
                rig.Thread(peer, "t" + i, "working");
            }
            return rig;
        }

        private static void Gone(PluginRig rig, string id)
        {
            Expect(rig.Broker.Hub.Find(id) == null && rig.Broker.Hub.All().Count == ThreadHub.MaxThreads, "one was evicted");
            Expect(Directory.GetFiles(rig.Broker.Hub.SessionDirectory, "thread-" + id + ".*").Length == 0, "an evicted thread leaves no files");
            Expect(rig.Relay.Sent("thread").All(t => Json.String(t, "thread") != id), "an evicted thread is not described");
        }

        public static void ThreadEvictedByItsParent()
        {
            PluginPeer peer;
            PluginRig rig = Full(out peer);
            string id = rig.Find("t0").Id;
            rig.Relay.Clear();
            rig.Broker.Hub.Find(id).LastEventTicks = 0;
            rig.Agents.Close(peer);
            PluginPeer back = rig.Connect("dsh", null, "send");
            rig.Say(back, "type", "thread", "thread", "p", "folder", "D:\\work", "status", "done");
            rig.Relay.Clear();
            rig.Say(back, "type", "thread", "thread", "t0", "folder", "D:\\work", "status", "done", "parent", "p");
            Gone(rig, id);
            rig.Finish();
        }

        public static void ThreadEvictedDuringSynced()
        {
            PluginPeer peer;
            PluginRig rig = Full(out peer);
            rig.Pass(1);
            rig.Entry(peer, "t0", "late", null);
            string id = rig.Find("t1").Id;
            rig.Agents.Close(peer);
            PluginPeer back = rig.Connect("dsh", null, "send");
            rig.Say(back, "type", "thread", "thread", "t0", "folder", "D:\\work", "status", "done", "parent", "p");
            rig.Say(back, "type", "thread", "thread", "p", "folder", "D:\\work", "status", "done");
            rig.Say(back, "type", "thread", "thread", "t1", "folder", "D:\\work", "status", "working");
            rig.Permission(back, "t1", "r");
            rig.Relay.Clear();
            rig.Say(back, "type", "synced");
            Gone(rig, id);
            Expect(rig.Relay.Sent("permission_request").Count == 1 && rig.Broker.OpenRequests == 1, "its request comes back once, with a new thread");
            rig.Finish();
        }

        public static void PairingWindowTakesPluginFolders()
        {
            var source = new LateFolders();
            using (var form = new PairingForm(new AppSettings(), null, source, new PairRequest()))
            {
                GC.KeepAlive(form.Handle);
                Expect(Folders(form).SequenceEqual(new[] { "C:\\now" }), "folders known at once");
                source.Found(new[] { "D:\\late", "c:/now/" });
                form.TakeFolders();
                Expect(Folders(form).SequenceEqual(new[] { "C:\\now", "D:\\late" }), "a late folder is added once");
                PairRequestTests.PairWith(form);
                source.Found(new[] { "E:\\after" });
                form.TakeFolders();
                Expect(Folders(form).Count == 2, "nothing is added after the pairing");
            }
        }

        private static List<string> Folders(PairingForm form)
        {
            return (List<string>)form.Describe()["folders"];
        }
    }
}
