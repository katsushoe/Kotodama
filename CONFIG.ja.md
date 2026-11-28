# 設定

[English](CONFIG.md) | [日本語](CONFIG.ja.md)

Kotodama本体の設定ファイルは `C:\Kotodama\config\kotodama.json` だけです。起動時に必須で読み込みます。ファイルがない、JSONが不正、値が無効な場合は起動に失敗します。環境変数、カレントディレクトリ、実行ファイル隣接の設定ファイルによる上書きや探索は行いません。

MSIは設定ファイルの初期版をインストールします。アップグレード時は利用者が編集したファイルを上書きせず、アンインストール後も保持します。

## 項目

| JSON名 | 型 | 既定値 | 説明 |
|---|---|---|---|
| `databasePath` | 文字列 | `C:\Kotodama\data\kotodama.db` | Knowledge GraphとMCP利用ログを保存するSQLite DB |
| `logDirectory` | 文字列 | `C:\Kotodama\logs` | 日別ログの保存先 |
| `dreamTempStore` | 文字列 | `Default` | dream一時領域の格納方式。`Default`、`Memory`、`File` |
| `dreamIntervalSeconds` | 正の整数 | `3600` | 常駐HTTPサービスのdream実行間隔（秒） |
| `transport` | 文字列 | `http` | `http`固定。stdioは0.18.0で廃止済み |
| `httpUrl` | 文字列 | `http://127.0.0.1:39280` | loopback上のHTTP／HTTPS待受URL。path等は指定不可 |
| `httpToken` | 文字列またはnull | `null` | 設定した場合はMCP要求にBearer認証を必須化 |
| `autoUpdate` | 真偽値 | `true` | トレイ起動時にGitHub Releasesから新しいMSIを確認し、検証後に適用する |

相対パスは設定ファイルのあるディレクトリを基準に解決します。待受URLのMCP endpointは `httpUrl` に `/mcp` を加えたものです。認証の有無にかかわらずloopback以外には公開できません。tokenはログへ出力しません。tokenを設定する場合、設定ファイルを信頼できる管理者だけが読めるようにしてください。

通知領域のKotodamaアイコンを右クリックし「設定」を選ぶと、設定画面で各項目を編集できます。保存後、トレイメニューの「再起動」で変更を反映します。更新処理の設計と制約は[ADR-0003](docs/decisions/ADR-0003-startup-update.ja.md)を参照してください。

## トレイのMCPサーバーメニュー

通知領域アイコンのツールチップは「Kotodama：MCPサーバー稼働中」のように製品名と状態を表示します。MCPサーバーのサブメニュー先頭には、選択できない「Kotodama」の見出しを表示します。

右クリックメニューの既存項目の順序を保ち、終了の直前の区切り線の上に「MCPサーバー」を配置します。状態行（クリック不可）、区切り線、「状態を確認」「起動」「停止」をまとめています。親項目と状態行の両方に16×16pxのピル型ランプを表示します。表示言語はWindowsのUIカルチャに従い、英語は英語リソース、その他は既定の日本語リソースを使います。

| 状態 | 判定 | ランプの基本色 |
|---|---|---|
| 稼働中 | HTTP 2xxかつJSONの`status`が`ok`。`version`があれば状態行に表示 | 緑 RGB(40,190,70) |
| 応答なし | 同じインストール先のサーバープロセスが存在するがHealthが無応答 | 黄 RGB(240,170,30) |
| エラー | HTTPエラー、不正JSON、`ok`以外の状態、または起動・停止の失敗 | 赤 RGB(215,50,45) |
| 停止中 | 対象プロセスもHealth応答もない | 灰 RGB(150,150,150) |
| 未確認 | まだ確認していない | 停止中と同じ灰 |

Health URLは設定の`httpUrl` + `/health`です。設定なし、読み取り失敗、不正JSON、HTTP/HTTPS以外、loopback以外の場合、状態確認だけは`http://127.0.0.1:39280/health`を使います。起動時の必須設定検証は変更しません。Healthのタイムアウトは2秒で、トークンなしで状態と版だけを返します。サブメニューを開くたびに再確認し、「状態を確認」では結果をバルーン通知します。稼働中は情報アイコン、それ以外は警告アイコンです。

トレイは同じフォルダーの`Kotodama.exe`を独立したHTTPホストとして起動します。タスクスケジューラや旧Windowsサービスは操作しません。プロセスはその実行ファイルのフルパスが一致したものだけを対象にします。稼働中の「起動」、停止中の「停止」は無効です。起動後は最大20秒、0.5秒ごとにHealthを確認し、期限内に稼働しなければエラーにします。

「停止」は確認ダイアログを表示し、既定ボタンは「いいえ」です。停止すると、再び起動するまでKotodamaを使うCodexとClaude Codeのすべてのセッションが切断されます。インストール先ごとの名前付きイベントで通常停止を要求し、最大10秒待って残る対象プロセスだけを強制終了します。停止しきれなければエラーです。処理中は起動・停止を無効にし、結果をバルーン通知します。Serverの停止後もトレイは残ります。最上位の「再起動」にも停止確認を適用します。「終了」と自動更新はサーバーを停止してからトレイを閉じます。構成の判断は[ADR-0004](docs/decisions/ADR-0004-tray-server-process.ja.md)を参照してください。

## CLI

`Kotodama call <tool> <arguments.json>` は、同じ設定ファイルにある `httpUrl` と `httpToken` を使って常駐サービスへ接続します。`Kotodama backup <出力先.db>` も `databasePath` のDBをバックアップします。CLI専用の設定上書きはありません。詳細は[知識タグ・CLI仕様](KNOWLEDGE_TAGS.ja.md)を参照してください。

Codexの `~/.codex/config.toml` やClaude Codeの `~/.claude/settings.json` は各クライアント自身が所有する接続登録ファイルです。Kotodama本体の設定ファイルとは別用途で、Codex／Claude連携を構成するときだけ更新します。
