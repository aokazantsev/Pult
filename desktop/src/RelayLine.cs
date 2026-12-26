using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace Pult
{
    internal sealed class RelayLine
    {
        public const int ConnectTimeoutMs = 15000;
        private const int StreamReadTimeoutMs = 60000;
        private const int PostTimeoutMs = 10000;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private readonly string url;
        private readonly string pair;
        private readonly string side;
        private readonly PairKeys keys;
        private volatile string stream;
        private long counter;

        public RelayLine(string server, string pair, string side, PairKeys keys)
        {
            url = server + "/v2/pairs/" + pair + "/";
            this.pair = pair;
            this.side = side;
            this.keys = keys;
        }

        public string Stream
        {
            get { return stream; }
        }

        public void Begin(string id)
        {
            Interlocked.Exchange(ref counter, 0);
            stream = id;
        }

        public void End()
        {
            stream = null;
        }

        public RelayResponse Challenge()
        {
            return RelayHttp.PostJson(url + "challenge", "{\"from\":\"" + side + "\"}", PostTimeoutMs);
        }

        public HttpWebRequest Login(string challenge)
        {
            var headers = new Dictionary<string, string>
            {
                { "Pult-From", side },
                { "Pult-Challenge", challenge },
                { "Pult-Sig", Sign(SignedStrings.Login(pair, side, challenge)) }
            };
            HttpWebRequest request = RelayHttp.Create(url + "stream", "GET", headers, ConnectTimeoutMs);
            request.Accept = "text/event-stream";
            request.ReadWriteTimeout = StreamReadTimeoutMs;
            request.AllowReadStreamBuffering = false;
            return request;
        }

        public static RelayResponse Read(HttpWebRequest request, Func<bool> goesOn, Action<string, string> take)
        {
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Utf8))
                {
                    ReadEvents(reader, goesOn, take);
                }
                return null;
            }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                if (response == null) throw;
                using (response) return new RelayResponse((int)response.StatusCode, RelayHttp.ReadBody(response), null);
            }
        }

        public RelayResponse Post(string op, byte[] body)
        {
            string current = stream;
            if (current == null) return new RelayResponse(-1, null, "no stream");
            long n = Interlocked.Increment(ref counter);
            var headers = new Dictionary<string, string>
            {
                { "Pult-From", side },
                { "Pult-Stream", current },
                { "Pult-N", n.ToString(CultureInfo.InvariantCulture) },
                { "Pult-Sig", Sign(SignedStrings.Post(op, pair, side, current, n, body)) }
            };
            return RelayHttp.Send(url + op, "POST", headers, body, PostTimeoutMs);
        }

        public RelayResponse Post(string op, string body)
        {
            return Post(op, Utf8.GetBytes(body));
        }

        private string Sign(string text)
        {
            return Base64Url.Encode(keys.SignData(Utf8.GetBytes(text)));
        }

        private static void ReadEvents(StreamReader reader, Func<bool> goesOn, Action<string, string> take)
        {
            string eventName = null;
            var data = new StringBuilder();
            while (goesOn())
            {
                string line = reader.ReadLine();
                if (line == null) return;
                if (line.Length == 0)
                {
                    if (data.Length > 0) take(eventName ?? "message", data.ToString());
                    eventName = null;
                    data.Length = 0;
                    continue;
                }
                if (line.StartsWith(":", StringComparison.Ordinal)) continue;
                int colon = line.IndexOf(':');
                string field = colon < 0 ? line : line.Substring(0, colon);
                string value = colon < 0 ? "" : line.Substring(colon + 1);
                if (value.StartsWith(" ", StringComparison.Ordinal)) value = value.Substring(1);
                if (field == "event") eventName = value;
                else if (field == "data")
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                }
            }
        }
    }
}
