using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class PluginThread : IAgentThread
    {
        private readonly IAgent agent;

        public readonly string AgentId;
        public readonly string Key;
        public string Name;
        public string FolderPath;
        public string ReportedTitle;
        public string FirstUser;
        public List<string> Allowed = new List<string>();
        public PluginPeer Holder;
        public DateTime? AbsentSince;
        public bool Expired;
        public PluginPeer HistoryAsked;
        public string HistoryId;
        public readonly List<Dictionary<string, object>> Held = new List<Dictionary<string, object>>();
        public readonly List<Dictionary<string, object>> Batch = new List<Dictionary<string, object>>();
        public readonly List<string> BatchKeys = new List<string>();
        public readonly HashSet<string> Issued = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<string, PluginRequest> Requests = new Dictionary<string, PluginRequest>(StringComparer.Ordinal);

        public PluginThread(IAgent agent, string agentId, string key)
        {
            this.agent = agent;
            AgentId = agentId;
            Key = key;
        }

        public IAgent Agent
        {
            get { return agent; }
        }

        public string AgentName
        {
            get { return Name; }
        }

        public IList<string> Can
        {
            get { return Allowed; }
        }

        public static PluginThread Of(ThreadState state)
        {
            return (PluginThread)state.Source;
        }

        public string PickTitle()
        {
            return ThreadTitle.Pick(ReportedTitle, FirstUser);
        }

        public void Save(Dictionary<string, object> map)
        {
            map["agent"] = AgentId;
            map["agent_key"] = Key;
            map["agent_name"] = Name;
            map["agent_folder"] = FolderPath;
            map["can"] = new List<object>(Allowed);
            ThreadState.Put(map, "agent_title", ReportedTitle);
            ThreadState.Put(map, "first_user", FirstUser);
        }

        public static PluginThread FromStorage(IAgent agent, Dictionary<string, object> map)
        {
            string id = Json.String(map, "agent");
            string key = Json.String(map, "agent_key");
            string folder = Json.String(map, "agent_folder");
            if (id == null || key == null || folder == null) return null;
            return new PluginThread(agent, id, key)
            {
                Name = Json.String(map, "agent_name") ?? id,
                FolderPath = folder,
                ReportedTitle = Json.String(map, "agent_title"),
                FirstUser = Json.String(map, "first_user"),
                Allowed = Json.Items(map, "can").OfType<string>().ToList()
            };
        }
    }
}
