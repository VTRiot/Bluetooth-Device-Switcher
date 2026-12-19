package com.btds.probe;

final class AudioRelease {
    static final long LIMIT_MS = 15_000;
    private static final long DISCONNECTED_HOLD_MS = 1_000;

    enum State { DISCONNECTED, CONNECTED, TRANSITIONING, UNKNOWN }
    enum Step { WAIT, DISCONNECT_A2DP, DISCONNECT_HFP, RELEASED, TIMED_OUT }

    private boolean a2dpRequested;
    private boolean hfpRequested;
    private long bothDisconnectedSince = -1;

    Step observe(State a2dp, State hfp, long elapsedMs) {
        if (elapsedMs >= LIMIT_MS) return Step.TIMED_OUT;
        if (a2dp == State.DISCONNECTED && hfp == State.DISCONNECTED) {
            if (bothDisconnectedSince < 0) bothDisconnectedSince = elapsedMs;
            return elapsedMs - bothDisconnectedSince >= DISCONNECTED_HOLD_MS
                    ? Step.RELEASED : Step.WAIT;
        }
        bothDisconnectedSince = -1;
        if (a2dp == State.UNKNOWN || hfp == State.UNKNOWN) return Step.WAIT;
        if (a2dp == State.CONNECTED && !a2dpRequested) {
            a2dpRequested = true;
            return Step.DISCONNECT_A2DP;
        }
        if (a2dp == State.DISCONNECTED && hfp == State.CONNECTED && !hfpRequested) {
            hfpRequested = true;
            return Step.DISCONNECT_HFP;
        }
        return Step.WAIT;
    }
}
