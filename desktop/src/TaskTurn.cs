using System;
using System.IO;
using System.Threading;

namespace Pult
{
    internal sealed class TaskTurn : IDisposable
    {
        private const int RetryMs = 50;

        private readonly FileStream file;

        private TaskTurn(FileStream file)
        {
            this.file = file;
        }

        public static string FilePath
        {
            get { return UserDataPaths.File("task-turn.lock"); }
        }

        public static TaskTurn Take(TimeSpan spacing)
        {
            var turn = new TaskTurn(Open());
            turn.KeepSpacing(spacing);
            return turn;
        }

        public void Dispose()
        {
            file.Dispose();
        }

        private static FileStream Open()
        {
            while (true)
            {
                try
                {
                    UserDataPaths.Ensure();
                    return new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException error)
                {
                    if (!AppLog.IsSharingViolation(error)) throw PathProblem.Closed("the data folder of Pult is not writable: " + error.Message);
                }
                catch (UnauthorizedAccessException error)
                {
                    throw PathProblem.Closed("the data folder of Pult is not writable: " + error.Message);
                }
                Thread.Sleep(RetryMs);
            }
        }

        private void KeepSpacing(TimeSpan spacing)
        {
            var bytes = new byte[sizeof(long)];
            if (file.Read(bytes, 0, bytes.Length) == bytes.Length)
            {
                long passed = DateTime.UtcNow.Ticks - BitConverter.ToInt64(bytes, 0);
                if (passed >= 0 && passed < spacing.Ticks) Thread.Sleep(TimeSpan.FromTicks(spacing.Ticks - passed));
            }
            file.Position = 0;
            file.Write(BitConverter.GetBytes(DateTime.UtcNow.Ticks), 0, sizeof(long));
            file.Flush();
        }
    }
}
