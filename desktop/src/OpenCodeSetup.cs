using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pult
{
    internal sealed class OpenCodeSetup : IAgentSetup
    {
        private const string UrlPlace = "PLUGIN-URL";
        private const int MaxBytes = 64 * 1024;
        private static readonly Regex Own = new Regex("\\A" + Regex.Escape(Text(UrlPlace)).Replace("\\n", "\r?\n").Replace(UrlPlace, "(file:///[^\"\r\n]*/opencode/[0-9a-f]{12}/opencode\\.mjs)") + "\\s*\\z");

        private readonly string home;
        private readonly PluginFiles files;

        public OpenCodeSetup(string home, PluginFiles files)
        {
            this.home = home;
            this.files = files;
        }

        public static string DefaultHome
        {
            get { return HomeFrom(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")); }
        }

        public static string HomeFrom(string configured)
        {
            string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            try
            {
                bool full = !string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured);
                return Path.Combine(full ? Path.GetFullPath(configured) : standard, "opencode");
            }
            catch (ArgumentException)
            {
                return Path.Combine(standard, "opencode");
            }
            catch (NotSupportedException)
            {
                return Path.Combine(standard, "opencode");
            }
            catch (PathTooLongException)
            {
                return Path.Combine(standard, "opencode");
            }
        }

        public string Id
        {
            get { return "opencode"; }
        }

        public string Name
        {
            get { return "OpenCode"; }
        }

        public string Change
        {
            get { return Text(Url); }
        }

        private string Url
        {
            get { return new Uri(files.EntryPath).AbsoluteUri; }
        }

        private string Folder
        {
            get { return Path.Combine(home, "plugins", "pult"); }
        }

        private string FilePath
        {
            get { return Path.Combine(Folder, "index.ts"); }
        }

        public AgentSetupReport Look()
        {
            return AgentSetupReport.Of(home, FilePath, Read);
        }

        public AgentSetupReport Connect()
        {
            return AgentSetupReport.Of(home, FilePath, report =>
            {
                if (report.State == AgentSetupState.NotInstalled)
                {
                    report.Problem = "нет папки " + home + ": сначала запустите " + Name;
                    return;
                }
                Read(report);
                if (report.Problem != null)
                {
                    report.Problem += "; Pult его не меняет. Уберите файл из папки plugins и подключите снова";
                    return;
                }
                if (report.State != AgentSetupState.Connected)
                {
                    files.Write();
                    Directory.CreateDirectory(Folder);
                    File.WriteAllText(FilePath, Change);
                    report.State = AgentSetupState.Connected;
                    report.Changed = true;
                }
                files.DeleteOthers();
            });
        }

        public AgentSetupReport Disconnect()
        {
            return AgentSetupReport.Of(home, FilePath, report =>
            {
                Read(report);
                if (report.Problem != null)
                {
                    report.Problem += "; Pult его не меняет. Удалите файл сами";
                    return;
                }
                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                    if (!Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder);
                    report.State = AgentSetupState.Disconnected;
                    report.Changed = true;
                }
                files.DeleteAll();
            });
        }

        private void Read(AgentSetupReport report)
        {
            if (!File.Exists(FilePath)) return;
            Match own = new FileInfo(FilePath).Length > MaxBytes ? Match.Empty : Own.Match(File.ReadAllText(FilePath));
            if (!own.Success) report.Problem = "файл создан не Pult или изменён руками";
            else report.State = own.Groups[1].Value == Url && files.Present ? AgentSetupState.Connected : AgentSetupState.Outdated;
        }

        private static string Text(string url)
        {
            return "// Pult: plugin for the phone, written by Pult; to remove: Pult.exe agent disconnect opencode\n"
                + "export { default } from \"" + url + "\"\n";
        }
    }
}
