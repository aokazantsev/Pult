using System;
using System.Collections.Generic;

namespace Pult.Tests
{
    internal sealed class LateFolders : IFolderSource
    {
        public Action<IList<string>> Found;

        public void FindFolders(int limit, Action<IList<string>> found)
        {
            Found = found;
            found(new[] { "C:\\now" });
        }
    }
}
