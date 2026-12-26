using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Pult
{
    internal sealed class TaskPrompt
    {
        private const string TooLong = "the prompt is too long: at most 32 messages of 48000 bytes";

        public readonly byte[] Bytes;
        public readonly List<string> Parts;

        private TaskPrompt(byte[] bytes, List<string> parts)
        {
            Bytes = bytes;
            Parts = parts;
        }

        public static TaskPrompt Read(string path, out string problem)
        {
            byte[] bytes;
            string text;
            problem = null;
            try
            {
                if (new FileInfo(path).Length > (long)TaskRules.MaxParts * MessageRules.MessageBytes)
                {
                    problem = TooLong;
                    return null;
                }
                bytes = File.ReadAllBytes(path);
                int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                text = new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
            }
            catch (DecoderFallbackException)
            {
                problem = "the prompt file is not UTF-8: " + path;
                return null;
            }
            catch (IOException error)
            {
                problem = "the prompt file is not read: " + error.Message;
                return null;
            }
            catch (UnauthorizedAccessException error)
            {
                problem = "the prompt file is not read: " + error.Message;
                return null;
            }
            if (MessageRules.IsBlank(text))
            {
                problem = "the prompt file is empty: " + path;
                return null;
            }
            List<string> parts = TaskText.Parts(text);
            if (parts.Count <= TaskRules.MaxParts) return new TaskPrompt(bytes, parts);
            problem = TooLong;
            return null;
        }
    }
}
