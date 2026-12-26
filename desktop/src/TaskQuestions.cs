using System.Collections.Generic;

namespace Pult
{
    internal static class TaskQuestions
    {
        public const string NotEnoughParts = "parts";

        public static Dictionary<string, object> Part(string task, long part, string text)
        {
            Dictionary<string, object> message = New("task_part", task);
            message["part"] = part;
            message["text"] = text;
            return message;
        }

        public static Dictionary<string, object> State(string task)
        {
            return New("get_task", task);
        }

        public static Dictionary<string, object> Stop(string task)
        {
            return New("stop_task", task);
        }

        public static Dictionary<string, object> Result(string task, long part)
        {
            Dictionary<string, object> message = New("get_task_result", task);
            message["part"] = part;
            return message;
        }

        public static Dictionary<string, object> Events(string task, long after)
        {
            Dictionary<string, object> message = New("get_task_events", task);
            message["after"] = after;
            return message;
        }

        public static Dictionary<string, object> New(string type, string task)
        {
            return new Dictionary<string, object> { { "type", type }, { "task", task } };
        }

        public static bool Fits(Dictionary<string, object> question, Dictionary<string, object> answer)
        {
            if (TaskRules.Check(answer, "client") != null || Json.String(answer, "task") != Json.String(question, "task")) return false;
            string asked = Json.String(question, "type");
            bool isContent = asked == "get_task_result" || asked == "get_task_events";
            switch (Json.String(answer, "type"))
            {
                case "task_refused":
                    return Json.String(answer, "reason") != NotEnoughParts || asked == "task";
                case "task_state":
                    return !isContent || Json.String(answer, "state") == "unknown";
                case "task_result":
                    return asked == "get_task_result" && Json.Long(answer, "part", 0) == Json.Long(question, "part", -1);
                case "task_events":
                    return asked == "get_task_events" && Json.Long(answer, "after", 0) == Json.Long(question, "after", -1);
                default:
                    return false;
            }
        }
    }
}
