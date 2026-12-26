using System;
using System.Collections.Generic;

namespace Pult
{
    internal interface ITaskTalk
    {
        void Tell(Dictionary<string, object> message);

        Dictionary<string, object> Ask(Dictionary<string, object> question, Action delivered);
    }
}
