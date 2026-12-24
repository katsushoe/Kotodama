# Windowsインストール

Windows x64向けの自己完結型MSIを使用します。.NET Runtimeの別途導入は不要です。
[ADR-0002](docs/decisions/ADR-0002-user-tray.ja.md) に従い、通常ユーザー権限のトレイ常駐へ移行しました。

## 保存先と初回準備

既定のインストール先は `C:\Kotodama` です。以下の `<インストール先>` はこの既定値、または導入時に指定した場所です。

- `<インストール先>\bin`: プログラム
- `<インストール先>\config\kotodama.json`: 唯一の設定ファイル
- `<インストール先>\data`: SQLite DB
- `<インストール先>\logs`: 日別ログ

初回だけ管理者が `installer/Initialize-UserInstall.ps1` を実行し、利用者のSIDへ
これらの保存先の変更権限を付与します。管理者とSYSTEMの権限は保持します。
旧Windowsサービス版がある場合はDBをバックアップし、`-RemoveMachineInstall` を指定して旧MSIを削除します。
SIDは通常ユーザーのPowerShellで `[Security.Principal.WindowsIdentity]::GetCurrent().User.Value` から取得します。

```powershell
# 管理者のPowerShellで実行（SIDとバックアップ先は利用環境の値を指定）
.\installer\Initialize-UserInstall.ps1 -UserSid '<利用者SID>' -BackupDirectory '<バックアップ先>' -RemoveMachineInstall
```

旧サービス版と新しいユーザー単位MSIを同時に導入しないでください。
固定保存先を使用するため、利用者はPC内の1ユーザーを想定します。

## Install / Upgrade

次を通常ユーザーのPowerShellで実行します。管理者として起動しません。

```powershell
msiexec.exe /i "Kotodama-0.24.2-user-x64.msi" /norestart
```

MSIはユーザーのPATH、タスクスケジューラのログイン時起動、Codexおよび導入済みClaude Codeの接続設定とHooksを登録します。
画面ありで（`/passive` や `/qn` を付けずに）Install・Upgrade・修復が完了すると、MSIはトレイを自動で起動します（直後の更新確認は1回スキップします）。`/passive`（進行状況だけの表示）や `/qn`（画面なし）での導入では起動しないため、導入後に手動で起動するか、次回ログインを待ちます。自動起動を止める場合は `msiexec.exe /i "<MSI>" KOTODAMA_START_TRAY=0` と指定し、後で `<インストール先>\bin\Kotodama.Tray.exe` を通常権限で実行します。
ログイン時の起動は、タスクスケジューラのタスク `Kotodama Tray <利用者のSID>` が行います。止める場合は、タスクスケジューラでこのタスクを「無効」にします。無効の設定は更新後も残ります。0.24.0以前が使っていたHKCU Runの登録は、更新時に削除します。
Codex用プラグインの配布元は `plugins\kotodama` です。
設定の読込元は `<インストール先>\config\kotodama.json` だけで、環境変数やユーザープロファイル側の設定は読みません。

### インストール先の指定

`C:\Kotodama` 以外へ導入する場合は、`INSTALLFOLDER` に絶対パスを指定します。利用者が書き込める場所を指定してください。

```powershell
msiexec.exe /i "Kotodama-0.24.2-user-x64.msi" INSTALLFOLDER="E:\Kotodama\" /norestart
```

MSIはインストール先を `HKCU\Software\Akatsukisoft\Kotodama` に記録します。`InstallDirectory` はアプリが設定ファイルを探すための値で、アンインストールで削除します。この値がないときの探し方は[CONFIG.ja.md](CONFIG.ja.md)にあります。`LastInstallDirectory` は削除せず、`INSTALLFOLDER` を指定しない次回の導入・更新（自動更新を含む）で同じ場所を使います。

システムドライブ（通常は `C:`）以外へ導入した場合、画面ありで更新・修復すると、Windows Installerがファイルごとにエラー1926（`Config.Msi` のセキュリティを設定できない）を出します。このためMSIは、画面ありの更新・修復を始める前に1回だけ案内を表示し、何も変更せずに中止します。手動で更新するときは `/passive` を付けて実行し、終わったら `<インストール先>\bin\Kotodama.Tray.exe` を起動します。起動時の自動更新は `/qn` で動くため、この中止の対象外です。

