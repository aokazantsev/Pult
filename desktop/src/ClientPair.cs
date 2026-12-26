using System;
using System.Collections.Generic;
using System.Threading;

namespace Pult
{
    internal sealed class ClientPair : ISessionListener
    {
        private static readonly TimeSpan ReplacePatience = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ExitPatience = TimeSpan.FromSeconds(3);

        private readonly object opening = new object();
        private readonly object gate = new object();
        private readonly Func<string> serverAddress;
        private readonly Func<Dictionary<string, object>, Dictionary<string, object>> answer;
        private RelayClient active;
        private RelayClient pending;
        private bool cleaned;
        private bool stopped;

        public ClientPair(Func<string> serverAddress, Func<Dictionary<string, object>, Dictionary<string, object>> answer)
        {
            this.serverAddress = serverAddress;
            this.answer = answer;
        }

        public void Clean()
        {
            lock (opening)
            {
                if (cleaned) return;
                cleaned = true;
                PairingFlow.CleanLeftover(PairRole.Client.ClaimFile, PairRole.Client, null);
                PairingFlow.CleanLeftover(PairRole.Client.PairFile, PairRole.Client, null);
            }
        }

        public Dictionary<string, object> Open(string pair)
        {
            Clean();
            lock (opening)
            {
                if (pair != null && IsActive(pair))
                {
                    Dictionary<string, object> same = ControlResult.Ok();
                    same["pair"] = pair;
                    return same;
                }
                Abandon("replaced", ReplacePatience);
                string problem;
                PairingOffer offer = PairingFlow.CreateOffer(serverAddress(), QrPayload.DefaultIdleSeconds, PairRole.Client, out problem);
                if (offer == null) return ControlResult.Fail(ControlResult.Failed, problem);
                var client = new RelayClient(offer.Session, this);
                bool exiting;
                lock (gate)
                {
                    exiting = stopped;
                    if (!exiting) pending = client;
                }
                client.Start(new ClientMessages(client, answer));
                if (exiting)
                {
                    PairingFlow.Abandon(client, "user", ExitPatience);
                    return ControlResult.Fail(ControlResult.Failed, "Pult is exiting");
                }
                Dictionary<string, object> result = ControlResult.Ok();
                result["offer"] = Json.ParseObject(offer.QrText);
                return result;
            }
        }

        public void Stop()
        {
            lock (gate) stopped = true;
            Abandon("user", ExitPatience);
        }

        public Dictionary<string, object> StatusView()
        {
            RelayClient client;
            lock (gate) client = active;
            var view = new Dictionary<string, object> { { "paired", client != null } };
            if (client == null) return view;
            view["pair"] = client.Session.Pair;
            view["connected"] = client.Connected;
            return view;
        }

        public void OnPaired(RelayClient client)
        {
            lock (gate)
            {
                if (client != pending) return;
                pending = null;
                active = client;
            }
            client.Session.PairedAtUtc = DateTime.UtcNow;
            client.Session.ToRecord().Save(UserDataPaths.File(PairRole.Client.PairFile));
            PairRecord.Delete(UserDataPaths.File(PairRole.Client.ClaimFile));
        }

        public void OnPairingRejected(RelayClient client)
        {
            Drop(client);
        }

        public void OnPairEnded(RelayClient client, string reason, string by)
        {
            Drop(client);
        }

        public void OnNotice(RelayClient client, string text)
        {
        }

        private bool IsActive(string pair)
        {
            lock (gate) return active != null && active.Configured && active.Session.Pair == pair;
        }

        private void Drop(RelayClient client)
        {
            lock (gate)
            {
                if (client != active && client != pending) return;
                if (client == active) active = null;
                else pending = null;
            }
            ThreadPool.QueueUserWorkItem(state => PairingFlow.Forget(client));
        }

        private void Abandon(string reason, TimeSpan patience)
        {
            RelayClient paired;
            RelayClient claimed;
            lock (gate)
            {
                paired = active;
                claimed = pending;
                active = null;
                pending = null;
            }
            PairingFlow.Abandon(paired, reason, patience);
            PairingFlow.Abandon(claimed, reason, patience);
        }
    }
}
