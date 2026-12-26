using System.Collections.Generic;

namespace Pult
{
    internal static class PluginView
    {
        public static Dictionary<string, object> Entry(Dictionary<string, object> source, Dictionary<string, string> callIds, bool sentFromPhone)
        {
            long at = Json.Long(source, "at", 0);
            string text = Json.String(source, "text");
            switch (Json.String(source, "kind"))
            {
                case "user":
                    return FeedEntry.User(text, at, sentFromPhone ? Json.String(source, "send") : null);
                case "assistant":
                    return FeedEntry.Assistant(text, at);
                case "notice":
                    return FeedEntry.Notice(text, at);
                case "tool_call":
                    return FeedEntry.ToolCall(CallIds.Map(callIds, Json.String(source, "call")), Json.String(source, "tool"), Json.String(source, "summary"), Json.Value(source, "input"), at);
                case "tool_result":
                    return FeedEntry.ToolResult(CallIds.Map(callIds, Json.String(source, "call")), Json.String(source, "output"), Json.Bool(source, "error"), at);
                default:
                    return new Dictionary<string, object> { { "kind", "unrecognized" }, { "count", 1L }, { "at", at } };
            }
        }

        public static PluginCard Card(PluginRequest request, ThreadState thread)
        {
            bool choice = request.Kind == "choice";
            var message = new Dictionary<string, object>
            {
                { "type", choice ? "choice_request" : "permission_request" },
                { "request_id", PendingRequest.NewId() },
                { "thread", thread.Id },
                { "title", thread.Title },
                { "after_seq", thread.LastSeq }
            };
            string tool = Json.String(request.Message, "tool");
            if (choice)
            {
                message["answerable"] = true;
                message["questions"] = Questions(request.Message);
            }
            else
            {
                message["tool"] = MessageRules.Cut(tool, 64);
                message["summary"] = MessageRules.Cut(Json.String(request.Message, "summary"), ToolInputs.SummaryLimit);
                Dictionary<string, object> input = ToolInputs.Trim(Json.Value(request.Message, "input"));
                if (input != null) message["input"] = input;
                if (!request.ReasonAllowed) message["reason_allowed"] = false;
            }
            FeedLimits.Fit(message);
            string summary = choice ? ChoiceAnswers.Summary(message) : tool + ": " + (string)message["summary"];
            return new PluginCard(request, choice ? RequestKind.Choice : RequestKind.Permission, message, thread)
            {
                ToolName = tool,
                Summary = MessageRules.Cut(summary, Broker.OutcomeSummaryLimit)
            };
        }

        private static List<object> Questions(Dictionary<string, object> source)
        {
            var questions = new List<object>();
            foreach (Dictionary<string, object> item in Json.Items(source, "questions"))
            {
                var options = new List<object>();
                foreach (Dictionary<string, object> choice in Json.Items(item, "options"))
                {
                    var option = new Dictionary<string, object> { { "id", choice["id"] }, { "label", MessageRules.Cut(Json.String(choice, "label"), 100) } };
                    if (choice.ContainsKey("description")) option["description"] = MessageRules.Cut(Json.String(choice, "description"), 300);
                    options.Add(option);
                }
                var question = new Dictionary<string, object>
                {
                    { "id", item["id"] },
                    { "question", MessageRules.Cut(Json.String(item, "question"), 500) },
                    { "multi", item["multi"] },
                    { "other", item["other"] },
                    { "options", options }
                };
                if (item.ContainsKey("header")) question["header"] = MessageRules.Cut(Json.String(item, "header"), 50);
                questions.Add(question);
            }
            return questions;
        }
    }
}
