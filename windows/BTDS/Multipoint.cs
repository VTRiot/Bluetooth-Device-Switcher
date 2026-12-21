using System;
using System.Collections.Generic;
using System.Linq;

namespace Btds
{
    internal static class Multipoint
    {
        internal const string FixedConnected = "FIXED_CONNECTED";
        internal const string FixedDisconnected = "FIXED_DISCONNECTED";
        internal const string Local = "LOCAL";
        internal const string Off = "OFF";

        internal static string Coordinator(PeerConfig config)
        {
            return config.Peers.Keys.Concat(new[] { config.Local }).OrderBy(key => key, System.StringComparer.Ordinal).First();
        }

        internal static string Command(string action, string endpoint)
        {
            return "PIN_" + action + "_" + endpoint.Replace('.', '_');
        }

        internal static bool IsConfigured(string state)
        {
            return state.StartsWith("FIXED_", System.StringComparison.Ordinal)
                || state.StartsWith("MP_", System.StringComparison.Ordinal);
        }

        internal static string Status(string fixedEndpoint, bool switching, string state)
        {
            if (switching) return "MP_BUSY";
            if (string.IsNullOrEmpty(fixedEndpoint)) return state;
            if (state != "CONNECTED" && state != "DISCONNECTED") return state;
            return (fixedEndpoint == Local ? "FIXED_" : "MP_") + state;
        }

        internal static string ConfirmFixedConnection(Func<string> query, Action waitBeforeRetry)
        {
            string state = query();
            if (state == FixedConnected) return state;
            waitBeforeRetry();
            return query();
        }

        internal static bool TryPlan(Dictionary<string, string> states, string fixedEndpoint, out string source)
        {
            source = null;
            string fixedState;
            bool localFixed = fixedEndpoint == Local;
            if (!localFixed && (!states.TryGetValue(fixedEndpoint, out fixedState) || fixedState != FixedConnected))
                return false;
            foreach (var entry in states.Where(entry => entry.Key != fixedEndpoint))
            {
                if (entry.Value == "MP_DISCONNECTED") continue;
                if (entry.Value != "MP_CONNECTED" || source != null) return false;
                source = entry.Key;
            }
            if (localFixed) source = null;
            return true;
        }
    }
}
