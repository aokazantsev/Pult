using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class ThreadState
    {
        public const int RingSize = 200;

        public string Id;
        public string Title = ThreadTitle.Empty;
        public string Folder = ThreadTitle.Empty;
        public string Status = "unknown";
        public bool PcDialog;
        public string ErrorCode;
        public string ParentId;
        public string ForkTitle;
        public string ForkThreadId;
        public string TurnNote;
        public long NextSeq = 1;
        public long LastEventTicks;
        public IAgentThread Source;
        public readonly List<Dictionary<string, object>> Ring = new List<Dictionary<string, object>>();
        public readonly Dictionary<string, string> CallIds = new Dictionary<string, string>();
        public long PhoneSent;
        public string LastSentDescription;

        public long LastSeq
        {
            get { return NextSeq - 1; }
        }

        public static string NewId()
        {
            return Base64Url.Encode(PairCrypto.RandomBytes(16));
        }

        public Dictionary<string, object> ToStorage()
        {
            var map = new Dictionary<string, object>
            {
                { "id", Id },
                { "title", Title },
                { "folder", Folder },
                { "status", Status },
                { "pc_dialog", PcDialog },
                { "next_seq", NextSeq },
                { "last_event", LastEventTicks },
                { "ring", new List<object>(Ring) },
                { "call_ids", new Dictionary<string, object>(CallIds.ToDictionary(p => p.Key, p => (object)p.Value)) }
            };
            Put(map, "error", ErrorCode);
            Put(map, "parent", ParentId);
            Put(map, "fork_title", ForkTitle);
            Put(map, "fork_thread", ForkThreadId);
            Put(map, "turn_note", TurnNote);
            if (Source != null) Source.Save(map);
            return map;
        }

        public static ThreadState FromStorage(Dictionary<string, object> map)
        {
            string id = Json.String(map, "id");
            if (!StrictJson.IsIdentifier(id)) return null;
            var state = new ThreadState
            {
                Id = id,
                Title = Json.String(map, "title") ?? ThreadTitle.Empty,
                Folder = Json.String(map, "folder") ?? ThreadTitle.Empty,
                Status = Json.String(map, "status") ?? "unknown",
                PcDialog = Json.Bool(map, "pc_dialog"),
                ErrorCode = Json.String(map, "error"),
                ParentId = Json.String(map, "parent"),
                ForkTitle = Json.String(map, "fork_title"),
                ForkThreadId = Json.String(map, "fork_thread"),
                TurnNote = Json.String(map, "turn_note"),
                NextSeq = Math.Max(1, Json.Long(map, "next_seq", 1)),
                LastEventTicks = Json.Long(map, "last_event", 0)
            };
            foreach (object item in Json.Items(map, "ring"))
            {
                var entry = item as Dictionary<string, object>;
                if (entry != null) state.Ring.Add(entry);
            }
            Dictionary<string, object> calls = Json.Object(map, "call_ids");
            if (calls != null)
            {
                foreach (KeyValuePair<string, object> pair in calls)
                {
                    var value = pair.Value as string;
                    if (value != null) state.CallIds[pair.Key] = value;
                }
            }
            return state;
        }

        public static void Put(Dictionary<string, object> map, string key, string value)
        {
            if (value != null) map[key] = value;
        }
    }
}