```powershell
msiexec.exe /i "Kotodama-0.24.2-user-x64.msi" /passive /norestart
```

中止せずに画面ありで続ける場合は `KOTODAMA_ALLOW_INTERACTIVE_UPDATE=1` を指定します（エラー1926の画面はファイルごとに出ます）。アンインストールは中止の対象外です。

### 既存のインストール先からの移動

MSIは設定ファイル・DB・ログを移動しません。次の順で移動します。

1. トレイの「終了」でトレイとMCPサーバーを止めます。
2. 旧インストール先の `config`、`data`、`logs`（必要なら `backup`）を新しいインストール先へコピーします。
3. コピーした `config\kotodama.json` の `databasePath` と `logDirectory` が旧インストール先を指している場合は、新しい場所（または `..\data\kotodama.db`・`..\logs`）に書き換えます。
4. `INSTALLFOLDER` に新しい場所を指定してMSIを導入します。旧インストール先の `bin` はMSIが削除し、AIクライアントの接続設定とHooksは新しい `bin` を指すように登録し直します。
5. 動作を確認した後、旧インストール先に残った設定・DB・ログを利用者の判断で削除します。

トレイから状態確認、設定画面とログの表示、再起動、終了を操作します。Kotodamaアイコンを右クリックして「バージョン情報」を選ぶと、稼働中のトレイのバージョン、開発元、ライセンスを確認できます。再起動時に設定を読み直します。
ログイン前・ログアウト後は稼働しません。HTTP接続先は設定の `httpUrl` に `/mcp` を付けたURLです。
既定値は `http://127.0.0.1:39280/mcp` です。
CLIの業務操作は `Kotodama.exe call` から稼働中のHTTPサーバーへ接続します。

起動時の自動更新は既定で有効です。新しい安定版がある場合、公式リリースのMSIとSHA-256を取得し、照合後に通常ユーザー権限で更新します。ネットワークや照合の失敗時は、既存版の起動を継続します。設定画面または `autoUpdate` で無効にできます。ZIPなど、記録されたインストール先の `bin` 以外からの起動では自動更新しません。MSIとチェックサムは同じGitHubリリースを信頼するため、リリース元自体の侵害はこの照合だけでは検出できません。

MSIが終了した後、トレイを再起動します。この再起動では更新確認を一度スキップするため、失敗した更新がその場で繰り返されることはありません。MSIはWindowsのRestart Manager（使用中ファイルの検出）を使いません。トレイとサーバーは更新の前に止めるため不要で、同名の.NETランタイムを読み込む他のアプリを使用中と誤判定し、更新が長引くことがあったためです。MSIの処理が10分を超えた場合は、ログフォルダーに `update-install.log.slow.txt` を残し、MSIの終了を待ってからトレイを再起動します。4時間を超えても終わらない場合は結果が不明となるため、トレイを自動的に再起動しません。ログフォルダーの `update-install.log` と `update-install.log.error.txt` を確認してから対処してください。自動更新前のDBバックアップは行いません。

手動更新時はDBをバックアップし、新しいMSIを同じ通常権限のコマンドで導入します。
起動中のトレイはMSIが終了させ、画面ありの更新なら更新後に自動で起動し直します。自動更新ではトレイ自身が再起動するため、MSIには `KOTODAMA_START_TRAY=0` を渡します。
既存設定と非空のDBディレクトリは保持されます。

## Uninstall

Windowsのインストール済みアプリ、または通常権限の `msiexec.exe /x {PRODUCT-CODE}` で削除します。
トレイ起動登録とクライアント設定を解除し、プログラムを削除します。設定ファイルと非空のDBディレクトリは保持します。

## ソースからのビルド

.NET 10 SDKとWindows Desktopの参照が必要です。[installer/README.md](installer/README.md) の手順を使用します。
コンソールでHTTPホストを起動する場合は `Kotodama.exe --http` を使用します。
