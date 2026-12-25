using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Pult
{
    internal sealed class PluginLink : IPluginLink
    {
        public const int QueueBytes = 8 * 1024 * 1024;
        private const int WriteTimeoutMs = 30000;

        private readonly object gate = new object();
        private readonly Socket socket;
        private readonly LineSocket line;
        private readonly int queueLimit;
        private readonly Queue<string> queue = new Queue<string>();
        private long queued;
        private bool closed;

        public PluginLink(Socket socket, LineSocket line, int queueLimit)
        {
            this.socket = socket;
            this.line = line;
            this.queueLimit = queueLimit;
            var writer = new Thread(Write) { IsBackground = true, Name = "plugin-write" };
            writer.Start();
        }

        public void Send(Dictionary<string, object> command)
        {
            string text = Json.Write(command);
            lock (gate)
            {
                if (closed) return;
                queued += Encoding.UTF8.GetByteCount(text);
                if (queued <= queueLimit)
                {
                    queue.Enqueue(text);
                    Monitor.Pulse(gate);
                    return;
                }
            }
            AppLog.Append("plugin does not read: connection closed");
            Close();
        }

        public void Close()
        {
            lock (gate)
            {
                closed = true;
                queue.Clear();
                Monitor.Pulse(gate);
            }
            socket.Close();
        }

        private void Write()
        {
            try
            {
                while (true)
                {
                    string text;
                    lock (gate)
                    {
                        while (queue.Count == 0 && !closed) Monitor.Wait(gate);
                        if (closed) return;
                        text = queue.Dequeue();
                    }
                    line.WriteLine(text, WriteTimeoutMs);
                    lock (gate) queued -= Encoding.UTF8.GetByteCount(text);
                }
            }
            catch (IOException)
            {
                Close();
            }
            catch (SocketException)
            {
                Close();
            }
            catch (ObjectDisposedException)
            {
                Close();
            }
        }
    }
}
