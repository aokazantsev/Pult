using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginCard : PendingRequest
    {
        public readonly PluginRequest Request;
        public Dictionary<string, object> Response;

        public PluginCard(PluginRequest request, RequestKind kind, Dictionary<string, object> message, ThreadState thread)
            : base(Json.String(message, "request_id"), kind, DateTime.MaxValue, message, thread)
        {
            Request = request;
        }
    }
}
