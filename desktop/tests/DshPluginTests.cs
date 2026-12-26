using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult.Tests
{
    internal static class DshPluginTests
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static string Status(PluginSocketRig rig)
        {
            return Json.String(rig.Rig.Relay.Sent("thread").Last(), "status");
        }

        public static void Conversation()
        {
            using (var plugin = new NodePlugin("dsh"))
            using (var rig = new PluginSocketRig())
            {
                plugin.Connect(rig);
                plugin.Do("turn", null);
                Dictionary<string, object> thread = rig.WaitPhone("thread", 1);
                Expect(Json.String(thread, "agent") == "DeepSeek" && ((object[])thread["can"]).SequenceEqual(new object[] { "send", "interrupt" }), "agent and can");
                string id = Json.String(thread, "thread");
                plugin.Do("ask", null);
                Dictionary<string, object> card = rig.WaitPhone("permission_request", 1);
                Expect(Json.String(card, "tool") == "pwsh" && Json.String(card, "summary") == "leave the sandbox" && false.Equals(card["reason_allowed"]), "card");
                rig.Rig.Phone("type", "permission_response", "request_id", card["request_id"], "decision", "deny");
                Dictionary<string, object> decided = plugin.Read();
                Expect(Json.String(decided, "result") == "rejected" && Json.Bool(decided, "dismissed"), "the decision reaches the agent, the window closes");
                Expect(Json.String(rig.WaitPhone("resolved", 1), "outcome") == "answered", "answered");
                plugin.Do("ask", null);
                rig.WaitPhone("permission_request", 2);
                plugin.Do("window", "allowed-once");
                Expect(Json.String(plugin.Read(), "result") == "allowed-once", "the window decides");
                Expect(Json.String(rig.WaitPhone("resolved", 2), "outcome") == "resolved_on_pc", "closed on the phone");
                plugin.Do("question", null);
                Dictionary<string, object> choice = rig.WaitPhone("choice_request", 1);
                rig.Rig.Phone("type", "choice_response", "request_id", choice["request_id"], "answers", new object[] { PluginRig.Map("question", "q0", "selected", new object[] { "o1" }) });
                Expect(Json.Write(plugin.Read()["result"]) == "{\"answers\":[{\"id\":\"color\",\"selected\":[\"Blue\"]}]}", "the answer reaches the agent");
                rig.Rig.Phone("type", "send_text", "request_id", "p1", "thread", id, "text", "Ещё");
                Expect(Json.String(plugin.Read(), "prompt") == "Ещё", "text reaches the agent");
                rig.WaitPhone("resolved", 4);
                PluginSocketRig.Until(() => rig.Texts().Contains("Ещё"), "own text");
                Expect(Json.String(rig.Rig.Feed().Last(), "via") == "phone", "own text is marked");
                rig.Rig.Phone("type", "interrupt", "request_id", "p2", "thread", id);
                Expect(Json.Bool(plugin.Read(), "cancel") && Json.String(rig.WaitPhone("resolved", 5), "outcome") == "answered", "interrupt");
                plugin.Do("end", "no money");
                PluginSocketRig.Until(() => Status(rig) == "error", "error status");
                Expect(rig.Texts().Last() == "no money", "error text");
            }
        }

        public static void RestartWithAnOpenRequest()
        {
            using (var plugin = new NodePlugin("dsh"))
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
                Expect(Json.String(plugin.Read(), "result") == "allowed-once", "the request is alive");
                plugin.Do("end", null);
                PluginSocketRig.Until(() => Status(rig) == "done", "done");
            }
        }
    }
}
