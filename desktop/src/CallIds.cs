using System;
using System.Collections.Generic;
using System.Globalization;

namespace Pult
{
    internal static class CallIds
    {
        public static string Map(Dictionary<string, string> known, string original)
        {
            if (StrictJson.IsIdentifier(original)) return original;
            string key = original ?? "";
            string mapped;
            if (!known.TryGetValue(key, out mapped))
            {
                mapped = "c" + (known.Count + 1).ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                known[key] = mapped;
            }
            return mapped;
        }
    }
}
