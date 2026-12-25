using System;

namespace Pult.Tests
{
    internal sealed class CallbackChannel : IHookChannel
    {
        private readonly Action delivered;

        public CallbackChannel(Action delivered)
        {
            this.delivered = delivered;
        }

        public volatile bool Gone;

        public bool IsGone
        {
            get { return Gone; }
        }

        public HookAck Deliver(string output)
        {
            delivered();
            return HookAck.Taken;
        }
    }
}
