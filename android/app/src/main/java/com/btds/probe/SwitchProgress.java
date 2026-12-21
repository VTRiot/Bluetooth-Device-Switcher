package com.btds.probe;

import android.app.Activity;
import android.app.AlertDialog;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.TextView;

final class SwitchProgress {
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final AlertDialog dialog;
    private final ProgressBar bar;
    private final TextView stage;
    private final TextView estimate;
    private final TextView elapsed;
    private final int estimatedSeconds;
    private final long started = SystemClock.elapsedRealtime();
    private boolean running = true;

    private final Runnable clock = new Runnable() {
        @Override public void run() {
            showElapsed();
            if (running) handler.postDelayed(this, 500);
        }
    };

    SwitchProgress(Activity activity, boolean remote) {
        estimatedSeconds = remote ? 15 : 10;
        LinearLayout content = new LinearLayout(activity);
        content.setOrientation(LinearLayout.VERTICAL);
        int margin = Math.round(24 * activity.getResources().getDisplayMetrics().density);
        content.setPadding(margin, margin / 2, margin, margin / 2);
        stage = addLabel(activity, content, 17);
        stage.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        bar = new ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal);
        bar.setMax(remote ? 3 : 2);
        bar.setContentDescription("切替の進捗");
        content.addView(bar, new LinearLayout.LayoutParams(-1, -2));
        estimate = addLabel(activity, content, 14);
        elapsed = addLabel(activity, content, 14);

        dialog = new AlertDialog.Builder(activity)
                .setTitle("切替中")
                .setView(content)
                .setCancelable(false)
                .setPositiveButton("閉じる", null)
                .setNeutralButton("Tailscale を開く", null)
                .create();
        dialog.setOnDismissListener(unused -> {
            running = false;
            handler.removeCallbacks(clock);
        });
        stage.setText("切替の準備をしています");
        estimate.setText(remote ? "完了の目安 5〜15秒" : "完了の目安 1〜10秒");
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setEnabled(false);
        dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setVisibility(View.GONE);
        dialog.getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        clock.run();
    }

    void step(int index, String message) {
        if (!running) return;
        bar.setProgress(index);
        stage.setText(message);
    }

    void finish(boolean success, String message) {
        finish(success, message, "切替を確認できませんでした");
    }

    void finish(boolean success, String message, String warningTitle) {
        if (!running) return;
        running = false;
        handler.removeCallbacks(clock);
        dialog.getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        if (success) {
            dialog.dismiss();
            return;
        }
        showElapsed();
        estimate.setVisibility(View.GONE);
        dialog.setTitle(warningTitle);
        stage.setText(message);
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setEnabled(true);
        dialog.setCancelable(true);
    }

    void close() {
        dialog.dismiss();
    }

    void finishWithRecovery(String message, String action, Runnable recover) {
        if (!running) return;
        finish(false, message);
        Button recovery = dialog.getButton(AlertDialog.BUTTON_NEUTRAL);
        recovery.setText(action);
        recovery.setOnClickListener(view -> {
            dialog.dismiss();
            recover.run();
        });
        recovery.setVisibility(View.VISIBLE);
    }

    private void showElapsed() {
        long seconds = (SystemClock.elapsedRealtime() - started) / 1000;
        elapsed.setText("経過 " + seconds + " 秒");
        if (running && seconds >= estimatedSeconds) {
            estimate.setText("目安を過ぎました。応答を待っています。");
        }
    }

    private static TextView addLabel(Activity activity, LinearLayout content, int size) {
        TextView label = new TextView(activity);
        label.setTextSize(size);
        content.addView(label, new LinearLayout.LayoutParams(-1, -2));
        return label;
    }
}
