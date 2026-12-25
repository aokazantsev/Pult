using System;
using System.Collections.Generic;

namespace Pult
{
    internal interface IFolderSource
    {
        void FindFolders(int limit, Action<IList<string>> found);
    }
}
