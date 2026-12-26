using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal sealed class BoardTask
    {
        public string Name;
        public long Order;
        public string Agent;
        public string Thread;
        public bool IsContinuation;
        public string Folder;
        public string Mode;
        public string Title;
        public string Model;
        public string Text;
        public long Accepted;
        public long Deadline;
        public string State;
        public long? Ended;
        public string Reason;
        public string Error;
        public string Note;
        public string Cause;
        public bool Confirmed;
        public long Creates;
        public bool OwesStop;
        public long AnswerParts;
        public Dictionary<string, object> Tokens;
        public string AnswerModel;
        public bool Truncated;

        public TaskFeed Feed;
        public readonly Dictionary<string, PluginPeer> Links = new Dictionary<string, PluginPeer>(StringComparer.Ordinal);
        public long AskedAt;
        public bool IsAsking;
        public bool AsksAgain;
        public string HistoryId;
        public long HistoryAt;
        public long LastChance;

        public bool IsOver
        {
            get { return Ended.HasValue; }
        }

        public bool IsRefused
        {
            get { return Reason != null; }
        }

        public bool IsClosing
        {
            get { return State != null && !IsOver; }
        }

        public bool IsRunning
        {
            get { return Confirmed && !IsOver && Cause == null && !IsClosing; }
        }

        public static BoardTask From(Dictionary<string, object> message, string text, long now)
        {
            return new BoardTask
            {
                Name = Json.String(message, "task"),
                Agent = Json.String(message, "agent"),
                Thread = Json.String(message, "thread"),
                IsContinuation = message.ContainsKey("thread"),
                Folder = Json.String(message, "folder"),
                Mode = Json.String(message, "mode"),
                Title = Json.String(message, "title"),
                Model = Json.String(message, "model"),
                Text = text,
                Accepted = now,
                Deadline = now + Json.Long(message, "timeout", 0)
            };
        }

        public Dictionary<string, object> CreateCommand(string id)
        {
            var command = new Dictionary<string, object> { { "type", "create" }, { "id", id }, { "task", Name }, { "mode", Mode } };
            if (IsContinuation)
            {
                command["thread"] = Thread;
            }
            else
            {
                command["folder"] = Folder;
                ThreadState.Put(command, "title", Title);
                ThreadState.Put(command, "model", Model);
            }
            command["text"] = TaskText.Pieces(Text);
            return command;
        }

        public Dictionary<string, object> ToRecord()
        {
            var record = new Dictionary<string, object>
            {
                { "task", Name },
                { "order", Order },
                { "agent", Agent },
                { "continues", IsContinuation },
                { "accepted", Accepted },
                { "deadline", Deadline },
                { "confirmed", Confirmed },
                { "creates", Creates },
                { "owes_stop", OwesStop },
                { "answer_parts", AnswerParts },
                { "truncated", Truncated }
            };
            ThreadState.Put(record, "thread", Thread);
            ThreadState.Put(record, "folder", Folder);
            ThreadState.Put(record, "mode", Mode);
            ThreadState.Put(record, "title", Title);
            ThreadState.Put(record, "model", Model);
            ThreadState.Put(record, "text", Text);
            ThreadState.Put(record, "state", State);
            ThreadState.Put(record, "reason", Reason);
            ThreadState.Put(record, "error", Error);
            ThreadState.Put(record, "note", Note);
            ThreadState.Put(record, "cause", Cause);
            ThreadState.Put(record, "answer_model", AnswerModel);
            if (Ended.HasValue) record["ended"] = Ended.Value;
            if (Tokens != null) record["tokens"] = Tokens;
            return record;
        }

        public static BoardTask FromRecord(Dictionary<string, object> record)
        {
            var task = new BoardTask
            {
                Name = Json.String(record, "task"),
                Order = Json.Long(record, "order", 0),
                Agent = Json.String(record, "agent"),
                Thread = Json.String(record, "thread"),
                IsContinuation = Json.Bool(record, "continues"),
                Folder = Json.String(record, "folder"),
                Mode = Json.String(record, "mode"),
                Title = Json.String(record, "title"),
                Model = Json.String(record, "model"),
                Text = Json.String(record, "text"),
                Accepted = Json.Long(record, "accepted", 0),
                Deadline = Json.Long(record, "deadline", 0),
                State = Json.String(record, "state"),
                Reason = Json.String(record, "reason"),
                Error = Json.String(record, "error"),
                Note = Json.String(record, "note"),
                Cause = Json.String(record, "cause"),
                Confirmed = Json.Bool(record, "confirmed"),
                Creates = Json.Long(record, "creates", 0),
                OwesStop = Json.Bool(record, "owes_stop"),
                AnswerParts = Json.Long(record, "answer_parts", 0),
                Tokens = Json.Object(record, "tokens"),
                AnswerModel = Json.String(record, "answer_model"),
                Truncated = Json.Bool(record, "truncated")
            };
            if (record.ContainsKey("ended")) task.Ended = Json.Long(record, "ended", 0);
            bool isWhole = StrictJson.IsIdentifier(task.Name) && task.Agent != null && task.Accepted > 0
                && (task.IsOver ? task.IsRefused || task.State != null : task.Deadline > 0 && (task.Confirmed ? task.Thread != null : task.Text != null));
            return isWhole ? task : null;
        }
    }
}
