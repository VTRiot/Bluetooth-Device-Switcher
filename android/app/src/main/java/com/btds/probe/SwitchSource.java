package com.btds.probe;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;

record SwitchSource(Action action, List<String> candidates) {
    enum Action { RELEASE, CONNECT, CHOOSE_CONNECTED, CHOOSE_UNVERIFIED }

    static SwitchSource from(Map<String, String> states) {
        var connected = new ArrayList<String>();
        var unverified = new ArrayList<String>();
        states.forEach((peer, state) -> {
            if ("CONNECTED".equals(state)) connected.add(peer);
            else if (!"DISCONNECTED".equals(state)) unverified.add(peer);
        });
        if (connected.size() == 1) return new SwitchSource(Action.RELEASE, connected);
        if (connected.size() > 1) return new SwitchSource(Action.CHOOSE_CONNECTED, connected);
        if (!unverified.isEmpty()) return new SwitchSource(Action.CHOOSE_UNVERIFIED, unverified);
        return new SwitchSource(Action.CONNECT, List.of());
    }
}
