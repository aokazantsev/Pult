using System;
using System.Collections.Generic;

namespace Pult
{
    internal class PendingRequest
    {
        public readonly string Id;
        public readonly RequestKind Kind;
        public readonly DateTime DeadlineUtc;
        public readonly Dictionary<string, object> Message;
        public readonly ThreadState Thread;

        public bool Released;
        public bool Handed;
        public bool Ghost;
        public bool NotifyPhone = true;
        public string Outcome;
        public string Cause;
        public string Summary;
        public string ToolName;

        public PendingRequest(string id, RequestKind kind, DateTime deadlineUtc, Dictionary<string, object> message, ThreadState thread)
        {
            Id = id;
            Kind = kind;
            DeadlineUtc = deadlineUtc;
            Message = message;
            Thread = thread;
        }

        public IAgent Agent
        {
            get { return Thread.Source.Agent; }
        }

        public string KindName
        {
            get { return Kind == RequestKind.Permission ? "permission" : Kind == RequestKind.Choice ? "choice" : "text"; }
        }

        public static string NewId()
        {
            return "r-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }
    }
}
