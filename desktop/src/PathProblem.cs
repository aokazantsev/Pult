using System;

namespace Pult
{
    internal sealed class PathProblem : Exception
    {
        private const int RateLimited = 429;

        public readonly bool IsFinal;
        public readonly bool IsBusy;

        private PathProblem(string message, bool isFinal, bool isBusy)
            : base(message)
        {
            IsFinal = isFinal;
            IsBusy = isBusy;
        }

        public static PathProblem Broken(string message)
        {
            return new PathProblem(message, false, false);
        }

        public static PathProblem Closed(string message)
        {
            return new PathProblem(message, true, false);
        }

        public static PathProblem Refused(string what, RelayResponse response)
        {
            return new PathProblem("server: " + what + ": " + response.Describe(), false, response.Status == RateLimited);
        }
    }
}
