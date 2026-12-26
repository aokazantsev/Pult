using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

namespace Pult
{
    internal sealed class PluginFiles
    {
        private const string ResourcePrefix = "Pult.plugins.";
        private const int VersionLength = 12;
        private static readonly string[] Shared = { "channel.mjs", "link.mjs", "protocol.mjs", "refusal.mjs", "tasks.mjs" };

        private readonly string folder;
        private readonly string entry;
        private readonly Dictionary<string, byte[]> contents = new Dictionary<string, byte[]>();

        public PluginFiles(string root, string agent, string entry)
        {
            folder = Path.Combine(root, agent);
            this.entry = entry;
            foreach (string name in new[] { entry }.Concat(Shared)) contents[name] = Resource(name);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(contents.Values.SelectMany(c => sha.ComputeHash(c)).ToArray());
                Version = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant().Substring(0, VersionLength);
            }
        }

        public string Version { get; private set; }

        public string EntryPath
        {
            get { return Path.Combine(folder, Version, entry); }
        }

        public bool Present
        {
            get { return contents.All(c => Holds(Path.Combine(folder, Version, c.Key), c.Value)); }
        }

        public void Write()
        {
            string current = Path.Combine(folder, Version);
            Directory.CreateDirectory(current);
            foreach (KeyValuePair<string, byte[]> content in contents)
            {
                string path = Path.Combine(current, content.Key);
                if (!Holds(path, content.Value)) File.WriteAllBytes(path, content.Value);
            }
        }

        public void DeleteOthers()
        {
            Delete(path => !string.Equals(Path.GetFileName(path), Version, StringComparison.OrdinalIgnoreCase));
        }

        public void DeleteAll()
        {
            Delete(path => true);
        }

        private void Delete(Func<string, bool> unwanted)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (string path in Directory.GetDirectories(folder).Where(unwanted)) Directory.Delete(path, true);
            }
            catch (IOException error)
            {
                AppLog.Append("old plugin files stay: " + error.Message);
            }
            catch (UnauthorizedAccessException error)
            {
                AppLog.Append("old plugin files stay: " + error.Message);
            }
        }

        private static bool Holds(string path, byte[] content)
        {
            try
            {
                return File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(content);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static byte[] Resource(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + name))
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }
    }
}
