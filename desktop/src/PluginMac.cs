using System.Security.Cryptography;
using System.Text;

namespace Pult
{
    internal static class PluginMac
    {
        public const string PultRole = "pult";
        public const string PluginRole = "plugin";

        public static string Text(string role, string pluginNonce, string pultNonce)
        {
            return string.Join("\n", new[] { "pult-agent/1", role, pluginNonce, pultNonce });
        }

        public static string Compute(string secret, string role, string pluginNonce, string pultNonce)
        {
            using (var hmac = new HMACSHA256(Encoding.ASCII.GetBytes(secret))) return Base64Url.Encode(hmac.ComputeHash(Encoding.UTF8.GetBytes(Text(role, pluginNonce, pultNonce))));
        }
    }
}
