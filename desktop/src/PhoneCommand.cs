using System.Collections.Generic;

namespace Pult
{
    internal sealed class PhoneCommand
    {
        public const string Send = "send";
        public const string Interrupt = "interrupt";

        public readonly string Id;
        public readonly string Kind;
        public readonly string ThreadId;
        public readonly long AfterSeq;
        public readonly string Summary;
        public ThreadState Thread;
        public string Text;
        public bool Passed;
        public string Outcome;

        public PhoneCommand(string id, string kind, string threadId, long afterSeq, string summary)
        {
            Id = id;
            Kind = kind;
            ThreadId = threadId;
            AfterSeq = afterSeq;
            Summary = summary;
        }

        public Dictionary<string, object> ToStorage()
        {
            var map = new Dictionary<string, object> { { "id", Id }, { "kind", Kind }, { "thread", ThreadId }, { "after_seq", AfterSeq }, { "summary", Summary }, { "passed", Passed } };
            ThreadState.Put(map, "outcome", Outcome);
            return map;
        }

        public static PhoneCommand FromStorage(Dictionary<string, object> map)
        {
            string id = Json.String(map, "id");
            if (!StrictJson.IsIdentifier(id)) return null;
            return new PhoneCommand(id, Json.String(map, "kind"), Json.String(map, "thread"), Json.Long(map, "after_seq", 0), Json.String(map, "summary") ?? "")
            {
                Passed = Json.Bool(map, "passed"),
                Outcome = Json.String(map, "outcome")
            };
        }
    }
}
