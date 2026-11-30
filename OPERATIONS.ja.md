# 運用手順

## バックアップ

```powershell
kotodama backup "D:\KotodamaBackup\kotodama.db"
```

稼働中のDBからSQLite Online Backup APIで整合した単一DBファイルを作成します。出力先の親ディレクトリが存在しない場合は自動作成します。バックアップ中にKotodamaを停止する必要はありません。

## 稼働確認

MCP接続を初期化し、`get_version`が`Kotodama`と`0.21.0`、`protocolVersion:2`を返すことを確認します。プロセスの存在確認だけでは正常性を保証しません。

Claude Codeでは`~/.claude/settings.json`の`UserPromptSubmit`に`--integration-id kotodama`を含むHookがあることを確認します。0.21.0以降はClaude Code向けの`Stop` Hookを登録せず、更新時に旧版が登録したKotodamaの`Stop` Hookだけを削除します。旧設定から呼ばれた`hook claude stop`も差し戻しを返しません。`kotodama configure claude`はMCP接続とHooksを登録し、`kotodama unconfigure claude`はKotodama固有設定だけを削除します。

「覚えておいて」等の明示的な永続化依頼では、内蔵メモリや読み込み済み文書だけで完了せず、Kotodama内を検索して未登録ならClaimを登録します。同等のactive Claimがある場合は重複登録しません。

Codexでは`~/.codex/hooks.json`の`UserPromptSubmit`と`Stop`に`--integration-id kotodama`を含むHookがあることを確認します。初回の信頼確認で内容を確認して許可してください。`kotodama unconfigure codex`はKotodama固有HookとMCP接続だけを削除します。

MSI版のStreamable HTTP接続先は`http://127.0.0.1:39280/mcp`です。ユーザー権限のトレイアプリ`Kotodama.Tray.exe`としてログイン時に起動し、同梱の`Kotodama.exe`を独立したHTTPホストとして管理します。「MCPサーバー」メニューには状態行、「状態を確認」「起動」「停止」があります。通知領域アイコン右下の円形ランプと、親項目と状態行のピル型ランプは、Health正常なら緑、対象プロセスが存在して無応答なら黄、HTTP異常・操作失敗なら赤、停止中・未確認なら灰です。「停止」はCodexとClaude Codeの全セッションが切断される旨を確認し、HTTPサーバーだけを停止してトレイを残します。最上位の「終了」はサーバーを停止してトレイも閉じます。判定・期限・色・日英表示の詳細は[設定](CONFIG.ja.md#トレイのmcpサーバーメニュー)を参照してください。ログイン前とログアウト後は稼働しません。`C:\Kotodama\config\kotodama.json`に`httpToken`を設定するとBearer認証が必須です。認証の有無にかかわらずloopback以外へ転送・公開しないでください。

## dream運用

鮮度管理を使用する場合は、RelationTypeへ`freshnessPolicy`と`refreshAfterSeconds`を設定します。HTTP常駐プロセスがdreamを定期実行し、間隔は`C:\Kotodama\config\kotodama.json`の`dreamIntervalSeconds`（既定3600秒）で設定します。

`examined`は評価対象数、`markedStale`は実更新数です。並行更新や別dreamとの競合により、`examined`より`markedStale`が少ないことは正常です。

## MCP利用ログ

すべてのMCP Tool呼び出しは`mcp_tool_usage_log`へ自動記録されます。保存項目はTool名、開始時刻（UTC）、所要時間、MCP応答の成功・エラー・キャンセルだけです。入力引数、応答本文、利用者IDは保存しません。記録に失敗してもToolの応答は維持し、警告をアプリケーションログへ出します。

ログは利用者がDBを管理・削除するまで保持し、自動削除しません。Tool呼び出しごとに1行ずつ増えるため、長期間の運用ではDB容量を確認し、保持期間を決めたうえで別途整理してください。

## 復旧

1. Kotodamaを停止します。
2. 現在のDB関連ファイルを別の退避先へコピーします。
3. `kotodama backup`で作成したDBファイルを設定されたDBパスへ復元します。
4. Kotodamaを起動し、`get_version`、`get_entity`、`query_claims`で確認します。
5. 必要な場合だけ`run_dream`を実行します。

## UpgradeとUninstall

MSI UpgradeおよびUninstallは、利用者が作成した非空の`data`、`config`、`logs`を意図的に削除しません。DBの削除はMSIへ任せず、バックアップ後に利用者が明示的に行ってください。

## 障害調査

| 症状 | 確認事項 |
|---|---|
| `unable to open database file` | 設定ファイルの`databasePath`、DB親ディレクトリの存在、実行ユーザーへの書き込み権限 |
| 起動直後に終了コード1 | 標準エラー出力、DBパス、SQLiteファイル、ディスク空き容量 |
| Toolが見つからない | MCP初期化結果と30個のTool一覧、接続先実行ファイル |
| Claimが検索されない | `includeRetracted`、`validAt`、Entity ID、RelationType名 |
| dreamで更新されない | Claim状態、freshness policy、refresh秒、基準日時、並行更新 |
| `markedStale`が0 | 期限未到来、既にstale、退避後の更新、他dreamによる先行更新 |

標準出力はMCPプロトコル専用です。診断メッセージを標準出力へ混在させないでください。
