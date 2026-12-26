using System;
using System.IO;
using System.Threading;

namespace Pult
{
    internal sealed class DshSetup : IAgentSetup
    {
        public const string PatchFile = "cordis.patch.yml";
        private const int OpenAttempts = 10;
        private const int OpenRetryMs = 50;
        private const int MaxBytes = 4 * 1024 * 1024;

        private readonly string home;
        private readonly PluginFiles files;

        public DshSetup(string home, PluginFiles files)
        {
            this.home = home;
            this.files = files;
        }

        public static string DefaultHome
        {
            get { return HomeFrom(Environment.GetEnvironmentVariable("DSH_HOME")); }
        }

        public static string HomeFrom(string configured)
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string standard = Path.Combine(user, ".dsh");
            if (string.IsNullOrWhiteSpace(configured)) return standard;
            string path = configured.Trim();
            try
            {
                if (path == "~") return user;
                bool inUser = path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal);
                return Path.GetFullPath(inUser ? Path.Combine(user, path.Substring(2)) : path);
            }
            catch (ArgumentException)
            {
                return standard;
            }
            catch (NotSupportedException)
            {
                return standard;
            }
            catch (PathTooLongException)
            {
                return standard;
            }
        }

        public string Id
        {
            get { return "dsh"; }
        }

        public string Name
        {
            get { return "DeepSeek Harness"; }
        }

        public string Change
        {
            get { return DshPatch.Block(Url, files.Version); }
        }

        private string FilePath
        {
            get { return Path.Combine(home, PatchFile); }
        }

        private string Url
        {
            get { return new Uri(RealPath.Of(files.EntryPath)).AbsoluteUri; }
        }

        public AgentSetupReport Look()
        {
            return Guarded(report =>
            {
                if (File.Exists(FilePath)) Read(report, FileAccess.Read, (stream, patch) => { });
            });
        }

        public AgentSetupReport Connect()
        {
            return Guarded(report =>
            {
                if (!Directory.Exists(home))
                {
                    report.Problem = "нет папки " + home + ": сначала запустите " + Name;
                    return;
                }
                bool repaired = !files.Present;
                files.Write();
                Read(report, FileAccess.ReadWrite, (stream, patch) =>
                {
                    if (patch.NotList) report.Problem = "файл не список YAML";
                    if (report.Problem != null)
                    {
                        report.Problem += "; Pult его не меняет. Впишите в список сами вместо прежнего блока Pult:\n" + Change;
                        return;
                    }
                    report.Changed = repaired || report.State != AgentSetupState.Connected;
                    if (report.State != AgentSetupState.Connected) Write(stream, patch.With(Url, files.Version));
                    report.State = AgentSetupState.Connected;
                });
                if (report.Problem == null) files.DeleteOthers();
            });
        }

        public AgentSetupReport Disconnect()
        {
            return Guarded(report =>
            {
                bool empty = false;
                if (File.Exists(FilePath)) Read(report, FileAccess.ReadWrite, (stream, patch) =>
                {
                    if (report.Problem != null)
                    {
                        report.Problem += "; Pult его не меняет. Удалите запись плагина Pult сами";
                        return;
                    }
                    if (patch.Url == null) return;
                    byte[] rest = patch.Without();
                    empty = rest == null;
                    if (!empty) Write(stream, rest);
                    report.State = AgentSetupState.Disconnected;
                    report.Changed = true;
                });
                if (empty) File.Delete(FilePath);
                if (report.Problem == null) files.DeleteAll();
            });
        }

        private AgentSetupReport Guarded(Action<AgentSetupReport> action)
        {
            var report = new AgentSetupReport { File = FilePath, State = Directory.Exists(home) ? AgentSetupState.Disconnected : AgentSetupState.NotInstalled };
            try
            {
                action(report);
            }
            catch (IOException error)
            {
                report.Problem = error.Message;
            }
            catch (UnauthorizedAccessException error)
            {
                report.Problem = error.Message;
            }
            return report;
        }

        private void Read(AgentSetupReport report, FileAccess access, Action<FileStream, DshPatch> action)
        {
            using (FileStream stream = Open(access))
            {
                if (stream.Length > MaxBytes) throw new IOException("файл больше " + MaxBytes / 1024 / 1024 + " МиБ");
                var bytes = new byte[stream.Length];
                int length = 0;
                while (length < bytes.Length) length += stream.Read(bytes, length, bytes.Length - length);
                var patch = new DshPatch(bytes);
                report.Problem = patch.Problem;
                if (patch.Url != null) report.State = patch.Url == Url && files.Present ? AgentSetupState.Connected : AgentSetupState.Outdated;
                action(stream, patch);
            }
        }

        private FileStream Open(FileAccess access)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return new FileStream(FilePath, access == FileAccess.Read ? FileMode.Open : FileMode.OpenOrCreate, access, access == FileAccess.Read ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read);
                }
                catch (IOException)
                {
                    if (attempt == OpenAttempts) throw;
                    Thread.Sleep(OpenRetryMs);
                }
            }
        }

        private static void Write(FileStream stream, byte[] content)
        {
            stream.Position = 0;
            stream.Write(content, 0, content.Length);
            stream.SetLength(content.Length);
        }
    }
}
