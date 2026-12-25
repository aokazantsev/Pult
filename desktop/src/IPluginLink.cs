using System.Collections.Generic;

namespace Pult
{
    internal interface IPluginLink
    {
        void Send(Dictionary<string, object> command);

        void Close();
    }
}
