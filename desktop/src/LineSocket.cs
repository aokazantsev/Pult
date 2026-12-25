using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Pult
{
    internal sealed class LineSocket
    {
        private readonly Socket socket;
        private readonly NetworkStream stream;
        private readonly MemoryStream pending = new MemoryStream();
        private readonly byte[] buffer = new byte[8192];

        public LineSocket(Socket socket)
        {
            this.socket = socket;
            stream = new NetworkStream(socket, false);
        }

        public string ReadLine(int timeoutMs, int maxBytes)
        {
            byte[] line = ReadBytes(timeoutMs, maxBytes);
            return line == null ? null : Decode(line);
        }

        public static string Decode(byte[] line)
        {
            return Encoding.UTF8.GetString(line).TrimEnd('\r');
        }

        public byte[] ReadBytes(int timeoutMs, int maxBytes)
        {
            Stopwatch clock = Stopwatch.StartNew();
            int scanned = 0;
            while (true)
            {
                int length = (int)pending.Length;
                int end = Array.IndexOf(pending.GetBuffer(), (byte)'\n', scanned, length - scanned);
                if (end >= maxBytes || (end < 0 && length >= maxBytes)) return null;
                if (end >= 0) return TakeLine(end, length);
                scanned = length;
                if (timeoutMs != Timeout.Infinite)
                {
                    long left = timeoutMs - clock.ElapsedMilliseconds;
                    if (left <= 0) return null;
                    socket.ReceiveTimeout = (int)left;
                }
                else
                {
                    socket.ReceiveTimeout = 0;
                }
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) return null;
                pending.Write(buffer, 0, read);
            }
        }

        private byte[] TakeLine(int end, int length)
        {
            byte[] data = pending.GetBuffer();
            var line = new byte[end];
            Array.Copy(data, line, end);
            var rest = new byte[length - end - 1];
            Array.Copy(data, end + 1, rest, 0, rest.Length);
            pending.SetLength(0);
            pending.Write(rest, 0, rest.Length);
            return line;
        }

        public void WriteLine(string line, int timeoutMs)
        {
            socket.SendTimeout = timeoutMs;
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public bool IsClosedByPeer
        {
            get
            {
                try
                {
                    return pending.Length == 0 && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
                }
                catch (SocketException)
                {
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return true;
                }
            }
        }
    }
}
