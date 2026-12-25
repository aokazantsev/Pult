using System;
using System.Collections.Generic;

namespace Pult
{
    internal static class FeedEntry
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long Seconds(DateTime utc)
        {
            return (long)(utc - Epoch).TotalSeconds;
        }

        public static Dictionary<string, object> User(string text, long at, string phoneRequestId)
        {
            var entry = New("user", at);
            SetText(entry, "text", text, FeedLimits.TextLimit);
            if (phoneRequestId != null)
            {
                entry["via"] = "phone";
                entry["request_id"] = phoneRequestId;
            }
            return Finish(entry);
        }

        public static Dictionary<string, object> Assistant(string text, long at)
        {
            var entry = New("assistant", at);
            SetText(entry, "text", text, FeedLimits.TextLimit);
            return Finish(entry);
        }

        public static Dictionary<string, object> Notice(string text, long at)
        {
            var entry = New("notice", at);
            SetText(entry, "text", text, FeedLimits.NoticeLimit);
            return entry;
        }

        public static Dictionary<string, object> ToolCall(string call, string tool, string summary, object input, long at)
        {
            var entry = New("tool_call", at);
            entry["call"] = call;
            SetText(entry, "tool", tool, 64);
            SetText(entry, "summary", summary, ToolInputs.SummaryLimit);
            bool cut;
            Dictionary<string, object> trimmed = ToolInputs.Trim(input, out cut);
            if (trimmed != null) entry["input"] = trimmed;
            if (cut) entry["truncated"] = true;
            return Finish(entry);
        }

        public static Dictionary<string, object> ToolResult(string call, string output, bool error, long at)
        {
            var entry = New("tool_result", at);
            entry["call"] = call;
            entry["error"] = error;
            SetText(entry, "output", output, FeedLimits.OutputLimit);
            return Finish(entry);
        }

        public static void SetText(Dictionary<string, object> entry, string field, string text, int limit)
        {
            string cut = MessageRules.Cut(text, limit);
            entry[field] = cut;
            if (cut != text) entry["truncated"] = true;
        }

        public static Dictionary<string, object> Finish(Dictionary<string, object> entry)
        {
            FeedLimits.Fit(entry);
            return entry;
        }

        private static Dictionary<string, object> New(string kind, long at)
        {
            return new Dictionary<string, object> { { "kind", kind }, { "at", at } };
        }
    }
}
