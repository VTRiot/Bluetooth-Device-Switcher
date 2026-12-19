package com.btds.probe;

import android.app.Activity;
import android.app.AlertDialog;
import android.app.Instrumentation;
import android.content.Intent;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.View;
import android.widget.Button;
import android.widget.ProgressBar;
import android.widget.TextView;

import java.lang.reflect.Field;
import java.util.concurrent.atomic.AtomicReference;

/** Checks visible switch progress independently of the Bluetooth and Tailnet hardware. */
public final class SwitchProgressSmoke extends Instrumentation {
    @Override public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        Activity activity = null;
        try {
            Intent launch = new Intent().setClassName(getTargetContext(), ProbeActivity.class.getName());
            launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            activity = startActivitySync(launch);
            Activity window = activity;
            AtomicReference<SwitchProgress> screen = new AtomicReference<>();
            checkOnMain(() -> {
                SwitchProgress progress = new SwitchProgress(window, true);
                screen.set(progress);
                progress.step(1, "Test PC が音声機器を切断するのを待っています");
                ProgressBar bar = field(progress, "bar", ProgressBar.class);
                require(bar.isShown() && bar.getProgress() == 1 && bar.getMax() == 3,
                        "Remote stage must be visible on the progress bar");
                require(text(progress, "stage").contains("Test PC"), "Current step must be visible");
                require(text(progress, "estimate").contains("5〜15秒"), "Time estimate must be visible");
                require(field(progress, "dialog", AlertDialog.class).getButton(AlertDialog.BUTTON_NEUTRAL)
                        .getVisibility() == View.GONE, "Recovery should be hidden while switching");
            });
            SystemClock.sleep(1400);
            checkOnMain(() -> {
                SwitchProgress progress = screen.get();
                require(text(progress, "elapsed").matches("経過 [1-9][0-9]* 秒"),
                        "Elapsed time must advance while waiting");
                progress.step(2, "このスマホに接続しています");
                progress.finish(true, "このスマホで接続しました。");
                require(!field(progress, "dialog", AlertDialog.class).isShowing(),
                        "Success must return to the home screen without a confirmation dialog");
                require(window.findViewById(android.R.id.content).isShown(),
                        "The app home screen must remain visible");

                SwitchProgress failed = new SwitchProgress(window, true);
                failed.step(1, "切替元を確認中");
                failed.finish(false, "切替元を確認できませんでした。");
                require(field(failed, "bar", ProgressBar.class).getProgress() == 1,
                        "Failure must preserve the last reached stage");
                require(text(failed, "stage").contains("確認できません"), "Recovery text must be visible");
                failed.close();

                SwitchProgress vpn = new SwitchProgress(window, true);
                boolean[] launched = {false};
                vpn.finishWithRecovery("Tailscale を接続してください。", "Tailscale を開く",
                        () -> launched[0] = true);
                Button action = field(vpn, "dialog", AlertDialog.class).getButton(AlertDialog.BUTTON_NEUTRAL);
                require(action.isShown() && action.getText().toString().equals("Tailscale を開く"),
                        "Local VPN failure must offer a Tailscale action");
                action.performClick();
                require(launched[0], "Recovery action must be invoked");
            });
            result.putString("stream", "\nSwitch progress display checks passed.\n");
            finish(Activity.RESULT_OK, result);
        } catch (Throwable failure) {
            result.putString("stream", "\n" + failure + "\n");
            finish(Activity.RESULT_CANCELED, result);
        } finally {
            if (activity != null) activity.finish();
        }
    }

    private void checkOnMain(Runnable work) {
        AtomicReference<Throwable> failure = new AtomicReference<>();
        runOnMainSync(() -> {
            try { work.run(); }
            catch (Throwable error) { failure.set(error); }
        });
        if (failure.get() != null) throw new AssertionError(failure.get());
    }

    private static String text(SwitchProgress progress, String name) {
        return field(progress, name, TextView.class).getText().toString();
    }

    private static <T> T field(SwitchProgress progress, String name, Class<T> type) {
        try {
            Field field = SwitchProgress.class.getDeclaredField(name);
            field.setAccessible(true);
            return type.cast(field.get(progress));
        } catch (ReflectiveOperationException failure) {
            throw new AssertionError(failure);
        }
    }

    private static void require(boolean check, String message) {
        if (!check) throw new AssertionError(message);
    }
}
