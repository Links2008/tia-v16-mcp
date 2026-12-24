using System;
using System.Text.Json;

namespace SiemensMCPServer.Mcp
{
    internal static class PlcsimLanguagePolicy
    {
        internal static bool ReadConsent(JsonElement args)
        {
            bool seen = false, consent = false;
            foreach (var property in args.EnumerateObject())
            {
                if (property.Name != "overwriteTargetLanguages") continue;
                if (seen || (property.Value.ValueKind != JsonValueKind.True && property.Value.ValueKind != JsonValueKind.False))
                    throw new ArgumentException("Specify overwriteTargetLanguages once as a JSON boolean.");
                seen = true;
                consent = property.Value.GetBoolean();
            }
            return consent;
        }

        internal static void RequireDirectSimulator(string mode, string requestedPc, string requestedTarget,
            string subnet, string resolvedPc, int number, string resolvedTarget)
        {
            if (mode != "PN/IE" || requestedPc != "PLCSIM" || requestedTarget != "1 X1" ||
                !string.IsNullOrEmpty(subnet) || resolvedPc != "PLCSIM" || number != 1 || resolvedTarget != "1 X1")
                throw new UnauthorizedAccessException("Language overwrite requires PN/IE, PLCSIM #1, target 1 X1 and no subnet.");
        }
    }
}
