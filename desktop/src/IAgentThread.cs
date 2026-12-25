using System.Collections.Generic;

namespace Pult
{
    internal interface IAgentThread
    {
        IAgent Agent { get; }

        void Save(Dictionary<string, object> map);
    }
}
