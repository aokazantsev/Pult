using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult.Tests
{
    internal sealed class FakeLink : IPluginLink
    {
        public readonly List<Dictionary<string, object>> Commands = new List<Dictionary<string, object>>();
        public Action<Dictionary<string, object>> Sending = command => { };
        public bool Closed;

        public void Send(Dictionary<string, object> command)
        {
            Commands.Add(command);
            Sending(command);
        }

        public void Close()
        {
            Closed = true;
        }

        public List<Dictionary<string, object>> Sent(string type)
        {
            return Commands.Where(c => Json.String(c, "type") == type).ToList();
        }
    }
}
