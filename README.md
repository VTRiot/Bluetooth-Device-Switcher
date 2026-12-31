# ![Bluetooth Device Switcher — Windows と Android で Bluetooth オーディオを切り替え](docs/images/btds-banner.png)

気に入っている Bluetooth スピーカーがある。でもマルチポイントに対応していなくて、スマホで聴いたあと PC で使いたいだけなのに、スマホで切断して、PC で接続し直すのが面倒だった。そこで、**次に使いたい端末からスピーカーを受け取る** Bluetooth Device Switcher（BTDS）を作りました。

スマホで聴いていたスピーカーを、PC の「この PC で使う」で受け取れます。スマホに戻すときは「このスマホで使う」を押します。接続元が1台に特定できれば、自動でその端末から受け取ります。

## 用意するもの

- **音を再生する端末を2台以上** — Android スマホ・タブレット、Windows PC。Windows＋Android、Windows 同士、Android 同士で使えます。
- **共有したい Bluetooth 機器** — スピーカーやヘッドホンなど。
- **Tailscale のアカウント** — 各端末を同じ Tailscale ネットワークにつなぎます。

![左から、Android と Windows の端末、Bluetooth スピーカーとヘッドホン、Tailscale のアカウント](docs/images/btds-requirements.png)

<details>
<summary>対応環境と接続の詳細</summary>

