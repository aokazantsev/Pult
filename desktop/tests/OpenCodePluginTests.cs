using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult.Tests
{
    internal static class OpenCodePluginTests
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static string Status(PluginSocketRig rig)
        {
            return Json.String(rig.Rig.Relay.Sent("thread").Last(), "status");
        }

        private static string Call(NodePlugin plugin)
        {
            return Json.Write(plugin.Read()["call"]);
        }

        public static void Conversation()
        {
            using (var plugin = new NodePlugin("opencode"))
            using (var rig = new PluginSocketRig())
            {
                plugin.Connect(rig);
                plugin.Do("turn", null);
                Dictionary<string, object> thread = rig.WaitPhone("thread", 1);
                Expect(Json.String(thread, "agent") == "OpenCode" && ((object[])thread["can"]).SequenceEqual(new object[] { "send", "interrupt" }), "agent and can");
                string id = Json.String(thread, "thread");
                plugin.Do("ask", null);
                Dictionary<string, object> card = rig.WaitPhone("permission_request", 1);
                Expect(Json.String(card, "tool") == "shell" && Json.String(card, "summary") == "echo one" && !false.Equals(Json.Value(card, "reason_allowed")), "card");
                rig.Rig.Phone("type", "permission_response", "request_id", card["request_id"], "decision", "deny", "reason", "other way");
                Expect(Call(plugin) == "[\"permission\",\"per_1\",{\"decision\":\"reject\",\"message\":\"other way\"}]", "the decision and the reason reach the agent");
                Expect(Json.String(rig.WaitPhone("resolved", 1), "outcome") == "answered", "answered");
                plugin.Do("ask", null);
                rig.WaitPhone("permission_request", 2);
                plugin.Do("window", "once");
                Expect(Json.String(rig.WaitPhone("resolved", 2), "outcome") == "resolved_on_pc", "closed on the phone");
                plugin.Do("question", null);
                Dictionary<string, object> choice = rig.WaitPhone("choice_request", 1);
                rig.Rig.Phone("type", "choice_response", "request_id", choice["request_id"], "answers", new object[] { PluginRig.Map("question", "q0", "selected", new object[] { "o1" }) });
                Expect(Call(plugin) == "[\"form\",\"frm_1\",{\"q0\":\"blue\"}]", "the answer reaches the agent");
                rig.Rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "Ещё");
                Expect(Call(plugin) == "[\"prompt\",\"ses_1\",{\"text\":\"Ещё\",\"delivery\":\"steer\"}]", "text reaches the agent");
                Expect(Json.String(rig.WaitPhone("resolved", 4), "outcome") == "answered", "text is accepted");
                PluginSocketRig.Until(() => rig.Texts().Contains("Ещё"), "own text");
                Expect(Json.String(rig.Rig.Feed().Last(), "via") == "phone", "own text is marked");
                rig.Rig.Phone("type", "interrupt", "request_id", "p2", "thread", id);
                Expect(Call(plugin) == "[\"interrupt\",\"ses_1\"]" && Json.String(rig.WaitPhone("resolved", 5), "outcome") == "answered", "interrupt");
                plugin.Do("end", "no money");
                PluginSocketRig.Until(() => Status(rig) == "error", "error status");
                Expect(rig.Texts().Last() == "no money", "error text");
            }
        }

        public static void RestartWithAnOpenRequest()
        {
            using (var plugin = new NodePlugin("opencode"))
            using (var rig = new PluginSocketRig())
            {
                plugin.Connect(rig);
                plugin.Do("turn", null);
                plugin.Do("say", "one");
                plugin.Do("ask", null);
                rig.WaitPhone("permission_request", 1);
                PluginSocketRig.Until(() => rig.Texts().Contains("one"), "first entry");
                rig.Restart();
                Dictionary<string, object> card = rig.WaitPhone("permission_request", 2);
                plugin.Do("say", "two");
                PluginSocketRig.Until(() => rig.Texts().Contains("two"), "entry after the restart");
                Expect(rig.Texts().Count(t => t == "one") == 1, "nothing is repeated");
                rig.Rig.Phone("type", "permission_response", "request_id", card["request_id"], "decision", "allow");
                Expect(Call(plugin) == "[\"permission\",\"per_1\",{\"decision\":\"once\"}]", "the request is alive");
                plugin.Do("end", null);
                PluginSocketRig.Until(() => Status(rig) == "done", "done");
            }
        }

        public static void TwoFolders()
        {
            using (var plugin = new NodePlugin("opencode"))
            using (var rig = new PluginSocketRig())
            {
                plugin.Connect(rig);
                PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Count(p => (bool)p["synced"]) == 2, "both copies");
                plugin.Do("askOther", null);
                plugin.Do("turn", null);
                plugin.Do("ask", null);
                plugin.Do("say", "one");
                Dictionary<string, object> card = rig.WaitPhone("permission_request", 1);
                PluginSocketRig.Until(() => rig.Texts().Contains("one"), "entry");
                Expect(rig.Rig.Relay.Sent("permission_request").Count == 1 && rig.Rig.Relay.Sent("thread").All(t => Json.String(t, "thread") == Json.String(card, "thread")), "one card, one thread, the unmarked folder is silent");
                Expect(rig.Texts().Count(t => t == "one") == 1, "one entry");
                rig.Rig.Phone("type", "permission_response", "request_id", card["request_id"], "decision", "allow");
                Expect(Call(plugin) == "[\"permission\",\"per_1\",{\"decision\":\"once\"}]", "answered by its own copy");
            }
        }
    }
}
