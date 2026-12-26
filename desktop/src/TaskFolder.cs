using System.IO;

namespace Pult
{
    internal static class TaskFolder
    {
        public static bool Exists(string path)
        {
            if (path == null) return false;
            bool isFull = (path.Length > 2 && path[1] == ':' && IsSlash(path[2])) || (path.Length > 2 && IsSlash(path[0]) && IsSlash(path[1]));
            return isFull && Directory.Exists(path);
        }

        private static bool IsSlash(char symbol)
        {
            return symbol == '\\' || symbol == '/';
        }
    }
}
