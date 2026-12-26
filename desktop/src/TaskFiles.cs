using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Pult
{
    internal sealed class TaskFiles
    {
        private const string Record = ".json";
        private const string Answer = ".answer";
        private const string Feed = ".feed";
        private const int NameLength = 40;
        private static readonly string[] Extensions = { Record, Answer, Feed };

        private readonly string folder;
        private readonly Dictionary<long, long> pageStarts = new Dictionary<long, long>();
        private string pagedTask;

        public TaskFiles(string folder)
        {
            this.folder = folder;
        }

        public bool Save(BoardTask task)
        {
            return StateFiles.WriteThrough(PathOf(task.Name, Record), new[] { task.ToRecord() });
        }

        public List<BoardTask> Load(DateTime oldestUtc)
        {
            string[] paths = Files();
            List<BoardTask> tasks = paths.Where(p => Path.GetExtension(p) == Record).Select(Read).Where(t => t != null).OrderBy(t => t.Order).ToList();
            var known = new HashSet<string>(tasks.SelectMany(t => Extensions.Select(e => PathOf(t.Name, e))), StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths.Where(p => !known.Contains(p) && File.GetLastWriteTimeUtc(p) < oldestUtc)) PairRecord.Delete(path);
            return tasks;
        }

        public void Forget(string task)
        {
            if (pagedTask == task) pagedTask = null;
            foreach (string extension in Extensions) PairRecord.Delete(PathOf(task, extension));
        }

        public bool SaveAnswer(string task, IEnumerable<string> parts)
        {
            return StateFiles.WriteThrough(PathOf(task, Answer), parts.Select(p => new Dictionary<string, object> { { "text", p } }));
        }

        public string ReadAnswer(string task, long part)
        {
            return Json.String(Json.TryParseObject(StateFiles.ReadLines(PathOf(task, Answer)).ElementAtOrDefault((int)part - 1) ?? ""), "text");
        }

        public void AppendFeed(string task, IEnumerable<Dictionary<string, object>> lines)
        {
            StateFiles.Append(PathOf(task, Feed), lines.Select(Json.Write));
        }

        public List<Dictionary<string, object>> ReopenFeed(string task)
        {
            string path = PathOf(task, Feed);
            StateFiles.EndLine(path);
            return StateFiles.ReadLines(path).Select(Json.TryParseObject).Where(IsFeedLine).ToList();
        }

        public List<object> Page(string task, long after, int limit, out bool more)
        {
            if (pagedTask != task) pageStarts.Clear();
            pagedTask = task;
            var entries = new List<object>();
            long seq;
            long position;
            seq = pageStarts.TryGetValue(after, out position) ? after : 0;
            more = false;
            try
            {
                string path = PathOf(task, Feed);
                if (!File.Exists(path)) return entries;
                using (var stream = new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), 65536))
                {
                    stream.Position = position;
                    int size = 0;
                    long next = position;
                    for (byte[] bytes = ReadLine(stream); bytes != null; bytes = ReadLine(stream))
                    {
                        long start = next;
                        next += bytes.Length + 1;
                        Dictionary<string, object> line = Json.TryParseObject(Encoding.UTF8.GetString(bytes));
                        if (!IsFeedLine(line) || ++seq <= after) continue;
                        Dictionary<string, object> entry = Json.Object(line, "entry");
                        entry["seq"] = seq;
                        size += MessageRules.Size(entry) + 1;
                        if (size > limit && entries.Count > 0)
                        {
                            pageStarts[seq - 1] = start;
                            more = true;
                            return entries;
                        }
                        entries.Add(entry);
                    }
                }
            }
            catch (IOException error)
            {
                AppLog.Append("the feed of a task is not read: " + error.Message);
            }
            catch (UnauthorizedAccessException error)
            {
                AppLog.Append("the feed of a task is not read: " + error.Message);
            }
            return entries;
        }

        private static byte[] ReadLine(Stream stream)
        {
            var bytes = new MemoryStream();
            for (int value = stream.ReadByte(); value >= 0; value = stream.ReadByte())
            {
                if (value == '\n') return bytes.ToArray();
                bytes.WriteByte((byte)value);
            }
            return bytes.Length == 0 ? null : bytes.ToArray();
        }

        private static bool IsFeedLine(Dictionary<string, object> line)
        {
            return Json.Object(line, "entry") != null;
        }

        private BoardTask Read(string path)
        {
            Dictionary<string, object> record = StateFiles.Read(path);
            BoardTask task = record == null ? null : BoardTask.FromRecord(record);
            if (task != null && string.Equals(PathOf(task.Name, Record), path, StringComparison.OrdinalIgnoreCase)) return task;
            AppLog.Append("task record " + Path.GetFileName(path) + " is damaged, skipped");
            return null;
        }

        private string[] Files()
        {
            try
            {
                return Directory.Exists(folder) ? Directory.GetFiles(folder) : new string[0];
            }
            catch (IOException error)
            {
                AppLog.Append("the task board is not read: " + error.Message);
            }
            catch (UnauthorizedAccessException error)
            {
                AppLog.Append("the task board is not read: " + error.Message);
            }
            return new string[0];
        }

        private string PathOf(string task, string extension)
        {
            using (var sha = SHA256.Create())
            {
                string name = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(task))).Replace("-", "").ToLowerInvariant();
                return Path.Combine(folder, name.Substring(0, NameLength) + extension);
            }
        }
    }
}
