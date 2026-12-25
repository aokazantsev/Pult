using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pult
{
    internal sealed class DshPatch
    {
        private const string BeginMark = "# >>> Pult";
        private const string EndMark = "# <<< Pult";
        private const string UrlPlace = "PLUGIN-URL";
        private const string VersionPlace = "PLUGIN-VERSION";
        private const string EmptyList = "[]";
        private const string ForeignLines = "((?:\r?\n)*(?:-(?:[ \t][^\n]*)?\n(?:[^\n]*\n)*?)?)";
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        private static readonly Regex Marks = new Regex("^(" + BeginMark + "|" + EndMark + @")(?![A-Za-z0-9])", RegexOptions.Multiline);
        private static readonly Regex OwnBlock = new Regex("^" + Regex.Escape(Block(UrlPlace, VersionPlace)).Replace("\\n", "\r?\n").Replace(VersionPlace, "([0-9a-f]{12})").Replace(UrlPlace, "(file:///[^\r\n]*/dsh/\\1/dsh\\.mjs)").Replace(Regex.Escape(EndMark), ForeignLines + Regex.Escape(EndMark)) + "(\r?\n|\\z)", RegexOptions.Multiline);
        private static readonly Regex OwnId = new Regex("^[ \t-]*id:[ \t]*[\"']?pult(-[0-9a-f]+)?[\"']?[ \t]*(#.*)?\r?$", RegexOptions.Multiline);
        private static readonly Regex Item = new Regex(@"^-([ \t]|$)");
        private static readonly Regex EmptyLine = new Regex(@"^\[\][ \t]*(\r?\n|\z)", RegexOptions.Multiline);

        private readonly bool bom;
        private readonly string text;
        private readonly string lineBreak;
        private readonly Match own;

        public DshPatch(byte[] bytes)
        {
            bom = bytes.Take(Bom.Length).SequenceEqual(Bom);
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes, bom ? Bom.Length : 0, bytes.Length - (bom ? Bom.Length : 0));
            }
            catch (DecoderFallbackException)
            {
                Problem = "файл не в UTF-8";
                return;
            }
            int last = text.LastIndexOf('\n');
            lineBreak = last > 0 && text[last - 1] == '\r' ? "\r\n" : "\n";
            own = OwnBlock.Match(text);
            int marks = Marks.Matches(text).Count;
            bool intact = own.Success && marks == 2;
            if (marks > 0 && !intact) Problem = "блок Pult изменён руками";
            else if (OwnId.IsMatch(intact ? Replace(own.Index, own.Length, Foreign) : text)) Problem = "в файле есть ещё одна запись плагина Pult";
            else if (intact) Url = own.Groups[2].Value;
            else if (!IsList(text)) NotList = true;
        }

        public string Problem { get; private set; }

        public bool NotList { get; private set; }

        public string Url { get; private set; }

        private string Foreign
        {
            get
            {
                string lines = own.Groups[3].Value.Trim('\r', '\n');
                return lines.Length == 0 ? "" : lines + lineBreak;
            }
        }

        public static string Block(string url, string version)
        {
            return BeginMark + ": plugin for the phone, written by Pult; to remove: Pult.exe agent disconnect dsh\n"
                + "- insert:\n"
                + "    - id: pult-" + version + "\n"
                + "      name: " + url + "\n"
                + EndMark;
        }

        public byte[] With(string url, string version)
        {
            string block = Block(url, version).Replace("\n", lineBreak) + lineBreak;
            if (Url != null) return Encode(Replace(own.Index, own.Length, block + Foreign));
            if (IsEmptyList(text))
            {
                Match empty = EmptyLine.Match(text);
                return Encode(Replace(empty.Index, empty.Length, block));
            }
            bool open = text.Length > 0 && !text.EndsWith("\n", StringComparison.Ordinal);
            return Encode(text + (open ? lineBreak : "") + block);
        }

        public byte[] Without()
        {
            string rest = Replace(own.Index, own.Length, Foreign);
            if (rest.Trim().Length == 0) return null;
            return Encode(Content(rest).Any() ? rest : Replace(own.Index, own.Length, EmptyList + lineBreak));
        }

        private string Replace(int start, int length, string insertion)
        {
            return text.Substring(0, start) + insertion + text.Substring(start + length);
        }

        private byte[] Encode(string content)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(content);
            return bom ? Bom.Concat(bytes).ToArray() : bytes;
        }

        private static bool IsEmptyList(string content)
        {
            List<string> lines = Content(content).ToList();
            return lines.Count == 1 && lines[0].TrimEnd() == EmptyList;
        }

        private static bool IsList(string content)
        {
            List<string> lines = Content(content).ToList();
            if (lines.Count == 0 || IsEmptyList(content)) return true;
            return Item.IsMatch(lines[0]) && lines.All(l => l[0] == ' ' || l[0] == '\t' || Item.IsMatch(l));
        }

        private static IEnumerable<string> Content(string content)
        {
            return content.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#", StringComparison.Ordinal));
        }
    }
}
