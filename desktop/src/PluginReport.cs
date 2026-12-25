using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginReport
    {
        public string Title;
        public string Folder;
        public string Parent;
        public string Status;
        public string Error;
        public long Order;
        public readonly Dictionary<string, Dictionary<string, object>> Requests = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);

        public void Apply(Dictionary<string, object> message, long order)
        {
            Title = Json.String(message, "title");
            Folder = Json.String(message, "folder");
            Parent = Json.String(message, "parent");
            Status = Json.String(message, "status");
            Error = Json.String(message, "error");
            Order = order;
        }
    }
}
