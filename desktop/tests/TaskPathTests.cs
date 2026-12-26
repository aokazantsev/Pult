using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Pult.Tests
{
    internal static class TaskPathTests
    {
        private static void Expect(bool c, string m) { MessageTests.Expect(c, m); }

        private static string StatusOf(Dictionary<string, object> result)
        {
            return Json.String(result, "status");
        }

        public static void WholeTask()
        {
            using (var rig = new TaskRig())
            {
                var bench = new TaskBench();
                bench.Connect("a", "dsh", null, "send", "interrupt", "create");
                string answer = string.Concat(Enumerable.Repeat("Ответ <\"&\U0001F600> ", 6000).ToArray());
                string prompt = string.Concat(Enumerable.Repeat("Задание \U0001F600\n", 9000).ToArray());
                TaskCall call = TaskCommandTests.NewRun(rig.Folder);
                File.WriteAllText(call.PromptFile, prompt);
                call.Folder = bench.Demo;
                rig.Answer = message =>
                {
                    Dictionary<string, object> reply = bench.Client(message);
                    if (Json.String(message, "type") != "task") return reply;
                    bench.Reply("create", call.Task, "thread", "s-1");
                    bench.Rig.Thread(bench.Peer("a"), "s-1", "working");
                    for (int i = 0; i < 400; i++) bench.Rig.Entry(bench.Peer("a"), "s-1", "запись " + i + new string('ж', 150), null);
                    bench.Reply("history", call.Task);
                    string problem = bench.Reply("result", call.Task, "state", "done", "text", TaskText.Pieces(answer).ToArray());
                    Expect(problem == null, "the agent answers: " + problem);
                    bench.Rig.Thread(bench.Peer("a"), "s-1", "done");
                    return reply;
                };
                Dictionary<string, object> result = new TaskCommand(call, rig.Path, rig.Timing).Execute(new MemoryStream());
                Expect(StatusOf(result) == "done" && Json.String(result, "thread") == "s-1", "done: " + Json.Write(result));
                Dictionary<string, object> created = bench.Commands.First(c => Json.String(c, "type") == "create");
                Expect(TaskText.Join(Json.Items(created, "text")) == prompt, "the agent got the whole prompt");
                Expect(rig.Asked.Count(t => t == "task_part") > 3 && rig.Asked.Count(t => t == "get_task_result") > 3 && rig.Asked.Count(t => t == "get_task_events") > 1, "everything goes in parts");
                Expect(File.ReadAllText(Path.Combine(call.Out, "answer.md")) == answer, "the answer is whole");
                Expect(File.ReadAllLines(Path.Combine(call.Out, "events.jsonl")).Length == 400, "the feed is whole");
                Expect(rig.Joins == 1 && rig.Server.PhoneStreams == rig.Known.Count, "one pair for all exchanges, one login for each");
                Expect(rig.Server.Posts("phone:acks").Count == 1 && rig.Server.Posts("phone:delete").Count == 0, "only hello is acked");
                Expect(rig.Server.Posts("phone:messages").TrueForAll(p => p.SignatureValid && p.Body.Contains("\"ttl\":0,")), "messages are signed and live");

                Expect(!File.ReadAllText(UserDataPaths.File("log.txt")).Contains("client stream"), "short connections do not fill the log");
                using (TaskPair pair = TaskPair.Load())
                {
                    Expect(pair.Keys.Sign.ExportPolicy == CngExportPolicies.None && pair.Keys.Agree.ExportPolicy == CngExportPolicies.None, "the keys never leave the store");
                    Expect(!File.ReadAllText(TaskPair.FilePath).Contains(pair.Keys.SignPublic) && pair.Keys.SignName.StartsWith("Pult-", StringComparison.Ordinal), "the file keeps the names of the keys only");
                }
            }
        }

        public static void CommandsAtOnce()
        {
            using (var rig = new TaskRig())
            {
                var polls = new Dictionary<string, int>();
                rig.Timing.TurnSpacing = TimeSpan.FromMilliseconds(100);
                rig.Answer = message =>
                {
                    string task = Json.String(message, "task");
                    switch (Json.String(message, "type"))
                    {
                        case "task_part":
                            polls[task] = 0;
                            return null;
                        case "get_task_result":
                            return TaskMessages.Result(task, 1, 1, task);
                        case "get_task_events":
                            return TaskMessages.Events(task, 0, new List<object>(), false);
                        default:
                            return TaskMessages.State(task, ++polls[task] > 3 ? "done" : "working", 1, null, null, null);
                    }
                };
                var results = new Dictionary<string, object>[6];
                var threads = results.Select((none, i) => new Thread(() => results[i] = rig.Run()) { IsBackground = true }).ToList();
                threads.ForEach(t => t.Start());
                Expect(threads.TrueForAll(t => t.Join(60000)), "all commands end");
                foreach (Dictionary<string, object> result in results)
                {
                    Expect(StatusOf(result) == "done", "done: " + Json.Write(result));
                    Expect(File.ReadAllText(Path.Combine(Json.String(result, "out"), "answer.md")) == Json.String(result, "task"), "every command gets its own answer");
                }
                Expect(rig.Joins == 1, "one pair for all: " + rig.Joins);
                Expect(rig.Server.PhoneStreamsCut == 0, "no command cuts the stream of another");
            }
        }

        public static void PairIsDeletedOnTheWay()
        {
            using (var rig = new TaskRig())
            {
                int polls = 0;
                rig.Answer = message =>
                {
                    string task = Json.String(message, "task");
                    switch (Json.String(message, "type"))
                    {
                        case "task_part":
                            return null;
                        case "get_task_result":
                            return TaskMessages.Result(task, 1, 1, "x");
                        case "get_task_events":
                            return TaskMessages.Events(task, 0, new List<object>(), false);
                        default:
                            if (++polls == 3) rig.Server.EndStreams("{\"error\":\"gone\",\"reason\":\"pc_offline\",\"by\":\"server\"}");
                            return TaskMessages.State(task, polls > 5 ? "done" : "working", 1, null, null, null);
                    }
                };
                Expect(StatusOf(rig.Run()) == "done", "the task goes on in a new pair");
                Expect(rig.Server.Pair == "claim-2" && rig.Asked.Count(t => t == "task") == 1, "a new pair, the task is not given again");
                using (TaskPair pair = TaskPair.Load()) Expect(pair.Id == "claim-2", "the new pair is saved");

                string[] old = Names();
                rig.Pairs.Stop();
                rig.StartPult();
                rig.State("k1");
                Expect(rig.Server.Pair == "claim-3" && Names()[0] != old[0], "Pult was restarted: a new pair");
                Expect(!CngKey.Exists(old[0]) && !CngKey.Exists(old[1]), "the keys of the previous pair are deleted");
                rig.Server.Plan("phone:challenge", 404, "{\"error\":\"not_found\"}");
                rig.State("k1");
                Expect(rig.Server.Pair == "claim-4", "a pair unknown to the server is made again at once");
                rig.Server.Plan("phone:stream", 410, "{\"error\":\"gone\"}");
                rig.State("k1");
                Expect(rig.Server.Pair == "claim-5", "a deleted pair is made again at once");
            }
        }

        private static string[] Names()
        {
            Dictionary<string, object> saved = StateFiles.Read(TaskPair.FilePath);
            return new[] { Json.String(saved, "sign_key"), Json.String(saved, "agree_key") };
        }

        public static void RefusalsOfTheServer()
        {
            using (var rig = new TaskRig())
            {
                rig.Server.Plan("join", 429, "{\"error\":\"rate_limited\"}");
                PathProblem problem = rig.Problem();
                Expect(problem.IsBusy && !problem.IsFinal && !File.Exists(TaskPair.FilePath), "a busy server while pairing: " + problem.Message);
                rig.Server.Plan("join", 409, "{\"error\":\"claim_used\"}");
                problem = rig.Problem();
                Expect(!problem.IsBusy && problem.Message.Contains("claim_used"), "a used claim: " + problem.Message);
                rig.State("k1");
                string pair = rig.Server.Pair;
                rig.Server.Plan("phone:challenge", 429, "{\"error\":\"rate_limited\"}");
                Expect(rig.Problem().IsBusy, "too many logins");
                rig.Server.Plan("phone:stream", 429, "{\"error\":\"rate_limited\"}");
                Expect(rig.Problem().IsBusy, "too many connections");
                rig.Server.Plan("phone:challenge", 502, "bad gateway");
                Expect(!rig.Problem().IsBusy, "a proxy without the server");
                rig.Server.Plan("phone:messages", 401, "{\"error\":\"stale_stream\"}");
                Expect(rig.Problem().Message.Contains("stale_stream"), "a stale stream");
                bool isDelivered = false;
                rig.Server.Plan("phone:messages", 413, "{\"error\":\"too_large\"}");
                try
                {
                    rig.Path.Exchange(talk => talk.Ask(TaskQuestions.State("k1"), () => isDelivered = true));
                }
                catch (PathProblem)
                {
                }
                Expect(!isDelivered, "a message refused by the server is not delivered");
                int deliveries = 0;
                rig.Timing.Answer = TimeSpan.FromMilliseconds(400);
                rig.Server.Plan("phone:messages", 502, "bad gateway");
                rig.Path.Exchange(talk => talk.Ask(TaskQuestions.State("k1"), () => deliveries++));
                Expect(deliveries == 2, "a message without a clear refusal may be delivered: " + deliveries);
                rig.Timing.Answer = TimeSpan.FromSeconds(10);
                rig.Server.Plan("phone:messages", 409, "{\"error\":\"replay\"}");
                rig.State("k1");
                List<RecordedPost> posts = rig.Server.Posts("phone:messages");
                Expect(posts[posts.Count - 1].N == posts[posts.Count - 2].N + 1, "a replay is sent with the next number");
                Expect(rig.Server.Pair == pair, "the pair is kept through all this");
                rig.Server.Plan("claims", 429, "{\"error\":\"rate_limited\"}");
                rig.Server.Plan("phone:challenge", 404, "{\"error\":\"not_found\"}");
                problem = rig.Problem();
                Expect(!problem.IsFinal && problem.Message.Contains("429"), "Pult did not make a claim: " + problem.Message);
                Expect(Json.String(rig.State("k1"), "state") == "working", "the next command works");
            }
        }

        public static void NoHello()
        {
            using (var rig = new TaskRig())
            {
                rig.Timing.Hello = TimeSpan.FromMilliseconds(700);
                rig.Server.Loses = side => side == "pc";
                PathProblem problem = rig.Problem();
                Expect(problem != null && rig.Server.Posts("phone:delete").Single().Body == "{\"reason\":\"no_hello\"}", "a pair without hello is deleted");
                Expect(!File.Exists(TaskPair.FilePath), "and forgotten");
                rig.Server.Loses = side => false;
                rig.Timing.Hello = TimeSpan.FromSeconds(20);
                Expect(Json.String(rig.State("k1"), "state") == "working", "the next pairing works");
            }
        }

        public static void QuestionsAreRepeated()
        {
            using (var rig = new TaskRig())
            {
                rig.State("k1");
                rig.Timing.Answer = TimeSpan.FromMilliseconds(400);
                int lost = 0;
                rig.Server.Loses = side => side == "phone" && ++lost < 3;
                int before = rig.Server.Posts("phone:messages").Count;
                rig.State("k1");
                List<string> ids = rig.Server.Posts("phone:messages").Skip(before).Select(p => Json.String(Json.ParseObject(p.Body), "id")).ToList();
                Expect(ids.Count == 3 && ids.Distinct().Count() == 3, "a lost question is repeated in a new envelope: " + ids.Count);
                rig.Server.Loses = side => side == "pc";
                int delivered = 0;
                try
                {
                    rig.Path.Exchange(talk => talk.Ask(TaskQuestions.State("k1"), () => delivered++));
                    Expect(false, "no answer is a problem");
                }
                catch (PathProblem problem)
                {
                    Expect(!problem.IsFinal && delivered == 3, "three questions, then a problem: " + delivered);
                }
                rig.Server.Loses = side => false;
                rig.Timing.Answer = TimeSpan.FromSeconds(10);

                rig.Answer = message => Json.String(message, "type") == "get_task" ? TaskMessages.State("k1", "working", 5, null, null, null) : TaskMessages.Result(Json.String(message, "task"), Json.Long(message, "part", 0), 9, "x");
                Dictionary<string, object> answer = rig.Path.Exchange(talk =>
                {
                    talk.Tell(TaskQuestions.State("k1"));
                    talk.Tell(TaskQuestions.Result("k2", 2));
                    talk.Tell(TaskQuestions.Result("k1", 1));
                    return talk.Ask(TaskQuestions.Result("k1", 2), null);
                });
                Expect(Json.Long(answer, "part", 0) == 2 && Json.String(answer, "task") == "k1", "late and foreign answers are skipped");
            }
        }

        public static void BadPairs()
        {
            using (var rig = new TaskRig())
            {
                rig.State("k1");
                string[] names = Names();
                PairKeys.DeleteByName(names[1]);
                rig.State("k1");
                Expect(rig.Joins == 2 && !CngKey.Exists(names[0]), "a pair without its key is made again");
                File.WriteAllText(TaskPair.FilePath, "damaged");
                rig.State("k1");
                Expect(rig.Joins == 3, "a damaged file is made again");
                ClientPair pairs = rig.Pairs;
                rig.Pairs = null;
                PathProblem problem = rig.Problem();
                rig.Pairs = pairs;
                Expect(problem.IsFinal && File.Exists(TaskPair.FilePath), "Pult is not running: the pair is kept");
                rig.State("k1");
                Expect(rig.Joins == 3, "and works again");
                foreach (string answer in new[] { "{\"ok\":true}", "{\"ok\":true,\"pair\":\"other\"}", "{\"ok\":true,\"offer\":{}}", "{\"ok\":true,\"offer\":{\"v\":[2],\"s\":\"file:///c\",\"c\":\"p\",\"k\":\"\",\"ps\":\"\",\"pa\":\"\",\"n\":900}}", "{\"ok\":false,\"error\":\"refused\",\"message\":\"x\"}" })
                {
                    try
                    {
                        new TaskPath(pair => Json.ParseObject(answer), rig.Timing).Exchange(talk => 1);
                        Expect(false, "accepted: " + answer);
                    }
                    catch (PathProblem error)
                    {
                        Expect(error.IsFinal, "a strange answer of Pult is final: " + answer);
                    }
                }
                rig.State("k1");
                Expect(rig.Joins == 3, "strange answers do not spoil the pair");
                using (new FileStream(TaskPair.FilePath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    TaskPair.Forget();
                    Expect(rig.Problem().Message.Contains("not saved") && !File.Exists(TaskPair.FilePath), "a pair that is not saved is not used");
                }
            }
        }

        public static void Turns()
        {
            var order = new List<int>();
            TaskTurn first = TaskTurn.Take(TimeSpan.Zero);
            var second = new Thread(() =>
            {
                using (TaskTurn.Take(TimeSpan.Zero)) lock (order) order.Add(2);
            }) { IsBackground = true };
            second.Start();
            Thread.Sleep(300);
            lock (order) order.Add(1);
            first.Dispose();
            Expect(second.Join(5000) && string.Join(",", order) == "1,2", "one exchange at a time");
            using (TaskTurn.Take(TimeSpan.Zero))
            {
            }
            Stopwatch clock = Stopwatch.StartNew();
            using (TaskTurn.Take(TimeSpan.FromMilliseconds(500))) Expect(clock.ElapsedMilliseconds > 350, "logins are spaced: " + clock.ElapsedMilliseconds);
            File.WriteAllBytes(TaskTurn.FilePath, BitConverter.GetBytes(DateTime.UtcNow.AddDays(1).Ticks));
            clock.Restart();
            using (TaskTurn.Take(TimeSpan.FromSeconds(5))) Expect(clock.ElapsedMilliseconds < 2000, "a clock set back does not stop the command");
            Expect(new TaskTiming().TurnSpacing == TimeSpan.FromSeconds(1) && new TaskTiming().Poll == TimeSpan.FromSeconds(5) && new TaskTiming().LinkPatience == TimeSpan.FromMinutes(5), "times of the specification");
        }

        public static void AnswersThatFit()
        {
            Dictionary<string, object> state = TaskMessages.State("k", "working", 1, null, null, null);
            Dictionary<string, object> parts = TaskMessages.Refused("k", "parts", null);
            Dictionary<string, object> give = PluginRig.Map("type", "task", "task", "k");
            foreach (Dictionary<string, object> question in new[] { give, TaskQuestions.State("k"), TaskQuestions.Stop("k") })
            {
                Expect(TaskQuestions.Fits(question, state) && TaskQuestions.Fits(question, TaskMessages.Unknown("k")) && TaskQuestions.Fits(question, TaskMessages.Refused("k", "busy", null)), "state and refusal fit");
                Expect(!TaskQuestions.Fits(question, TaskMessages.Result("k", 1, 1, "")) && !TaskQuestions.Fits(question, TaskMessages.State("other", "working", 1, null, null, null)), "content and foreign answers do not");
                Expect(TaskQuestions.Fits(question, parts) == (question == give), "parts is for the task only");
            }
            foreach (Dictionary<string, object> question in new[] { TaskQuestions.Result("k", 2), TaskQuestions.Events("k", 2) })
            {
                Expect(!TaskQuestions.Fits(question, state) && TaskQuestions.Fits(question, TaskMessages.Unknown("k")) && TaskQuestions.Fits(question, TaskMessages.Refused("k", "invalid", null)) && !TaskQuestions.Fits(question, parts), "a late state is skipped");
            }
            Expect(TaskQuestions.Fits(TaskQuestions.Result("k", 2), TaskMessages.Result("k", 2, 2, "")) && !TaskQuestions.Fits(TaskQuestions.Result("k", 2), TaskMessages.Result("k", 1, 2, "")), "the part");
            Expect(TaskQuestions.Fits(TaskQuestions.Events("k", 2), TaskMessages.Events("k", 2, new List<object>(), false)) && !TaskQuestions.Fits(TaskQuestions.Events("k", 2), TaskMessages.Events("k", 0, new List<object>(), false)), "the page");
            Expect(!TaskQuestions.Fits(TaskQuestions.State("k"), PluginRig.Map("type", "task_state", "task", "k", "state", 5)), "a bad form");
        }
    }
}
