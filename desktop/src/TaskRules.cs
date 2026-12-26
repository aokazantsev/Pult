using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Pult
{
    internal static class TaskRules
    {
        private static readonly Regex Escape = new Regex(@"\\(?:u(?<extra>003c|003e|0026|0027|0085|2028|2029)|.)", RegexOptions.CultureInvariant);

        public const int MaxParts = 32;
        public const int MaxTimeout = 86400;
        public const int ErrorLimit = 64;
        public const int NoteLimit = 1000;
        public const int ModelLimit = 200;
        private const int KeyLimit = 200;
        private const int FolderLimit = 1000;
        private const int TitleLimit = 120;

        public static bool IsCommand(Dictionary<string, object> message)
        {
            switch (Json.String(message, "type"))
            {
                case "task_part":
                case "task":
                case "get_task":
                case "get_task_result":
                case "get_task_events":
                case "stop_task":
                    return true;
                default:
                    return false;
            }
        }

        public static string Check(Dictionary<string, object> message, string to)
        {
            if (to == "client" && Json.String(message, "type") == "hello") return MessageRules.Check(message, "phone");
            try
            {
                MessageRules.NoNulls(message);
                WellFormed(message);
                if (to == "pc" ? IsTooLarge(message) : MessageRules.Size(message) > MessageRules.MessageBytes) return "message too large";
                if (to == "pc" ? !IsCommand(message) : !IsAnswer(message)) return "not allowed";
                MessageRules.Ident(message, "task", true);
                if (to == "pc") CheckCommand(message);
                else CheckAnswer(message);
                return null;
            }
            catch (MessageRules.Rejected error)
            {
                return error.Message;
            }
        }

        private static bool IsTooLarge(Dictionary<string, object> message)
        {
            string plain = Escape.Replace(Json.Write(message), match => match.Groups["extra"].Success ? ((char)Convert.ToInt32(match.Groups["extra"].Value, 16)).ToString() : match.Value);
            return Encoding.UTF8.GetByteCount(plain) > MessageRules.MessageBytes;
        }

        public static bool IsAgentId(string text)
        {
            if (text.Length < 1 || text.Length > 32) return false;
            foreach (char c in text)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
            }
            return true;
        }

        public static void CheckTokens(Dictionary<string, object> message)
        {
            if (!message.ContainsKey("tokens")) return;
            Dictionary<string, object> tokens = Json.Object(message, "tokens");
            if (tokens == null) throw new MessageRules.Rejected("bad tokens");
            MessageRules.Int(tokens, "input", true, 0);
            MessageRules.Int(tokens, "output", true, 0);
        }

        private static bool IsAnswer(Dictionary<string, object> message)
        {
            switch (Json.String(message, "type"))
            {
                case "task_state":
                case "task_refused":
                case "task_result":
                case "task_events":
                    return true;
                default:
                    return false;
            }
        }

        private static void CheckCommand(Dictionary<string, object> message)
        {
            switch ((string)message["type"])
            {
                case "task_part":
                    if (MessageRules.Int(message, "part", true, 1) > MaxParts) throw new MessageRules.Rejected("bad part");
                    if (MessageRules.Text(message, "text", MessageRules.MessageBytes, true, false).Length == 0) throw new MessageRules.Rejected("empty part");
                    break;
                case "task":
                    CheckTask(message);
                    break;
                case "get_task_result":
                    MessageRules.Int(message, "part", true, 1);
                    break;
                case "get_task_events":
                    MessageRules.Int(message, "after", true, 0);
                    break;
            }
        }

        private static void CheckTask(Dictionary<string, object> message)
        {
            if (!IsAgentId(MessageRules.Text(message, "agent", 32, true, false))) throw new MessageRules.Rejected("bad agent");
            if (MessageRules.Int(message, "parts", true, 1) > MaxParts) throw new MessageRules.Rejected("too many parts");
            if (MessageRules.Int(message, "timeout", true, 1) > MaxTimeout) throw new MessageRules.Rejected("bad timeout");
            if (message.ContainsKey("thread"))
            {
                if (Array.Exists(new[] { "folder", "mode", "title", "model" }, message.ContainsKey)) throw new MessageRules.Rejected("bad continuation");
                CheckThread(message);
                return;
            }
            MessageRules.Text(message, "folder", FolderLimit, true, true);
            string mode = MessageRules.Text(message, "mode", ErrorLimit, true, false);
            if (mode != "full" && mode != "ask") throw new MessageRules.Rejected("bad mode");
            MessageRules.Text(message, "title", TitleLimit, false, true);
            MessageRules.Text(message, "model", ModelLimit, false, true);
        }

        private static void CheckAnswer(Dictionary<string, object> message)
        {
            switch ((string)message["type"])
            {
                case "task_state":
                    string state = MessageRules.Text(message, "state", ErrorLimit, true, false);
                    MessageRules.Int(message, "elapsed", state != "unknown", 0);
                    if (message.ContainsKey("thread")) CheckThread(message);
                    MessageRules.Text(message, "error", ErrorLimit, state == "failed", false);
                    MessageRules.Text(message, "message", NoteLimit, false, false);
                    break;
                case "task_refused":
                    MessageRules.Text(message, "reason", ErrorLimit, true, false);
                    MessageRules.Text(message, "message", NoteLimit, false, false);
                    break;
                case "task_result":
                    if (MessageRules.Int(message, "part", true, 1) > MessageRules.Int(message, "parts", true, 1)) throw new MessageRules.Rejected("part beyond parts");
                    MessageRules.Text(message, "text", MessageRules.MessageBytes, true, false);
                    CheckTokens(message);
                    MessageRules.Text(message, "model", ModelLimit, false, false);
                    MessageRules.Bool(message, "truncated", false);
                    break;
                case "task_events":
                    CheckEvents(message);
                    break;
            }
        }

        private static void CheckEvents(Dictionary<string, object> message)
        {
            long seq = MessageRules.Int(message, "after", true, 0);
            object[] entries = MessageRules.ArrayOf(message, "entries", true, MessageRules.Bool(message, "more", true) ? 1 : 0, -1);
            foreach (object item in entries)
            {
                MessageRules.CheckEntry(MessageRules.ObjectOf(item, "entry"));
                if (Json.Long((Dictionary<string, object>)item, "seq", 0) != ++seq) throw new MessageRules.Rejected("seq not contiguous");
            }
        }

        private static void CheckThread(Dictionary<string, object> message)
        {
            if (MessageRules.Text(message, "thread", KeyLimit, true, false).Length == 0) throw new MessageRules.Rejected("empty thread");
        }

        private static void WellFormed(object value)
        {
            var text = value as string;
            var map = value as Dictionary<string, object>;
            var list = value as System.Collections.IList;
            if (text != null && MessageRules.HasLoneSurrogate(text)) throw new MessageRules.Rejected("lone surrogate");
            if (map != null)
            {
                foreach (object item in map.Values) WellFormed(item);
            }
            else if (list != null)
            {
                foreach (object item in list) WellFormed(item);
            }
        }
    }
}
