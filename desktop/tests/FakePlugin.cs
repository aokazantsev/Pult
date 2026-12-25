using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Pult.Tests
{
    internal sealed class FakePlugin : IDisposable
    {
        private readonly TcpClient client;
        private readonly StreamReader reader;
        private readonly NetworkStream stream;
        private readonly string nonce = Base64Url.Encode(PairCrypto.RandomBytes(32));

        public FakePlugin(int port)
        {
            client = new TcpClient("127.0.0.1", port) { ReceiveTimeout = 5000 };
            stream = client.GetStream();
            reader = new StreamReader(stream, new UTF8Encoding(false));
        }

        public static FakePlugin Connected(int port, string secret, string folder, params object[] can)
        {
            var plugin = new FakePlugin(port);
            plugin.Connect(secret);
            Dictionary<string, object> hello = PluginRig.Map("type", "hello", "mac", plugin.Proof, "agent", "dsh", "name", "DeepSeek", "agent_version", "0.3.0", "plugin_version", "1", "can", can);
            if (folder != null) hello["folder"] = folder;
            plugin.Say(hello);
            return plugin;
        }

        public string Proof { get; private set; }

        public void Connect(string secret)
        {
            Say(PluginRig.Map("type", "connect", "v", 1, "nonce", nonce));
            Dictionary<string, object> challenge = Read();
            if (Json.String(challenge, "mac") != PluginMac.Compute(secret, PluginMac.PultRole, nonce, Json.String(challenge, "nonce"))) throw new Exception("Pult did not prove itself");
            Proof = PluginMac.Compute(secret, PluginMac.PluginRole, nonce, Json.String(challenge, "nonce"));
        }

        public void Say(params object[] pairs)
        {
            Say(PluginRig.Map(pairs));
        }

        public void Say(Dictionary<string, object> message)
        {
            Raw(Json.Write(message) + "\n");
        }

        public void Raw(string text)
        {
            Raw(new UTF8Encoding(false).GetBytes(text));
        }

        public void Raw(byte[] bytes)
        {
            stream.Write(bytes, 0, bytes.Length);
        }

        public Dictionary<string, object> Read()
        {
            string line = reader.ReadLine();
            return line == null ? null : Json.ParseObject(line);
        }

        public Dictionary<string, object> Read(string type)
        {
            while (true)
            {
                Dictionary<string, object> message = Read();
                if (message == null) throw new Exception("closed while waiting for " + type);
                if (Json.String(message, "type") == type) return message;
                if (Json.String(message, "type") == "history") Say("type", "reply", "id", message["id"]);
            }
        }

        public bool ClosedByPult()
        {
            try
            {
                while (reader.ReadLine() != null)
                {
                }
                return true;
            }
            catch (IOException error)
            {
                var socket = error.InnerException as SocketException;
                return socket != null && socket.SocketErrorCode != SocketError.TimedOut;
            }
        }

        public void Dispose()
        {
            client.Close();
        }
    }
}
