using System.Collections.Generic;

namespace Pult
{
    internal interface IAgentThread
    {
        IAgent Agent { get; }

        string AgentName { get; }

        IList<string> Can { get; }

        void Save(Dictionary<string, object> map);
    }
}
