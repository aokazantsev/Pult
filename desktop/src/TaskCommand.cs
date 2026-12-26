using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Pult
{
    internal sealed class TaskCommand
    {
        private const int PartsAttempts = 3;
        private static readonly string[] Details = { "tokens", "model", "truncated" };

        private readonly TaskCall call;
        private readonly ITaskPath path;
        private readonly TaskTiming timing;
        private readonly TaskOutput output;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<string> pieces = new List<string>();
        private readonly List<string> events = new List<string>();
        private readonly Dictionary<string, object> details = new Dictionary<string, object>();
        private long parts = 1;
        private bool hasMoreEvents = true;
        private bool couldBegin;
        private bool accepted;
        private string thread;
        private Stopwatch silence;

        public TaskCommand(TaskCall call, ITaskPath path, TaskTiming timing)
        {
            this.call = call;
            this.path = path;
            this.timing = timing;
            couldBegin = call.Action != TaskCall.Run;
            output = call.Action == TaskCall.Stop ? null : new TaskOutput(call.Out, call.Task);
        }

        public static int Run(IList<string> args, Stream standardOutput, Stream standardError)
        {
            string problem;
            TaskCall call = TaskCall.Parse(args, Environment.CurrentDirectory, out problem);
            var timing = new TaskTiming();
            Dictionary<string, object> result = call == null
                ? Usage(problem + "; Pult.exe help lists the commands")
                : new TaskCommand(call, new TaskPath(TaskPath.AskRunningPult, timing), timing).Execute(standardError);
            Print(standardOutput, result);
            return (int)result["exit_code"];
        }

        public Dictionary<string, object> Execute(Stream standardError)
        {
            string problem = null;
            TaskPrompt prompt = null;
            if (call.Action == TaskCall.Run)
            {
                prompt = TaskPrompt.Read(call.PromptFile, out problem);
                if (prompt == null) return Usage(problem);
            }
            if (call.Action == TaskCall.Run) problem = output.Prepare(prompt.Bytes, Describe("running"));
            Dictionary<string, object> ready = null;
            if (call.Action == TaskCall.Wait) problem = output.PrepareAgain(Describe("running"), out ready);
            if (problem != null) return Usage(problem);
            if (ready != null) return ready;
            if (prompt != null) Print(standardError, new Dictionary<string, object> { { "task", call.Task }, { "out", call.Out } });
            TaskExit exit;
            Dictionary<string, object> result;
            try
            {
                Dictionary<string, object> end = call.Action == TaskCall.Stop ? StopTask() : Follow(prompt == null ? AskState() : Give(prompt));
                exit = TaskExit.Of(call.Action, end, accepted);
                if (exit.HasContent && output != null)
                {
                    end = Collect() ?? end;
                    exit = TaskExit.Of(call.Action, end, accepted);
                }
                result = Describe(exit, end, null);
            }
            catch (Exception error)
            {
                exit = TaskExit.NoAnswer(couldBegin);
                result = Describe(exit, null, error.Message);
            }
            return output == null ? result : Save(exit, result);
        }

        private Dictionary<string, object> Save(TaskExit exit, Dictionary<string, object> result)
        {
            Dictionary<string, object> ready;
            string problem = exit.HasContent
                ? output.Finish(string.Concat(pieces), events, result, out ready)
                : output.Finish(null, null, result, out ready);
            if (ready != null) return ready;
            if (problem == null || !exit.HasContent) return result;
            result = Describe(TaskExit.Lost(), null, problem);
            output.Finish(null, null, result, out ready);
            return ready ?? result;
        }

        private Dictionary<string, object> Give(TaskPrompt prompt)
        {
            for (int attempt = 0; attempt < PartsAttempts; attempt++)
            {
                bool isSent = false;
                Dictionary<string, object> answer = Reach(talk =>
                {
                    if (isSent) return talk.Ask(TaskQuestions.State(call.Task), null);
                    for (int i = 0; i < prompt.Parts.Count; i++) talk.Tell(TaskQuestions.Part(call.Task, i + 1, prompt.Parts[i]));
                    return talk.Ask(call.Message(prompt.Parts.Count), () => couldBegin = isSent = true);
                });
                if (Json.String(answer, "reason") != TaskQuestions.NotEnoughParts) return answer;
            }
            return AskState();
        }

        private Dictionary<string, object> AskState()
        {
            return Reach(talk => talk.Ask(TaskQuestions.State(call.Task), null));
        }

        private Dictionary<string, object> Follow(Dictionary<string, object> answer)
        {
            while (true)
            {
                if (Json.String(answer, "type") == "task_state" && Json.String(answer, "state") != TaskExit.Unknown)
                {
                    accepted = true;
                    thread = Json.String(answer, "thread") ?? thread;
                }
                if (TaskExit.Of(call.Action, answer, accepted) != null) return answer;
                Thread.Sleep(timing.Poll);
                answer = AskState();
            }
        }

        private Dictionary<string, object> StopTask()
        {
            Dictionary<string, object> answer = Reach(talk => talk.Ask(TaskQuestions.Stop(call.Task), null));
            while (TaskExit.Of(TaskCall.Wait, answer, true) == null && clock.Elapsed < timing.StopPatience)
            {
                TimeSpan left = timing.StopPatience - clock.Elapsed;
                if (left > TimeSpan.Zero) Thread.Sleep(left < timing.Poll ? left : timing.Poll);
                answer = AskState();
            }
            return answer;
        }

        private Dictionary<string, object> Collect()
        {
            return Reach(talk =>
            {
                while (pieces.Count < parts)
                {
                    Dictionary<string, object> answer = talk.Ask(TaskQuestions.Result(call.Task, pieces.Count + 1), null);
                    if (Json.String(answer, "type") != "task_result") return answer;
                    foreach (string name in Details)
                    {
                        if (answer.ContainsKey(name)) details[name] = answer[name];
                    }
                    parts = Json.Long(answer, "parts", 1);
                    pieces.Add(Json.String(answer, "text"));
                    silence = null;
                }
                while (hasMoreEvents)
                {
                    Dictionary<string, object> answer = talk.Ask(TaskQuestions.Events(call.Task, events.Count), null);
                    if (Json.String(answer, "type") != "task_events") return answer;
                    foreach (object entry in Json.Items(answer, "entries")) events.Add(Json.Write(entry));
                    hasMoreEvents = Json.Bool(answer, "more");
                    silence = null;
                }
                return null;
            });
        }

        private T Reach<T>(Func<ITaskTalk, T> talk)
        {
            silence = null;
            while (true)
            {
                PathProblem problem;
                try
                {
                    return path.Exchange(talk);
                }
                catch (PathProblem error)
                {
                    problem = error;
                }
                silence = silence ?? Stopwatch.StartNew();
                TimeSpan passed = call.Action == TaskCall.Stop ? clock.Elapsed : silence.Elapsed;
                if (passed >= Patience(problem)) throw problem;
                Thread.Sleep(problem.IsBusy ? timing.BusyPause : timing.Poll);
            }
        }

        private TimeSpan Patience(PathProblem problem)
        {
            if (call.Action == TaskCall.Stop) return timing.StopPatience;
            if (couldBegin) return timing.LinkPatience;
            if (problem.IsFinal) return TimeSpan.Zero;
            return problem.IsBusy ? timing.BusyPatience : timing.StartPatience;
        }

        private Dictionary<string, object> Describe(string status)
        {
            var result = new Dictionary<string, object> { { "status", status }, { "task", call.Task } };
            if (output == null) return result;
            if (call.Agent != null) result["agent"] = call.Agent;
            result["out"] = call.Out;
            if (thread != null) result["thread"] = thread;
            return result;
        }

        private Dictionary<string, object> Describe(TaskExit exit, Dictionary<string, object> end, string problem)
        {
            Dictionary<string, object> result = Describe(exit.Status);
            result["exit_code"] = exit.Code;
            if (output != null)
            {
                result["ok"] = exit.Code == 0;
                if (exit.HasContent) result["elapsed"] = Json.Long(end, "elapsed", 0);
                ThreadState.Put(result, "reason", exit.Reason);
                ThreadState.Put(result, "error", exit.HasContent ? Json.String(end, "error") : null);
                if (exit.HasContent)
                {
                    foreach (KeyValuePair<string, object> detail in details) result[detail.Key] = detail.Value;
                }
            }
            ThreadState.Put(result, "message", Json.String(end, "message") ?? Explain(exit, problem));
            return result;
        }

        private string Explain(TaskExit exit, string problem)
        {
            if (exit.Status == "lost") return (problem ?? "Pult does not know the task any more") + "; the task may have been started: repeat Pult.exe task wait " + call.Task;
            if (exit.Status == "running") return "the task is still stopping: repeat Pult.exe task stop " + call.Task;
            if (exit.Reason != TaskExit.Unknown) return problem;
            return call.Action == TaskCall.Run ? "the task did not reach Pult" : "Pult does not know this task: the number is wrong or the task ended more than 7 days ago";
        }

        private static Dictionary<string, object> Usage(string problem)
        {
            TaskExit exit = TaskExit.Usage();
            return new Dictionary<string, object> { { "ok", false }, { "status", exit.Status }, { "exit_code", exit.Code }, { "message", problem } };
        }

        private static void Print(Stream stream, Dictionary<string, object> value)
        {
            try
            {
                ControlChannel.WriteLine(stream, Json.Write(value));
            }
            catch (IOException)
            {
            }
        }
    }
}
