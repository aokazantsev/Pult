namespace Pult
{
    internal static class ThreadTitle
    {
        public const string Empty = "…";

        public static string Pick(params string[] candidates)
        {
            foreach (string candidate in candidates)
            {
                if (candidate == null) continue;
                string line = candidate.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (line.Length == 0 || MessageRules.IsBlank(line)) continue;
                return MessageRules.Cut(line, 120);
            }
            return Empty;
        }
    }
}
