using System;

namespace Pult
{
    internal sealed class TaskTiming
    {
        public TimeSpan Poll = TimeSpan.FromSeconds(5);
        public TimeSpan BusyPause = TimeSpan.FromSeconds(15);
        public TimeSpan StartPatience = TimeSpan.FromSeconds(15);
        public TimeSpan BusyPatience = TimeSpan.FromSeconds(90);
        public TimeSpan LinkPatience = TimeSpan.FromMinutes(5);
        public TimeSpan StopPatience = TimeSpan.FromSeconds(60);
        public TimeSpan Answer = TimeSpan.FromSeconds(10);
        public TimeSpan Session = TimeSpan.FromSeconds(20);
        public TimeSpan Hello = TimeSpan.FromSeconds(30);
        public TimeSpan TurnSpacing = TimeSpan.FromSeconds(1);
    }
}
