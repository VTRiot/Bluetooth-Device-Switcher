using System;
using System.Collections.Generic;
using Btds;

internal static class MultipointTest
{
    private static void Main()
    {
        var peers = new Dictionary<string, string> { { "fixed", "FIXED_CONNECTED" }, { "old", "MP_CONNECTED" } };
        Expect("handoff", peers, "fixed", true, "old");
        peers["old"] = "MP_DISCONNECTED";
        Expect("vacant", peers, "fixed", true, null);
        peers["fixed"] = "FIXED_DISCONNECTED";
        Expect("lost fixed connection", peers, "fixed", false, null);
        peers["fixed"] = "FIXED_CONNECTED";
        foreach (string state in new[] { "NO_REPLY", "MP_BUSY", "FIXED_CONNECTED", "DISCONNECTED" })
        {
            peers["old"] = state;
            Expect(state, peers, "fixed", false, null);
        }
        peers["old"] = "MP_CONNECTED";
        peers["extra"] = "MP_CONNECTED";
        Expect("multiple sources", peers, "fixed", false, null);
        peers.Remove("fixed");
        peers["extra"] = "MP_DISCONNECTED";
        Expect("fixed host reconnect", peers, Multipoint.Local, true, null);
        if (Multipoint.Status(Multipoint.Local, false, "CONNECTED") != "FIXED_CONNECTED"
            || Multipoint.Status("peer", true, "DISCONNECTED") != "MP_BUSY"
            || Multipoint.Status("", false, "CONNECTED") != "CONNECTED")
            throw new InvalidOperationException("Unexpected BTDS status.");
        Console.WriteLine("Multipoint: 9 plans and 3 status checks passed.");
        Confirm("FIXED_CONNECTED", "FIXED_CONNECTED");
        Confirm("FIXED_CONNECTED", "FIXED_DISCONNECTED", "FIXED_CONNECTED");
        Confirm("FIXED_CONNECTED", "NO_REPLY", "FIXED_CONNECTED");
        Confirm("FIXED_DISCONNECTED", "FIXED_DISCONNECTED", "FIXED_DISCONNECTED");
        Confirm("NO_REPLY", "FIXED_DISCONNECTED", "NO_REPLY");
        Confirm("NO_REPLY", "NO_REPLY", "NO_REPLY");
        Console.WriteLine("Multipoint: 6 post-connect confirmation checks passed.");
    }

    private static void Confirm(string expected, params string[] replies)
    {
        int queries = 0;
        int waits = 0;
        string confirmed = Multipoint.ConfirmFixedConnection(() => replies[queries++], () =>
        {
            if (queries != 1) throw new InvalidOperationException("Wait must precede the retry.");
            waits++;
        });
        if (confirmed != expected || queries != replies.Length || waits != replies.Length - 1)
            throw new InvalidOperationException("Unexpected confirmation of " + string.Join(", ", replies));
    }

    private static void Expect(string scenario, Dictionary<string, string> states, string fixedEndpoint,
        bool ready, string expectedSource)
    {
        string source;
        if (Multipoint.TryPlan(states, fixedEndpoint, out source) != ready || (ready && source != expectedSource))
            throw new InvalidOperationException(scenario + ": " + source);
    }
}
