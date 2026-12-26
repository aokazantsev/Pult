using System.Collections.Generic;

namespace Pult
{
    internal sealed class TaskExit
    {
        public const string Path = "path";
        public const string Unknown = "unknown";

        public readonly string Status;
        public readonly int Code;
        public readonly string Reason;

        private TaskExit(string status, int code, string reason)
        {
            Status = status;
            Code = code;
            Reason = reason;
        }

        public bool HasContent
        {
            get { return IsEnd(Status); }
        }

        public static TaskExit Usage()
        {
            return new TaskExit("usage", 2, null);
        }

        public static TaskExit Lost()
        {
            return new TaskExit("lost", 4, null);
        }

        public static TaskExit NoAnswer(bool couldBegin)
        {
            return couldBegin ? Lost() : new TaskExit("not_started", 3, Path);
        }

        public static TaskExit Of(string action, Dictionary<string, object> answer, bool accepted)
        {
            bool stops = action == TaskCall.Stop;
            if (Json.String(answer, "type") == "task_refused") return Refused(Json.String(answer, "reason"), stops);
            string state = Json.String(answer, "state");
            if (state == Unknown)
            {
                if (action != TaskCall.Run) return new TaskExit("refused", 2, Unknown);
                return accepted ? Lost() : new TaskExit("not_started", 3, Unknown);
            }
            if (IsEnd(state)) return new TaskExit(state, stops || state == "done" ? 0 : 1, null);
            return stops ? new TaskExit("running", 1, null) : null;
        }

        private static TaskExit Refused(string reason, bool stops)
        {
            bool isElsewhere = reason == "no_agent" || reason == "unsupported" || reason == "create_failed";
            return new TaskExit(isElsewhere ? "not_started" : "refused", stops ? 0 : isElsewhere ? 3 : 2, reason);
        }

        private static bool IsEnd(string state)
        {
            return state == "done" || state == "failed" || state == "timeout" || state == "stopped";
        }
    }
}
