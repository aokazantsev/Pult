using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginMessage
    {
        public readonly PluginVerdict Verdict;
        public readonly string Problem;
        public readonly Dictionary<string, object> Body;

        public PluginMessage(PluginVerdict verdict, string problem, Dictionary<string, object> body)
        {
            Verdict = verdict;
            Problem = problem;
            Body = body;
        }

        public string Type
        {
            get { return Json.String(Body, "type"); }
        }
    }
}
