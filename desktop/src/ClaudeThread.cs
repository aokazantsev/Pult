using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class ClaudeThread : IAgentThread
    {
        public const int MaxTranscripts = 4;

        private readonly IAgent agent;

        public string HostId;
        public string EventTitle;
        public string TranscriptTitle;
        public string MetaTitle;
        public string FirstUser;
        public bool DesktopApp;
        public int Interruptions;
        public readonly List<string> SessionIds = new List<string>();
        public readonly List<TranscriptCursor> Cursors = new List<TranscriptCursor>();
        public readonly List<PhoneText> PhoneTexts = new List<PhoneText>();

        public ClaudeThread(IAgent agent)
        {
            this.agent = agent;
        }

        public IAgent Agent
        {
            get { return agent; }
        }

        public string AgentName
        {
            get { return null; }
        }

        public IList<string> Can
        {
            get { return new string[0]; }
        }

        public static ClaudeThread Of(ThreadState state)
        {
            return (ClaudeThread)state.Source;
        }

        public string PickTitle()
        {
            return ThreadTitle.Pick(TranscriptTitle, EventTitle, MetaTitle, FirstUser);
        }

        public void Save(Dictionary<string, object> map)
        {
            var transcripts = new Dictionary<string, object>();
            foreach (TranscriptCursor cursor in Cursors) transcripts[cursor.Path] = cursor.Offset;
            map["desktop_app"] = DesktopApp;
            map["sessions"] = new List<object>(SessionIds);
            map["transcripts"] = transcripts;
            map["phone_texts"] = PhoneTexts.Select(p => (object)new Dictionary<string, object> { { "text", p.Text }, { "request_id", p.RequestId } }).ToList();
            ThreadState.Put(map, "host", HostId);
            ThreadState.Put(map, "event_title", EventTitle);
            ThreadState.Put(map, "transcript_title", TranscriptTitle);
            ThreadState.Put(map, "meta_title", MetaTitle);
            ThreadState.Put(map, "first_user", FirstUser);
        }

        public static ClaudeThread FromStorage(IAgent agent, Dictionary<string, object> map)
        {
            var thread = new ClaudeThread(agent)
            {
                HostId = Json.String(map, "host"),
                EventTitle = Json.String(map, "event_title"),
                TranscriptTitle = Json.String(map, "transcript_title"),
                MetaTitle = Json.String(map, "meta_title"),
                FirstUser = Json.String(map, "first_user"),
                DesktopApp = Json.Bool(map, "desktop_app")
            };
            foreach (object item in Json.Items(map, "sessions"))
            {
                var text = item as string;
                if (text != null) thread.SessionIds.Add(text);
            }
            Dictionary<string, object> transcripts = Json.Object(map, "transcripts");
            if (transcripts != null)
            {
                foreach (KeyValuePair<string, object> pair in transcripts)
                {
                    TranscriptCursor cursor = TranscriptCursor.FromOffset(pair.Key, Convert.ToInt64(pair.Value));
                    if (cursor != null) thread.Cursors.Add(cursor);
                }
            }
            foreach (object item in Json.Items(map, "phone_texts"))
            {
                var phone = item as Dictionary<string, object>;
                string text = Json.String(phone, "text");
                string requestId = Json.String(phone, "request_id");
                if (text != null && requestId != null) thread.PhoneTexts.Add(new PhoneText { Text = text, RequestId = requestId });
            }
            return thread;
        }
    }
}
