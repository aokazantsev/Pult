using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class ClientMessages : IRelayListener
    {
        private readonly IRelay relay;
        private readonly Func<Dictionary<string, object>, Dictionary<string, object>> answer;

        public ClientMessages(IRelay relay, Func<Dictionary<string, object>, Dictionary<string, object>> answer)
        {
            this.relay = relay;
            this.answer = answer;
        }

        public void OnRelayConnected()
        {
        }

        public void OnPhoneStreamChanged()
        {
        }

        public void OnPhoneMessage(Dictionary<string, object> inner)
        {
            Dictionary<string, object> reply = answer(inner);
            if (reply != null) relay.SendLive(reply);
        }
    }
}
