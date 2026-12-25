using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Pult.Tests
{
    internal static class InterruptTests
    {
        private const string Title = "Десктоп";

        private static void Expect(bool condition, string message)
        {
            MessageTests.Expect(condition, message);
        }

        private static Rig NewRig()
        {
            var rig = new Rig(5);
            rig.WriteMeta("local_I", "s-i", "C:\\work\\proj", Title, null, null);
            Send(rig, "UserPromptSubmit", "s-i");
            return rig;
        }

        private static HookEvent Event(Rig rig, string name, string session, params object[] pairs)
        {
            return rig.Event(name, session, "C:\\work\\proj", session == "s-i" ? "local_I" : null, null, pairs);
        }

        private static FakeChannel Send(Rig rig, string name, string session, params object[] pairs)
        {
            var channel = new FakeChannel(HookAck.Taken);
            rig.Broker.Handle(Event(rig, name, session, pairs), TimeSpan.FromSeconds(1), channel);
            return channel;
        }

        private static HookEvent Permission(Rig rig, string session)
        {
            return Event(rig, "PermissionRequest", session, "tool_name", "Bash", "tool_input", new Dictionary<string, object> { { "command", "ls" } });
        }

        private static void Allow(Rig rig, string id)
        {
            rig.Broker.OnPhoneMessage(new Dictionary<string, object> { { "type", "permission_response" }, { "request_id", id }, { "decision", "allow" } });
        }

        private static string Status(Rig rig)
        {
            return Json.String(rig.LastThread(Title), "status");
        }

        private static void ExpectResolvedOnPc(Rig rig, string id)
        {
            List<Dictionary<string, object>> resolved = rig.Relay.Sent("resolved");
            Expect(resolved.Count == 1 && Json.String(resolved[0], "request_id") == id && Json.String(resolved[0], "outcome") == Outcome.ResolvedOnPc, "the card is closed once as resolved on the PC");
        }

        public static void FinishesTheTurn()
        {
            foreach (string reason in new[] { "stop", "permission_denied", "rewind", "other" })
            {
                Rig rig = NewRig();
                Expect(Status(rig) == "working", "working before the stop");
                FakeChannel channel = Send(rig, "Interrupt", "s-i", "reason", reason);
                Expect(channel.Deliveries == 1 && channel.Output == null, "the hook is released without a decision");
                Expect(Status(rig) == "done", reason + " gives done, got " + Status(rig));
                Expect(rig.Relay.Sent("text_request").Count == 0, "no text window after the stop");
                Send(rig, "UserPromptSubmit", "s-i");
                Expect(Status(rig) == "working", "the next turn works as usual");
                rig.NoProblems();
            }
        }

        public static void ClosesPermission()
        {
            Rig rig = NewRig();
            var channel = new FakeChannel(HookAck.Taken);
            Thread waiting = rig.Hook(Permission(rig, "s-i"), channel);
            string id = rig.WaitRequest("permission_request");
            Send(rig, "Interrupt", "s-i", "reason", "permission_denied");
            Expect(waiting.Join(3000), "the waiting hook is released");
            Expect(channel.Output == null, "no decision for the agent");
            ExpectResolvedOnPc(rig, id);
            Expect(Status(rig) == "done" && !(bool)rig.LastThread(Title)["pc_dialog"], "done, no dialog on the PC");
            Expect(rig.Broker.OpenRequests == 0, "nothing stays open");
            rig.NoProblems();
        }

        public static void ClosesTextWindow()
        {
            Rig rig = NewRig();
            Thread waiting = rig.Hook(Event(rig, "Stop", "s-i"), new FakeChannel(HookAck.Taken));
            string id = rig.WaitRequest("text_request");
            Send(rig, "Interrupt", "s-i", "reason", "stop");
            Expect(waiting.Join(3000), "the waiting hook is released");
            ExpectResolvedOnPc(rig, id);
            Expect(Status(rig) == "done", "done");
        }

        public static void ClosesGhost()
        {
            Rig rig = NewRig();
            rig.Broker.Claude().ChoiceDelivery = false;
            rig.Hello("choice");
            var option = new Dictionary<string, object> { { "label", "A" } };
            var question = new Dictionary<string, object> { { "question", "Как?" }, { "options", new object[] { option } } };
            Send(rig, "PermissionRequest", "s-i", "tool_name", "AskUserQuestion", "tool_input", new Dictionary<string, object> { { "questions", new object[] { question } } });
            string id = rig.WaitRequest("choice_request");
            Send(rig, "Interrupt", "s-i", "reason", "stop");
            ExpectResolvedOnPc(rig, id);
            Expect(!(bool)rig.LastThread(Title)["pc_dialog"], "no dialog on the PC");
        }

        public static void LeavesOtherThreads()
        {
            Rig rig = NewRig();
            rig.Start("s-other", "C:\\work\\proj", null);
            Thread waiting = rig.Hook(Permission(rig, "s-other"), new FakeChannel(HookAck.Taken));
            string id = rig.WaitRequest("permission_request");
            Send(rig, "Interrupt", "s-i", "reason", "stop");
            Expect(!waiting.Join(200) && rig.Broker.OpenRequests == 1, "the other thread still waits for the phone");
            Allow(rig, id);
            Expect(waiting.Join(3000), "and gets its answer");
            Expect(Status(rig) == "done", "the stopped thread stays done");
        }

        public static void WinsOverTakenAnswer()
        {
            Rig rig = NewRig();
            var channel = new CallbackChannel(delegate { Send(rig, "Interrupt", "s-i", "reason", "stop"); });
            Thread waiting = rig.Hook(Permission(rig, "s-i"), channel);
            Allow(rig, rig.WaitRequest("permission_request"));
            Expect(waiting.Join(3000), "answered");
            Expect(Json.String(rig.Relay.Sent("resolved").Single(), "outcome") == Outcome.Answered, "the outcome is the phone answer");
            Expect(Status(rig) == "done", "the stop came after the answer: done, got " + Status(rig));
        }

        public static void KeepsMarkOffWhenHookDies()
        {
            Rig rig = NewRig();
            var channel = new CallbackChannel(delegate { Send(rig, "Interrupt", "s-i", "reason", "stop"); });
            Thread waiting = rig.Hook(Permission(rig, "s-i"), channel);
            rig.WaitRequest("permission_request");
            channel.Gone = true;
            Expect(waiting.Join(3000), "released");
            Expect(!(bool)rig.LastThread(Title)["pc_dialog"], "the stopped turn has no dialog on the PC");
            Expect(Status(rig) == "done", "done");
        }

        public static void ClosesRequestStillOpening()
        {
            foreach (string type in new[] { "permission_request", "text_request" })
            {
                Rig rig = NewRig();
                rig.Relay.RouteChecked = delegate { Send(rig, "Interrupt", "s-i", "reason", "stop"); };
                Thread waiting = rig.Hook(type == "text_request" ? Event(rig, "Stop", "s-i") : Permission(rig, "s-i"), new FakeChannel(HookAck.Taken));
                Expect(waiting.Join(3000), type + ": the hook is released");
                ExpectResolvedOnPc(rig, Json.String(rig.Relay.Sent(type).Single(), "request_id"));
                Expect(Status(rig) == "done" && !(bool)rig.LastThread(Title)["pc_dialog"], type + ": done, no dialog on the PC");
            }
        }

        public static void InterruptedToolDoesNotResume()
        {
            Rig rig = NewRig();
            Send(rig, "Interrupt", "s-i", "reason", "stop");
            Send(rig, "PostToolUseFailure", "s-i", "tool_name", "Bash", "is_interrupt", true);
            Expect(Status(rig) == "done", "the late failure of the cut tool keeps done");
            Send(rig, "PostToolUseFailure", "s-i", "tool_name", "Bash", "is_interrupt", false);
            Expect(Status(rig) == "working", "an ordinary failure works as before");
        }
    }
}
