using System;
using System.Collections.Generic;

namespace Pult
{
    internal sealed class PairRole
    {
        public static readonly PairRole Phone = new PairRole("phone", "pair.txt", "claim.txt", message => MessageRules.Check(message, "pc"));
        public static readonly PairRole Client = new PairRole("client", "client-pair.txt", "client-claim.txt", message => TaskRules.IsCommand(message) ? null : "not a message of the client");

        public readonly string Name;
        public readonly string PairFile;
        public readonly string ClaimFile;
        public readonly Func<Dictionary<string, object>, string> Check;

        private PairRole(string name, string pairFile, string claimFile, Func<Dictionary<string, object>, string> check)
        {
            Name = name;
            PairFile = pairFile;
            ClaimFile = claimFile;
            Check = check;
        }
    }
}
