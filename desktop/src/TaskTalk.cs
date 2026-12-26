using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;

namespace Pult
{
    internal sealed class TaskTalk : ITaskTalk, IDisposable
    {
        private const string Side = "phone";
        private const int Attempts = 3;

        private readonly TaskPair pair;
        private readonly TaskTiming timing;
        private readonly RelayLine line;
        private readonly BlockingCollection<KeyValuePair<string, string>> inbox = new BlockingCollection<KeyValuePair<string, string>>();
        private HttpWebRequest request;
        private volatile bool closed;
        private volatile RelayResponse refusal;
        private volatile string broken = "the server closed it";

        private TaskTalk(TaskPair pair, TaskTiming timing)
        {
            this.pair = pair;
            this.timing = timing;
            line = new RelayLine(pair.Server, pair.Id, Side, pair.Keys);
        }

        public static TaskTalk Open(TaskPair pair, TaskTiming timing)
        {
            var talk = new TaskTalk(pair, timing);
            bool entered = false;
            try
            {
                entered = talk.Enter();
            }
            finally
            {
                if (!entered) talk.Dispose();
            }
            return entered ? talk : null;
        }

        public void Tell(Dictionary<string, object> message)
        {
            RelayResponse response = Send(message);
            if (response.Status != 202) throw PathProblem.Refused("message", response);
        }

        public Dictionary<string, object> Ask(Dictionary<string, object> question, Action delivered)
        {
            for (int attempt = 0; attempt < Attempts; attempt++)
            {
                bool isRefused = false;
                try
                {
                    RelayResponse response = Send(question);
                    isRefused = response.Status >= 400 && response.Status < 500;
                    if (isRefused) throw PathProblem.Refused("message", response);
                }
                finally
                {
                    if (!isRefused && delivered != null) delivered();
                }
                Dictionary<string, object> answer = Await(timing.Answer, message => TaskQuestions.Fits(question, message));
                if (answer != null) return answer;
            }
            throw PathProblem.Broken("Pult does not answer over the server");
        }

        public bool AwaitHello()
        {
            return Await(timing.Hello, message => Json.String(message, "type") == "hello" && TaskRules.Check(message, "client") == null) != null;
        }

        public void Delete(string reason)
        {
            line.Post("delete", "{\"reason\":\"" + reason + "\"}");
        }

        public void Dispose()
        {
            closed = true;
            if (request != null) request.Abort();
        }

        public static bool IsGone(RelayResponse response)
        {
            return response.Status == 404 || response.Status == 410;
        }

        private bool Enter()
        {
            RelayResponse response = line.Challenge();
            if (IsGone(response)) return false;
            string challenge = Json.String(response.Json, "challenge");
            if (response.Status != 200 || !StrictJson.IsIdentifier(challenge)) throw PathProblem.Refused("login", response);
            request = line.Login(challenge);
            new Thread(Read) { IsBackground = true, Name = "task stream" }.Start();
            KeyValuePair<string, string> first;
            if (inbox.TryTake(out first, timing.Session))
            {
                Dictionary<string, object> session = StrictJson.TryParseObject(first.Value);
                string stream = Json.String(session, "stream");
                if (first.Key != "server" || Json.String(session, "type") != "session" || !StrictJson.IsIdentifier(stream)) throw PathProblem.Broken("server: login: no session");
                line.Begin(stream);
                return true;
            }
            if (refusal == null) throw PathProblem.Broken("server: login: " + (inbox.IsCompleted ? broken : "no answer"));
            if (IsGone(refusal)) return false;
            throw PathProblem.Refused("login", refusal);
        }

        private void Read()
        {
            try
            {
                refusal = RelayLine.Read(request, () => !closed, (name, data) => inbox.Add(new KeyValuePair<string, string>(name, data)));
            }
            catch (Exception error)
            {
                broken = error.Message;
            }
            finally
            {
                inbox.CompleteAdding();
            }
        }

        private Dictionary<string, object> Await(TimeSpan limit, Func<Dictionary<string, object>, bool> fits)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                TimeSpan left = limit - clock.Elapsed;
                KeyValuePair<string, string> item;
                if (left <= TimeSpan.Zero || !inbox.TryTake(out item, left))
                {
                    if (inbox.IsCompleted) throw PathProblem.Broken("the connection to the server is lost: " + broken);
                    return null;
                }
                Dictionary<string, object> message = Open(item.Key, StrictJson.TryParseObject(item.Value));
                if (message != null && fits(message)) return message;
            }
        }

        private Dictionary<string, object> Open(string kind, Dictionary<string, object> payload)
        {
            if (kind == "server" && Json.String(payload, "type") == "pair_deleted") throw PathProblem.Broken("the pair is deleted: " + Json.String(payload, "reason"));
            if (kind != "message") return null;
            OpenedEnvelope envelope = Envelope.Open(pair.Directions, pair.Id, Side, payload);
            if (!envelope.Accepted) return null;
            if (Json.Long(payload, "ttl", 0) > 0) line.Post("acks", Json.Write(new Dictionary<string, object> { { "ids", new[] { envelope.Id } } }));
            return envelope.Inner;
        }

        private RelayResponse Send(Dictionary<string, object> message)
        {
            string body = Envelope.Seal(pair.Directions, pair.Id, Side, "client-" + Guid.NewGuid().ToString("N"), FeedEntry.Seconds(DateTime.UtcNow), 0, Json.Write(message));
            for (int attempt = 1; ; attempt++)
            {
                RelayResponse response = line.Post("messages", body);
                if (response.Status != 409 || response.Error != "replay" || attempt == Attempts) return response;
            }
        }
    }
}
