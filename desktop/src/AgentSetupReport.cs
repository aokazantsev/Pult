using System;
using System.Collections.Generic;
using System.IO;

namespace Pult
{
    internal sealed class AgentSetupReport
    {
        public AgentSetupState State;
        public string File;
        public string Problem;
        public bool Changed;

        public static AgentSetupReport Of(string home, string file, Action<AgentSetupReport> action)
        {
            var report = new AgentSetupReport { File = file, State = Directory.Exists(home) ? AgentSetupState.Disconnected : AgentSetupState.NotInstalled };
            try
            {
                action(report);
            }
            catch (IOException error)
            {
                report.Problem = error.Message;
            }
            catch (UnauthorizedAccessException error)
            {
                report.Problem = error.Message;
            }
            return report;
        }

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
