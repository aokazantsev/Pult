using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Pult.Tests
{
    internal static class TaskCommandTests
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private static void Expect(bool c, string m) { MessageTests.Expect(c, m); }

        public static TaskTiming Fast()
        {
            return new TaskTiming
            {
                Poll = TimeSpan.FromMilliseconds(5),
                BusyPause = TimeSpan.FromMilliseconds(5),
                StartPatience = TimeSpan.FromMilliseconds(60),
                BusyPatience = TimeSpan.FromMilliseconds(400),
                LinkPatience = TimeSpan.FromMilliseconds(400),
                StopPatience = TimeSpan.FromMilliseconds(200),
                TurnSpacing = TimeSpan.Zero
            };
        }

        public static string NewFolder()
        {
            string folder = Path.Combine(UserDataPaths.File("task-" + Guid.NewGuid().ToString("N").Substring(0, 8)), "папка с пробелом");
            Directory.CreateDirectory(folder);
            return folder;
        }

        public static TaskCall Call(string folder, params string[] args)
        {
            string problem;
            TaskCall call = TaskCall.Parse(new[] { "task" }.Concat(args).ToArray(), folder, out problem);
            Expect(call != null, "parsed: " + string.Join(" ", args) + ": " + problem);
            return call;
        }

        public static TaskCall NewRun(string folder)
        {
            File.WriteAllText(Path.Combine(folder, "задание.md"), "Прочитай README", Utf8);
            return Call(folder, "run", "--agent", "dsh", "--prompt-file", "задание.md", "--cwd", ".", "--out", "итог");
        }

        private static string Refusal(params string[] args)
        {
            string problem;
            Expect(TaskCall.Parse(new[] { "task" }.Concat(args).ToArray(), "D:\\work", out problem) == null && problem != null, "refused: " + string.Join(" ", args));
            return problem;
        }

        private static Dictionary<string, object> Execute(TaskCall call, FakeTaskPath path)
        {
            return new TaskCommand(call, path, Fast()).Execute(new MemoryStream());
        }

        private static Dictionary<string, object> State(TaskCall call, string state)
        {
            if (state == "unknown") return TaskMessages.Unknown(call.Task);
            return TaskMessages.State(call.Task, state, 7, "t-1", state == "failed" ? "agent_lost" : null, state == "failed" ? "агент пропал" : null);
        }

        private static FakeTaskPath Working(TaskCall call, string end, params string[] parts)
        {
            int polls = 0;
            var path = new FakeTaskPath();
            path.Answer = question =>
            {
                switch (Json.String(question, "type"))
                {
                    case "get_task":
                        return State(call, ++polls < 3 ? "working" : end);
                    case "get_task_result":
                        long part = Json.Long(question, "part", 0);
                        Dictionary<string, object> result = TaskMessages.Result(call.Task, part, parts.Length, parts[part - 1]);
                        if (part == 1)
                        {
                            result["tokens"] = PluginRig.Map("input", 10L, "output", 3L);
                            result["model"] = "m/x";
                            result["truncated"] = true;
                        }
                        return result;
                    case "get_task_events":
                        long after = Json.Long(question, "after", 0);
                        return TaskMessages.Events(call.Task, after, new List<object> { Entry(after + 1) }, after < 2);
                    default:
                        return State(call, "working");
                }
            };
            return path;
        }

        private static Dictionary<string, object> Entry(long seq)
        {
            return PluginRig.Map("seq", seq, "at", 1000L, "kind", "assistant", "text", "шаг <" + seq + ">\n");
        }

        private static string Text(TaskCall call, string name)
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(call.Out, name));
            Expect(bytes.Length < 3 || bytes[0] != 0xEF, name + " has no BOM");
            return new UTF8Encoding(false, true).GetString(bytes);
        }

        private static bool Has(TaskCall call, string name)
        {
            return File.Exists(Path.Combine(call.Out, name));
        }

        private static void Ends(Dictionary<string, object> result, string status, int code, string reason)
        {
            Expect(Json.String(result, "status") == status && (int)result["exit_code"] == code && Json.String(result, "reason") == reason,
                "expected " + status + " " + code + " " + reason + ", got " + Json.Write(result));
        }

        public static void Exits()
        {
            object[] cases = (object[])VectorTests.Load("tasks.json")["exits"];
            Expect(cases.Length > 50, "the examples are read");
            foreach (Dictionary<string, object> item in cases)
            {
                string action = Json.String(item, "command");
                var end = item["end"] as Dictionary<string, object>;
                string special = item["end"] as string;
                Dictionary<string, object> expected = Json.Object(item, "expected");
                string folder = NewFolder();
                TaskCall call = action == "run" ? NewRun(folder) : action == "wait"
                    ? Call(folder, action, Base64Url.Encode(PairCrypto.RandomBytes(16)), "--out", "итог")
                    : Call(folder, action, Base64Url.Encode(PairCrypto.RandomBytes(16)));
                var path = new FakeTaskPath();
                PathProblem broken = PathProblem.Closed("no path");
                bool isSent = Json.Bool(item, "task_sent");
                if (special == "usage" && action != "stop")
                {
                    call.Out = Path.Combine(folder, "file");
                    File.WriteAllText(call.Out, "");
                }
                if (special == "path" && !isSent) path.Closed = () => broken;
                if (special == "no_answer" || isSent) path.After = question => broken;
                path.Answer = question =>
                {
                    string type = Json.String(question, "type");
                    if (type == "get_task_result") return TaskMessages.Result(call.Task, 1, 1, "x");
                    if (type == "get_task_events") return TaskMessages.Events(call.Task, 0, new List<object>(), false);
                    if (type == "task" && Json.Bool(item, "accepted")) return State(call, "working");
                    if (Json.String(end, "type") == "task_refused") return TaskMessages.Refused(call.Task, Json.String(end, "reason"), null);
                    return State(call, Json.String(end, "state"));
                };
                Dictionary<string, object> result;
                if (special == "usage" && action == "stop")
                {
                    var output = new MemoryStream();
                    int code = TaskCommand.Run(new[] { "task", "stop" }, output, new MemoryStream());
                    result = Json.ParseObject(Utf8.GetString(output.ToArray()));
                    Expect(code == (int)result["exit_code"], "the exit code is printed");
                }
                else result = Execute(call, path);
                string reason = action == "stop" ? Json.String(expected, "reason") : Json.String(result, "reason");
                Expect(Json.String(result, "status") == Json.String(expected, "status") && (int)result["exit_code"] == Convert.ToInt32(expected["exit_code"]) && reason == Json.String(expected, "reason"),
                    Json.String(item, "name") + ": " + Json.Write(result));
                if (action == "stop" || special == "usage") continue;
                Expect(TaskBench.Canonical(Json.ParseObject(Text(call, "result.json"))) == TaskBench.Canonical(Json.ParseObject(Json.Write(result))), Json.String(item, "name") + ": the file is the printed result");
                Expect(Has(call, "answer.md") == (int)result["exit_code"] < 2 && Has(call, "events.jsonl") == Has(call, "answer.md"), Json.String(item, "name") + ": the answer is there only for codes 0 and 1");
                Expect(Json.Bool(result, "ok") == ((int)result["exit_code"] == 0), "ok is code 0");
            }
        }

        public static void Arguments()
        {
            TaskCall call = Call("D:\\work", "run", "--agent", "opencode", "--prompt-file", "a b\\зад.md", "--cwd", "папка\\", "--mode", "ask", "--model", "p/m", "--title", "Имя", "--timeout", "86400", "--out", "D:\\out dir\\");
            Expect(call.PromptFile == "D:\\work\\a b\\зад.md" && call.Folder == "D:\\work\\папка" && call.Out == "D:\\out dir", "paths are full");
            Expect(TaskBench.Canonical(call.Message(2)) == TaskBench.Canonical(PluginRig.Map("type", "task", "task", call.Task, "agent", "opencode", "parts", 2, "timeout", 86400, "folder", "D:\\work\\папка", "mode", "ask", "title", "Имя", "model", "p/m")), "all fields are sent: " + Json.Write(call.Message(2)));
            call = Call("D:\\work", "run", "--agent", "dsh", "--prompt-file", "x", "--cwd", "D:\\");
            Expect(TaskBench.Canonical(call.Message(1)) == TaskBench.Canonical(PluginRig.Map("type", "task", "task", call.Task, "agent", "dsh", "parts", 1, "timeout", 1800, "folder", "D:\\", "mode", "full")), "defaults: " + Json.Write(call.Message(1)));
            Expect(Base64Url.Decode(call.Task, 16) != null && call.Task != Call("D:\\work", "run", "--agent", "dsh", "--prompt-file", "x", "--cwd", "D:\\").Task, "every run has its own number of 16 bytes");
            Expect(call.Out == Path.Combine(Path.GetTempPath(), "pult-tasks", call.Task), "default output folder of run");
            call = Call("D:\\work", "run", "--agent", "dsh", "--prompt-file", "x", "--thread", "--t 1");
            Expect(TaskBench.Canonical(call.Message(1)) == TaskBench.Canonical(PluginRig.Map("type", "task", "task", call.Task, "agent", "dsh", "parts", 1, "timeout", 1800, "thread", "--t 1")), "a thread goes without the folder and the mode");
            string number = "-" + new string('A', 21);
            call = Call("D:\\work", "wait", number);
            Expect(call.Task == number && call.Out == Path.Combine(Path.GetTempPath(), "pult-tasks", number), "wait takes a number that starts with a dash");
            Expect(Call("D:\\work", "stop", number).Task == number, "stop");

            Expect(Refusal().Contains("run, wait or stop") && Refusal("start").Contains("run, wait or stop"), "action");
            Expect(Refusal("wait").Contains("task number") && Refusal("stop", "..\\x").Contains("task number") && Refusal("wait", new string('A', 21)).Contains("task number"), "number of a task");
            Expect(Refusal("stop", number, "--out", "x").Contains("unexpected") && Refusal("wait", number, "--timeout", "5").Contains("unexpected") && Refusal("wait", number, "x").Contains("unexpected"), "foreign options");
            var full = new[] { "run", "--agent", "dsh", "--prompt-file", "x", "--cwd", "D:\\w" };
            Func<string[], string> more = extra => Refusal(full.Concat(extra).ToArray());
            Expect(more(new[] { "--out" }).Contains("needs a value") && more(new[] { "--cwd", "D:\\q" }).Contains("twice"), "values");
            foreach (string timeout in new[] { "0", "86401", "-1", "1.5", "x", "" }) Expect(more(new[] { "--timeout", timeout }).Contains("1-86400"), "timeout " + timeout);
            Expect(more(new[] { "--mode", "fast" }).Contains("bad mode") && more(new[] { "--title", " " }).Contains("title") && more(new[] { "--title", new string('t', 121) }).Contains("title") && more(new[] { "--model", new string('m', 201) }).Contains("model"), "bad fields");
            Expect(more(new[] { "--thread", "t" }).Contains("either --cwd or --thread") && Refusal("run", "--agent", "dsh", "--prompt-file", "x").Contains("either --cwd or --thread"), "folder or thread");
            Expect(Refusal("run", "--agent", "dsh", "--prompt-file", "x", "--thread", "t", "--mode", "ask").Contains("for a new thread"), "a thread keeps its mode");
            Expect(Refusal("run", "--agent", "dsh", "--prompt-file", "x", "--thread", "").Contains("thread"), "an empty thread");
            Expect(Refusal("run", "--prompt-file", "x", "--cwd", "D:\\w").Contains("--agent") && Refusal("run", "--agent", "claude", "--prompt-file", "x", "--cwd", "D:\\w").Contains("dsh|opencode") && Refusal("run", "--agent", "dsh", "--cwd", "D:\\w").Contains("--prompt-file"), "required options");
            Expect(Refusal("run", "--agent", "dsh", "--prompt-file", "\\x", "--cwd", "D:\\w").Contains("not a file path") && Refusal("run", "--agent", "dsh", "--prompt-file", "x", "--cwd", "D:w").Contains("not a folder path"), "half paths");
        }

        public static void Prompts()
        {
            string folder = NewFolder();
            string file = Path.Combine(folder, "p.md");
            string problem;
            File.WriteAllBytes(file, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8.GetBytes("Привет")).ToArray());
            TaskPrompt prompt = TaskPrompt.Read(file, out problem);
            Expect(prompt.Parts.Single() == "Привет" && prompt.Bytes.Length == 15, "BOM is not sent, the copy keeps it");
            int fits = 1;
            for (int over = TaskText.PartBytes * 32 + 1; over - fits > 1;)
            {
                int middle = (fits + over) / 2;
                if (TaskText.Parts(new string('a', middle)).Count > 32) over = middle;
                else fits = middle;
            }
            File.WriteAllText(file, new string('a', fits), Utf8);
            prompt = TaskPrompt.Read(file, out problem);
            Expect(prompt.Parts.Count == 32 && string.Concat(prompt.Parts).Length == fits, "32 parts are sent whole");
            Expect(prompt.Parts.TrueForAll(p => TaskRules.Check(TaskQuestions.Part("k", 1, p), "pc") == null), "every part is a good message");
            File.WriteAllText(file, new string('a', fits + 1), Utf8);
            Expect(TaskPrompt.Read(file, out problem) == null && problem.Contains("too long"), "33 parts are refused");
            File.WriteAllText(file, new string('a', 32 * 48000 + 1), Utf8);
            Expect(TaskPrompt.Read(file, out problem) == null && problem.Contains("too long"), "a huge file is refused");
            File.WriteAllBytes(file, new byte[] { 0xCF, 0xF0, 0xE8 });
            Expect(TaskPrompt.Read(file, out problem) == null && problem.Contains("not UTF-8"), "windows-1251 is refused");
            foreach (string blank in new[] { "", " \r\n\t", "\uFEFF", "\u00A0\u2003" })
            {
                File.WriteAllText(file, blank, Utf8);
                Expect(TaskPrompt.Read(file, out problem) == null && problem.Contains("empty"), "blank is refused");
            }
            Expect(TaskPrompt.Read(Path.Combine(folder, "none"), out problem) == null && problem.Contains("not read"), "no file");
            Expect(TaskPrompt.Read(folder, out problem) == null && problem.Contains("not read"), "a folder");
        }

        public static void WritesTheResult()
        {
            string folder = NewFolder();
            TaskCall call = NewRun(folder);
            Directory.CreateDirectory(call.Out);
            File.WriteAllText(Path.Combine(call.Out, "answer.md"), "прежний");
            File.WriteAllText(Path.Combine(call.Out, "events.jsonl"), "прежние");
            FakeTaskPath path = Working(call, "done", "Готово, ", "", "<b>всё</b>");
            var error = new MemoryStream();
            path.Closed = () =>
            {
                Expect(Utf8.GetString(error.ToArray()) == Json.Write(PluginRig.Map("task", call.Task, "out", call.Out)) + "\n", "the number is printed before sending");
                Expect(!Has(call, "answer.md") && !Has(call, "events.jsonl"), "the previous answer is gone");
                Expect(TaskBench.Canonical(Json.ParseObject(Text(call, "result.json"))) == TaskBench.Canonical(PluginRig.Map("status", "running", "task", call.Task, "agent", "dsh", "out", call.Out)), "running is written before sending");
                Expect(Text(call, "prompt.md") == "Прочитай README", "the prompt is copied");
                return null;
            };
            Dictionary<string, object> result = new TaskCommand(call, path, Fast()).Execute(error);
            Ends(result, "done", 0, null);
            Expect(TaskBench.Canonical(result) == TaskBench.Canonical(PluginRig.Map("ok", true, "status", "done", "exit_code", 0, "task", call.Task, "agent", "dsh", "out", call.Out, "thread", "t-1", "elapsed", 7,
                "tokens", PluginRig.Map("input", 10, "output", 3), "model", "m/x", "truncated", true)), "all fields: " + Json.Write(result));
            Expect(Text(call, "answer.md") == "Готово, <b>всё</b>", "the answer is whole");
            string[] lines = Text(call, "events.jsonl").Split('\n');
            Expect(lines.Length == 4 && lines[3] == "" && TaskBench.Canonical(Json.ParseObject(lines[2])) == TaskBench.Canonical(Entry(3)), "an entry in a line");
            Expect(path.Types == "task_part,task,get_task,get_task,get_task,get_task_result,get_task_result,get_task_result,get_task_events,get_task_events,get_task_events", "nothing else is asked: " + path.Types);
            Expect(path.Exchanges == 5, "the answer and the feed are taken in one exchange: " + path.Exchanges);
            DateTime answered = File.GetLastWriteTimeUtc(Path.Combine(call.Out, "answer.md"));
            DateTime logged = File.GetLastWriteTimeUtc(Path.Combine(call.Out, "events.jsonl"));
            Expect(answered <= File.GetLastWriteTimeUtc(Path.Combine(call.Out, "result.json")) && logged <= File.GetLastWriteTimeUtc(Path.Combine(call.Out, "result.json")), "the result is written last");

            TaskCall again = Call(folder, "wait", call.Task, "--out", "ещё");
            for (int i = 0; i < 2; i++)
            {
                FakeTaskPath waiting = Working(again, "failed", "");
                Dictionary<string, object> waited = Execute(again, waiting);
                Expect(waiting.Exchanges == 0 == (i == 1), "a ready result is taken from the folder");
                Ends(waited, "failed", 1, null);
                Expect(Json.String(waited, "error") == "agent_lost" && Json.String(waited, "message") == "агент пропал" && !waited.ContainsKey("agent"), "failed names the error");
                Expect(Text(again, "answer.md") == "" && !Has(again, "prompt.md"), "no answer is an empty file");
            }
        }

        public static void ResultIsLast()
        {
            string folder = NewFolder();
            var output = new TaskOutput(folder, "k1");
            Func<string> status = () => Json.String(StateFiles.Read(Path.Combine(folder, "result.json")), "status");
            Expect(output.Prepare(new byte[0], PluginRig.Map("status", "running", "task", "k1")) == null, "prepared");
            int seen = 0;
            IEnumerable<string> events = new[] { "{}" }.Select(line =>
            {
                seen++;
                Expect(File.ReadAllText(Path.Combine(folder, "answer.md")) == "ответ" && status() == "running", "the answer is written, the result is not yet");
                return line;
            });
            Dictionary<string, object> ready;
            Expect(output.Finish("ответ", events, PluginRig.Map("status", "done", "exit_code", 0, "task", "k1"), out ready) == null && ready == null && seen == 1 && status() == "done", "finished");
            Expect(Directory.GetFiles(folder).Length == 4, "no drafts are left");
        }

        public static void WaitKeepsWhatIsReady()
        {
            string folder = NewFolder();
            TaskCall call = NewRun(folder);
            Dictionary<string, object> done = Execute(call, Working(call, "done", "ответ"));
            var closed = new FakeTaskPath { Closed = () => PathProblem.Closed("Pult is not running") };
            TaskCall wait = Call(folder, "wait", call.Task, "--out", call.Out);
            Dictionary<string, object> again = Execute(wait, closed);
            Expect(TaskBench.Canonical(again) == TaskBench.Canonical(Json.ParseObject(Json.Write(done))) && closed.Exchanges == 0, "the ready result is printed without Pult: " + Json.Write(again));
            Expect(Text(call, "answer.md") == "ответ" && (int)again["exit_code"] == 0, "the ready answer is kept");

            TaskCall other = Call(folder, "wait", Base64Url.Encode(PairCrypto.RandomBytes(16)), "--out", call.Out);
            Ends(Execute(other, closed), "usage", 2, null);
            Expect(Text(call, "answer.md") == "ответ" && Json.String(Json.ParseObject(Text(call, "result.json")), "task") == call.Task, "wait does not take the folder of another task");

            foreach (string name in new[] { "answer.md", "events.jsonl" })
            {
                File.Delete(Path.Combine(call.Out, name));
                FakeTaskPath path = Working(call, "done", "ответ");
                Ends(Execute(wait, path), "done", 0, null);
                Expect(path.Exchanges > 0 && Text(call, name).Length > 0, "a result without " + name + " is taken again");
            }
            File.WriteAllText(Path.Combine(call.Out, "result.json"), Json.Write(PluginRig.Map("status", "running", "task", call.Task)));
            Ends(Execute(wait, closed), "lost", 4, null);
            Expect(!Has(call, "answer.md"), "a leftover of an unfinished run is not an answer");
        }

        public static void RunAndWaitInOneFolder()
        {
            string folder = NewFolder();
            TaskCall run = NewRun(folder);
            TaskCall wait = Call(folder, "wait", run.Task, "--out", run.Out);
            FakeTaskPath closed = Working(run, "done", "ответ");
            closed.Closed = () =>
            {
                if (closed.Exchanges == 1) Ends(Execute(run, Working(run, "done", "ответ")), "done", 0, null);
                return PathProblem.Closed("Pult is not running");
            };
            Ends(Execute(wait, closed), "done", 0, null);
            Expect(Text(run, "answer.md") == "ответ" && Json.String(Json.ParseObject(Text(run, "result.json")), "status") == "done", "a wait without a link does not spoil the result of the run");

            for (int i = 0; i < 5; i++)
            {
                run = NewRun(folder);
                wait = Call(folder, "wait", run.Task, "--out", run.Out);
                var results = new Dictionary<string, object>[4];
                results[0] = Execute(run, new FakeTaskPath { Closed = () => PathProblem.Closed("x") });
                var threads = results.Select((none, n) => new System.Threading.Thread(() => results[n] = Execute(wait, Working(wait, "done", "ответ " + run.Task))) { IsBackground = true }).ToList();
                threads.ForEach(t => t.Start());
                Expect(threads.TrueForAll(t => t.Join(30000)), "all commands end");
                foreach (Dictionary<string, object> result in results) Ends(result, "done", 0, null);
                Expect(Text(run, "answer.md") == "ответ " + run.Task && Directory.GetFiles(run.Out).Length == 4, "one whole result is left");
            }
        }

        public static void BusyFolderIsNotTouched()
        {
            string folder = NewFolder();
            Dictionary<string, object> ready;
            Dictionary<string, object> done = PluginRig.Map("status", "done", "exit_code", 0, "task", "k1");
            Expect(new TaskOutput(folder, "k1").Prepare(new byte[0], PluginRig.Map("status", "running", "task", "k1")) == null, "prepared");
            string problem = null;
            System.Threading.Thread late = null;
            IEnumerable<string> events = new[] { "{}" }.Select(line =>
            {
                late = new System.Threading.Thread(() =>
                {
                    Dictionary<string, object> none;
                    problem = new TaskOutput(folder, "k1").Finish("второй", new string[0], done, out none);
                }) { IsBackground = true };
                late.Start();
                Expect(late.Join(10000), "the second command gives up");
                return line;
            });
            Expect(new TaskOutput(folder, "k1").Finish("первый", events, done, out ready) == null, "the first command writes");
            Expect(problem != null && File.ReadAllText(Path.Combine(folder, "answer.md")) == "первый", "a command that did not get the folder does not clean it: " + problem);
        }

        public static void ProgressRenewsPatience()
        {
            TaskCall call = NewRun(NewFolder());
            FakeTaskPath path = Working(call, "done", Enumerable.Repeat("x", 12).ToArray());
            bool isBroken = false;
            path.Before = message =>
            {
                if (Json.String(message, "type") != "get_task_result") return null;
                isBroken = !isBroken;
                System.Threading.Thread.Sleep(50);
                return isBroken ? PathProblem.Broken("no network") : null;
            };
            Ends(Execute(call, path), "done", 0, null);
            Expect(Text(call, "answer.md").Length == 12, "a slow transfer with breaks goes to its end");
        }

        public static void OutputFolderWithoutOwnerRights()
        {
            TaskCall call = NewRun(NewFolder());
            var rights = new DirectorySecurity();
            rights.SetAccessRuleProtection(true, false);
            foreach (SecurityIdentifier sid in new[] { new SecurityIdentifier("S-1-3-4"), WindowsIdentity.GetCurrent().User })
            {
                rights.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            Directory.CreateDirectory(call.Out, rights);
            Ends(Execute(call, Working(call, "done", "x")), "done", 0, null);
            Expect(Json.String(Json.ParseObject(Text(call, "result.json")), "status") == "done", "the result replaces the running one in a sandboxed folder");
        }

        public static void OutputFolder()
        {
            string folder = NewFolder();
            TaskCall call = NewRun(folder);
            FakeTaskPath path = Working(call, "done", "x");
            File.WriteAllText(call.Out, "file");
            Dictionary<string, object> result = Execute(call, path);
            Ends(result, "usage", 2, null);
            Expect(path.Exchanges == 0 && !result.ContainsKey("task"), "nothing is sent when the folder is a file");
            File.Delete(call.Out);
            Directory.CreateDirectory(call.Out);
            using (File.Open(Path.Combine(call.Out, "answer.md"), FileMode.Create, FileAccess.Write, FileShare.None)) Ends(Execute(call, path), "usage", 2, null);
            Expect(path.Exchanges == 0, "nothing is sent when a file is busy");
            Directory.CreateDirectory(Path.Combine(call.Out, "result.json"));
            Ends(Execute(call, path), "usage", 2, null);
            Directory.Delete(Path.Combine(call.Out, "result.json"));

            path = Working(call, "done", "x");
            path.Before = message =>
            {
                if (Json.String(message, "type") == "get_task_events" && !Directory.Exists(Path.Combine(call.Out, "events.jsonl"))) Directory.CreateDirectory(Path.Combine(call.Out, "events.jsonl"));
                return null;
            };
            result = Execute(call, path);
            Ends(result, "lost", 4, null);
            Expect(Json.String(result, "message").Contains("task wait " + call.Task) && Json.String(Json.ParseObject(Text(call, "result.json")), "status") == "lost" && !Has(call, "answer.md"), "a result that is not written is not done: " + Json.Write(result));
            Directory.Delete(Path.Combine(call.Out, "events.jsonl"));

            path = Working(call, "done", "x");
            path.Before = message =>
            {
                if (Json.String(message, "type") == "get_task_events") File.WriteAllText(Path.Combine(call.Out, "result.json"), "{\"task\":\"other\",\"status\":\"done\"}");
                return null;
            };
            File.WriteAllText(Path.Combine(call.Out, "answer.md"), "прежний");
            result = Execute(call, path);
            Ends(result, "lost", 4, null);
            Expect(Json.String(result, "message").Contains("taken by task other") && Text(call, "result.json").Contains("other") && !Has(call, "answer.md"), "the result of another task is not touched");
            Directory.Delete(call.Out, true);

            path = Working(call, "done", "x");
            path.Before = message =>
            {
                if (Json.String(message, "type") == "get_task_events" && Directory.Exists(call.Out)) Directory.Move(call.Out, call.Out + "-away");
                return null;
            };
            Ends(Execute(call, path), "done", 0, null);
            Expect(Text(call, "answer.md") == "x", "a deleted folder is made again");
        }

        public static void LinkBreaks()
        {
            string folder = NewFolder();
            TaskCall call = NewRun(folder);
            FakeTaskPath path = Working(call, "done", "x");
            path.Closed = () => PathProblem.Closed("Pult is not running");
            Dictionary<string, object> result = Execute(call, path);
            Ends(result, "not_started", 3, "path");
            Expect(path.Exchanges == 1 && Json.String(result, "message") == "Pult is not running", "a closed path is told at once");

            path = Working(call, "done", "x");
            path.Before = message => PathProblem.Broken("no network");
            Ends(Execute(call, path), "not_started", 3, "path");
            Expect(path.Exchanges > 1, "the server is tried again before the start");

            path = Working(call, "done", "x");
            path.Closed = () => path.Exchanges < 10 ? PathProblem.Refused("login", new RelayResponse(429, "{}", null)) : null;
            Ends(Execute(call, path), "done", 0, null);

            path = Working(call, "done", "x");
            path.Before = message => path.Count("task_part") == 1 ? PathProblem.Broken("no network") : null;
            Ends(Execute(call, path), "done", 0, null);
            Expect(path.Types.StartsWith("task_part,task_part,task,get_task", StringComparison.Ordinal), "parts are sent again after a break: " + path.Types);

            path = Working(call, "done", "x");
            path.After = message => Json.String(message, "type") == "task" ? PathProblem.Broken("no answer") : null;
            Ends(Execute(call, path), "done", 0, null);
            Expect(path.Count("task") == 1 && path.Types.StartsWith("task_part,task,get_task", StringComparison.Ordinal), "a task that may have begun is asked about, not sent again: " + path.Types);

            path.Answer = message => TaskMessages.Unknown(call.Task);
            Ends(Execute(call, path), "not_started", 3, "unknown");

            path = Working(call, "done", "x");
            path.Closed = () => path.Exchanges > 1 && path.Exchanges < 10 ? PathProblem.Closed("Pult is not running") : null;
            Ends(Execute(call, path), "done", 0, null);

            path = Working(call, "done", "x");
            path.Closed = () => path.Exchanges > 1 ? PathProblem.Closed("Pult is not running") : null;
            result = Execute(call, path);
            Ends(result, "lost", 4, null);
            Expect(Json.String(result, "message").Contains("task wait " + call.Task) && Json.String(result, "thread") == "t-1", "lost says what to do");

            path = Working(call, "done", "раз", "два", "три");
            bool isBroken = false;
            path.Before = message =>
            {
                if (isBroken || Json.String(message, "type") != "get_task_result" || Json.Long(message, "part", 0) != 3) return null;
                isBroken = true;
                return PathProblem.Broken("no network");
            };
            Ends(Execute(call, path), "done", 0, null);
            Expect(Text(call, "answer.md") == "раздватри" && path.Count("get_task_result") == 4, "a broken transfer goes on from its place");

            path = Working(call, "done", "раз", "два");
            path.Before = message => Json.String(message, "type") == "get_task_events" ? PathProblem.Broken("no network") : null;
            Ends(Execute(call, path), "lost", 4, null);
            Expect(!Has(call, "answer.md"), "no answer without the feed");

            path = Working(call, "done", "x");
            path.Before = message => { throw new InvalidOperationException("unexpected"); };
            Ends(Execute(call, path), "not_started", 3, "path");
            path = Working(call, "done", "x");
            path.After = message => { throw new InvalidOperationException("unexpected"); };
            Ends(Execute(call, path), "lost", 4, null);
        }

        public static void PartsAreSentAgain()
        {
            TaskCall call = NewRun(NewFolder());
            FakeTaskPath path = Working(call, "done", "x");
            Func<Dictionary<string, object>, Dictionary<string, object>> works = path.Answer;
            path.Answer = message => Json.String(message, "type") == "task" && path.Count("task") < 3 ? TaskMessages.Refused(call.Task, "parts", null) : works(message);
            Ends(Execute(call, path), "done", 0, null);
            Expect(path.Count("task_part") == 3, "parts go with every try");
            path = new FakeTaskPath { Answer = message => Json.String(message, "type") == "task" ? TaskMessages.Refused(call.Task, "parts", null) : TaskMessages.Unknown(call.Task) };
            Ends(Execute(call, path), "not_started", 3, "unknown");
            Expect(path.Types == "task_part,task,task_part,task,task_part,task,get_task", "three tries, then the question: " + path.Types);
        }

        public static void Stops()
        {
            TaskCall call = Call("D:\\work", "stop", Base64Url.Encode(PairCrypto.RandomBytes(16)));
            FakeTaskPath path = Working(call, "stopped");
            Dictionary<string, object> result = Execute(call, path);
            Expect(TaskBench.Canonical(result) == TaskBench.Canonical(PluginRig.Map("task", call.Task, "status", "stopped", "exit_code", 0)), "stop prints its fields only: " + Json.Write(result));
            Expect(path.Types == "stop_task,get_task,get_task,get_task", "stop asks once: " + path.Types);
            path = Working(call, "working");
            result = Execute(call, path);
            Expect(Json.String(result, "status") == "running" && (int)result["exit_code"] == 1 && Json.String(result, "message").Contains("task stop"), "still running: " + Json.Write(result));
            path.Closed = () => path.Exchanges > 1 ? PathProblem.Broken("x") : null;
            path.Exchanges = 0;
            Expect((int)Execute(call, path)["exit_code"] == 4, "no answer after the request is lost");
        }

        public static void HelpNamesTheCommand()
        {
            string help = Json.Write(ControlHelp.Describe());
            foreach (string part in new[] { "task run --agent dsh|opencode", "--thread", "task wait", "task stop", "task_exit_codes" }) Expect(help.Contains(part), "help names " + part);
        }
    }
}
