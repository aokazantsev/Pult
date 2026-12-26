using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Pult.Tests
{
    internal static class AgentSetupTests
    {
        private const string Foreign = "# мой файл\n- insert:\n    - id: other\n      name: \"x\"\n      config:\n        text: |\n          # >>> not a mark\n          строка\n- id: ui\n  disabled: true\n";

        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void InHome(Action<string, PluginFiles, DshSetup> test)
        {
            string root = Path.Combine(Path.GetTempPath(), "Pult настройка #1 " + Guid.NewGuid().ToString("N"));
            string home = Path.Combine(root, "home");
            Directory.CreateDirectory(home);
            try
            {
                var files = new PluginFiles(Path.Combine(root, "plugins"), "dsh", "dsh.mjs");
                test(Path.Combine(home, DshSetup.PatchFile), files, new DshSetup(home, files));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        private static byte[] Utf8(string text, bool bom)
        {
            return (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : new byte[0]).Concat(Encoding.UTF8.GetBytes(text)).ToArray();
        }

        private static void Same(byte[] expected, string path, string what)
        {
            Expect(File.ReadAllBytes(path).SequenceEqual(expected), what + ": " + File.ReadAllText(path));
        }

        private static string BlockOf(DshSetup setup, string lineBreak)
        {
            return (setup.Change + "\n").Replace("\n", lineBreak);
        }

        public static void NewFile()
        {
            InHome((path, files, setup) =>
            {
                Expect(setup.Look().State == AgentSetupState.Disconnected && !File.Exists(path), "looking creates nothing");
                AgentSetupReport report = setup.Connect();
                Expect(report.Problem == null && report.Changed && report.State == AgentSetupState.Connected && report.File == path, "connected: " + report.Problem);
                Same(Utf8(BlockOf(setup, "\n"), false), path, "only the block");
                Expect(files.Present && File.Exists(files.EntryPath) && File.Exists(Path.Combine(Path.GetDirectoryName(files.EntryPath), "channel.mjs")), "plugin files");
                Expect(setup.Change.Contains("name: file:///") && setup.Change.Contains("%231") && setup.Change.All(c => c < 128), "address is escaped: " + setup.Change);
                Expect(new Uri(File.ReadAllLines(path)[3].Substring("      name: ".Length)).LocalPath == files.EntryPath, "address leads to the file");
                report = setup.Connect();
                Expect(report.Problem == null && !report.Changed, "repeated connect changes nothing");
                Same(Utf8(BlockOf(setup, "\n"), false), path, "the same block");
                report = setup.Disconnect();
                Expect(report.Problem == null && report.Changed && report.State == AgentSetupState.Disconnected, "disconnected");
                Expect(!File.Exists(path) && !File.Exists(files.EntryPath), "nothing is left");
                report = setup.Disconnect();
                Expect(report.Problem == null && !report.Changed && !File.Exists(path), "repeated disconnect creates nothing");
            });
        }

        public static void ForeignLines()
        {
            foreach (bool bom in new[] { false, true })
            {
                foreach (string lineBreak in new[] { "\n", "\r\n" })
                {
                    InHome((path, files, setup) =>
                    {
                        string text = Foreign.Replace("\n", lineBreak);
                        File.WriteAllBytes(path, Utf8(text, bom));
                        Expect(setup.Connect().Problem == null, "connected");
                        Same(Utf8(text + BlockOf(setup, lineBreak), bom), path, "the block is appended");
                        File.WriteAllBytes(path, File.ReadAllBytes(path).Concat(Encoding.UTF8.GetBytes("- id: later" + lineBreak)).ToArray());
                        Expect(setup.Look().State == AgentSetupState.Connected && !setup.Connect().Changed, "lines after the block do not matter");
                        Expect(setup.Disconnect().Problem == null, "disconnected");
                        Same(Utf8(text + "- id: later" + lineBreak, bom), path, "foreign lines are back");
                    });
                }
            }
        }

        public static void EmptyForms()
        {
            foreach (string text in new[] { "", "\n", "[]\n", "[]", "  \r\n[]\r\n" })
            {
                InHome((path, files, setup) =>
                {
                    File.WriteAllBytes(path, Utf8(text, false));
                    Expect(setup.Connect().Problem == null, "connected to <" + text + ">");
                    Expect(File.ReadAllText(path).TrimStart() == BlockOf(setup, text.Contains("\r\n") ? "\r\n" : "\n"), "the block instead of the empty list");
                    Expect(setup.Disconnect().Problem == null && !File.Exists(path), "a file without entries is removed");
                });
            }
            InHome((path, files, setup) =>
            {
                File.WriteAllText(path, "# note\n[]\n# end\n");
                setup.Connect();
                Expect(File.ReadAllText(path) == "# note\n" + BlockOf(setup, "\n") + "# end\n", "comments stay");
                setup.Disconnect();
                Expect(File.ReadAllText(path) == "# note\n[]\n# end\n", "the list is valid without the block");
            });
            InHome((path, files, setup) =>
            {
                File.WriteAllText(path, "- id: last");
                setup.Connect();
                Expect(File.ReadAllText(path) == "- id: last\n" + BlockOf(setup, "\n"), "the last line is ended");
            });
        }

        public static void Refusals()
        {
            foreach (string text in new[] { "key: value\n", "---\n- id: a\n", "- id: a\n...\n", "  - id: a\n", "[a, b]\n", "[]\n- id: a\n", "- id: a\nkey: b\n", "- insert:\n    - id: pult\n      name: x\n", "- id: 'pult-0123456789ab'\r\n" })
            {
                InHome((path, files, setup) =>
                {
                    File.WriteAllText(path, text);
                    AgentSetupReport report = setup.Connect();
                    Expect(report.Problem != null && report.Problem.Contains(setup.Change) && !report.Changed, "refused with the text to write: " + text);
                    Same(Utf8(text, false), path, "the file is not touched");
                    Expect(files.Present, "the file named in the text exists");
                });
            }
            InHome((path, files, setup) =>
            {
                byte[] wide = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("- id: a\n")).ToArray();
                File.WriteAllBytes(path, wide);
                Expect(setup.Connect().Problem.Contains("UTF-8") && setup.Disconnect().Problem.Contains("UTF-8"), "other encoding");
                Same(wide, path, "the file is not touched");
            });
            InHome((path, files, setup) =>
            {
                File.WriteAllText(path, "key: value\n");
                Expect(setup.Disconnect().Problem == null, "nothing to remove from a foreign file");
                Same(Utf8("key: value\n", false), path, "the file is not touched");
                var missing = new DshSetup(Path.Combine(Path.GetDirectoryName(path), "none"), files);
                Expect(missing.Look().State == AgentSetupState.NotInstalled && missing.Connect().Problem.Contains("none") && missing.Disconnect().Problem == null, "no agent");
                Expect(!Directory.Exists(Path.Combine(Path.GetDirectoryName(path), "none")), "its folder is not created");
            });
        }

        public static void EditedBlock()
        {
            InHome((path, files, setup) =>
            {
                setup.Connect();
                string own = File.ReadAllText(path);
                foreach (string text in new[]
                {
                    own.Replace("id: pult-", "id: mine-"), own.Replace("id: pult-", "id: pult-0"), own.Replace("# <<< Pult\n", ""), own + own, own.Replace("dsh.mjs", "other.mjs"),
                    own.Replace("- insert:\n", "- insert:\n    - id: more\n"), own.Substring(own.IndexOf('\n') + 1), own.Replace("dsh.mjs\n", "dsh.mjs\n      config: {}\n"), own.Replace("dsh.mjs\n", "dsh.mjs\n# note\n"),
                    own + "- insert:\n    - id: pult\n      name: x\n"
                })
                {
                    File.WriteAllText(path, text);
                    Expect(setup.Look().Problem != null && setup.Connect().Problem != null, "connect refuses an edited block: " + text);
                    Expect(setup.Disconnect().Problem != null, "disconnect refuses an edited block: " + text);
                    Same(Utf8(text, false), path, "the file is not touched");
                    Expect(files.Present, "the plugin of the edited block stays");
                }
                File.WriteAllText(path, own.TrimEnd('\n'));
                Expect(setup.Look().State == AgentSetupState.Connected, "the last line break does not matter");
            });
        }

        public static void RewrittenByDsh()
        {
            const string Added = "- id: ui\n  config:\n    theme: dark\n";
            foreach (string lineBreak in new[] { "\n", "\r\n" })
            {
                foreach (string added in new[] { "", Added.Replace("\n", lineBreak) })
                {
                    InHome((path, files, setup) =>
                    {
                        string foreign = "- id: first" + lineBreak;
                        File.WriteAllText(path, foreign);
                        setup.Connect();
                        string rewritten = File.ReadAllText(path).Replace("# <<< Pult", added + lineBreak + "# <<< Pult");
                        File.WriteAllText(path, rewritten);
                        Expect(setup.Look().State == AgentSetupState.Connected && !setup.Connect().Changed, "the block is still ours: " + rewritten);
                        string previous = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(files.EntryPath)), "0123456789ab");
                        Directory.Move(Path.GetDirectoryName(files.EntryPath), previous);
                        File.WriteAllText(path, rewritten.Replace(files.Version, "0123456789ab"));
                        AgentCatalog.Refresh(new IAgentSetup[] { setup });
                        Expect(File.ReadAllText(path) == foreign + BlockOf(setup, lineBreak) + added, "an update moves foreign lines out of the block: " + File.ReadAllText(path));
                        File.WriteAllText(path, rewritten);
                        Expect(setup.Disconnect().Problem == null && File.ReadAllText(path) == foreign + added, "foreign lines stay: " + File.ReadAllText(path));
                    });
                }
            }
        }

        public static void RealAddress()
        {
            InHome((path, files, setup) =>
            {
                Expect(RealPath.Of(files.EntryPath) == files.EntryPath, "a missing file keeps its path");
                files.Write();
                Expect(new Uri(RealPath.Of(files.EntryPath)).AbsoluteUri == new Uri(files.EntryPath).AbsoluteUri, "an ordinary file: " + RealPath.Of(files.EntryPath));
                string plugins = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)), "plugins");
                string link = plugins + "-link";
                var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + plugins + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
                made.WaitForExit();
                try
                {
                    var linked = new DshSetup(Path.GetDirectoryName(path), new PluginFiles(link, "dsh", "dsh.mjs"));
                    Expect(linked.Connect().State == AgentSetupState.Connected && linked.Change == setup.Change, "the block names the real file: " + linked.Change);
                }
                finally
                {
                    Directory.Delete(link);
                }
            });
            Expect(RealPath.Plain(@"\\?\D:\a") == @"D:\a" && RealPath.Plain(@"\\?\UNC\server\share\a") == null, "a network address is not used");
        }

        public static void HomeFolder()
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string standard = Path.Combine(user, ".dsh");
            foreach (string absent in new[] { null, "", "  ", "\"D:\\dsh\"", "D:\\a:b", "D:\\" + new string('a', 40000) }) Expect(DshSetup.HomeFrom(absent) == standard, "standard folder for <" + absent + ">");
            Expect(DshSetup.HomeFrom(" D:\\one\\..\\two ") == "D:\\two", "full path");
            Expect(DshSetup.HomeFrom("~") == user && DshSetup.HomeFrom("~/x") == Path.Combine(user, "x") && DshSetup.HomeFrom("~\\x") == Path.Combine(user, "x"), "user folder");
        }

        public static void Update()
        {
            InHome((path, files, setup) =>
            {
                setup.Connect();
                string current = Path.GetDirectoryName(files.EntryPath);
                string previous = Path.Combine(Path.GetDirectoryName(current), "0123456789ab");
                Directory.Move(current, previous);
                string text = Foreign + BlockOf(setup, "\n").Replace(files.Version, "0123456789ab") + "- id: later\n";
                File.WriteAllText(path, text);
                Expect(setup.Look().State == AgentSetupState.Outdated, "outdated");
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(File.ReadAllText(path) == Foreign + BlockOf(setup, "\n") + "- id: later\n", "the address is replaced in place");
                Expect(files.Present && !Directory.Exists(previous), "new files instead of the old ones");
                File.WriteAllText(files.EntryPath, "broken");
                Expect(setup.Look().State == AgentSetupState.Outdated, "a damaged plugin is seen");
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(files.Present && setup.Look().State == AgentSetupState.Connected, "a damaged plugin is repaired");
                setup.Disconnect();
                AgentCatalog.Refresh(new IAgentSetup[] { setup });
                Expect(File.ReadAllText(path) == Foreign + "- id: later\n" && !files.Present, "a disconnected agent is not connected by an update");
            });
        }

        public static void BusyFile()
        {
            InHome((path, files, setup) =>
            {
                File.WriteAllText(path, Foreign);
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) Expect(setup.Connect().Problem != null, "a busy file is a refusal, not a crash");
                Same(Utf8(Foreign, false), path, "the file is not touched");
                Expect(setup.Connect().Problem == null, "connected later");
            });
        }

        public static void Commands()
        {
            InHome((path, files, setup) =>
            {
                Dictionary<string, object> result = ControlClient.AgentCommand(setup, true);
                Expect(Json.Bool(result, "ok") && Json.String(result, "state") == "connected" && Json.String(result, "agent") == "dsh" && Json.String(result, "file") == path && Json.Bool(result, "changed"), "connect answer");
                Expect(!Json.Bool(ControlClient.AgentCommand(setup, true), "changed"), "nothing to change");
                Expect(Json.String(ControlClient.AgentCommand(setup, false), "state") == "disconnected", "disconnect answer");
                File.WriteAllText(path, "key: value\n");
                result = ControlClient.AgentCommand(setup, true);
                Expect(ControlResult.ExitCode(result) == ControlResult.ExitFailed && Json.String(result, "message").Contains("- insert:"), "refusal answer");
            });
            Expect(AgentCatalog.Find("dsh") != null && AgentCatalog.Find("none") == null, "catalog");
            Expect(Json.String(AgentCatalog.All[0].Look().Describe(AgentCatalog.All[0]), "name") == "DeepSeek Harness", "description");
        }

        public static void TrayTexts()
        {
            Func<AgentSetupState, string, bool, string> text = (state, problem, online) => TrayApplication.AgentText(new AgentSetupReport { State = state, Problem = problem }, online);
            Expect(text(AgentSetupState.NotInstalled, null, false) == "не установлен", "not installed");
            Expect(text(AgentSetupState.Disconnected, null, false) == "не подключён", "disconnected");
            Expect(text(AgentSetupState.Disconnected, "беда", false) == "беда", "problem");
            Expect(text(AgentSetupState.Connected, null, true) == "подключён, на связи", "online");
            Expect(text(AgentSetupState.Outdated, null, false) == "подключён, агент не запущен", "offline");
        }
    }
}
