using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class HookRequest : PendingRequest
    {
        public readonly string SessionId;
        public readonly string ToolInputKey;
        public readonly object ToolInput;
        public readonly TranscriptCursor Transcript;
        public readonly int InterruptionsBefore;
        public string Output;

        public HookRequest(string id, RequestKind kind, HookEvent hookEvent, DateTime deadlineUtc, Dictionary<string, object> message, ThreadState thread)
            : base(id, kind, deadlineUtc, message, thread)
        {
            SessionId = hookEvent.SessionId;
            ToolName = hookEvent.ToolName;
            ToolInputKey = kind != RequestKind.Text ? hookEvent.ToolInputKey : null;
            ToolInput = hookEvent.ToolInput;
            Transcript = TranscriptCursor.AtEnd(hookEvent.TranscriptPath);
            InterruptionsBefore = hookEvent.InterruptionsBefore;
        }

        public bool Interrupted
        {
            get { return ClaudeThread.Of(Thread).Interruptions != InterruptionsBefore; }
        }
    }
}
