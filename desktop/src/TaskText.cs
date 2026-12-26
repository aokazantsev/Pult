using System;
using System.Collections.Generic;
using System.Linq;

namespace Pult
{
    internal static class TaskText
    {
        public const int PieceLength = 16000;
        public const int PartBytes = MessageRules.MessageBytes - 1000;

        public static List<string> Pieces(string text)
        {
            var pieces = new List<string>();
            int start = 0;
            while (start < text.Length)
            {
                int end = start;
                for (int count = 0; count < PieceLength && end < text.Length; count++) end += IsPair(text, end) ? 2 : 1;
                pieces.Add(text.Substring(start, end - start));
                start = end;
            }
            return pieces;
        }

        public static List<string> Parts(string text)
        {
            var parts = new List<string>();
            int start = 0;
            do
            {
                int length = Whole(text, start, Math.Min(PartBytes, text.Length - start));
                while (MessageRules.Size(text.Substring(start, length)) > PartBytes) length = Whole(text, start, length * 9 / 10);
                parts.Add(text.Substring(start, length));
                start += length;
            }
            while (start < text.Length);
            return parts;
        }

        public static string Join(IEnumerable<object> pieces)
        {
            return string.Concat(pieces.Cast<string>());
        }

        private static int Whole(string text, int start, int length)
        {
            return length > 1 && start + length < text.Length && IsPair(text, start + length - 1) ? length - 1 : length;
        }

        private static bool IsPair(string text, int index)
        {
            return char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]);
        }
    }
}
