using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pult
{
    internal static class RealPath
    {
        private const int MaxLength = 32768;
        private const string Prefix = @"\\?\";
        private const string NetworkPrefix = Prefix + @"UNC\";

        public static string Of(string file)
        {
            if (!File.Exists(file)) return file;
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var path = new StringBuilder(MaxLength);
                    uint length = GetFinalPathNameByHandle(stream.SafeFileHandle, path, MaxLength, 0);
                    return length == 0 || length >= MaxLength ? file : Plain(path.ToString()) ?? file;
                }
            }
            catch (IOException)
            {
                return file;
            }
            catch (UnauthorizedAccessException)
            {
                return file;
            }
        }

        public static string Plain(string path)
        {
            bool local = path.StartsWith(Prefix, StringComparison.Ordinal) && !path.StartsWith(NetworkPrefix, StringComparison.Ordinal);
            return local ? path.Substring(Prefix.Length) : null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);
    }
}
