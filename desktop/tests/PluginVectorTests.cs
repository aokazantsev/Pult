using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Pult.Tests
{
    internal static class PluginVectorTests
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        public static void Mac()
        {
            foreach (Dictionary<string, object> item in Section("mac"))
            {
                foreach (string role in new[] { "pult", "plugin" })
                {
                    Dictionary<string, object> expected = Json.Object(item, role);
                    string secret = Json.String(item, "secret");
                    string pluginNonce = Json.String(item, "plugin_nonce");
                    string pultNonce = Json.String(item, "pult_nonce");
                    Same(Json.String(expected, "text"), PluginMac.Text(role, pluginNonce, pultNonce), "mac text " + role);
                    string mac = PluginMac.Compute(secret, role, pluginNonce, pultNonce);
                    Same(Json.String(expected, "mac"), mac, "mac " + role);
                    foreach (Dictionary<string, object> wrong in Json.Items(expected, "wrong")) Check(!HookSecret.Matches(mac, Json.String(wrong, "mac")), "wrong mac accepted: " + wrong["name"]);
                }
            }
        }

        public static void Lines()
        {
            foreach (Dictionary<string, object> item in Section("lines").Where(ToPult)) Check(Json.Bool(item, "closes") == (Read(item).Verdict == PluginVerdict.Closes), Name(item));
        }

        public static void Valid()
        {
            int built = 0;
            foreach (Dictionary<string, object> item in Section("valid"))
            {
                if (ToPult(item))
                {
                    PluginMessage message = Read(item);
                    Check(message.Verdict == PluginVerdict.Accepted, Name(item) + ": " + message.Problem);
                    continue;
                }
                if (Name(item).Contains("unknown field")) continue;
                var expected = (Dictionary<string, object>)Expand(item["message"]);
                Same(Canonical(expected), Canonical(Build(expected)), Name(item));
                built++;
            }
            Check(built > 5, "commands are built from the vectors");
        }

        public static void Reject()
        {
            foreach (Dictionary<string, object> item in Section("reject").Where(ToPult))
            {
                PluginVerdict expected = Json.Bool(item, "closes") ? PluginVerdict.Closes : PluginVerdict.Skipped;
                Check(Read(item).Verdict == expected, Name(item) + ": " + Read(item).Verdict);
            }
        }

        public static void Handshake()
        {
            Dictionary<string, object> mac = Section("mac").First();
            foreach (Dictionary<string, object> item in Section("handshake").Where(ToPult))
            {
                var handshake = new PluginHandshake(Json.String(mac, "secret"), Json.String(mac, "pult_nonce"));
                foreach (object message in Json.Items(item, "messages"))
                {
                    if (handshake.State == PluginHandshakeState.Connect || handshake.State == PluginHandshakeState.Hello) handshake.Next(PluginRules.Read(Utf8.GetBytes(Json.Write(Expand(message)))));
                }
                string state = handshake.State == PluginHandshakeState.Connected ? "connected" : handshake.State == PluginHandshakeState.Refused ? "refused" : "closed";
                Same(Json.String(item, "expected"), state, Name(item));
            }
        }

        public static void Threads()
        {
            foreach (Dictionary<string, object> item in Section("threads"))
            {
                var rig = new PluginRig(Json.Bool(item, "paired"));
                PluginPeer peer = null;
                foreach (string step in Json.Items(item, "events"))
                {
                    if (step == "pair")
                    {
                        rig.Start(false);
                        continue;
                    }
                    if (peer == null) peer = rig.Connect("dsh", null, "send");
                    if (step == "synced") rig.Say(peer, "type", "synced");
                    else if (step == "entry") rig.Entry(peer, "t", Guid.NewGuid().ToString("N"), null);
                    else if (step == "request") rig.Permission(peer, "t", "r");
                    else if (step == "request_closed") rig.Say(peer, "type", "request_closed", "thread", "t", "request", "r");
                    else if (step == "disconnect") rig.Agents.Close(peer);
                    else rig.Thread(peer, "t", step);
                    if (step == "disconnect") peer = null;
                }
                Dictionary<string, object> expected = Json.Object(item, "expected");
                ThreadState state = rig.Find("t");
                Check((state != null) == Json.Bool(expected, "in_session"), Name(item) + ": in session " + (state != null));
                if (state != null) Same(Json.String(expected, "status"), state.Status, Name(item));
                rig.Finish();
            }
        }

        public static void Requests()
        {
            foreach (Dictionary<string, object> item in Section("requests"))
            {
                var rig = new PluginRig(true);
                PluginPeer peer = rig.Connect("dsh", null, "send");
                rig.Say(peer, "type", "synced");
                rig.Thread(peer, "t", "working");
                if (Json.String(item, "mode") == "pc") rig.Broker.SetMode(ControlMode.Pc);
                string kind = Json.String(item, "kind");
                foreach (string step in Json.Items(item, "events")) peer = RequestStep(rig, peer, kind, step);
                Dictionary<string, object> expected = Json.Object(item, "expected");
                Same(string.Join(",", Json.Items(expected, "outcomes").Cast<string>().ToArray()), string.Join(",", rig.Outcomes().ToArray()), Name(item) + ": outcomes");
                Same(Json.Long(expected, "answers_sent", -1).ToString(), rig.Commands("answer").Count.ToString(), Name(item) + ": answers");
                Check(Json.Bool(expected, "card_open") == (rig.Broker.OpenRequests > 0), Name(item) + ": card open " + rig.Broker.OpenRequests);
                Check(Json.Bool(expected, "pc_dialog") == (rig.Find("t") != null && rig.Find("t").PcDialog), Name(item) + ": pc dialog");
                rig.Finish();
            }
        }

        private static PluginPeer RequestStep(PluginRig rig, PluginPeer peer, string kind, string step)
        {
            switch (step)
            {
                case "request":
                    Ask(rig, peer, kind);
                    return peer;
                case "answer":
                    AnswerCard(rig);
                    return peer;
                case "reply_ok":
                case "reply_gone":
                case "reply_failed":
                    List<Dictionary<string, object>> sent = rig.Commands("answer");
                    string error = step.Substring("reply_".Length);
                    rig.Reply(peer, Json.String(sent[sent.Count - 1], "id"), error == "ok" ? null : error);
                    return peer;
                case "request_closed":
                    rig.Say(peer, "type", "request_closed", "thread", "t", "request", "r");
                    return peer;
                case "no_reply":
                    rig.Pass(10);
                    return peer;
                case "mode_pc":
                    rig.Broker.SetMode(ControlMode.Pc);
                    return peer;
                case "mode_phone":
                    rig.Broker.SetMode(ControlMode.Phone);
                    return peer;
                case "disconnect":
                    rig.Agents.Close(peer);
                    return null;
                case "return_named":
                case "return_unnamed":
                    PluginPeer next = rig.Connect("dsh", null, "send");
                    rig.Thread(next, "t", "working");
                    if (step == "return_named") Ask(rig, next, kind);
                    rig.Say(next, "type", "synced");
                    return next;
                case "new_pairing":
                    rig.Broker.EndSession();
                    rig.Start(false);
                    return peer;
                case "absent_60s":
                    rig.Pass(60);
                    return peer;
                case "restart":
                    rig.Restart();
                    return null;
                default:
                    throw new Exception("unknown step " + step);
            }
        }

        private static void Ask(PluginRig rig, PluginPeer peer, string kind)
        {
            if (kind == "permission")
            {
                rig.Permission(peer, "t", "r");
                return;
            }
            Dictionary<string, object> request = PluginRig.Map("type", "request", "thread", "t", "request", "r", "kind", kind);
            if (kind == "choice")
            {
                var option = PluginRig.Map("id", "o1", "label", "Да");
                request["questions"] = new object[] { PluginRig.Map("id", "q1", "question", "Продолжать?", "multi", false, "other", true, "options", new object[] { option }) };
            }
            rig.Agents.Receive(peer, PluginRig.Checked(request));
        }

        private static void AnswerCard(PluginRig rig)
        {
            Dictionary<string, object> card = rig.Relay.Sent("permission_request").Concat(rig.Relay.Sent("choice_request")).LastOrDefault();
            if (card == null) return;
            string id = Json.String(card, "request_id");
            if (Json.String(card, "type") == "permission_request") rig.Phone("type", "permission_response", "request_id", id, "decision", "allow");
            else rig.Phone("type", "choice_response", "request_id", id, "answers", new object[] { PluginRig.Map("question", "q1", "selected", new object[] { "o1" }) });
        }

        public static void Commands()
        {
            foreach (Dictionary<string, object> item in Section("commands"))
            {
                var rig = new PluginRig(true);
                PluginPeer peer = rig.Connect("dsh", null, Json.Items(item, "can").Cast<string>().ToArray());
                rig.Say(peer, "type", "synced");
                rig.Thread(peer, "t", Json.Bool(item, "in_session") ? "working" : "done");
                ThreadState state = rig.Find("t");
                string thread = state == null ? "unknown" : state.Id;
                if (Json.String(item, "mode") == "pc") rig.Broker.SetMode(ControlMode.Pc);
                if (!Json.Bool(item, "connected")) rig.Agents.Close(peer);
                string[] steps = Json.Items(item, "events").Cast<string>().ToArray();
                if (steps.Contains("disconnect") && !steps.Contains("passed")) steps = new[] { "disconnect" }.Concat(steps.Where(s => s != "disconnect")).ToArray();
                for (int i = 0; i < steps.Length; i++) CommandStep(rig, peer, Json.String(item, "type"), thread, steps, i);
                Dictionary<string, object> expected = Json.Object(item, "expected");
                Same(string.Join(",", Json.Items(expected, "resolved").Cast<string>().ToArray()), string.Join(",", rig.Outcomes().ToArray()), Name(item) + ": resolved");
                int sent = rig.Commands("send").Count + rig.Commands("interrupt").Count;
                if (!CutBeforePass(steps)) Same(Json.Long(expected, "sent", -1).ToString(), sent.ToString(), Name(item) + ": sent");
                rig.Finish();
            }
        }

        private static bool CutBeforePass(string[] steps)
        {
            return !steps.Contains("passed") && steps.Contains("restart");
        }

        private static void CommandStep(PluginRig rig, PluginPeer peer, string type, string thread, string[] steps, int index)
        {
            switch (steps[index])
            {
                case "received":
                    if (type == "send_text") rig.Phone("type", type, "request_id", "p1", "thread", thread, "text", "Ещё");
                    else rig.Phone("type", type, "request_id", "p1", "thread", thread);
                    return;
                case "passed":
                    Check(rig.Commands("send").Count + rig.Commands("interrupt").Count == 1, "command passed once");
                    return;
                case "reply_ok":
                case "reply_failed":
                case "reply_gone":
                case "reply_unsupported":
                    string error = steps[index].Substring("reply_".Length);
                    rig.Reply(peer, "p1", error == "ok" ? null : error);
                    return;
                case "no_reply":
                    rig.Pass(10);
                    return;
                case "disconnect":
                    rig.Agents.Close(peer);
                    return;
                case "restart":
                    if (!steps.Contains("passed")) ForgetPass(rig);
                    rig.Restart();
                    return;
                default:
                    throw new Exception("unknown step " + steps[index]);
            }
        }

        private static void ForgetPass(PluginRig rig)
        {
            string file = rig.Broker.Hub.SessionFile;
            Dictionary<string, object> session = StateFiles.Read(file);
            foreach (Dictionary<string, object> command in Json.Items(session, "commands")) command["passed"] = false;
            StateFiles.Write(file, session);
        }

        public static void History()
        {
            foreach (Dictionary<string, object> item in Section("history"))
            {
                var rig = new PluginRig(false);
                long paired = Json.Long(item, "paired_at", 0);
                rig.PairedAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(paired);
                rig.Start(false);
                PluginPeer peer = rig.Connect("dsh", null, "send");
                rig.Say(peer, "type", "synced");
                rig.Thread(peer, "t", "working");
                foreach (string key in Json.Items(item, "issued")) PluginThread.Of(rig.Find("t")).Issued.Add(key);
                Dictionary<string, object> asked = rig.Commands("history").Single();
                Check(Json.Long(asked, "since", -1) == paired, "history since pairing");
                string id = Json.String(asked, "id");
                foreach (Dictionary<string, object> step in Json.Items(item, "events"))
                {
                    string name = Json.String(step, "event");
                    if (name == "history_entry" || name == "entry") rig.Entry(peer, "t", Json.String(step, "key"), name == "entry" ? null : id, Json.Long(step, "at", 0));
                    else if (name == "no_reply") rig.Pass(30);
                    else if (name == "disconnect") rig.Agents.Close(peer);
                    else rig.Reply(peer, id, name == "reply_ok" ? null : name.Substring("reply_".Length));
                }
                rig.Broker.Tick();
                string got = string.Join(",", rig.Feed().Select(e => Json.String(e, "kind") == "notice" ? "notice" : Json.String(e, "text")).ToArray());
                Same(string.Join(",", Json.Items(item, "expected").Cast<string>().ToArray()), got, Name(item));
                rig.Finish();
            }
        }

        public static void Connections()
        {
            foreach (Dictionary<string, object> item in Section("connections"))
            {
                var rig = new PluginRig(true);
                string agent = Json.String(item, "agent");
                string folder = Json.String(item, "folder");
                PluginPeer first = rig.Connect(agent, null, "send");
                rig.Say(first, "type", "synced");
                rig.Say(first, "type", "thread", "thread", "t", "folder", folder, "status", "working");
                rig.Agents.Close(first);
                var peers = new Dictionary<string, PluginPeer>();
                foreach (Dictionary<string, object> step in Json.Items(item, "events"))
                {
                    string name = Json.String(step, "connection");
                    switch (Json.String(step, "event"))
                    {
                        case "open":
                            peers[name] = rig.Connect(Json.String(step, "agent"), Json.String(step, "folder"), Json.Items(step, "can").Cast<string>().ToArray());
                            break;
                        case "thread":
                            rig.Say(peers[name], "type", "thread", "thread", "t", "folder", folder, "status", "working");
                            break;
                        case "synced":
                            rig.Say(peers[name], "type", "synced");
                            break;
                        case "close":
                            rig.Agents.Close(peers[name]);
                            break;
                        case "after_60s":
                            rig.Pass(60);
                            break;
                    }
                }
                Dictionary<string, object> expected = Json.Object(item, "expected");
                PluginThread thread = PluginThread.Of(rig.Find("t"));
                Same(Joined(Json.Items(expected, "can")), Joined(thread.Can.Cast<object>()), Name(item) + ": can");
                Same(Joined(Json.Items(expected, "holder")), Joined(peers.Where(p => p.Value == thread.Holder).Select(p => (object)p.Key)), Name(item) + ": holder");
                string[] targets = Json.Items(expected, "send").Cast<string>().ToArray();
                foreach (PluginPeer peer in peers.Values.Where(p => p.Agent == agent)) rig.Say(peer, "type", "synced");
                rig.Phone("type", "send_text", "request_id", "p1", "thread", rig.Find("t").Id, "text", "Ещё");
                string[] took = peers.Where(p => PluginRig.LinkOf(p.Value).Sent("send").Count > 0).Select(p => p.Key).ToArray();
                bool allowed = thread.Can.Contains("send");
                Check(allowed && targets.Length > 0 ? took.Length == 1 && targets.Contains(took[0]) : took.Length == 0, Name(item) + ": text went to [" + string.Join(",", took) + "]");
                rig.Finish();
            }
        }

        private static string Joined(IEnumerable<object> items)
        {
            return string.Join(",", items.Cast<string>().OrderBy(i => i, StringComparer.Ordinal).ToArray());
        }

        private static List<Dictionary<string, object>> Section(string name)
        {
            List<Dictionary<string, object>> section = Json.Items(VectorTests.Load("agent.json"), name).Cast<Dictionary<string, object>>().ToList();
            Check(section.Count > 0, "section " + name + " is empty");
            return section;
        }

        private static bool ToPult(Dictionary<string, object> item)
        {
            return Json.String(item, "to") == "pult";
        }

        private static PluginMessage Read(Dictionary<string, object> item)
        {
            string line = Json.String(item, "line") ?? Json.Write(Expand(item["message"]));
            long pad = Json.Long(item, "pad", 0);
            if (pad > 0) line = line.Substring(0, line.Length - 1) + new string(' ', (int)pad - Utf8.GetByteCount(line) - 1) + "}";
            return PluginRules.Read(Utf8.GetBytes(line));
        }

        private static object Expand(object value)
        {
            var map = value as Dictionary<string, object>;
            if (map != null && map.Count == 1 && map.ContainsKey("$repeat"))
            {
                var repeat = (object[])map["$repeat"];
                return new StringBuilder().Insert(0, (string)repeat[0], Convert.ToInt32(repeat[1])).ToString();
            }
            if (map != null && map.Count == 1 && map.ContainsKey("$nest"))
            {
                var nested = new object[0];
                for (long i = 1; i < (long)map["$nest"]; i++) nested = new object[] { nested };
                return nested;
            }
            if (map != null) return map.ToDictionary(p => p.Key, p => Expand(p.Value));
            var list = value as object[];
            return list == null ? value : list.Select(Expand).ToArray();
        }

        private static Dictionary<string, object> Build(Dictionary<string, object> source)
        {
            string id = Json.String(source, "id");
            string thread = Json.String(source, "thread");
            switch (Json.String(source, "type"))
            {
                case "refused":
                    return PluginCommands.Refused();
                case "challenge":
                    return PluginCommands.Challenge(Json.String(source, "nonce"), Json.String(source, "mac"));
                case "answer":
                    string request = Json.String(source, "request");
                    return source.ContainsKey("answers") ? PluginCommands.Answers(id, thread, request, source["answers"]) : PluginCommands.Decision(id, thread, request, Json.String(source, "decision"), Json.String(source, "reason"));
                case "send":
                    return PluginCommands.Send(id, thread, Json.String(source, "text"));
                case "interrupt":
                    return PluginCommands.Interrupt(id, thread);
                case "history":
                    return PluginCommands.History(id, thread, Json.Long(source, "since", -1));
                case "folders":
                    return PluginCommands.Folders(id);
                default:
                    throw new Exception("no builder of " + Json.String(source, "type"));
            }
        }

        private static string Canonical(Dictionary<string, object> map)
        {
            return Json.Write(map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new object[] { p.Key, p.Value }).ToArray());
        }

        private static string Name(Dictionary<string, object> item)
        {
            return Json.String(item, "name") ?? "case";
        }

        private static void Same(string expected, string got, string label)
        {
            if (expected != got) throw new Exception(label + ": expected [" + expected + "], got [" + got + "]");
        }

        private static void Check(bool condition, string label)
        {
            if (!condition) throw new Exception(label);
        }
    }
}
