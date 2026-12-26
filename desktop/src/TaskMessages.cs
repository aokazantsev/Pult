using System.Collections.Generic;

namespace Pult
{
    internal static class TaskMessages
    {
        public static Dictionary<string, object> Unknown(string task)
        {
            Dictionary<string, object> message = New("task_state", task);
            message["state"] = "unknown";
            return message;
        }

        public static Dictionary<string, object> State(string task, string state, long elapsed, string thread, string error, string note)
        {
            Dictionary<string, object> message = New("task_state", task);
            message["state"] = state;
            message["elapsed"] = elapsed;
            ThreadState.Put(message, "thread", thread);
            ThreadState.Put(message, "error", error);
            ThreadState.Put(message, "message", note);
            return message;
        }

        public static Dictionary<string, object> Refused(string task, string reason, string note)
        {
            Dictionary<string, object> message = New("task_refused", task);
            message["reason"] = reason;
            ThreadState.Put(message, "message", note);
            return message;
        }

        public static Dictionary<string, object> Result(string task, long part, long parts, string text)
        {
            Dictionary<string, object> message = New("task_result", task);
            message["part"] = part;
            message["parts"] = parts;
            message["text"] = text;
            return message;
        }

        public static Dictionary<string, object> Events(string task, long after, List<object> entries, bool more)
        {
            Dictionary<string, object> message = New("task_events", task);
            message["after"] = after;
            message["entries"] = entries;
            message["more"] = more;
            return message;
        }

        private static Dictionary<string, object> New(string type, string task)
        {
            return new Dictionary<string, object> { { "type", type }, { "task", task } };
        }
    }
}
