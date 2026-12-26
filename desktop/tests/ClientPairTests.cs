using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Pult.Tests
{
    internal static class ClientPairTests
    {
        private static string ClaimPath
        {
            get { return UserDataPaths.File(PairRole.Client.ClaimFile); }
        }

        private static string PairPath
        {
            get { return UserDataPaths.File(PairRole.Client.PairFile); }
        }

        public static void PairsAndAnswers()
        {
            var asked = new List<string>();
            int port = RelayTests.FreePort();
            File.WriteAllText(UserDataPaths.File(PairRole.Phone.PairFile), "phone");
            using (var server = new FakeRelayServer(port, "none", null))
            {
                var pairs = new ClientPair(() => "http://127.0.0.1:" + port, message =>
                {
                    lock (asked) asked.Add(Json.String(message, "type"));
                    return Json.String(message, "type") == "task_part" ? null : TaskMessages.Unknown(Json.String(message, "task"));
                });
                Dictionary<string, object> offer = Offer(pairs.Open(null));
                Expect(Json.String(offer, "c") == "claim-1" && Json.String(offer, "s") == "http://127.0.0.1:" + port, "offer of the new claim");
                Expect(PairRecord.Load(ClaimPath).Pair == "claim-1", "claim is saved");
                Expect(!Json.Bool(pairs.StatusView(), "paired"), "not paired yet");
                RelaySession session = Scan(server, pairs, offer);
                Expect(PairRecord.Load(PairPath).Pair == "claim-1" && !File.Exists(ClaimPath), "pair is saved, claim is gone");
                Expect(File.ReadAllText(UserDataPaths.File(PairRole.Phone.PairFile)) == "phone", "the file of the phone is not touched");
                Expect(Json.String(pairs.Open("claim-1"), "pair") == "claim-1", "the known pair still works");
                RelayTests.WaitFor(() => RelayTests.Inner(server, session, "hello") != null, 10, "hello to the client");

                Tell(server, session, 1, "{\"type\":\"set_mode\",\"mode\":\"full\"}");
                Tell(server, session, 2, "{\"type\":\"permission_response\",\"request_id\":\"r\",\"decision\":\"allow\"}");
                Tell(server, session, 3, "{\"type\":\"task_part\",\"task\":\"k1\",\"part\":1,\"text\":\"x\"}");
                Tell(server, session, 4, "{\"type\":\"get_task\",\"task\":\"k1\"}");
                RelayTests.WaitFor(() => RelayTests.Inner(server, session, "task_state") != null, 10, "answer to the client");
                lock (asked) Expect(string.Join(",", asked.ToArray()) == "task_part,get_task", "only messages of tasks pass: " + string.Join(",", asked.ToArray()));
                Expect(server.Posts("messages").Count == 2, "the client gets hello and its answer only");
                Expect(server.Posts("acks").Count == 0, "messages with ttl 0 are not acked");
                pairs.Stop();
                Expect(server.Posts("delete").Single().Body == "{\"reason\":\"user\"}", "the pair is deleted at exit");
                Expect(!File.Exists(PairPath), "nothing is left after exit");
                Expect(!Json.Bool(pairs.Open(null), "ok") && server.Pair == "claim-2" && server.Posts("delete").Count == 2, "no new pair after exit");
            }
            File.Delete(UserDataPaths.File(PairRole.Phone.PairFile));
        }

        public static void PairsAgain()
        {
            int port = RelayTests.FreePort();
            using (var server = new FakeRelayServer(port, "none", null))
            {
                var pairs = new ClientPair(() => "http://127.0.0.1:" + port, message => null);
                Scan(server, pairs, Offer(pairs.Open(null)));
                Expect(Json.String(Offer(pairs.Open("forgotten")), "c") == "claim-2", "an unknown pair gives a new offer");
                Expect(server.Posts("delete").Single().Body == "{\"reason\":\"replaced\"}", "the previous pair is replaced");
                Expect(!File.Exists(PairPath) && PairRecord.Load(ClaimPath).Pair == "claim-2", "only the new claim is left");
                Expect(Json.String(Offer(pairs.Open(null)), "c") == "claim-3" && server.Posts("delete").Count == 2, "an unused claim is replaced too");
                Scan(server, pairs, Json.Object(pairs.Open(null), "offer"));
                server.EndStreams("{\"error\":\"gone\",\"reason\":\"pc_offline\",\"by\":\"server\"}");
                RelayTests.WaitFor(() => !Json.Bool(pairs.StatusView(), "paired"), 15, "the pair ended by the server is dropped");
                RelayTests.WaitFor(() => !File.Exists(PairPath), 10, "its file is deleted");
                Expect(Json.String(Offer(pairs.Open("claim-4")), "c") == "claim-5", "the ended pair gives a new offer");
                pairs.Stop();
            }
        }

        public static void Refusals()
        {
            int port = RelayTests.FreePort();
            var pairs = new ClientPair(() => "", message => null);
            Expect(Json.String(pairs.Open(null), "error") == ControlResult.Failed, "no server address");
            pairs = new ClientPair(() => "http://127.0.0.1:" + port, message => null);
            Expect(Json.String(pairs.Open(null), "error") == ControlResult.Failed, "no server");
            using (var server = new FakeRelayServer(port, "none", null))
            {
                server.Plan("claims", 429, "{\"error\":\"rate_limited\"}");
                Dictionary<string, object> refused = pairs.Open(null);
                Expect(Json.String(refused, "error") == ControlResult.Failed && Json.String(refused, "message").Contains("429"), "the server refused the claim: " + Json.Write(refused));
                Expect(!File.Exists(ClaimPath), "no claim is left");
                Expect(Json.String(Offer(pairs.Open(null)), "c") == "claim-1", "the next try works");
                pairs.Stop();
            }
        }

        public static void PairsDoNotTouchEachOther()
        {
            int phonePort = RelayTests.FreePort();
            RelaySession phone = RelayTests.ActiveSession(phonePort);
            var listener = new RecordingListener();
            using (var phoneServer = new FakeRelayServer(phonePort, phone.Pair, RelayTests.Point("pc_sign")))
            using (var phoneClient = new RelayClient(phone, listener, RelayTests.TempFile()))
            {
                int port = RelayTests.FreePort();
                using (var server = new FakeRelayServer(port, "none", null))
                {
                    phoneClient.Start(listener);
                    RelayTests.WaitFor(() => phoneClient.Connected, 10, "phone pair works");
                    var pairs = new ClientPair(() => "http://127.0.0.1:" + port, message => TaskMessages.Unknown("k1"));
                    RelaySession session = Scan(server, pairs, Offer(pairs.Open(null)));
                    Tell(phoneServer, phone, 1, "{\"type\":\"get_task\",\"task\":\"k1\"}");
                    Tell(phoneServer, phone, 2, "{\"type\":\"get_snapshot\"}");
                    RelayTests.WaitFor(() => phoneServer.Posts("acks").Count == 2, 10, "both messages of the phone are read");
                    Expect(RelayTests.Inner(phoneServer, phone, "task_state") == null, "the phone gets no answer about a task");
                    server.EndStreams("{\"error\":\"gone\",\"reason\":\"pc_offline\",\"by\":\"server\"}");
                    RelayTests.WaitFor(() => !Json.Bool(pairs.StatusView(), "paired"), 15, "the client pair is over");
                    Expect(phoneClient.Connected && listener.Ended == null && phoneServer.Streams == 1, "the phone pair did not notice");

                    session = Scan(server, pairs, Offer(pairs.Open(null)));
                    phoneServer.EndStreams("{\"error\":\"gone\",\"reason\":\"phone\",\"by\":\"phone\"}");
                    RelayTests.WaitFor(() => listener.Ended != null, 15, "the phone pair is over");
                    Tell(server, session, 1, "{\"type\":\"get_task\",\"task\":\"k1\"}");
                    RelayTests.WaitFor(() => RelayTests.Inner(server, session, "task_state") != null, 10, "the client pair still answers");
                    pairs.Stop();
                }
            }
        }

        public static void LeftoversAreDeleted()
        {
            int port = RelayTests.FreePort();
            using (var server = new FakeRelayServer(port, "none", null))
            {
                string address = "http://127.0.0.1:" + port;
                PairKeys keys = PairKeys.Create();
                var record = new PairRecord { Server = address, Pair = "old", SignKey = keys.SignName, AgreeKey = keys.AgreeName };
                record.Save(PairPath);
                File.WriteAllText(ClaimPath, "damaged");
                server.Adopt("old", P256.ParsePoint(keys.SignPublic));
                new ClientPair(() => address, message => null).Clean();
                Expect(server.Posts("delete").Single().Body == "{\"reason\":\"user\"}", "the pair of the previous run is deleted on the server");
                Expect(!File.Exists(PairPath) && !File.Exists(ClaimPath), "its files are deleted");
                Expect(PairKeys.Open(keys.SignName, keys.AgreeName) == null, "its keys are deleted");
            }
        }

        private static RelaySession Scan(FakeRelayServer server, ClientPair pairs, Dictionary<string, object> offer)
        {
            Dictionary<string, object> v = VectorTests.Load("pairing.json");
            string sign = Json.String(v, "phone_sign");
            string agree = Json.String(v, "phone_agree");
            string transcript = PairCrypto.Transcript(Json.String(offer, "c"), Json.String(offer, "ps"), Json.String(offer, "pa"), sign, agree);
            string signal = RelayTests.PairSignal(sign, agree, Base64Url.Encode(PairCrypto.ClaimTag(Base64Url.Decode(Json.String(offer, "k")), transcript)));
            server.Queue(signal);
            server.Push(signal);
            RelayTests.WaitFor(() => Json.Bool(pairs.StatusView(), "paired"), 10, "client is paired");
            RelayTests.WaitFor(() => File.Exists(PairPath), 5, "pair file");
            RelaySession session = ((RelayClient)typeof(ClientPair).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pairs)).Session;
            Expect(session.Role == PairRole.Client, "Pult gives the role");
            return session;
        }

        private static void Tell(FakeRelayServer server, RelaySession session, int number, string inner)
        {
            int ttl = session.Role == PairRole.Client ? 0 : 60;
            server.Push("event: message\ndata: " + Envelope.Seal(session.Directions, session.Pair, "phone", "c-" + number, FeedEntry.Seconds(DateTime.UtcNow), ttl, inner) + "\n\n");
        }

        private static Dictionary<string, object> Offer(Dictionary<string, object> result)
        {
            Expect(Json.Bool(result, "ok") && Json.Object(result, "offer") != null, "an offer: " + Json.Write(result));
            return Json.Object(result, "offer");
        }

        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
