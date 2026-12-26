using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class PluginWait
    {
        public readonly DateTime DeadlineUtc;
        public readonly ThreadState Thread;
        public readonly Action<Dictionary<string, object>> Replied;
        public readonly Action TimedOut;
        public readonly Action Lost;
        public string Command;
        public bool Late;

        public PluginWait(ThreadState thread, DateTime deadlineUtc, Action<Dictionary<string, object>> replied, Action timedOut, Action lost)
        {
            Thread = thread;
            DeadlineUtc = deadlineUtc;
            Replied = replied;
            TimedOut = timedOut;
            Lost = lost;
        }
    }
}
