package com.btds.probe;

import static com.btds.probe.AudioRelease.State.CONNECTED;
import static com.btds.probe.AudioRelease.State.DISCONNECTED;
import static com.btds.probe.AudioRelease.State.TRANSITIONING;
import static com.btds.probe.AudioRelease.State.UNKNOWN;
import static com.btds.probe.AudioRelease.Step.DISCONNECT_A2DP;
import static com.btds.probe.AudioRelease.Step.DISCONNECT_HFP;
import static com.btds.probe.AudioRelease.Step.RELEASED;
import static com.btds.probe.AudioRelease.Step.TIMED_OUT;
import static com.btds.probe.AudioRelease.Step.WAIT;

public final class AudioReleaseTest {
    public static void main(String[] args) {
        AudioRelease both = new AudioRelease();
        expect("A2DP goes first", DISCONNECT_A2DP, both.observe(CONNECTED, CONNECTED, 0));
        expect("no repeated request", WAIT, both.observe(CONNECTED, CONNECTED, 200));
        expect("A2DP still changing", WAIT, both.observe(TRANSITIONING, CONNECTED, 400));
        expect("HFP releases second", DISCONNECT_HFP, both.observe(DISCONNECTED, CONNECTED, 600));
        expect("no repeated HFP request", WAIT, both.observe(DISCONNECTED, CONNECTED, 800));
        expect("first simultaneous observation", WAIT, both.observe(DISCONNECTED, DISCONNECTED, 1000));
        expect("settling threshold", WAIT, both.observe(DISCONNECTED, DISCONNECTED, 1999));
        expect("verified release", RELEASED, both.observe(DISCONNECTED, DISCONNECTED, 2000));

        AudioRelease reconnect = new AudioRelease();
        expect("HFP only", DISCONNECT_HFP, reconnect.observe(DISCONNECTED, CONNECTED, 0));
        expect("starts settling", WAIT, reconnect.observe(DISCONNECTED, DISCONNECTED, 200));
        expect("reconnect resets evidence", WAIT, reconnect.observe(DISCONNECTED, CONNECTED, 800));
        expect("later disconnect starts again", WAIT, reconnect.observe(DISCONNECTED, DISCONNECTED, 1200));
        expect("old evidence cannot count", WAIT, reconnect.observe(DISCONNECTED, DISCONNECTED, 1399));
        expect("new settling period passed", RELEASED, reconnect.observe(DISCONNECTED, DISCONNECTED, 2200));

        AudioRelease missing = new AudioRelease();
        expect("unknown peer profile blocks requests", WAIT, missing.observe(CONNECTED, UNKNOWN, 0));
        expect("unknown is not disconnected", WAIT, missing.observe(DISCONNECTED, UNKNOWN, 14_999));
        expect("expires at deadline", TIMED_OUT, missing.observe(DISCONNECTED, CONNECTED, 15_000));

        AudioRelease refused = new AudioRelease();
        expect("A2DP still receives one request", DISCONNECT_A2DP, refused.observe(CONNECTED, CONNECTED, 0));
        expect("HFP untouched if A2DP stays connected", WAIT, refused.observe(CONNECTED, CONNECTED, 14_999));
        expect("request alone is never success", TIMED_OUT, refused.observe(CONNECTED, CONNECTED, 15_000));
        System.out.println("AudioRelease cases passed.");
    }

    private static void expect(String scenario, AudioRelease.Step expected, AudioRelease.Step actual) {
        if (expected != actual) {
            throw new AssertionError(scenario + ": expected " + expected + ", got " + actual);
        }
    }
}
