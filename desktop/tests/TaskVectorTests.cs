using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult.Tests
{
    internal static class TaskVectorTests
    {
        public static void Valid()
        {
            int built = 0;
            foreach (Dictionary<string, object> item in Section("valid"))
            {
                var message = (Dictionary<string, object>)PluginVectorTests.Expand(item["message"]);
                string to = Json.String(item, "to");
                Check(TaskRules.Check(message, to) == null, item, TaskRules.Check(message, to));
                if (to == "pc")
                {
                    Check(TaskRules.IsCommand(message) && PairRole.Client.Check(message) == null, item, "is not a command");
                    continue;
                }
                Dictionary<string, object> copy = Build(message);
                if (copy == null) continue;
                Same(message, copy, item);
                built++;
            }
            Check(built > 5, null, "messages are built from the vectors");
        }

        public static void Reject()
        {
            foreach (Dictionary<string, object> item in Section("reject"))
            {
                var message = (Dictionary<string, object>)PluginVectorTests.Expand(item["message"]);
                string to = Json.String(item, "to");
                Check(TaskRules.Check(message, to) != null, item, "is accepted");
                if (to != "pc") continue;
                Dictionary<string, object> answer = PairRole.Client.Check(message) == null ? new TaskBench().Rig.Agents.OnClientMessage(message) : null;
                Check(Json.String(answer, "reason") == Json.String(item, "answer"), item, "answer " + Json.String(answer, "reason"));
            }
        }

        public static void AgentReplies()
        {
            foreach (string section in new[] { "agent_valid", "agent_reject" })
            {
                foreach (Dictionary<string, object> item in Section(section).Where(i => Json.String(i, "to") == "pult"))
                {
                    PluginMessage read = PluginRules.Read(System.Text.Encoding.UTF8.GetBytes(Json.Write(PluginVectorTests.Expand(item["message"]))));
                    bool accepted = read.Verdict == PluginVerdict.Accepted && PluginRules.ReplyProblem(read.Body, Json.String(item, "reply_to")) == null;
                    Check(accepted == (section == "agent_valid"), item, accepted ? "is accepted" : "is rejected");
                }
            }
        }

        public static void AgentCommands()
        {
            int built = 0;
            foreach (Dictionary<string, object> item in Section("agent_valid").Where(i => Json.String(i, "to") == "plugin"))
            {
                var command = (Dictionary<string, object>)PluginVectorTests.Expand(item["message"]);
                string type = Json.String(command, "type");
                string id = Json.String(command, "id");
                if (type == "create")
                {
                    BoardTask task = BoardTask.From(command, TaskText.Join(Json.Items(command, "text")), 1000);
                    Dictionary<string, object> copy = task.CreateCommand(id);
                    copy["text"] = TaskText.Join(Json.Items(copy, "text"));
                    command["text"] = task.Text;
                    Same(command, copy, item);
                }
                else
                {
                    Same(command, PluginCommands.ForTask(type, id, Json.String(command, "task"), Json.String(command, "thread")), item);
                }
                built++;
            }
            Check(built > 3, null, "commands are built from the vectors");
        }

        public static void Board()
        {
            var failures = new List<string>();
            foreach (Dictionary<string, object> item in Section("board"))
            {
                var bench = new TaskBench();
                string problem = null;
                int number = 0;
                foreach (Dictionary<string, object> step in Json.Items(item, "steps"))
                {
                    number++;
                    problem = bench.Play(step);
                    if (problem != null) break;
                }
                if (problem != null) failures.Add(Json.String(item, "name") + ", step " + number + ": " + problem);
                bench.Rig.Finish();
            }
            Check(failures.Count == 0, null, failures.Count + " of the board: " + string.Join("\n", failures.ToArray()));
        }

        public static void Long()
        {
            foreach (Dictionary<string, object> item in Section("long"))
            {
                var bench = new TaskBench();
                string answer = (string)PluginVectorTests.Expand(item["answer"]);
                long entries = Json.Long(item, "entries", 0);
                bench.Begin("k1");
                bench.Reply("history", "k1");
                for (int i = 0; i < entries; i++) bench.Rig.Say(bench.Peer("a"), "type", "entry", "thread", "s-k1", "key", "e" + i, "at", 1000L, "kind", "assistant", "text", PluginVectorTests.Expand(item["entry"]));
                bench.Reply("result", "k1", "state", "done", "text", TaskText.Pieces(answer).Cast<object>().ToArray());
                string whole = "";
                Dictionary<string, object> part;
                long number = 0;
                do
                {
                    part = bench.Client("type", "get_task_result", "task", "k1", "part", ++number);
                    whole += Json.String(part, "text");
                }
                while (number < Json.Long(part, "parts", 0));
                Check(whole == answer, item, "the answer is changed");
                Check(bench.Events("k1").Count == entries, item, "events are lost");
                bench.Rig.Finish();
            }
        }

        private static Dictionary<string, object> Build(Dictionary<string, object> message)
        {
            string task = Json.String(message, "task");
            switch (Json.String(message, "type"))
            {
                case "task_state":
                    string state = Json.String(message, "state");
                    if (state == "unknown") return TaskMessages.Unknown(task);
                    return TaskMessages.State(task, state, Json.Long(message, "elapsed", 0), Json.String(message, "thread"), Json.String(message, "error"), Json.String(message, "message"));
                case "task_refused":
                    return TaskMessages.Refused(task, Json.String(message, "reason"), Json.String(message, "message"));
                case "task_result":
                    Dictionary<string, object> result = TaskMessages.Result(task, Json.Long(message, "part", 0), Json.Long(message, "parts", 0), Json.String(message, "text"));
                    foreach (string name in new[] { "tokens", "model", "truncated" })
                    {
                        if (message.ContainsKey(name)) result[name] = message[name];
                    }
                    return result;
                case "task_events":
                    return TaskMessages.Events(task, Json.Long(message, "after", 0), Json.Items(message, "entries").ToList(), Json.Bool(message, "more"));
                default:
                    return null;
            }
        }

        private static IEnumerable<Dictionary<string, object>> Section(string name)
        {
            return Json.Items(VectorTests.Load("tasks.json"), name).Cast<Dictionary<string, object>>();
        }

        private static void Same(object expected, object actual, Dictionary<string, object> item)
        {
            Check(TaskBench.Canonical(expected) == TaskBench.Canonical(actual), item, "built " + TaskBench.Canonical(actual));
        }

        private static void Check(bool condition, Dictionary<string, object> item, string message)
        {
            if (!condition) throw new Exception((item == null ? "" : Json.String(item, "name") + ": ") + message);
        }
    }
}
