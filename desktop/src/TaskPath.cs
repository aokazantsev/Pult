using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class TaskPath : ITaskPath
    {
        private const int ClaimTimeoutMs = 15000;

        private readonly Func<string, Dictionary<string, object>> askPult;
        private readonly TaskTiming timing;

        public TaskPath(Func<string, Dictionary<string, object>> askPult, TaskTiming timing)
        {
            this.askPult = askPult;
            this.timing = timing;
        }

        public static Dictionary<string, object> AskRunningPult(string pair)
        {
            ControlCommand command = new ControlCommand { Name = ControlCommand.ClientPair };
            var args = new List<string> { command.Name };
            if (pair != null) args.Add(pair);
            return ControlClient.Send(ControlChannel.PipeName, args, ControlClient.AnswerSeconds(command));
        }

        public T Exchange<T>(Func<ITaskTalk, T> talk)
        {
            using (TaskTurn.Take(timing.TurnSpacing))
            {
                Dictionary<string, object> offer;
                using (TaskPair saved = TaskPair.Load())
                {
                    Dictionary<string, object> answer = Ask(saved == null ? null : saved.Id);
                    offer = Json.Object(answer, "offer");
                    if (offer == null && saved != null && Json.String(answer, "pair") == saved.Id)
                    {
                        using (TaskTalk known = TaskTalk.Open(saved, timing))
                        {
                            if (known != null) return talk(known);
                        }
                    }
                }
                offer = offer ?? Json.Object(Ask(null), "offer");
                if (offer == null) throw PathProblem.Closed("Pult did not make a pairing offer");
                using (TaskPair pair = Join(offer))
                using (TaskTalk fresh = TaskTalk.Open(pair, timing))
                {
                    if (fresh == null) throw PathProblem.Broken("the server does not know the new pair");
                    Greet(fresh);
                    AppLog.Append("task client: paired " + pair.Id);
                    return talk(fresh);
                }
            }
        }

        private Dictionary<string, object> Ask(string pair)
        {
            Dictionary<string, object> answer = askPult(pair);
            if (Json.Bool(answer, "ok")) return answer;
            string error = Json.String(answer, "error");
            string message = Json.String(answer, "message") ?? "Pult refused the pair";
            throw error == ControlResult.NotRunning || error == ControlResult.Refused ? PathProblem.Closed(message) : PathProblem.Broken(message);
        }

        private static TaskPair Join(Dictionary<string, object> offer)
        {
            TaskPair pair = TaskPair.Create(offer);
            RelayResponse response = RelayHttp.PostJson(pair.Server + "/v2/claims/" + pair.Id, pair.Claim(Json.String(offer, "k")), ClaimTimeoutMs);
            if (response.Status == 200) return pair;
            pair.Dispose();
            if (response.Status >= 400 && response.Status < 500) TaskPair.Forget();
            throw PathProblem.Refused("pairing", response);
        }

        private static void Greet(TaskTalk talk)
        {
            if (talk.AwaitHello()) return;
            talk.Delete("no_hello");
            TaskPair.Forget();
            throw PathProblem.Broken("Pult did not answer over the server while pairing");
        }
    }
}
