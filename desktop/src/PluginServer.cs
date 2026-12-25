using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;

namespace Pult
{
    internal sealed class PluginServer
    {
        private const int LoggedProblems = 20;

        private readonly string secret;
        private readonly PluginAgents agents;
        private readonly PluginLimits limits;

        public PluginServer(string secret, PluginAgents agents, PluginLimits limits)
        {
            this.secret = secret;
            this.agents = agents;
            this.limits = limits;
        }

        public void Serve(Socket socket, LineSocket line, byte[] first)
        {
            var handshake = new PluginHandshake(secret, Base64Url.Encode(PairCrypto.RandomBytes(32)));
            PluginMessage message = PluginRules.Read(first);
            while (true)
            {
                Dictionary<string, object> answer = handshake.Next(message);
                if (answer != null) line.WriteLine(Json.Write(answer), limits.HandshakeMs);
                if (handshake.State != PluginHandshakeState.Hello) break;
                byte[] next = line.ReadBytes(limits.HandshakeMs, PluginRules.LineBytes);
                if (next == null) return;
                message = PluginRules.Read(next);
            }
            if (handshake.State != PluginHandshakeState.Connected)
            {
                AppLog.Append("plugin rejected: " + handshake.Problem);
                return;
            }
            Converse(new PluginPeer(message.Body, new PluginLink(socket, line, limits.QueueBytes)), line);
        }

        private void Converse(PluginPeer peer, LineSocket line)
        {
            if (!agents.Open(peer))
            {
                peer.Link.Close();
                return;
            }
            int problems = 0;
            try
            {
                while (true)
                {
                    byte[] bytes = line.ReadBytes(Timeout.Infinite, PluginRules.LineBytes);
                    if (bytes == null) return;
                    PluginMessage message = PluginRules.Read(bytes);
                    string problem = message.Verdict == PluginVerdict.Accepted ? agents.Receive(peer, message.Body) : message.Problem;
                    if (problem != null && message.Type != null && problems++ < LoggedProblems) AppLog.Append("plugin " + peer.Agent + ": message skipped: " + problem);
                    if (message.Verdict != PluginVerdict.Closes) continue;
                    AppLog.Append("plugin " + peer.Agent + " broke the channel: " + problem);
                    return;
                }
            }
            finally
            {
                peer.Link.Close();
                agents.Close(peer);
            }
        }
    }
}
