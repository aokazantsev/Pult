using System;

namespace Pult
{
    internal interface ITaskPath
    {
        T Exchange<T>(Func<ITaskTalk, T> talk);
    }
}
