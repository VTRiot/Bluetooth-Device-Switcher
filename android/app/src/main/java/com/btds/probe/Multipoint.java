package com.btds.probe;

import java.util.Map;
import java.util.function.Supplier;

final class Multipoint {
    static final String LOCAL = "LOCAL";
    static final String FIXED_CONNECTED = "FIXED_CONNECTED";
    static final String FIXED_DISCONNECTED = "FIXED_DISCONNECTED";

    record Plan(boolean ready, String source) { }

    static String key(String address) {
        return "multipoint_fixed_" + address;
    }

    static boolean isConfigured(String state) {
        return state.startsWith("FIXED_") || state.startsWith("MP_");
    }

    static String status(String fixedEndpoint, boolean switching, String state) {
        if (switching) return "MP_BUSY";
        if (fixedEndpoint.isEmpty()) return state;
        if (!state.equals("CONNECTED") && !state.equals("DISCONNECTED")) return state;
        return (fixedEndpoint.equals(LOCAL) ? "FIXED_" : "MP_") + state;
    }

    static String confirmFixedConnection(Supplier<String> query, Runnable waitBeforeRetry) {
        String state = query.get();
        if (FIXED_CONNECTED.equals(state)) return state;
        waitBeforeRetry.run();
        return query.get();
    }

    static Plan plan(Map<String, String> states, String fixedEndpoint) {
        boolean localFixed = LOCAL.equals(fixedEndpoint);
        if (!localFixed && !FIXED_CONNECTED.equals(states.get(fixedEndpoint))) return new Plan(false, null);
        String source = null;
        for (var entry : states.entrySet()) {
            if (entry.getKey().equals(fixedEndpoint) || "MP_DISCONNECTED".equals(entry.getValue())) continue;
            if (!"MP_CONNECTED".equals(entry.getValue()) || source != null) return new Plan(false, null);
            source = entry.getKey();
        }
        return new Plan(true, localFixed ? null : source);
    }
}
