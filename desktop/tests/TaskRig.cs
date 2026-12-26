using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal sealed class TaskRig : IDisposable
    {
        public readonly FakeRelayServer Server;
        public readonly TaskTiming Timing = TaskCommandTests.Fast();
        public readonly List<string> Asked = new List<string>();
        public readonly List<string> Known = new List<string>();
        public readonly string Folder = TaskCommandTests.NewFolder();
        public Func<Dictionary<string, object>, Dictionary<string, object>> Answer;
        public ClientPair Pairs;
        private readonly string address;

        public TaskRig()
        {
            TaskPair.Forget();
            int port = RelayTests.FreePort();
            address = "http://127.0.0.1:" + port;
            Server = new FakeRelayServer(port, "none", null);
            Answer = message => Json.String(message, "type") == "task_part" ? null : TaskMessages.State(Json.String(message, "task"), "working", 1, null, null, null);
            Timing.LinkPatience = TimeSpan.FromSeconds(20);
            Timing.StartPatience = TimeSpan.FromSeconds(5);
            StartPult();
        }

        public TaskPath Path
        {
            get { return new TaskPath(Ask, Timing); }
        }

        public void StartPult()
        {
            Pairs = new ClientPair(() => address, message =>
            {
                lock (Asked)
                {
                    Asked.Add(Json.String(message, "type"));
                    try
                    {
                        return Answer(message);
                    }
                    catch (Exception error)
                    {
                        Console.WriteLine("the answer of the test failed: " + error.Message);
                        throw;
                    }
                }
            });
        }

        public Dictionary<string, object> State(string task)
        {
            return Path.Exchange(talk => talk.Ask(TaskQuestions.State(task), null));
        }

        public Dictionary<string, object> Run()
        {
            return new TaskCommand(TaskCommandTests.NewRun(TaskCommandTests.NewFolder()), Path, Timing).Execute(new MemoryStream());
        }

        public PathProblem Problem()
        {
            try
            {
                State("k1");
                return null;
            }
            catch (PathProblem problem)
            {
                return problem;
            }
        }

        public int Joins
        {
            get { lock (Known) return Known.Count(k => k == null); }
        }

        public void Dispose()
        {
            Pairs.Stop();
            Server.Dispose();
            TaskPair.Forget();
        }

        private Dictionary<string, object> Ask(string pair)
        {
            lock (Known) Known.Add(pair);
            return Pairs == null ? ControlResult.Fail(ControlResult.NotRunning, "Pult is not running") : Pairs.Open(pair);
        }
    }
}
