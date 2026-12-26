using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Pult
{
    internal sealed class TaskCall
    {
        public const string Command = "task";
        public const string Run = "run";
        public const string Wait = "wait";
        public const string Stop = "stop";
        private const int DefaultTimeout = 1800;
        private const int TaskBytes = 16;

        public string Action;
        public string Task;
        public string Agent;
        public string PromptFile;
        public string Folder;
        public string Thread;
        public string Mode;
        public string Model;
        public string Title;
        public int Timeout = DefaultTimeout;
        public string Out;

        public static TaskCall Parse(IList<string> args, string workingDirectory, out string problem)
        {
            string action = args.Count > 1 ? args[1] : null;
            if (action != Run && action != Wait && action != Stop)
            {
                problem = "task needs run, wait or stop";
                return null;
            }
            var call = new TaskCall { Action = action };
            var rest = new Queue<string>();
            for (int i = 2; i < args.Count; i++) rest.Enqueue(args[i] ?? "");
            problem = action == Run ? null : call.ReadTask(rest);
            problem = problem ?? call.ReadOptions(rest, workingDirectory) ?? (action == Run ? call.CheckRun() : null);
            if (problem != null) return null;
            if (action == Run) call.Task = Base64Url.Encode(PairCrypto.RandomBytes(TaskBytes));
            if (call.Out == null) call.Out = Path.Combine(Path.GetTempPath(), "pult-tasks", call.Task);
            return call;
        }

        public Dictionary<string, object> Message(long parts)
        {
            Dictionary<string, object> message = TaskQuestions.New("task", Task ?? "new");
            message["agent"] = Agent;
            message["parts"] = parts;
            message["timeout"] = (long)Timeout;
            if (Thread != null)
            {
                message["thread"] = Thread;
                return message;
            }
            message["folder"] = Folder;
            message["mode"] = Mode ?? "full";
            if (Title != null) message["title"] = Title;
            if (Model != null) message["model"] = Model;
            return message;
        }

        private string ReadTask(Queue<string> rest)
        {
            Task = rest.Count == 0 ? null : rest.Dequeue();
            return Base64Url.Decode(Task, TaskBytes) == null ? "task " + Action + " needs the task number printed by task run" : null;
        }

        private string ReadOptions(Queue<string> rest, string workingDirectory)
        {
            var seen = new HashSet<string>();
            while (rest.Count > 0)
            {
                string option = rest.Dequeue();
                if (!IsAllowed(option)) return "unexpected argument: " + option;
                if (rest.Count == 0) return option + " needs a value";
                if (!seen.Add(option)) return option + " is given twice";
                string problem = ReadOption(option, rest.Dequeue(), workingDirectory);
                if (problem != null) return problem;
            }
            return null;
        }

        private bool IsAllowed(string option)
        {
            switch (option)
            {
                case "--out":
                    return Action != Stop;
                case "--agent":
                case "--prompt-file":
                case "--cwd":
                case "--thread":
                case "--mode":
                case "--model":
                case "--title":
                case "--timeout":
                    return Action == Run;
                default:
                    return false;
            }
        }

        private string ReadOption(string option, string value, string workingDirectory)
        {
            switch (option)
            {
                case "--agent":
                    Agent = value;
                    return AgentCatalog.Find(value) == null ? "--agent must be one of " + AgentCatalog.Names : null;
                case "--prompt-file":
                    PromptFile = ControlCommand.ResolvePath(value, workingDirectory);
                    return PromptFile == null ? "--prompt-file is not a file path: " + value : null;
                case "--cwd":
                    Folder = ControlCommand.ResolvePath(value, workingDirectory);
                    return Folder == null ? "--cwd is not a folder path: " + value : null;
                case "--out":
                    Out = ControlCommand.ResolvePath(value, workingDirectory);
                    return Out == null ? "--out is not a folder path: " + value : null;
                case "--thread":
                    Thread = value;
                    return null;
                case "--mode":
                    Mode = value;
                    return null;
                case "--model":
                    Model = value;
                    return null;
                case "--title":
                    Title = value;
                    return null;
                default:
                    bool isNumber = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out Timeout);
                    return isNumber && Timeout >= 1 && Timeout <= TaskRules.MaxTimeout ? null : "--timeout must be a whole number 1-" + TaskRules.MaxTimeout;
            }
        }

        private string CheckRun()
        {
            if (Agent == null) return "task run needs --agent " + AgentCatalog.Names;
            if (PromptFile == null) return "task run needs --prompt-file";
            if ((Folder == null) == (Thread == null)) return "task run needs either --cwd or --thread";
            if (Thread != null && (Mode ?? Model ?? Title) != null) return "--mode, --model and --title are for a new thread, not for --thread";
            string problem = TaskRules.Check(Message(1), "pc");
            return problem == null ? null : "the task is not accepted: " + problem;
        }
    }
}
