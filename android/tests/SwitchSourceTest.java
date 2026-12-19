package com.btds.probe;

import java.util.List;
import java.util.Map;

import static com.btds.probe.SwitchSource.Action.CHOOSE_CONNECTED;
import static com.btds.probe.SwitchSource.Action.CHOOSE_UNVERIFIED;
import static com.btds.probe.SwitchSource.Action.CONNECT;
import static com.btds.probe.SwitchSource.Action.RELEASE;

public final class SwitchSourceTest {
    public static void main(String[] args) {
        expect("one connected", Map.of("PC", "CONNECTED", "tablet", "DISCONNECTED"), RELEASE, "PC");
        expect("one known owner and one offline", Map.of("PC", "NO_REPLY", "tablet", "CONNECTED"),
                RELEASE, "tablet");
        expect("all disconnected", Map.of("PC", "DISCONNECTED", "tablet", "DISCONNECTED"), CONNECT);
        expect("two connected", Map.of("PC", "CONNECTED", "tablet", "CONNECTED", "old", "NO_REPLY"),
                CHOOSE_CONNECTED, "PC", "tablet");
        expect("one offline", Map.of("PC", "NO_REPLY", "tablet", "DISCONNECTED"), CHOOSE_UNVERIFIED, "PC");
        expect("one unregistered", Map.of("PC", "UNREGISTERED"), CHOOSE_UNVERIFIED, "PC");
        expect("one uncertain", Map.of("tablet", "UNKNOWN"), CHOOSE_UNVERIFIED, "tablet");
        expect("unexpected state", Map.of("tablet", "UNAVAILABLE"), CHOOSE_UNVERIFIED, "tablet");
        System.out.println("8 SwitchSource cases passed.");
    }

    private static void expect(String scenario, Map<String, String> states,
                               SwitchSource.Action action, String... candidates) {
        SwitchSource result = SwitchSource.from(states);
        if (result.action() != action || result.candidates().size() != candidates.length
                || !result.candidates().containsAll(List.of(candidates))) {
            throw new AssertionError(scenario + ": " + result);
        }
    }
}
