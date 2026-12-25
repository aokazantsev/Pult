using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Pult.Tests
{
    internal sealed class PluginSocketRig : IDisposable
    {
        public const string Secret = "0123456789abcdef0123456789abcdef";
        public readonly PluginRig Rig = new PluginRig(true);
        public readonly int Port;
        private HookListener listener;

        public PluginSocketRig()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Listen();
        }

        private void Listen()
        {
            listener = new HookListener(Port, Secret, Rig.Broker.Claude(), new PluginServer(Secret, Rig.Agents, Rig.Limits));
            listener.Start();
            Until(() => listener.State == HookListenerState.Listening, "listening");
        }

        public FakePlugin Plugin(params object[] can)
        {
            return FakePlugin.Connected(Port, Secret, null, can);
        }

        public void Restart()
        {
            listener.Dispose();
            Rig.Broker.Stop();
            Rig.Restart();
            Listen();
        }

        public static void Until(Func<bool> done, string what)
        {
            DateTime limit = DateTime.UtcNow.AddSeconds(5);
            while (!done())
            {
                if (DateTime.UtcNow > limit) throw new Exception("did not happen: " + what);
                Thread.Sleep(5);
            }
        }

        public Dictionary<string, object> WaitPhone(string type, int count)
        {
            Until(() => Rig.Relay.Sent(type).Count >= count, type + " x" + count);
            return Rig.Relay.Sent(type)[count - 1];
        }

        public List<string> Texts()
        {
            return Rig.Feed().Select(e => Json.String(e, "text")).ToList();
        }

        public void Dispose()
        {
            listener.Dispose();
            Rig.Finish();
        }
    }
}
