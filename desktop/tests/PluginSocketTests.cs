using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Pult.Tests
{
    internal static class PluginSocketTests
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void Name(FakePlugin plugin, string status)
        {
            plugin.Say("type", "thread", "thread", "ses", "title", "Тред", "folder", "D:\\work\\demo", "status", status);
        }

        private static void Text(FakePlugin plugin, string key, string history)
        {
            Dictionary<string, object> entry = PluginRig.Map("type", "entry", "thread", "ses", "key", key, "at", PluginRig.Unix(DateTime.UtcNow), "kind", "assistant", "text", key);
            if (history != null) entry["history"] = history;
            plugin.Say(entry);
        }

        public static void HandshakeRefusals()
        {
            using (var rig = new PluginSocketRig())
            {
                rig.Rig.Limits.HandshakeMs = 300;
                using (var liar = new FakePlugin(rig.Port))
                {
                    liar.Connect(PluginSocketRig.Secret);
                    liar.Say("type", "hello", "mac", new string('A', 43), "agent", "dsh", "name", "x", "agent_version", "1", "plugin_version", "1", "can", new object[0]);
                    Expect(liar.ClosedByPult(), "wrong proof closes the connection");
                }
                using (var future = new FakePlugin(rig.Port))
                {
                    future.Say("type", "connect", "v", 2, "nonce", new string('A', 43));
                    Expect(Json.String(future.Read(), "type") == "refused" && future.ClosedByPult(), "unknown version is refused");
                }
                using (var silent = new FakePlugin(rig.Port))
                {
                    silent.Connect(PluginSocketRig.Secret);
                    Stopwatch clock = Stopwatch.StartNew();
                    Expect(silent.ClosedByPult() && clock.ElapsedMilliseconds < 3000, "silent plugin is dropped");
                }
                Expect(rig.Rig.Agents.StatusView().Count == 0, "nobody is connected");
            }
        }

        public static void Conversation()
        {
            using (var rig = new PluginSocketRig())
            using (FakePlugin plugin = rig.Plugin("send", "interrupt", "future"))
            {
                plugin.Say("type", "synced");
                Name(plugin, "working");
                Dictionary<string, object> history = plugin.Read();
                Expect(Json.String(history, "type") == "history", "history is asked first");
                Text(plugin, "живая", null);
                Text(plugin, "прошлая", Json.String(history, "id"));
                plugin.Say("type", "reply", "id", history["id"]);
                PluginSocketRig.Until(() => rig.Texts().Count == 2, "both entries");
                Expect(rig.Texts().SequenceEqual(new[] { "прошлая", "живая" }), "history goes first");
                Dictionary<string, object> thread = rig.Rig.Relay.Sent("thread").Last();
                Expect(Json.String(thread, "agent") == "DeepSeek" && ((object[])thread["can"]).SequenceEqual(new object[] { "send", "interrupt" }), "agent and can reach the phone");
                string id = Json.String(thread, "thread");
                plugin.Say("type", "request", "thread", "ses", "request", "per", "kind", "permission", "tool", "bash", "summary", "ls");
                Dictionary<string, object> card = rig.WaitPhone("permission_request", 1);
                Expect(!card.ContainsKey("reason_allowed"), "reason is allowed by default");
                rig.Rig.Phone("type", "permission_response", "request_id", card["request_id"], "decision", "deny", "reason", "не надо");
                Dictionary<string, object> answer = plugin.Read("answer");
                Expect(Json.String(answer, "decision") == "deny" && Json.String(answer, "reason") == "не надо" && Json.String(answer, "request") == "per", "decision reaches the plugin");
                plugin.Say("type", "reply", "id", answer["id"]);
                Expect(Json.String(rig.WaitPhone("resolved", 1), "outcome") == "answered", "answered");
                rig.Rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "Ещё");
                Dictionary<string, object> send = plugin.Read("send");
                Expect(Json.String(send, "id") == "p1" && Json.String(send, "text") == "Ещё" && Json.String(send, "thread") == "ses", "text reaches the plugin");
                plugin.Say("type", "entry", "thread", "ses", "key", "u1", "at", PluginRig.Unix(DateTime.UtcNow), "kind", "user", "text", "Ещё", "send", "p1");
                plugin.Say("type", "reply", "id", "p1");
                rig.WaitPhone("resolved", 2);
                PluginSocketRig.Until(() => rig.Texts().Count == 3, "user entry");
                Dictionary<string, object> own = rig.Rig.Feed().Last();
                Expect(Json.String(own, "via") == "phone" && Json.String(own, "request_id") == "p1", "own text is marked");
                rig.Rig.Phone("type", "interrupt", "request_id", "p2", "thread", id);
                Expect(Json.String(plugin.Read("interrupt"), "id") == "p2", "interrupt reaches the plugin");
                plugin.Say("type", "reply", "id", "p2", "error", "unsupported");
                Expect(Json.String(rig.WaitPhone("resolved", 3), "outcome") == "failed", "refused interrupt");
                IList<string> folders = null;
                rig.Rig.Broker.FindFolders(2, found => { if (found.Count > 0) folders = found; });
                plugin.Say("type", "reply", "id", plugin.Read("folders")["id"], "folders", new object[] { "D:\\a", "D:\\b", "D:\\c" });
                PluginSocketRig.Until(() => folders != null, "folders");
                Expect(folders.SequenceEqual(new[] { "D:\\a", "D:\\b" }), "folders are limited");
                Dictionary<string, object> status = rig.Rig.Agents.StatusView().Single();
                Expect((string)status["agent_version"] == "0.3.0" && (string)status["plugin_version"] == "1" && (bool)status["synced"], "versions in status");
            }
        }

        public static void ReconnectAndRestart()
        {
            using (var rig = new PluginSocketRig())
            {
                using (FakePlugin plugin = rig.Plugin("send"))
                {
                    plugin.Say("type", "synced");
                    Name(plugin, "working");
                    plugin.Say("type", "reply", "id", plugin.Read()["id"]);
                    Text(plugin, "a", null);
                    PluginSocketRig.Until(() => rig.Texts().Count == 1, "first entry");
                }
                PluginSocketRig.Until(() => Json.String(rig.Rig.Relay.Sent("thread").Last(), "status") == "unknown", "lost connection is shown");
                string id = rig.Rig.Find("ses").Id;
                Return(rig, "b", 2);
                rig.Restart();
                Return(rig, "c", 3);
                Expect(rig.Rig.Find("ses").Id == id, "thread keeps its id after a restart");
                Expect(rig.Texts().SequenceEqual(new[] { "a", "b", "c" }), "nothing is repeated: " + string.Join(",", rig.Texts().ToArray()));
            }
        }

        private static void Return(PluginSocketRig rig, string fresh, int count)
        {
            using (FakePlugin plugin = rig.Plugin("send"))
            {
                Name(plugin, "working");
                plugin.Say("type", "synced");
                Dictionary<string, object> history = plugin.Read();
                foreach (string key in new[] { "a", "b", "c" }.TakeWhile(k => string.CompareOrdinal(k, fresh) <= 0)) Text(plugin, key, Json.String(history, "id"));
                plugin.Say("type", "reply", "id", history["id"]);
                PluginSocketRig.Until(() => rig.Texts().Count == count, "entry " + fresh);
            }
            PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Count == 0, "disconnect");
        }

        public static void BrokenPlugin()
        {
            using (var rig = new PluginSocketRig())
            {
                using (FakePlugin plugin = rig.Plugin())
                {
                    plugin.Say("type", "synced");
                    plugin.Say("type", "thread", "thread", "ses", "folder", 5, "status", "working");
                    plugin.Say("type", "future");
                    Text(plugin, "unnamed", null);
                    plugin.Say("type", "reply", "id", "nobody");
                    byte[] name = new System.Text.UTF8Encoding(false).GetBytes("{\"type\":\"thread\",\"thread\":\"ses\",\"title\":\"Тред\",\"folder\":\"D:\\\\work\",\"status\":\"working\"}\n");
                    foreach (byte part in name) plugin.Raw(new[] { part });
                    Expect(Json.String(plugin.Read(), "type") == "history", "bad messages are skipped, split bytes are joined");
                    plugin.Raw("{\"type\":\"thread\",\"thread\":\"ses\",\"folder\":\"D:/work\",\"status\":\"done\"}");
                    Thread.Sleep(100);
                    plugin.Raw("\n");
                    PluginSocketRig.Until(() => rig.Rig.Find("ses").Status == "done", "a lone line end is seen");
                    plugin.Raw("{\"type\":\"synced\",\"type\":\"synced\"}\n");
                    Expect(plugin.ClosedByPult(), "repeated key closes");
                }
                using (FakePlugin plugin = rig.Plugin())
                {
                    byte[] broken = System.Text.Encoding.ASCII.GetBytes("{\"type\":\"future\",\"x\":\"?\"}\n");
                    broken[Array.IndexOf(broken, (byte)'?')] = 0xff;
                    plugin.Raw(broken);
                    Expect(plugin.ClosedByPult(), "bad utf-8 closes");
                }
                using (FakePlugin plugin = rig.Plugin())
                {
                    string head = "{\"type\":\"future\"";
                    plugin.Raw(head + new string(' ', PluginRules.LineBytes - head.Length - 2) + "}\n");
                    plugin.Say("type", "synced");
                    PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Any(p => (bool)p["synced"]), "the longest line is taken");
                    plugin.Raw(new string(' ', PluginRules.LineBytes));
                    Expect(plugin.ClosedByPult(), "endless line closes");
                }
            }
        }

        public static void SlowPlugin()
        {
            using (var rig = new PluginSocketRig())
            {
                rig.Rig.Limits.QueueBytes = 200000;
                using (FakePlugin plugin = rig.Plugin("send"))
                {
                    plugin.Say("type", "synced");
                    Name(plugin, "working");
                    PluginSocketRig.Until(() => rig.Rig.Find("ses") != null, "thread");
                    string id = rig.Rig.Find("ses").Id;
                    Stopwatch clock = Stopwatch.StartNew();
                    int sent = 0;
                    while (sent < 2000 && rig.Rig.Agents.StatusView().Count > 0) rig.Rig.Phone("type", "send_text", "request_id", "p" + sent++, "thread", id, "text", new string('ы', 8000));
                    Expect(clock.ElapsedMilliseconds < 20000, "Pult is not held by the plugin");
                    PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Count == 0, "the plugin that does not read is dropped");
                    PluginSocketRig.Until(() => rig.Rig.Outcomes().Count == sent, "every text has an outcome");
                    Expect(rig.Rig.Outcomes().All(o => o == "unknown" || o == "failed"), "outcomes are honest");
                }
            }
        }

        public static void TwoConnections()
        {
            using (var rig = new PluginSocketRig())
            using (FakePlugin demo = FakePlugin.Connected(rig.Port, PluginSocketRig.Secret, "d:/work/demo/", "send"))
            using (FakePlugin other = FakePlugin.Connected(rig.Port, PluginSocketRig.Secret, "D:\\work\\other", "send"))
            {
                other.Say("type", "synced");
                demo.Say("type", "synced");
                PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Count(p => (bool)p["synced"]) == 2, "both are synced");
                Name(demo, "working");
                demo.Say("type", "reply", "id", demo.Read()["id"]);
                PluginSocketRig.Until(() => rig.Rig.Find("ses") != null, "thread");
                string id = rig.Rig.Find("ses").Id;
                rig.Rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "держателю");
                Expect(Json.String(demo.Read("send"), "id") == "p1", "the holder takes the text");
                demo.Dispose();
                Expect(Json.String(rig.WaitPhone("resolved", 1), "outcome") == "unknown", "lost after sending");
                rig.Rig.Phone("type", "send_text", "request_id", "p2", "thread", id, "text", "другому");
                Expect(Json.String(other.Read("send"), "text") == "другому", "the other connection takes the text");
                rig.Rig.Phone("type", "interrupt", "request_id", "p3", "thread", id);
                PluginSocketRig.Until(() => rig.Rig.Outcomes().Contains("failed"), "nobody to interrupt");
            }
        }

        public static void HooksShareThePort()
        {
            using (var rig = new PluginSocketRig())
            using (FakePlugin plugin = rig.Plugin("send"))
            using (var hook = new FakePlugin(rig.Port))
            {
                plugin.Say("type", "synced");
                hook.Say("secret", PluginSocketRig.Secret, "event", PluginRig.Map("hook_event_name", "UserPromptSubmit", "session_id", "cli", "cwd", "D:\\work\\demo", "transcript_path", "C:\\x\\D--work-demo\\cli.jsonl"), "env", new Dictionary<string, object>());
                hook.Read();
                PluginSocketRig.Until(() => rig.Rig.Relay.Sent("thread").Count > 0, "hook thread");
                Dictionary<string, object> thread = rig.Rig.Relay.Sent("thread").Last();
                Expect(!thread.ContainsKey("agent") && !thread.ContainsKey("can"), "Claude Code thread has no agent and can");
                rig.Rig.Phone("type", "send_text", "request_id", "p1", "thread", thread["thread"], "text", "нельзя");
                Expect(rig.Rig.Outcomes().SequenceEqual(new[] { "failed" }), "text to a Claude Code thread fails");
            }
        }
    }
}
