using System.Collections.Generic;

namespace Pult
{
    internal static class PluginCommands
    {
        public static string NewId()
        {
            return Base64Url.Encode(PairCrypto.RandomBytes(16));
        }

        public static Dictionary<string, object> Refused()
        {
            return new Dictionary<string, object> { { "type", "refused" } };
        }

        public static Dictionary<string, object> Challenge(string nonce, string mac)
        {
            return new Dictionary<string, object> { { "type", "challenge" }, { "nonce", nonce }, { "mac", mac } };
        }

        public static Dictionary<string, object> Decision(string id, string thread, string request, string decision, string reason)
        {
            Dictionary<string, object> command = Answer(id, thread, request);
            command["decision"] = decision;
            if (reason != null) command["reason"] = reason;
            return command;
        }

        public static Dictionary<string, object> Answers(string id, string thread, string request, object answers)
        {
            Dictionary<string, object> command = Answer(id, thread, request);
            command["answers"] = answers;
            return command;
        }

        public static Dictionary<string, object> Send(string id, string thread, string text)
        {
            Dictionary<string, object> command = ForThread("send", id, thread);
            command["text"] = text;
            return command;
        }

        public static Dictionary<string, object> Interrupt(string id, string thread)
        {
            return ForThread("interrupt", id, thread);
        }

        public static Dictionary<string, object> History(string id, string thread, long since)
        {
            Dictionary<string, object> command = ForThread("history", id, thread);
            command["since"] = since;
            return command;
        }

        public static Dictionary<string, object> Folders(string id)
        {
            return new Dictionary<string, object> { { "type", "folders" }, { "id", id } };
        }

        public static Dictionary<string, object> ForTask(string type, string id, string task, string thread)
        {
            var command = new Dictionary<string, object> { { "type", type }, { "id", id }, { "task", task } };
            ThreadState.Put(command, "thread", thread);
            return command;
        }

        private static Dictionary<string, object> Answer(string id, string thread, string request)
        {
            Dictionary<string, object> command = ForThread("answer", id, thread);
            command["request"] = request;
            return command;
        }

        private static Dictionary<string, object> ForThread(string type, string id, string thread)
        {
            return new Dictionary<string, object> { { "type", type }, { "id", id }, { "thread", thread } };
        }
    }
}
