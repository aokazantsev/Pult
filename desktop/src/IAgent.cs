using System.Collections.Generic;

namespace Pult
{
    internal interface IAgent : IFolderSource
    {
        void BeginSession();

        bool Restore(ThreadState thread, Dictionary<string, object> saved);

        void EndSession();

        void Forget(ThreadState thread);

        void Sync();

        void Tick();

        void RouteChanged();

        void Answer(PendingRequest request, Dictionary<string, object> response);

        void Execute(PhoneCommand command);

        void Stop();
    }
}
