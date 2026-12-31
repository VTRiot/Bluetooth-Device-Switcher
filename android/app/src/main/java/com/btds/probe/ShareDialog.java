package com.btds.probe;

import android.app.AlertDialog;
import android.graphics.Bitmap;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.View;
import android.view.WindowManager;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;
import com.google.zxing.BarcodeFormat;
import com.google.zxing.WriterException;
import com.google.zxing.qrcode.QRCodeWriter;
import java.io.IOException;
import java.security.GeneralSecurityException;
import java.util.ArrayList;
import java.util.concurrent.CompletableFuture;

final class ShareDialog {
    private final ProbeActivity activity;
    private final String local;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private AlertDialog dialog;
    private ShareJoin join;
    private TextView message;
    private ImageView image;
    private boolean pressed, busy;
    private long expires;

    ShareDialog(ProbeActivity activity, String local) {
        this.activity = activity;
        this.local = local;
    }

    void open() {
        var session = activity.sharing();
        var rows = new ArrayList<SharePeers.Row>();
        try {
            if (session != null) session.openList();
            rows.addAll(activity.shareRows());
        } catch (IOException | GeneralSecurityException error) {
            activity.shareMessage("共有の状態を確認できません。");
            return;
        }
        var names = new ArrayList<String>();
        names.add("共有 QR を表示");
        names.add("共有 QR を読み取る");
        for (var row : rows) names.add(row.name + (row.shared == null ? (row.blocked ? "　除外済み" : "　手動登録") : "　共有中"));
        var builder = new AlertDialog.Builder(activity).setTitle("この端末をすべての端末で共有")
                .setItems(names.toArray(new String[0]), (list, index) -> {
                    if (index == 0) begin(null);
                    else if (index == 1) activity.scanShare();
                    else {
                        var row = rows.get(index - 2);
                        if (row.shared != null) confirmRemoval(row);
                        else activity.shareMessage("手動登録は「登録済み端末を編集」で変更します。");
                    }
                }).setNegativeButton("閉じる", null);
        if (session != null && session.snapshot() != null)
            builder.setNeutralButton("共有をやめる", (d, which) -> confirmRemoval(null));
        builder.show();
    }

    private void confirmRemoval(SharePeers.Row row) {
        String action = row == null ? "共有をやめる" : "外す";
        String text = row == null ? "この端末の共有をやめますか？" :
                row.name + " を共有から外します。手動登録も使えなくなります。休止中の端末には次の同期で伝わります。";
        new AlertDialog.Builder(activity).setMessage(text).setNegativeButton("取りやめ", null)
                .setPositiveButton(action, (d, which) -> {
                    var session = activity.sharing();
                    if (session == null || session.snapshot() == null) return;
                    try {
                        if (row == null) session.leave(session.clock.getAsLong());
                        else session.remove(row.address, session.clock.getAsLong());
                        activity.finishShare();
                        open();
                    } catch (IOException | GeneralSecurityException error) {
                        activity.shareMessage("共有の変更を保存できませんでした。");
                    }
                }).show();
    }

    void begin(String code) {
        try {
            join = activity.startShare(local, code);
            expires = SystemClock.elapsedRealtime() + 300_000;
            var content = new LinearLayout(activity);
            content.setOrientation(LinearLayout.VERTICAL);
            int padding = activity.dp(16);
            content.setPadding(padding, padding, padding, padding);
            message = new TextView(activity);
            message.setTextSize(17);
            content.addView(message);
            image = new ImageView(activity);
            image.setAdjustViewBounds(true);
            image.setMaxHeight(activity.dp(310));
            content.addView(image);
            if (code == null) {
                var qr = new QRCodeWriter().encode(join.qrText, BarcodeFormat.QR_CODE, 480, 480);
                int size = qr.getWidth();
                int[] pixels = new int[size * size];
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++) pixels[y * size + x] = qr.get(x, y) ? 0xff000000 : 0xffffffff;
                image.setImageBitmap(Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888));
                message.setText("相手の「共有 QR を読み取る」で読み取ってください。");
            } else message.setText("相手に接続しています…");
            dialog = new AlertDialog.Builder(activity).setTitle("この端末をすべての端末で共有")
                    .setView(content).setNegativeButton("閉じる", null).setPositiveButton("確認", null).create();
            dialog.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
            dialog.setOnDismissListener(d -> {
                handler.removeCallbacksAndMessages(null);
                activity.finishShare();
            });
            dialog.show();
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setVisibility(View.GONE);
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> confirm());
            poll(code != null);
        } catch (IOException | GeneralSecurityException | WriterException | IllegalArgumentException failure) {
            activity.finishShare();
            activity.shareMessage("共有を始められません。Tailscale と QR を確認してください。");
        }
    }

    private void confirm() {
        try {
            join.confirm();
            pressed = true;
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setVisibility(View.GONE);
            message.setText("相手の確認を待っています…");
        } catch (IOException error) { end("確認できませんでした。"); }
    }

    private void poll(boolean first) {
        if (!dialog.isShowing() || busy) return;
        if (join.failed || SystemClock.elapsedRealtime() >= expires) {
            end("共有できませんでした。新しい QR でやり直してください。");
            return;
        }
        if (join.qrText != null || join.completed()) {
            update();
            return;
        }
        busy = true;
        CompletableFuture.supplyAsync(() -> {
            try { return activity.exchangeShare(local, first); }
            catch (IOException | GeneralSecurityException error) { return null; }
        }).thenAccept(result -> handler.post(() -> {
            busy = false;
            if (!dialog.isShowing()) return;
            if (first && result == null) end("共有できませんでした。Tailscale と QR を確認してください。");
            else if (first && Boolean.TRUE.equals(result)) end("共有の状態を確認しました。");
            else update();
        }));
    }

    private void update() {
        if (join.failed) { end("共有できませんでした。新しい QR でやり直してください。"); return; }
        try {
            if (join.completed()) {
                end(join.adds() ? "端末を加えました。" : "共有に加わりました。");
                return;
            }
            var other = join.other();
            if (other != null && !pressed) {
                image.setVisibility(View.GONE);
                String kind = other.device == 1 ? "Windows" : other.device == 2 ? "Android" : "Mac";
                message.setText(other.name + "　" + kind + "\n照合値 " + join.check() + "\n両画面で名前と照合値を確認してください。");
                var button = dialog.getButton(AlertDialog.BUTTON_POSITIVE);
                button.setText(join.adds() ? "加える" : "加わる");
                button.setVisibility(View.VISIBLE);
            }
            handler.postDelayed(() -> poll(false), 2000);
        } catch (IOException error) { end("共有を確認できませんでした。"); }
    }

    private void end(String text) {
        dialog.dismiss();
        activity.shareMessage(text);
    }
}
