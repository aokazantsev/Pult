using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;

namespace Pult
{
    internal static class PluginRules
    {
        public const int LineBytes = 1024 * 1024;
        public const int Version = 1;
        private const int MaxDepth = 32;
        private const int StringLimit = 16000;
        private const int KeyLimit = 200;
        private const int MaxFolders = 50;
        private const int NonceLength = 43;
        private static readonly string[] ResultStates = { "working", "done", "error", "stopped" };
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private sealed class Rejected : Exception
        {
            public Rejected(string reason)
                : base(reason)
            {
            }
        }

        public static PluginMessage Read(byte[] line)
        {
            if (line.Length + 1 > LineBytes) return Closes("line too long");
            Dictionary<string, object> body;
            try
            {
                body = StrictJson.TryParseObject(Utf8.GetString(line));
            }
            catch (DecoderFallbackException)
            {
                return Closes("not utf-8");
            }
            if (body == null) return Closes("not json");
            string type = Json.String(body, "type");
            if (type == null) return Closes("no type");
            if (Depth(body) > MaxDepth) return Closes("too deep");
            bool handshake = type == "connect" || type == "hello";
            try
            {
                if (!Known(type)) return new PluginMessage(PluginVerdict.Skipped, "unknown type", body);
                CheckStrings(body, false);
                Check(type, body);
                return new PluginMessage(PluginVerdict.Accepted, null, body);
            }
            catch (Rejected error)
            {
                return handshake ? Closes(type + ": " + error.Message) : new PluginMessage(PluginVerdict.Skipped, type + ": " + error.Message, body);
            }
        }

        public static string ReplyProblem(Dictionary<string, object> reply, string command)
        {
            if (reply.ContainsKey("error")) return null;
            try
            {
                if (command == "create") Key(reply, "thread", true);
                if (command == "result") CheckResult(reply);
                return null;
            }
            catch (Rejected error)
            {
                return error.Message;
            }
            catch (MessageRules.Rejected error)
            {
                return error.Message;
            }
        }

        private static void CheckResult(Dictionary<string, object> reply)
        {
            string state = Text(reply, "state", true);
            if (Array.IndexOf(ResultStates, state) < 0) throw new Rejected("bad state");
            Strings(reply, "text", state != "working");
            Bool(reply, "truncated", false);
            TaskRules.CheckTokens(reply);
            MessageRules.Text(reply, "model", TaskRules.ModelLimit, false, false);
            foreach (string name in new[] { "turn_error", "turn_message" })
            {
                if (Text(reply, name, false) != null && state != "error") throw new Rejected(name + " without state error");
            }
        }

        private static PluginMessage Closes(string problem)
        {
            return new PluginMessage(PluginVerdict.Closes, problem, null);
        }

        private static bool Known(string type)
        {
            switch (type)
            {
                case "connect":
                case "hello":
                case "thread":
                case "entry":
                case "request":
                case "request_closed":
                case "synced":
                case "reply":
                    return true;
                default:
                    return false;
            }
        }

        private static void Check(string type, Dictionary<string, object> body)
        {
            switch (type)
            {
                case "connect":
                    Whole(body, "v");
                    Nonce(body, "nonce");
                    break;
                case "hello":
                    CheckHello(body);
                    break;
                case "thread":
                    CheckThread(body);
                    break;
                case "entry":
                    CheckEntry(body);
                    break;
                case "request":
                    CheckRequest(body);
                    break;
                case "request_closed":
                    Key(body, "thread", true);
                    Key(body, "request", true);
                    break;
                case "reply":
                    Ident(body, "id", true);
                    Text(body, "error", false);
                    Text(body, "message", false);
                    object[] folders = Strings(body, "folders", false);
                    if (folders != null && folders.Length > MaxFolders) throw new Rejected("too many folders");
                    break;
            }
        }

        private static void CheckHello(Dictionary<string, object> body)
        {
            Nonce(body, "mac");
            if (!TaskRules.IsAgentId(Text(body, "agent", true))) throw new Rejected("bad agent");
            NonEmpty(body, "name");
            Text(body, "agent_version", true);
            Text(body, "plugin_version", true);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (object item in Strings(body, "can", true))
            {
                if (!seen.Add((string)item)) throw new Rejected("repeated can");
            }
            if (body.ContainsKey("folder")) NonEmpty(body, "folder");
        }

        private static void CheckThread(Dictionary<string, object> body)
        {
            Key(body, "thread", true);
            Text(body, "title", false);
            NonEmpty(body, "folder");
            Key(body, "parent", false);
            string status = Text(body, "status", true);
            if (status != "working" && status != "done" && status != "error") throw new Rejected("bad status");
            if (Text(body, "error", false) != null && status != "error") throw new Rejected("error without status error");
        }

        private static void CheckEntry(Dictionary<string, object> body)
        {
            Key(body, "thread", true);
            Key(body, "key", true);
            Whole(body, "at");
            Ident(body, "history", false);
            switch (Text(body, "kind", true))
            {
                case "user":
                    NonEmpty(body, "text");
                    Ident(body, "send", false);
                    break;
                case "assistant":
                case "notice":
                    NonEmpty(body, "text");
                    break;
                case "tool_call":
                    Key(body, "call", true);
                    CheckTool(body);
                    break;
                case "tool_result":
                    Key(body, "call", true);
                    Text(body, "output", true);
                    Bool(body, "error", true);
                    break;
            }
        }

