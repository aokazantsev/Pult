using System;
using System.Linq;

namespace Pult.Tests
{
    internal static class ClaudeBroker
    {
        public static Broker Create(IRelay relay, TimeSpan wait, int pollMs)
        {
            return Create(relay, wait, pollMs, new DesktopSessions(null), UserDataPaths.Directory, Broker.DefaultTickMs, Broker.DefaultSnapshotDelayMs);
        }

        public static Broker Create(IRelay relay, TimeSpan wait, int pollMs, DesktopSessions sessions, string stateRoot, int tickMs, int snapshotDelayMs)
        {
            var broker = new Broker(relay, stateRoot, tickMs, snapshotDelayMs);
            new ClaudeCode(broker, sessions, wait, pollMs);
            return broker;
        }

        public static ClaudeCode Claude(this Broker broker)
        {
            return broker.Agents.OfType<ClaudeCode>().Single();
        }

        public static ClaudeThread Claude(this ThreadState state)
        {
            return ClaudeThread.Of(state);
        }

        public static HookListener Listener(this Broker broker, int port, string secret, int retryIntervalMs, int retryLimitMs)
        {
            var limits = new PluginLimits();
            return new HookListener(port, secret, broker.Claude(), new PluginServer(secret, new PluginAgents(broker, limits, UserDataPaths.File("board")), limits), retryIntervalMs, retryLimitMs);
        }

        public static void Handle(this Broker broker, HookEvent hookEvent, TimeSpan hookLimit, IHookChannel channel)
        {
            broker.Claude().Handle(hookEvent, hookLimit, channel);
        }
    }
}
