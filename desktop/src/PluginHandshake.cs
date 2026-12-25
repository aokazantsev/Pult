using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginHandshake
    {
        private readonly string secret;
        private readonly string pultNonce;
        private string pluginNonce;

        public PluginHandshake(string secret, string pultNonce)
        {
            this.secret = secret;
            this.pultNonce = pultNonce;
        }

        public PluginHandshakeState State { get; private set; }

        public string Problem { get; private set; }

        public Dictionary<string, object> Next(PluginMessage message)
        {
            if (message.Verdict != PluginVerdict.Accepted) return Close(message.Problem);
            if (message.Type != (State == PluginHandshakeState.Connect ? "connect" : "hello")) return Close("unexpected " + message.Type);
            if (State == PluginHandshakeState.Connect) return Challenge(message.Body);
            if (!HookSecret.Matches(PluginMac.Compute(secret, PluginMac.PluginRole, pluginNonce, pultNonce), Json.String(message.Body, "mac"))) return Close("wrong mac");
            State = PluginHandshakeState.Connected;
            return null;
        }

        private Dictionary<string, object> Challenge(Dictionary<string, object> connect)
        {
            long version = Json.Long(connect, "v", 0);
            if (version != PluginRules.Version)
            {
                State = PluginHandshakeState.Refused;
                Problem = "channel version " + version;
                return PluginCommands.Refused();
            }
            pluginNonce = Json.String(connect, "nonce");
            State = PluginHandshakeState.Hello;
            return PluginCommands.Challenge(pultNonce, PluginMac.Compute(secret, PluginMac.PultRole, pluginNonce, pultNonce));
        }

        private Dictionary<string, object> Close(string problem)
        {
            State = PluginHandshakeState.Closed;
            Problem = problem;
            return null;
        }
    }
}