        private static void CheckRequest(Dictionary<string, object> body)
        {
            Key(body, "thread", true);
            Key(body, "request", true);
            string kind = Text(body, "kind", true);
            if (kind == "permission")
            {
                CheckTool(body);
                Bool(body, "reason_allowed", false);
            }
            if (kind == "choice") CheckQuestions(body);
        }

        private static void CheckTool(Dictionary<string, object> body)
        {
            Text(body, "tool", true);
            Text(body, "summary", true);
            if (body.ContainsKey("input") && Json.Object(body, "input") == null) throw new Rejected("bad type of input");
        }

        private static void CheckQuestions(Dictionary<string, object> body)
        {
            var questionIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (object item in Objects(body, "questions", 4))
            {
                var question = (Dictionary<string, object>)item;
                if (!questionIds.Add(Ident(question, "id", true))) throw new Rejected("repeated question id");
                Text(question, "header", false);
                Text(question, "question", true);
                Bool(question, "multi", true);
                Bool(question, "other", true);
                var optionIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (object optionItem in Objects(question, "options", 8))
                {
                    var option = (Dictionary<string, object>)optionItem;
                    if (!optionIds.Add(Ident(option, "id", true))) throw new Rejected("repeated option id");
                    Text(option, "label", true);
                    Text(option, "description", false);
                }
            }
        }

        private static int Depth(object root)
        {
            int level = 0;
            var layer = new List<object> { root };
            while (true)
            {
                var next = new List<object>();
                bool nested = false;
                foreach (object item in layer)
                {
                    var map = item as Dictionary<string, object>;
                    var list = item as object[];
                    if (map == null && list == null) continue;
                    nested = true;
                    next.AddRange(map != null ? map.Values : (IEnumerable<object>)list);
                }
                if (!nested) return level;
                level++;
                layer = next;
            }
        }

        private static void CheckStrings(object value, bool insideInput)
        {
            var text = value as string;
            var map = value as Dictionary<string, object>;
            var list = value as object[];
            if (text != null)
            {
                if (MessageRules.Length(text) > StringLimit) throw new Rejected("string too long");
                if (MessageRules.HasLoneSurrogate(text)) throw new Rejected("lone surrogate");
            }
            else if (map != null)
            {
                foreach (KeyValuePair<string, object> pair in map)
                {
                    CheckStrings(pair.Key, false);
                    CheckStrings(pair.Value, insideInput || pair.Key == "input");
                }
            }
            else if (list != null)
            {
                foreach (object item in list) CheckStrings(item, insideInput);
            }
            else if (value == null && !insideInput)
            {
                throw new Rejected("null");
            }
        }

        private static string Text(Dictionary<string, object> body, string key, bool required)
        {
            if (!body.ContainsKey(key))
            {
                if (required) throw new Rejected("missing " + key);
                return null;
            }
            var text = body[key] as string;
            if (text == null) throw new Rejected("bad type of " + key);
            return text;
        }

        private static void NonEmpty(Dictionary<string, object> body, string key)
        {
            if (MessageRules.IsBlank(Text(body, key, true))) throw new Rejected("empty " + key);
        }

        private static void Key(Dictionary<string, object> body, string key, bool required)
        {
            string text = Text(body, key, required);
            if (text != null && (text.Length == 0 || MessageRules.Length(text) > KeyLimit)) throw new Rejected("bad key " + key);
        }

        private static string Ident(Dictionary<string, object> body, string key, bool required)
        {
            string text = Text(body, key, required);
            if (text != null && !StrictJson.IsIdentifier(text)) throw new Rejected("bad " + key);
            return text;
        }

        private static void Nonce(Dictionary<string, object> body, string key)
        {
            if (Ident(body, key, true).Length != NonceLength) throw new Rejected("bad " + key);
        }

        private static void Whole(Dictionary<string, object> body, string key)
        {
            if (!body.ContainsKey(key)) throw new Rejected("missing " + key);
            if (!StrictJson.IsSafeInteger(body[key])) throw new Rejected("bad " + key);
        }

        private static void Bool(Dictionary<string, object> body, string key, bool required)
        {
            if (!body.ContainsKey(key))
            {
                if (required) throw new Rejected("missing " + key);
                return;
            }
            if (!(body[key] is bool)) throw new Rejected("bad type of " + key);
        }

        private static object[] Strings(Dictionary<string, object> body, string key, bool required)
        {
            if (!body.ContainsKey(key) && !required) return null;
            var list = Json.Value(body, key) as object[];
            if (list == null || Array.Exists(list, item => !(item is string))) throw new Rejected("bad " + key);
            return list;
        }

        private static IEnumerable Objects(Dictionary<string, object> body, string key, int maximum)
        {
            var list = Json.Value(body, key) as object[];
            if (list == null || list.Length < 1 || list.Length > maximum || Array.Exists(list, item => !(item is Dictionary<string, object>))) throw new Rejected("bad " + key);
            return list;
        }
    }
}
