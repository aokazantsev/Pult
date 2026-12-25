using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Pult
{
    internal static class ChoiceAnswers
    {
        public static string Summary(Dictionary<string, object> request)
        {
            var first = (Dictionary<string, object>)Json.Items(request, "questions").First();
            return MessageRules.Cut((string)first["question"], Broker.OutcomeSummaryLimit);
        }

        public static string Validate(Dictionary<string, object> request, Dictionary<string, object> response)
        {
            if (!Json.Bool(request, "answerable")) return "not answerable";
            var questions = new Dictionary<string, Dictionary<string, object>>();
            foreach (object item in Json.Items(request, "questions")) questions[Json.String((Dictionary<string, object>)item, "id")] = (Dictionary<string, object>)item;
            var answered = new HashSet<string>();
            foreach (object item in Json.Items(response, "answers"))
            {
                var answer = (Dictionary<string, object>)item;
                string questionId = Json.String(answer, "question");
                Dictionary<string, object> question;
                if (!questions.TryGetValue(questionId, out question) || !answered.Add(questionId)) return "unknown or repeated question";
                var options = new HashSet<string>();
                foreach (object option in Json.Items(question, "options")) options.Add(Json.String((Dictionary<string, object>)option, "id"));
                var selected = new List<string>();
                foreach (object id in Json.Items(answer, "selected")) selected.Add((string)id);
                if (new HashSet<string>(selected).Count != selected.Count) return "bad selection";
                foreach (string id in selected)
                {
                    if (!options.Contains(id)) return "bad selection";
                }
                string other = Json.String(answer, "other");
                bool hasOther = answer.ContainsKey("other");
                if (hasOther && (other == null || !Json.Bool(question, "other") || MessageRules.IsBlank(other))) return "bad other";
                if (Json.Bool(question, "multi"))
                {
                    if (selected.Count == 0 && !hasOther) return "empty multi answer";
                }
                else if (!((selected.Count == 1 && !hasOther) || (selected.Count == 0 && hasOther)))
                {
                    return "single answer must be one option or other";
                }
            }
            if (answered.Count != questions.Count) return "not every question answered";
            return null;
        }

        public static Dictionary<string, object> UpdatedInput(Dictionary<string, object> toolInput, Dictionary<string, object> request, Dictionary<string, object> response)
        {
            var original = new List<object>(Json.Items(toolInput, "questions"));
            var byQuestion = new Dictionary<string, Dictionary<string, object>>();
            foreach (object item in Json.Items(response, "answers")) byQuestion[Json.String((Dictionary<string, object>)item, "question")] = (Dictionary<string, object>)item;
            var answers = new Dictionary<string, object>();
            int number = 0;
            foreach (object item in Json.Items(request, "questions"))
            {
                var question = (Dictionary<string, object>)item;
                var source = (Dictionary<string, object>)original[number++];
                var sourceOptions = new List<object>(Json.Items(source, "options"));
                Dictionary<string, object> answer = byQuestion[Json.String(question, "id")];
                var labels = new Dictionary<string, string>();
                int optionNumber = 0;
                foreach (object option in Json.Items(question, "options"))
                {
                    labels[Json.String((Dictionary<string, object>)option, "id")] = Json.String((Dictionary<string, object>)sourceOptions[optionNumber++], "label");
                }
                var parts = new List<string>();
                foreach (object id in Json.Items(answer, "selected")) parts.Add(labels[(string)id]);
                string other = Json.String(answer, "other");
                if (other != null) parts.Add(other.Trim());
                answers[Json.String(source, "question")] = string.Join(", ", parts.ToArray());
            }
            var updated = new Dictionary<string, object>(toolInput);
            updated["answers"] = answers;
            return updated;
        }
    }
}
