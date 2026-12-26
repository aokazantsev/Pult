using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class TaskFeed
    {
        public const string CutNotice = "лента задачи обрезана";
        private const int BatchSize = 50;

        private readonly TaskFiles files;
        private readonly string task;
        private readonly long since;
        private readonly long limit;
        private readonly HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> callIds = new Dictionary<string, string>();
        private readonly List<Dictionary<string, object>> held = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> pending = new List<Dictionary<string, object>>();
        private long bytes;
        private bool isFull;

        public TaskFeed(TaskFiles files, string task, long since, long limit)
        {
            this.files = files;
            this.task = task;
            this.since = since;
            this.limit = limit;
            foreach (Dictionary<string, object> line in files.ReopenFeed(task))
            {
                bytes += MessageRules.Size(line);
                isFull |= Json.Bool(line, "last");
                string key = Json.String(line, "key");
                if (key != null) keys.Add(key);
            }
        }

        public void Take(Dictionary<string, object> message)
        {
            string key = Json.String(message, "key");
            long at = Json.Long(message, "at", 0);
            if (at < since || !keys.Add(key)) return;
            Add(new Dictionary<string, object> { { "key", key }, { "entry", PluginView.Entry(message, callIds, false) } }, at);
        }

        public void Hold(Dictionary<string, object> message)
        {
            held.Add(message);
        }

        public void DropHeld()
        {
            held.Clear();
        }

        public void ShowHeld(bool isLost, long now)
        {
            if (isLost) Add(new Dictionary<string, object> { { "entry", FeedEntry.Notice(PluginAgents.LostFeedNotice, now) } }, now);
            foreach (Dictionary<string, object> message in held) Take(message);
            held.Clear();
            Flush();
        }

        public void Flush()
        {
            if (pending.Count == 0) return;
            files.AppendFeed(task, pending);
            pending.Clear();
        }

        private void Add(Dictionary<string, object> line, long at)
        {
            if (isFull) return;
            bytes += MessageRules.Size(line);
            if (bytes > limit)
            {
                isFull = true;
                line = new Dictionary<string, object> { { "entry", FeedEntry.Notice(CutNotice, at) }, { "last", true } };
            }
            pending.Add(line);
            if (pending.Count >= BatchSize) Flush();
        }
    }
}
