using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal static class OpenCodeSetupTests
    {
        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void InHome(Action<string, PluginFiles, OpenCodeSetup> test)
        {
            string root = Path.Combine(Path.GetTempPath(), "Pult настройка #1 " + Guid.NewGuid().ToString("N"));
            string home = Path.Combine(root, "opencode");
            Directory.CreateDirectory(home);
            try
            {
                var files = new PluginFiles(Path.Combine(root, "data"), "opencode", "opencode.mjs");
                test(Path.Combine(home, "plugins", "pult", "index.ts"), files, new OpenCodeSetup(home, files));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        private static string PluginsOf(string path)
        {
            return Path.GetDirectoryName(Path.GetDirectoryName(path));
        }

        public static void NewFile()
        {
            InHome((path, files, setup) =>
            {
                Expect(setup.Look().State == AgentSetupState.Disconnected && !Directory.Exists(PluginsOf(path)), "looking creates nothing");
                AgentSetupReport report = setup.Connect();
                Expect(report.Problem == null && report.Changed && report.State == AgentSetupState.Connected && report.File == path, "connected: " + report.Problem);
                string text = File.ReadAllText(path);
                Expect(text == setup.Change && text.All(c => c < 128) && text.Contains("%231"), "the shown text is written, the address is escaped: " + text);
                Expect(new Uri(text.Split('"')[1]).LocalPath == files.EntryPath && files.Present, "the address leads to the plugin");
                Expect(File.ReadAllBytes(path)[0] == (byte)'/', "without BOM");
                Expect(!setup.Connect().Changed && setup.Look().State == AgentSetupState.Connected, "repeated connect changes nothing");
                report = setup.Disconnect();
                Expect(report.Problem == null && report.Changed && report.State == AgentSetupState.Disconnected, "disconnected");
                Expect(!Directory.Exists(Path.GetDirectoryName(path)) && !File.Exists(files.EntryPath), "nothing is left");
                report = setup.Disconnect();
                Expect(report.Problem == null && !report.Changed, "repeated disconnect");
            });
        }

        public static void ForeignFiles()
        {
            InHome((path, files, setup) =>
            {
                string neighbour = Path.Combine(PluginsOf(path), "other", "index.ts");
                string settings = Path.Combine(Path.GetDirectoryName(PluginsOf(path)), "opencode.json");
                string inside = Path.Combine(Path.GetDirectoryName(path), "note.txt");
                foreach (string file in new[] { neighbour, settings, inside })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(file, "mine");
                }
                Expect(setup.Connect().Problem == null && setup.Disconnect().Problem == null && !File.Exists(path), "connected and disconnected");
                Expect(new[] { neighbour, settings, inside }.All(f => File.ReadAllText(f) == "mine"), "foreign files stay");
            });
        }

        public static void EditedFile()
        {
            InHome((path, files, setup) =>
            {
                setup.Connect();
                string own = File.ReadAllText(path);
                foreach (string text in new[] { "", "export default {}\n", own + "console.log(1)\n", "// note\n" + own, own.Replace("written by Pult", "written by me"), own.Replace("opencode.mjs", "other.mjs"), own + own, new string(' ', 70000) + own })
                {
                    File.WriteAllText(path, text);
                    Expect(setup.Look().Problem != null && setup.Look().State == AgentSetupState.Disconnected, "seen: " + text);
                    AgentSetupReport report = setup.Connect();
                    Expect(report.Problem.Contains("Pult его не меняет") && !report.Changed, "connect refuses: " + text);
                    Expect(setup.Disconnect().Problem.Contains("Удалите файл сами"), "disconnect refuses: " + text);
                    Expect(File.ReadAllText(path) == text && files.Present, "nothing is touched");
                }
                File.WriteAllText(path, own.Replace("\n", "\r\n") + "\r\n");
                Expect(setup.Look().State == AgentSetupState.Connected, "line breaks do not matter");
            });
        }

        public static void Update()
        {
            InHome((path, files, setup) =>
            {
                setup.Connect();
                string current = Path.GetDirectoryName(files.EntryPath);
                string previous = Path.Combine(Path.GetDirectoryName(current), "0123456789ab");
                Directory.Move(current, previous);
                File.WriteAllText(path, setup.Change.Replace(files.Version, "0123456789ab"));
                Expect(setup.Look().State == AgentSetupState.Outdated, "outdated");
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(File.ReadAllText(path) == setup.Change && files.Present && !Directory.Exists(previous), "the new version instead of the old one");
                File.WriteAllText(files.EntryPath, "broken");
                Expect(setup.Look().State == AgentSetupState.Outdated, "a damaged plugin is seen");
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(files.Present && setup.Look().State == AgentSetupState.Connected, "a damaged plugin is repaired");
                setup.Disconnect();
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(!File.Exists(path) && !files.Present, "a disconnected agent is not connected by an update");
            });
        }

        public static void NoAgentAndBusyFile()
        {
            InHome((path, files, setup) =>
            {
                string none = Path.Combine(PluginsOf(path), "none");
                var missing = new OpenCodeSetup(none, files);
                Expect(missing.Look().State == AgentSetupState.NotInstalled && missing.Connect().Problem.Contains(none) && missing.Disconnect().Problem == null, "no agent");
                Expect(!Directory.Exists(none) && !files.Present, "nothing is created");
                setup.Connect();
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) Expect(setup.Disconnect().Problem != null, "a busy file is a refusal, not a crash");
                Expect(setup.Look().State == AgentSetupState.Connected, "still connected");
                Expect(setup.Disconnect().Problem == null, "disconnected later");
            });
        }

        public static void HomeFolder()
        {
            string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "opencode");
            foreach (string absent in new[] { null, "", "  ", "relative", "\"D:\\a\"", "D:\\a:b", "D:\\" + new string('a', 40000) }) Expect(OpenCodeSetup.HomeFrom(absent) == standard, "standard folder for <" + absent + ">");
            Expect(OpenCodeSetup.HomeFrom("D:\\one\\..\\two") == "D:\\two\\opencode", "full path");
        }

        public static void Commands()
        {
            InHome((path, files, setup) =>
            {
                Dictionary<string, object> result = ControlClient.AgentCommand(setup, true);
                Expect(Json.Bool(result, "ok") && Json.String(result, "state") == "connected" && Json.String(result, "agent") == "opencode" && Json.String(result, "name") == "OpenCode" && Json.String(result, "file") == path, "connect answer");
                File.WriteAllText(path, "mine");
                Expect(ControlResult.ExitCode(ControlClient.AgentCommand(setup, true)) == ControlResult.ExitFailed, "refusal answer");
            });
            Expect(AgentCatalog.Find("opencode") is OpenCodeSetup && AgentCatalog.Names == "dsh|opencode", "catalog");
        }
    }
}
