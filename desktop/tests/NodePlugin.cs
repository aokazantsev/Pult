using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Pult.Tests
{
    internal sealed class NodePlugin : IDisposable
    {
        private readonly string data = Path.Combine(Path.GetTempPath(), "PultNode-" + Guid.NewGuid().ToString("N"));
        private readonly BlockingCollection<string> lines = new BlockingCollection<string>();
        private readonly Process process;

        public NodePlugin(string agent)
        {
            Directory.CreateDirectory(data);
            process = Process.Start(new ProcessStartInfo("node.exe", "\"" + Path.GetFullPath("plugins\\tests\\host.mjs") + "\" \"" + data + "\" " + agent)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            });
            process.OutputDataReceived += (sender, e) => { if (e.Data != null) lines.Add(e.Data); };
            process.BeginOutputReadLine();
        }

        public void Connect(PluginSocketRig rig)
        {
            File.WriteAllText(Path.Combine(data, "settings.txt"), "hook_port=" + rig.Port + "\r\n");
            File.WriteAllText(Path.Combine(data, "hook-secret.txt"), PluginSocketRig.Secret);
            PluginSocketRig.Until(() => rig.Rig.Agents.StatusView().Any(p => (bool)p["synced"]), "synced");
        }

        public void Do(string step, object value)
        {
            process.StandardInput.WriteLine(Json.Write(new Dictionary<string, object> { { "step", step }, { "value", value } }));
            process.StandardInput.Flush();
        }

        public Dictionary<string, object> Read()
        {
            string line;
            if (!lines.TryTake(out line, 5000)) throw new Exception("the plugin host is silent");
            return Json.ParseObject(line);
        }

        public void Dispose()
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(5000)) process.Kill();
            process.WaitForExit();
            process.Dispose();
            Directory.Delete(data, true);
        }
    }
}
