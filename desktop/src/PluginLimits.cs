using System;

namespace Pult
{
    internal sealed class PluginLimits
    {
        public Func<DateTime> UtcNow = () => DateTime.UtcNow;
        public TimeSpan Reply = TimeSpan.FromSeconds(10);
        public TimeSpan History = TimeSpan.FromSeconds(30);
        public TimeSpan Absence = TimeSpan.FromSeconds(60);
        public int HandshakeMs = 5000;
        public int QueueBytes = PluginLink.QueueBytes;
    }
}
