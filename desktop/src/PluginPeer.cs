using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class PluginPeer
    {
        public const string CanSend = "send";
        public const string CanInterrupt = "interrupt";
        public const string CanCreateTasks = "create";

        public readonly IPluginLink Link;
        public readonly string Agent;
        public readonly string Name;
        public readonly string AgentVersion;
        public readonly string PluginVersion;
        public readonly string Folder;
        public readonly List<string> Can;
        public readonly bool CanCreate;
        public readonly Dictionary<string, PluginReport> Reports = new Dictionary<string, PluginReport>(StringComparer.Ordinal);
        public readonly Dictionary<string, PluginWait> Waits = new Dictionary<string, PluginWait>(StringComparer.Ordinal);
        public bool Synced;

        public PluginPeer(Dictionary<string, object> hello, IPluginLink link)
        {
            Link = link;
            Agent = Json.String(hello, "agent");
            Name = MessageRules.Cut(Json.String(hello, "name"), 40);
            AgentVersion = Json.String(hello, "agent_version");
            PluginVersion = Json.String(hello, "plugin_version");
            Folder = Json.String(hello, "folder");
            CanCreate = Json.Items(hello, "can").Contains(CanCreateTasks);
            Can = Json.Items(hello, "can").Cast<string>().Where(c => c == CanSend || c == CanInterrupt).ToList();
        }

        public void Ask(string id, Dictionary<string, object> command, PluginWait wait)
        {
            Waits[id] = wait;
            Link.Send(command);
        }

        public PluginReport ReportOf(string thread)
        {
            PluginReport report;
            return Reports.TryGetValue(thread, out report) ? report : null;
        }

        public bool Covers(string agent, string folder)
        {
            return Agent == agent && (Folder == null || string.Equals(FolderMembership.Normalize(Folder), FolderMembership.Normalize(folder), StringComparison.OrdinalIgnoreCase));
        }
    }
}
