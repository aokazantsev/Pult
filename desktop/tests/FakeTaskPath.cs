using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult.Tests
{
    internal sealed class FakeTaskPath : ITaskPath, ITaskTalk
    {
        public readonly List<string> Asked = new List<string>();
        public readonly List<Dictionary<string, object>> Told = new List<Dictionary<string, object>>();
        public int Exchanges;
        public Func<PathProblem> Closed = () => null;
        public Func<Dictionary<string, object>, PathProblem> Before = message => null;
        public Func<Dictionary<string, object>, PathProblem> After = message => null;
        public Func<Dictionary<string, object>, Dictionary<string, object>> Answer;

        public T Exchange<T>(Func<ITaskTalk, T> talk)
        {
            Exchanges++;
            PathProblem problem = Closed();
            if (problem != null) throw problem;
            return talk(this);
        }

        public void Tell(Dictionary<string, object> message)
        {
            Record(message);
        }

        public Dictionary<string, object> Ask(Dictionary<string, object> question, Action delivered)
        {
            Record(question);
            if (delivered != null) delivered();
            PathProblem problem = After(question);
            if (problem != null) throw problem;
            Dictionary<string, object> answer = Answer(question);
            if (!TaskQuestions.Fits(question, answer)) throw new Exception("the test answers wrongly: " + Json.Write(answer));
            return answer;
        }

        public string Types
        {
            get { return string.Join(",", Asked.ToArray()); }
        }

        public int Count(string type)
        {
            return Asked.Count(t => t == type);
        }

        private void Record(Dictionary<string, object> message)
        {
            string refusal = TaskRules.Check(message, "pc");
            if (refusal != null) throw new Exception("the command sends a bad message: " + refusal);
            Asked.Add(Json.String(message, "type"));
            Told.Add(message);
            PathProblem problem = Before(message);
            if (problem != null) throw problem;
        }
    }
}
