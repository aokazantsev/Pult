using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal sealed class TaskBench
    {
        private const string VectorWork = "D:\\work";

        public readonly PluginRig Rig = new PluginRig(false);
        public readonly List<Dictionary<string, object>> Commands = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, PluginPeer> links = new Dictionary<string, PluginPeer>();
        private readonly Dictionary<string, string> requests = new Dictionary<string, string>();
        private readonly Dictionary<string, string> threads = new Dictionary<string, string>();
        private readonly Dictionary<string, long> accepted = new Dictionary<string, long>();
        private readonly string work;

        public TaskBench()
        {
            work = Path.Combine(Rig.State, "work");
            Directory.CreateDirectory(Path.Combine(work, "demo"));
            Directory.CreateDirectory(Path.Combine(work, "other"));
            Rig.Now = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(1000);
        }

        public string Demo
        {
            get { return Path.Combine(work, "demo"); }
        }

        public string BoardFolder
        {
            get { return Path.Combine(Rig.State, "board"); }
        }

        public PluginPeer Peer(string link)
        {
            return links[link];
        }

        public Dictionary<string, object> Client(params object[] pairs)
        {
            return Client(PluginRig.Map(pairs));
        }

        public Dictionary<string, object> Client(Dictionary<string, object> message)
        {
            message = (Dictionary<string, object>)StrictJson.TryParseObject(Json.Write(message));
            string name = Json.String(message, "task");
            Dictionary<string, object> answer = Rig.Agents.OnClientMessage(message);
            if (Json.String(message, "type") == "task" && Json.String(answer, "type") == "task_state" && !accepted.ContainsKey(name))
            {
                accepted[name] = PluginRig.Unix(Rig.Now);
                threads[name] = Json.String(message, "thread");
            }
            string problem = answer == null ? null : TaskRules.Check(answer, "client");
            if (problem != null) throw new Exception("bad message to the client: " + problem);
            return answer;
        }

        public Dictionary<string, object> Give(string task, params object[] extra)
        {
            Client("type", "task_part", "task", task, "part", 1, "text", "Прочитай README");
            Dictionary<string, object> message = PluginRig.Map("type", "task", "task", task, "agent", "dsh", "parts", 1, "timeout", 600);
            foreach (KeyValuePair<string, object> field in PluginRig.Map(extra)) message[field.Key] = field.Value;
            if (!message.ContainsKey("thread"))
            {
                message["folder"] = Demo;
                message["mode"] = "full";
            }
            return Client(message);
        }

        public Dictionary<string, object> Begin(string task)
        {
            if (!links.ContainsKey("a")) Connect("a", "dsh", null, "send", "interrupt", "create");
            Dictionary<string, object> state = Give(task);
            Reply("create", task, "thread", "s-" + task);
            Rig.Thread(links["a"], "s-" + task, "working");
            return state;
        }

        public void Finish(string task, string text)
        {
            Reply("history", task);
            Reply("result", task, "state", "done", "text", new object[] { text });
            Rig.Thread(links.Values.First(), threads[task], "done");
        }

        public string Answer(string task)
        {
            return Json.String(Client("type", "get_task_result", "task", task, "part", 1), "text");
        }

        public string Texts(string task)
        {
            return string.Join(",", Events(task).Select(e => Json.String((Dictionary<string, object>)e, "text")).ToArray());
        }

        public string PathOf(string task, string extension)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                string name = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(task))).Replace("-", "").ToLowerInvariant();
                return Path.Combine(BoardFolder, name.Substring(0, 40) + extension);
            }
        }

        public BoardTask OnDisk(string task)
        {
            return new TaskFiles(BoardFolder).Load(DateTime.MinValue).FirstOrDefault(t => t.Name == task);
        }

        public string StateOf(string task)
        {
            Dictionary<string, object> answer = Client("type", "get_task", "task", task);
            return Json.String(answer, "state") ?? "refused " + Json.String(answer, "reason");
        }

        public PluginPeer Connect(string link, string agent, string folder, params string[] can)
        {
            PluginPeer peer = Rig.Connect(agent, folder, can);
            links[link] = peer;
            PluginRig.LinkOf(peer).Sending = command =>
            {
                var sent = new Dictionary<string, object>(command);
                sent["to"] = link;
                Commands.Add(sent);
            };
            Rig.Say(peer, "type", "synced");
            return peer;
        }

        public void Disconnect(string link)
        {
            PluginPeer peer = links[link];
            links.Remove(link);
            Rig.Agents.Close(peer);
        }

        public void Restart()
        {
            links.Clear();
            Rig.Build();
        }

        public string Reply(string kind, string task, params object[] fields)
        {
            Dictionary<string, object> reply = PluginRig.Map(fields);
            Dictionary<string, object> command = Commands.LastOrDefault(c => Json.String(c, "type") == kind && TaskOf(c) == task && !c.ContainsKey("answered"));
            if (command == null) return "no command " + kind;
            command["answered"] = true;
            if (kind == "create" && reply.ContainsKey("thread")) threads[task] = Json.String(reply, "thread");
            reply["type"] = "reply";
            reply["id"] = command["id"];
            PluginPeer peer;
            return links.TryGetValue(Json.String(command, "to"), out peer) ? Rig.Agents.Receive(peer, PluginRig.Checked(reply)) : "no link";
        }

        public List<object> Events(string task)
        {
            var entries = new List<object>();
            while (true)
            {
                Dictionary<string, object> page = Client("type", "get_task_events", "task", task, "after", (long)entries.Count);
                entries.AddRange(Json.Items(page, "entries"));
                if (!Json.Bool(page, "more")) return entries;
            }
        }

        public string Play(Dictionary<string, object> step)
        {
            int from = Commands.Count;
            KeyValuePair<string, object> on = ((Dictionary<string, object>)Local(step["on"])).Single();
            Dictionary<string, object> answer = Do(on.Key, on.Value as Dictionary<string, object>, on.Value);
            string client = Canonical(answer == null ? new object[0] : new object[] { answer });
            string agent = Canonical(Commands.Skip(from).Select(Named).ToArray());
            string wantedClient = Canonical(Local(step.ContainsKey("client") ? step["client"] : new object[0]));
            string wantedAgent = Canonical(Local(step.ContainsKey("agent") ? step["agent"] : new object[0]));
            if (client != wantedClient) return "to the client " + Cut(client) + ", expected " + Cut(wantedClient);
            return agent == wantedAgent ? null : "to the agent " + Cut(agent) + ", expected " + Cut(wantedAgent);
        }

        public static string Canonical(object value)
        {
            return Json.Write(Sorted(value));
        }

        private Dictionary<string, object> Do(string name, Dictionary<string, object> fields, object value)
        {
            switch (name)
            {
                case "from_client":
                    return Client(fields);
                case "connect":
                    Connect(Json.String(fields, "link"), Json.String(fields, "agent"), Json.String(fields, "folder"), Json.Items(fields, "can").Cast<string>().ToArray());
                    return null;
                case "disconnect":
                    Disconnect((string)value);
                    return null;
                case "restart":
                    Restart();
                    return null;
                case "new_pair":
                    return null;
                case "seconds":
                    for (int i = 0; i < Convert.ToInt32(value); i++) Rig.Pass(1);
                    return null;
                case "reply":
                    Reply(Json.String(fields, "to"), Json.String(fields, "task"), fields.Where(f => f.Key != "to" && f.Key != "task").SelectMany(f => new[] { f.Key, f.Value }).ToArray());
                    return null;
                case "thread":
                    Say("thread", fields, "folder", Demo);
                    return null;
                case "entry":
                    if (fields.ContainsKey("history")) fields["history"] = Commands.Last(c => Json.String(c, "type") == "history")["id"];
                    Say("entry", fields);
                    return null;
                case "request":
                    requests[Json.String(fields, "request")] = Json.String(fields, "thread");
                    Say("request", fields, "kind", "permission", "tool", "bash", "summary", "ls");
                    return null;
                case "request_closed":
                    Say("request_closed", fields, "thread", requests[Json.String(fields, "request")]);
                    return null;
                default:
                    throw new Exception("unknown event " + name);
            }
        }

        private void Say(string type, Dictionary<string, object> fields, params object[] extra)
        {
            Dictionary<string, object> message = PluginRig.Map(extra);
            foreach (KeyValuePair<string, object> field in fields.Where(f => f.Key != "link")) message[field.Key] = field.Value;
            message["type"] = type;
            Rig.Agents.Receive(links[Json.String(fields, "link")], PluginRig.Checked(message));
        }

        private string TaskOf(Dictionary<string, object> command)
        {
            string task = Json.String(command, "task");
            if (task != null || Json.String(command, "type") != "history") return task;
            return accepted.Where(a => a.Value == Json.Long(command, "since", 0) && threads[a.Key] == Json.String(command, "thread")).Select(a => a.Key).LastOrDefault();
        }

        private object Local(object value)
        {
            value = PluginVectorTests.Expand(value);
            var text = value as string;
            var map = value as Dictionary<string, object>;
            var list = value as object[];
            if (text != null) return text.Replace(VectorWork, work).Replace("d:/work", work.Replace('\\', '/').ToLowerInvariant());
            if (map != null) return map.ToDictionary(p => p.Key, p => Local(p.Value));
            return list == null ? value : list.Select(Local).ToArray();
        }

        private static Dictionary<string, object> Named(Dictionary<string, object> command)
        {
            return command.Where(p => p.Key != "id").ToDictionary(p => p.Key, p => p.Value);
        }

        private static object Sorted(object value)
        {
            var map = value as Dictionary<string, object>;
            var list = value as System.Collections.IList;
            if (map != null) return map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, Sorted(p.Value) }).ToArray();
            return list == null ? value : list.Cast<object>().Select(Sorted).ToArray();
        }

        private static string Cut(string text)
        {
            return MessageRules.Cut(text, 700);
        }
    }
}
