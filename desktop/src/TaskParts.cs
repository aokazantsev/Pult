using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class TaskParts
    {
        private const int KeepSeconds = 600;
        private const int MaxSets = 8;

        private readonly Dictionary<string, SortedDictionary<long, string>> texts = new Dictionary<string, SortedDictionary<long, string>>(StringComparer.Ordinal);
        private readonly List<KeyValuePair<string, long>> order = new List<KeyValuePair<string, long>>();

        public void Take(string task, long part, string text, long now)
        {
            if (!texts.ContainsKey(task)) texts[task] = new SortedDictionary<long, string>();
            texts[task][part] = text;
            order.RemoveAll(o => o.Key == task);
            order.Add(new KeyValuePair<string, long>(task, now));
            if (order.Count > MaxSets) Forget(order[0].Key);
        }

        public string Join(string task, long parts)
        {
            SortedDictionary<long, string> kept;
            if (!texts.TryGetValue(task, out kept)) return null;
            List<string> wanted = kept.Where(p => p.Key <= parts).Select(p => p.Value).ToList();
            if (wanted.Count < parts) return null;
            Forget(task);
            return string.Concat(wanted);
        }

        public void Tick(long now)
        {
            foreach (KeyValuePair<string, long> old in order.Where(o => now >= o.Value + KeepSeconds).ToList()) Forget(old.Key);
        }

        private void Forget(string task)
        {
            texts.Remove(task);
            order.RemoveAll(o => o.Key == task);
        }
    }
}
