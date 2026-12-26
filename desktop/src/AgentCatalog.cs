using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal static class AgentCatalog
    {
        public static readonly IList<IAgentSetup> All = new IAgentSetup[]
        {
            new DshSetup(DshSetup.DefaultHome, new PluginFiles(UserDataPaths.File("plugins"), "dsh", "dsh.mjs")),
            new OpenCodeSetup(OpenCodeSetup.DefaultHome, new PluginFiles(UserDataPaths.File("plugins"), "opencode", "opencode.mjs"))
        };

        public static IAgentSetup Find(string id)
        {
            return All.FirstOrDefault(s => s.Id == id);
        }

        public static string Names
        {
            get { return string.Join("|", All.Select(s => s.Id)); }
        }

        public static AgentSetupReport Apply(IAgentSetup setup, bool connect)
        {
            AgentSetupReport report = connect ? setup.Connect() : setup.Disconnect();
            if (report.Problem != null) AppLog.Append("agent " + setup.Id + ": " + (connect ? "not connected: " : "not disconnected: ") + report.Problem);
            else if (report.Changed) AppLog.Append("agent " + setup.Id + ": " + (connect ? "connected in " : "disconnected in ") + report.File);
            return report;
        }

        public static void Refresh(IEnumerable<IAgentSetup> setups)
        {
            foreach (IAgentSetup setup in setups)
            {
                if (setup.Look().State == AgentSetupState.Outdated) Apply(setup, true);
            }
        }

        public static List<Dictionary<string, object>> StatusView()
        {
            return All.Select(s => s.Look().Describe(s)).ToList();
        }
    }
}
