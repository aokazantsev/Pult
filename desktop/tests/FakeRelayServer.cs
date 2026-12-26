using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Pult.Tests
{
    internal sealed class FakeRelayServer : IDisposable
    {
        private readonly TcpListener listener;
        private volatile string pair;
        private volatile byte[] pcSign;
        private volatile byte[] phoneSign;
        private readonly object gate = new object();
        private readonly List<string> queued = new List<string>();
        private readonly List<string> live = new List<string>();
        private readonly Dictionary<string, string> phoneQueued = new Dictionary<string, string>();
        private readonly List<string> phoneLive = new List<string>();
        private readonly List<RecordedPost> posts = new List<RecordedPost>();
        private readonly Dictionary<string, Queue<KeyValuePair<int, string>>> planned = new Dictionary<string, Queue<KeyValuePair<int, string>>>();
        private volatile bool stopped;
        private int challenges;
        private int streams;
        private int phoneStreams;
        private int phoneStreamsOpen;
        private int badLogins;
        private int claims;
        private string streamGone;

        public FakeRelayServer(int port, string pair, byte[] pcSign)
        {
            this.pair = pair;
            this.pcSign = pcSign;
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            new Thread(AcceptLoop) { IsBackground = true }.Start();
        }

        public int Challenges
        {
            get { return Thread.VolatileRead(ref challenges); }
        }

        public int Streams
        {
            get { return Thread.VolatileRead(ref streams); }
        }

        public volatile Func<string, bool> Loses = side => false;

        public int PhoneStreams
        {
            get { return Thread.VolatileRead(ref phoneStreams); }
        }

        public int PhoneStreamsCut;

        public int BadLogins
        {
            get { return Thread.VolatileRead(ref badLogins); }
        }

        public string Pair
        {
            get { return pair; }
        }

        public void Adopt(string otherPair, byte[] otherSign)
        {
            pair = otherPair;
            pcSign = otherSign;
        }

        public void Queue(string sseEvent)
        {
            lock (gate) queued.Add(sseEvent);
        }

        public void Push(string sseEvent)
        {
            lock (gate) live.Add(sseEvent);
        }

        public void Plan(string op, int status, string body)
        {
            lock (gate)
            {
                if (!planned.ContainsKey(op)) planned[op] = new Queue<KeyValuePair<int, string>>();
                planned[op].Enqueue(new KeyValuePair<int, string>(status, body));
            }
        }

        public void EndStreams(string goneBody)
        {
            streamGone = goneBody;
        }

        public List<RecordedPost> Posts(string op)
        {
            lock (gate) return posts.FindAll(p => p.Op == op);
        }

        public void Dispose()
        {
            stopped = true;
            listener.Stop();
        }

        private void AcceptLoop()
        {
            while (!stopped)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    return;
                }
                new Thread(() => Serve(client)) { IsBackground = true }.Start();
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    string head = ReadHead(stream);
                    if (head == null) return;
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string[] first = lines[0].Split(' ');
                    string method = first[0];
                    string path = first[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string line in lines)
                    {
                        int colon = line.IndexOf(':');
                        if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                    }
                    string prefix = "/v2/pairs/" + pair + "/";
                    if (method == "GET" && path == "/info")
                    {
                        Answer(stream, 200, "{\"name\":\"pult-relay\",\"protocol\":[2]}");
                        return;
                    }
                    byte[] body = ReadBody(stream, headers);
                    if (method == "POST" && path == "/v2/claims")
                    {
                        AnswerClaim(stream, Encoding.UTF8.GetString(body));
                        return;
                    }
                    if (method == "POST" && path == "/v2/claims/" + pair)
                    {
                        AnswerJoin(stream, Encoding.UTF8.GetString(body));
                        return;
                    }
                    if (method == "POST" && path == prefix + "challenge")
                    {
                        KeyValuePair<int, string> planned = Planned(Json.String(Json.ParseObject(Encoding.UTF8.GetString(body)), "from") == "phone" ? "phone:challenge" : "challenge", 0, null);
                        if (planned.Key != 0)
                        {
                            Answer(stream, planned.Key, planned.Value);
                            return;
                        }
                        int number = Interlocked.Increment(ref challenges);
                        Answer(stream, 200, "{\"challenge\":\"ch" + number + "\",\"ttl\":60}");
                        return;
                    }
                    if (method == "GET" && path == prefix + "stream")
                    {
                        ServeStream(client, stream, headers);
                        return;
                    }
                    if (method == "POST" && path.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        string op = path.Substring(prefix.Length);
                        long n = long.Parse(Header(headers, "Pult-N") ?? "0");
                        string side = Header(headers, "Pult-From");
                        string signed = SignedStrings.Post(op, pair, Header(headers, "Pult-From"), Header(headers, "Pult-Stream"), n, body);
                        bool valid = P256.Verify(SignOf(side), Encoding.UTF8.GetBytes(signed), Base64Url.Decode(Header(headers, "Pult-Sig")));
                        string text = Encoding.UTF8.GetString(body);
                        string kind = side == "phone" ? "phone:" + op : op;
                        lock (gate) posts.Add(new RecordedPost(kind, Header(headers, "Pult-Stream"), n, valid, text));
                        KeyValuePair<int, string> reply = Planned(kind, op == "messages" ? 202 : 200, "{}");
                        if (valid && reply.Key < 300 && phoneSign != null) Pass(side, op, text);
                        Answer(stream, valid ? reply.Key : 401, valid ? reply.Value : "{\"error\":\"bad_signature\"}");
                        return;
                    }
                    Answer(stream, 404, "{\"error\":\"not_found\"}");
                }
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private KeyValuePair<int, string> Planned(string op, int status, string body)
        {
            lock (gate)
            {
                Queue<KeyValuePair<int, string>> plan;
                return planned.TryGetValue(op, out plan) && plan.Count > 0 ? plan.Dequeue() : new KeyValuePair<int, string>(status, body);
            }
        }

        private byte[] SignOf(string side)
        {
            return side == "phone" ? phoneSign : pcSign;
        }

        private void Pass(string side, string op, string body)
        {
            Dictionary<string, object> content = StrictJson.TryParseObject(body);
            lock (gate)
            {
                if (op == "acks" && side == "phone")
                {
                    foreach (object id in Json.Items(content, "ids")) phoneQueued.Remove((string)id);
                }
                if (op != "messages" || Loses(side)) return;
                string item = "event: message\ndata: " + body + "\n\n";
                if (side == "phone") live.Add(item);
                else
                {
                    phoneLive.Add(item);
                    if (Json.Long(content, "ttl", 0) > 0) phoneQueued[Json.String(content, "id")] = item;
                }
            }
        }

        private void AnswerJoin(NetworkStream stream, string body)
        {
            KeyValuePair<int, string> reply = Planned("join", 200, "{\"pair\":\"" + pair + "\"}");
            if (reply.Key == 200)
            {
                Dictionary<string, object> claim = Json.ParseObject(body);
                phoneSign = P256.ParsePoint(Json.String(claim, "phone_sign"));
                string signal = RelayTests.PairSignal(Json.String(claim, "phone_sign"), Json.String(claim, "phone_agree"), Json.String(claim, "tag"));
                Queue(signal);
                Push(signal);
            }
            Answer(stream, reply.Key, reply.Value);
        }

        private void AnswerClaim(NetworkStream stream, string body)
        {
            lock (gate)
            {
                Queue<KeyValuePair<int, string>> plan;
                if (planned.TryGetValue("claims", out plan) && plan.Count > 0)
                {
                    KeyValuePair<int, string> reply = plan.Dequeue();
                    Answer(stream, reply.Key, reply.Value);
                    return;
                }
                pcSign = P256.ParsePoint(Json.String(Json.ParseObject(body), "pc_sign"));
                pair = "claim-" + ++claims;
                live.Clear();
                phoneSign = null;
                phoneLive.Clear();
                phoneQueued.Clear();
                queued.Clear();
                streamGone = null;
            }
            Answer(stream, 201, "{\"pair\":\"" + pair + "\",\"ttl\":600}");
        }

        private void ServeStream(TcpClient client, NetworkStream stream, Dictionary<string, string> headers)
        {
            if (streamGone != null)
            {
                Answer(stream, 410, streamGone);
                return;
            }
            string side = Header(headers, "Pult-From");
            bool isPhone = side == "phone";
            KeyValuePair<int, string> planned = Planned(isPhone ? "phone:stream" : "stream", 0, null);
            if (planned.Key != 0)
            {
                Answer(stream, planned.Key, planned.Value);
                return;
            }
            string challenge = Header(headers, "Pult-Challenge");
            string login = SignedStrings.Login(pair, Header(headers, "Pult-From"), challenge ?? "");
            if (challenge == null || !P256.Verify(SignOf(side), Encoding.UTF8.GetBytes(login), Base64Url.Decode(Header(headers, "Pult-Sig"))))
            {
                Interlocked.Increment(ref badLogins);
                Answer(stream, 401, "{\"error\":\"bad_signature\"}");
                return;
            }
            List<string> source = isPhone ? phoneLive : live;
            int number = isPhone ? Interlocked.Increment(ref phoneStreams) : Interlocked.Increment(ref streams);
            if (isPhone && Interlocked.Increment(ref phoneStreamsOpen) > 1) Interlocked.Increment(ref PhoneStreamsCut);
            string own = pair;
            try
            {
                List<string> backlog;
                int sentLive;
                lock (gate)
                {
                    backlog = new List<string>(isPhone ? (IEnumerable<string>)phoneQueued.Values : queued);
                    sentLive = source.Count;
                }
                Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                Write(stream, "event: server\ndata: {\"type\":\"session\",\"stream\":\"st" + (isPhone ? "-phone-" : "") + number + "\"}\n\n");
                foreach (string item in backlog) Write(stream, item);
                while (!stopped && client.Connected && (isPhone ? PhoneStreams : Streams) == number && streamGone == null && (!isPhone || pair == own))
                {
                    Thread.Sleep(isPhone ? 5 : 50);
                    if (isPhone && client.Client.Poll(0, SelectMode.SelectRead)) return;
                    List<string> fresh = null;
                    lock (gate)
                    {
                        if (source.Count > sentLive)
                        {
                            fresh = source.GetRange(sentLive, source.Count - sentLive);
                            sentLive = source.Count;
                        }
                    }
                    if (fresh != null)
                    {
                        foreach (string item in fresh) Write(stream, item);
                    }
                    else Write(stream, ": keepalive\n\n");
                }
            }
            finally
            {
                if (isPhone) Interlocked.Decrement(ref phoneStreamsOpen);
            }
        }

        private static string Header(Dictionary<string, string> headers, string name)
        {
            string value;
            return headers.TryGetValue(name, out value) ? value : null;
        }

        private static byte[] ReadBody(NetworkStream stream, Dictionary<string, string> headers)
        {
            int length = 0;
            string text = Header(headers, "Content-Length");
            if (text != null) length = int.Parse(text);
            var body = new byte[length];
            int total = 0;
            while (total < length)
            {
                int read = stream.Read(body, total, length - total);
                if (read <= 0) break;
                total += read;
            }
            return body;
        }

        private static void Answer(NetworkStream stream, int status, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            Write(stream, "HTTP/1.1 " + status + " X\r\nContent-Type: application/json\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\n\r\n" + body);
        }

        private static string ReadHead(NetworkStream stream)
        {
            var collected = new StringBuilder();
            var one = new byte[1];
            while (!collected.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (stream.Read(one, 0, 1) <= 0) return null;
                collected.Append((char)one[0]);
            }
            return collected.ToString();
        }

        private static void Write(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
    }
}
