package com.btds.probe;

import java.util.Map;

public final class MultipointTest {
    public static void main(String[] args) {
        expect("交代元だけを切断", Map.of("fixed", "FIXED_CONNECTED", "old", "MP_CONNECTED"), "fixed", true, "old");
        expect("解放済み", Map.of("fixed", "FIXED_CONNECTED", "old", "MP_DISCONNECTED"), "fixed", true, null);
        expect("固定側の接続消失", Map.of("fixed", "FIXED_DISCONNECTED", "old", "MP_DISCONNECTED"), "fixed", false, null);
        expect("不明な接続", Map.of("fixed", "FIXED_CONNECTED", "old", "NO_REPLY"), "fixed", false, null);
        expect("他端末が切替中", Map.of("fixed", "FIXED_CONNECTED", "old", "MP_BUSY"), "fixed", false, null);
        expect("固定指定の重複", Map.of("fixed", "FIXED_CONNECTED", "old", "FIXED_CONNECTED"), "fixed", false, null);
        expect("旧版または設定漏れ", Map.of("fixed", "FIXED_CONNECTED", "old", "DISCONNECTED"), "fixed", false, null);
        expect("複数の交代元", Map.of("fixed", "FIXED_CONNECTED", "old", "MP_CONNECTED", "extra", "MP_CONNECTED"),
                "fixed", false, null);
        expect("固定端末自身の復帰", Map.of("old", "MP_CONNECTED", "new", "MP_DISCONNECTED"), Multipoint.LOCAL, true, null);
        if (!"FIXED_CONNECTED".equals(Multipoint.status(Multipoint.LOCAL, false, "CONNECTED"))
                || !"MP_BUSY".equals(Multipoint.status("peer", true, "DISCONNECTED"))
                || !"CONNECTED".equals(Multipoint.status("", false, "CONNECTED"))) {
            throw new AssertionError("Unexpected BTDS status");
        }
        System.out.println("Multipoint: 9 plans and 3 status checks passed.");
        confirm("FIXED_CONNECTED", "FIXED_CONNECTED");
        confirm("FIXED_CONNECTED", "FIXED_DISCONNECTED", "FIXED_CONNECTED");
        confirm("FIXED_CONNECTED", "NO_REPLY", "FIXED_CONNECTED");
        confirm("FIXED_DISCONNECTED", "FIXED_DISCONNECTED", "FIXED_DISCONNECTED");
        confirm("NO_REPLY", "FIXED_DISCONNECTED", "NO_REPLY");
        confirm("NO_REPLY", "NO_REPLY", "NO_REPLY");
        System.out.println("Multipoint: 6 post-connect confirmation checks passed.");
    }

    private static void confirm(String expected, String... replies) {
        var remaining = new java.util.ArrayDeque<>(java.util.List.of(replies));
        var waits = new java.util.concurrent.atomic.AtomicInteger();
        String confirmed = Multipoint.confirmFixedConnection(remaining::remove, () -> {
            if (remaining.size() != replies.length - 1) throw new AssertionError("Wait must precede the retry.");
            waits.incrementAndGet();
        });
        if (!expected.equals(confirmed) || !remaining.isEmpty() || waits.get() != replies.length - 1) {
            throw new AssertionError("Unexpected confirmation of " + String.join(", ", replies));
        }
    }

    private static void expect(String scenario, Map<String, String> states, String fixed,
                               boolean ready, String source) {
        var expected = new Multipoint.Plan(ready, source);
        var actual = Multipoint.plan(states, fixed);
        if (!expected.equals(actual)) throw new AssertionError(scenario + ": " + actual);
    }
}
