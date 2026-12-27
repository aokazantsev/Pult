using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Pult
{
    internal sealed class TaskOutput
    {
        public const string PromptName = "prompt.md";
        public const string AnswerName = "answer.md";
        public const string EventsName = "events.jsonl";
        public const string ResultName = "result.json";
        private const string LockName = "result.lock";
        private const int Attempts = 20;
        private const int RetryMs = 100;
        private const int MoveReplaceExisting = 1;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private readonly string folder;
        private readonly string task;

        public TaskOutput(string folder, string task)
        {
            this.folder = folder;
            this.task = task;
        }

        public string Prepare(byte[] prompt, Dictionary<string, object> running)
        {
            return Guard(() =>
            {
                DropContent();
                File.WriteAllBytes(PathOf(PromptName), prompt);
                WriteResult(running);
            });
        }

        public string PrepareAgain(Dictionary<string, object> running, out Dictionary<string, object> ready)
        {
            Dictionary<string, object> found = null;
            string problem = Guard(() =>
            {
                CheckOwner();
                found = Ready();
                if (found != null) return;
                DropContent();
                WriteResult(running);
            });
            ready = found;
            return problem;
        }

        public string Finish(string answer, IEnumerable<string> events, Dictionary<string, object> result, out Dictionary<string, object> ready)
        {
            Dictionary<string, object> found = null;
            string problem = Guard(() =>
            {
                CheckOwner();
                found = Ready();
                if (found != null) return;
                if (answer == null) WriteResult(result);
                else WriteWhole(answer, events, result);
            });
            ready = found;
            return problem;
        }

        private Dictionary<string, object> Ready()
        {
            Dictionary<string, object> saved = StateFiles.Read(PathOf(ResultName));
            long code = Json.Long(saved, "exit_code", -1);
            if ((code != 0 && code != 1) || Json.String(saved, "task") != task || !File.Exists(PathOf(AnswerName)) || !File.Exists(PathOf(EventsName))) return null;
            saved["exit_code"] = (int)code;
            return saved;
        }

        private void WriteWhole(string answer, IEnumerable<string> events, Dictionary<string, object> result)
        {
            bool isWhole = false;
            try
            {
                File.WriteAllText(PathOf(AnswerName), answer, Utf8);
                WriteEvents(events);
                WriteResult(result);
                isWhole = true;
            }
            finally
            {
                if (!isWhole) TryDropContent();
            }
        }

        private void TryDropContent()
        {
            try
            {
                DropContent();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private void DropContent()
        {
            File.Delete(PathOf(AnswerName));
            File.Delete(PathOf(EventsName));
        }

        private void CheckOwner()
        {
            Dictionary<string, object> current = StateFiles.Read(PathOf(ResultName));
            string owner = Json.String(current, "task");
            if (owner != null && owner != task) throw new IOException("the folder is taken by task " + owner);
        }

        private void WriteEvents(IEnumerable<string> events)
        {
            using (var writer = new StreamWriter(PathOf(EventsName), false, Utf8))
            {
                foreach (string line in events)
                {
                    writer.Write(line);
                    writer.Write('\n');
                }
            }
        }

        private void WriteResult(Dictionary<string, object> result)
        {
            string path = PathOf(ResultName);
            string temp = path + ".tmp";
            File.WriteAllText(temp, Json.Write(result), Utf8);
            Insist(() =>
            {
                if (!MoveFileEx(temp, path, MoveReplaceExisting)) throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
                return true;
            });
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string from, string to, int flags);

        private static T Insist<T>(Func<T> action)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (IOException)
                {
                    if (attempt == Attempts) throw;
                }
                catch (UnauthorizedAccessException)
                {
                    if (attempt == Attempts) throw;
                }
                Thread.Sleep(RetryMs);
            }
        }

        private FileStream Lock()
        {
            return Insist(() => new FileStream(PathOf(LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        }

        private string PathOf(string name)
        {
            return Path.Combine(folder, name);
        }

        private string Guard(Action write)
        {
            try
            {
                Directory.CreateDirectory(folder);
                using (Lock()) write();
                return null;
            }
            catch (IOException error)
            {
                return "the output folder is not written: " + folder + ": " + error.Message;
            }
            catch (UnauthorizedAccessException error)
            {
                return "the output folder is not written: " + folder + ": " + error.Message;
            }
            catch (ArgumentException error)
            {
                return "the output folder is not written: " + folder + ": " + error.Message;
            }
            catch (NotSupportedException error)
            {
                return "the output folder is not written: " + folder + ": " + error.Message;
            }
        }
    }
}
