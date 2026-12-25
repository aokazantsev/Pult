using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginRequest
    {
        public readonly string Key;
        public readonly Dictionary<string, object> Message;
        public PluginCard Card;
        public bool Unconfirmed;
        public bool Refused;

        public PluginRequest(string key, Dictionary<string, object> message)
        {
            Key = key;
            Message = message;
        }

        public bool InDoubt
        {
            get { return Unconfirmed || (Card != null && Card.Handed); }
        }

        public string Kind
        {
            get { return Json.String(Message, "kind"); }
        }

        public bool ReasonAllowed
        {
            get { return !Message.ContainsKey("reason_allowed") || Json.Bool(Message, "reason_allowed"); }
        }
    }
}
