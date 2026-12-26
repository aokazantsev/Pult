using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pult.Tests
{
    internal sealed class PluginRig
    {
        public readonly FakeRelay Relay = new FakeRelay();
        public readonly string State = Path.Combine(Path.GetTempPath(), "PultPlugins-" + Guid.NewGuid().ToString("N"));
        public readonly string Pair = "pair-" + Guid.NewGuid().ToString("N").Substring(0, 10);
        public readonly PluginLimits Limits = new PluginLimits();
        public readonly List<FakeLink> Links = new List<FakeLink>();
        public DateTime Now = DateTime.UtcNow;
        public DateTime PairedAt = DateTime.UtcNow.AddHours(-1);
        public Broker Broker;
        public PluginAgents Agents;

        public PluginRig(bool paired)
        {
            Limits.UtcNow = () => Now;
            Build();
            if (paired) Start(false);
        }

        public static long Unix(DateTime time)
        {
            return FeedEntry.Seconds(time);
        }

        public void Build()
        {
            Broker = ClaudeBroker.Create(Relay, TimeSpan.FromSeconds(5), 20, new DesktopSessions(null), State, 0, 0);
            Agents = new PluginAgents(Broker, Limits, Path.Combine(State, "board"));
        }

        public void Start(bool restored)
        {
            Broker.BeginSession(Pair, PairedAt, new List<string> { "D:\\work" }, restored);
            if (!restored) Phone("type", "hello", "protocol", new object[] { 2L }, "capabilities", new object[] { "choice" });
        }

        public void Restart()
        {
            Build();
            Start(true);
        }

        public static Dictionary<string, object> Map(params object[] pairs)
        {
            var map = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2) map[(string)pairs[i]] = pairs[i + 1];
            return map;
        }

        public void Phone(params object[] pairs)
        {
            Dictionary<string, object> message = Map(pairs);
            string problem = MessageRules.Check(message, "pc");
            if (problem != null) throw new Exception("test sends a bad phone message: " + problem);
            Broker.OnPhoneMessage(message);
        }

        public PluginPeer Connect(string agent, string folder, params string[] can)
        {
            Dictionary<string, object> hello = Map("type", "hello", "mac", new string('a', 43), "agent", agent, "name", "Агент " + agent, "agent_version", "1.2", "plugin_version", "3", "can", can.Cast<object>().ToArray());
            if (folder != null) hello["folder"] = folder;
            var link = new FakeLink();
            Links.Add(link);
            var peer = new PluginPeer(Checked(hello), link);
            Agents.Open(peer);
            return peer;
        }

        public static FakeLink LinkOf(PluginPeer peer)
        {
            return (FakeLink)peer.Link;
        }

        public string Say(PluginPeer peer, params object[] pairs)
        {
            return Agents.Receive(peer, Checked(Map(pairs)));
        }

        public void Thread(PluginPeer peer, string key, string status)
        {
            Say(peer, "type", "thread", "thread", key, "title", "Тред " + key, "folder", "D:\\work\\demo", "status", status);
        }

        public void Entry(PluginPeer peer, string thread, string key, string history)
        {
            Entry(peer, thread, key, history, Unix(Now));
        }

        public void Entry(PluginPeer peer, string thread, string key, string history, long at)
        {
            Dictionary<string, object> entry = Map("type", "entry", "thread", thread, "key", key, "at", at, "kind", "assistant", "text", key);
            if (history != null) entry["history"] = history;
            Agents.Receive(peer, Checked(entry));
        }

        public void Permission(PluginPeer peer, string thread, string key)
        {
            Say(peer, "type", "request", "thread", thread, "request", key, "kind", "permission", "tool", "bash", "summary", "ls", "input", Map("command", "ls"));
        }

        public void Reply(PluginPeer peer, string id, string error)
        {
            if (error == null) Say(peer, "type", "reply", "id", id);
            else Say(peer, "type", "reply", "id", id, "error", error);
        }

        public ThreadState Find(string key)
        {
            return Broker.Hub.All().FirstOrDefault(t => PluginThread.Of(t).Key == key);
        }

        public void Pass(int seconds)
        {
            Now = Now.AddSeconds(seconds);
            Broker.Tick();
        }

        public List<string> Outcomes()
        {
            return Relay.Sent("resolved").Select(m => Json.String(m, "outcome")).ToList();
        }

        public List<Dictionary<string, object>> Commands(string type)
        {
            return Links.SelectMany(l => l.Sent(type)).ToList();
        }

        public List<Dictionary<string, object>> Feed()
        {
            return Relay.Sent("feed").SelectMany(m => Json.Items(m, "entries")).Cast<Dictionary<string, object>>().ToList();
        }

        public static Dictionary<string, object> Checked(Dictionary<string, object> message)
        {
            PluginMessage read = PluginRules.Read(System.Text.Encoding.UTF8.GetBytes(Json.Write(message)));
            if (read.Verdict != PluginVerdict.Accepted) throw new Exception("test sends a bad message: " + read.Problem);
            return read.Body;
        }

        public void Finish()
        {
            Broker.Stop();
            if (Relay.Problems.Count > 0) throw new Exception("bad messages to the phone: " + Relay.Problems[0]);
            if (Directory.Exists(State)) Directory.Delete(State, true);
        }
    }
}