- **端末** — Android 12 以降が必要です。Windows は .NET Framework 4.8 が必要で、Windows 11 で試用しています。Windows 10 での動作は未確認です。
- **Bluetooth 機器** — Bluetooth Classic のオーディオ機器を、使う端末すべてとペアリングします。MIATONE BoomPro で試用しました。Android の機種や OS によっては、アプリからの Bluetooth 接続・切断要求が拒否される場合があります。Android では「付近のデバイス」を許可し、QR 登録ではカメラも許可します。
- **Tailscale** — 各端末にアプリを入れ、同じネットワーク（Tailnet）に参加します。アクセスを制限している場合は端末間の TCP 47683 を両方向に許可します。音は Bluetooth で再生し、Tailscale は状態の確認と切断依頼に使います。 [Tailscale の初期設定](https://tailscale.com/docs/how-to/quickstart)

</details>

## インストール

[GitHub Releases](https://github.com/VTRiot/Bluetooth-Device-Switcher/releases) の 1.2.0 の Assets から、使う端末に合うファイルを入手します。

### Windows と Android

1. Windows で `BTDS-Setup-1.2.0.exe` を実行します。
2. 完了画面の「BTDS の初回設定ガイドを開く」を選びます。ガイドに沿って Android に `BTDS-Android-1.2.0.apk` を入れ、Tailscale とスピーカーを設定し、下の「端末をまとめて共有する」の手順で共有を始めます。
3. スマホをスピーカーにつなぎ、PC の BTDS で「この PC で使う」を押して音を確認します。

Windows へのサインイン時は、既定で BTDS がタスクトレイに起動します。「機器・端末を管理」→「プリファレンス」→「起動設定」で変更できます。初回ガイドはスタートメニューからも開けます。

### Windows 同士

1. 両方の PC に Setup で BTDS を入れ、同じ Tailscale ネットワークに接続します。両方で同じ音声機器をペアリングし、BTDS に追加します。
2. 1台目で「機器・端末を管理」→「切替端末の追加・編集」→「招待を送る」を開きます。2台目を選ぶか、その Tailscale IPv4 を入力して「ファイルに保存」を押し、設定を保存します。
3. 2台目で「招待ファイル・QR 画像を開く」からそのファイルを読み込み、設定を保存します。受け取りたい PC で「この PC で使う」を押します。

### Android 同士

1. 両端末に `BTDS-Android-1.2.0.apk` をインストールし、Tailscale に接続します。Bluetooth 設定で同じスピーカーをそれぞれペアリングし、両方の BTDS の「すべてのペア済み機器から追加」で登録します。
2. 片方の BTDS で右上のメニューから「切替端末を追加・設定」→「他の端末を招待」を開きます。相手の Tailscale IPv4 を入力して「QR を表示」を押します。
3. 相手の BTDS で「招待 QR コードを読み取る」を選び、表示に沿って両端で登録を確定します。スピーカーを受け取りたい端末で「このスマホで使う」を押します。

通常の切替では切替元の BTDS を起動しておきます。PC がトレイ常駐、Android が常駐受信中なら、画面を閉じていても受け付けます。切替元が電源オフの場合は、Android のメニューの「切替元の電源が切れているとき」から直接接続を試せます。

Android の公開版はアプリ一覧に「Bluetooth Device Switcher」として追加されます。試用版「BTDS」が入っている場合は、先に試用版の常駐受信を停止してアプリを閉じ、公開版で音声機器と切替端末を登録してください。試用版の登録はそのアプリに残ります。

## 端末をまとめて共有する

共有を始めると、3台目以降は**すでに共有している1台と新しい1台だけ**で登録できます。ほかの端末での承認は不要です。各端末で BTDS 1.2.0 を起動し、同じ Tailscale ネットワークに接続してください。

1. 両端末で「共有を設定」を開きます。Windows は「機器・端末を管理」→「切替端末の追加・編集」の下段、Android は右上のメニューにあります。
2. 片方で「共有 QR を表示」を押し、もう片方で「共有 QR を読み取る」を選びます。Android はカメラで読み取ります。Windows は QR の画像ファイルを選びます。Windows 同士なら、表示した QR を画像として保存し、相手の PC に渡してください。
3. 両画面の相手の名前と照合値を確認し、一致したら「加える」と「加わる」をそれぞれ押します。違っていたら閉じてやり直してください。
4. 3台目以降は、共有済みの端末で新しい QR を表示して同じ手順を繰り返します。ほかの端末にも自動で伝わります。休止していた端末は、復帰後の同期で追いつきます。

共有するのは切替端末の情報です。音声機器は使う端末ごとに Bluetooth でペアリングし、BTDS に追加してください。既存の手動登録は残ります。固定先が未設定なら、共有先で設定が一致している場合に引き継ぎます。設定が食い違う場合は「接続を残す端末」で同じ端末を選び、保存結果を確認してください。

共有から端末を外すには、共有画面の一覧で端末を選んで「外す」を確認します。自分だけ抜ける場合は「共有をやめる」を選びます。

## マルチポイントで1台の接続を残す

たとえばスマホの接続を残し、もう1枠を PC とタブレットで交代できます。WH-1000XM5 で試用しました。

1. ヘッドホンのマルチポイントを有効にします。参加する全端末を BTDS 1.2.0 に更新してください。
2. 同じヘッドホンを全端末でペアリングして BTDS に追加し、「共有を設定」で同じ共有に加えます。
3. いずれかの BTDS でヘッドホンを選び、「接続中」の左にあるトグルで固定する端末をオンにします。保存結果で確認できた端末と未確認の端末を確認します。別の端末をオンにすると以前の固定が外れます。
4. 使いたい端末で「この PC で使う」または「このスマホで使う」を押します。BTDS は交代元だけを切断し、空きが確認できてから交代先をつなぎます。

固定の変更と切替には、参加端末の BTDS と Tailscale を起動しておいてください。接続前に固定端末の接続や空きが確認できない場合、切替は止まります。

切替後に固定端末の接続を確認できない場合は、約1秒後にもう一度確認します。接続が切れている場合や状態が取得できない場合は、切替先の接続結果とあわせて表示します。

## 今後の機能

- macOS にも対応する予定です。

## ソースからビルド

### Windows

.NET Framework 4.8、PowerShell 7、Inno Setup 6 を用意します。[BluetoothDevicePairing v14.0](https://github.com/PolarGoose/BluetoothDevicePairing/releases/tag/v14.0) の公式 ZIP を展開せずに `BluetoothDevicePairing.zip` として保存し、同版の `LICENSE.txt` と一緒に `windows/build/connector/` に置きます。Inno Setup が別の場所にある場合は、`-InnoCompiler` で `ISCC.exe` を指定できます。

リポジトリ直下で実行します。初回ビルドでは QR コード用の ZXing.Net を NuGet から取得します。

```powershell
pwsh -NoProfile -File windows/Build-BTDS.ps1 -ConnectorDirectory windows/build/connector
```

セットアップは `windows/build/installer/BTDS-Setup-1.2.0.exe` に生成されます。

### Android

JDK 17、Gradle 9.1.0、Android SDK Platform 36 を用意し、Android の SDK フォルダを `ANDROID_HOME` に設定します。リポジトリ直下で実行します。

```powershell
gradle -p android :app:assembleRelease :app:lintDebug
```

`android/app/build/outputs/apk/release/app-release-unsigned.apk` が生成されます。Android にインストールできる配布用 APK にするには、リリース用の鍵で署名します。 [Android のアプリ署名](https://developer.android.com/studio/publish/app-signing)

## 同梱ライブラリ

Windows と Android の配布物に含まれるライブラリは [第三者ライセンス](THIRD-PARTY.md) に記載しています。

公開版を更新する際は [メンテナンス手順](MAINTAINING.md) を参照してください。
