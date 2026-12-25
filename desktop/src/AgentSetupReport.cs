using System.Collections.Generic;

namespace Pult
{
    internal sealed class AgentSetupReport
    {
        public AgentSetupState State;
        public string File;
        public string Problem;
        public bool Changed;

        public Dictionary<string, object> Describe(IAgentSetup setup)
        {
            return new Dictionary<string, object>
            {
                { "agent", setup.Id },
                { "name", setup.Name },
                { "state", StateName() },
                { "file", File },
                { "problem", Problem }
            };
        }

        private string StateName()
        {
            switch (State)
            {
                case AgentSetupState.Connected: return "connected";
                case AgentSetupState.Outdated: return "outdated";
                case AgentSetupState.Disconnected: return "disconnected";
                default: return "not_installed";
            }
        }
    }
}
