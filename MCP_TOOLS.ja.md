# MCP Tool仕様

KotodamaはStreamable HTTP Transport（`http://127.0.0.1:39280/mcp`）で36個のToolを提供します。プロパティ名はJSONではcamelCaseを使用します。

知識タグの8個のTool、`remember_knowledge.input.tags`、エラー、移行、サービス接続CLIの契約は[知識タグ仕様](KNOWLEDGE_TAGS.ja.md)を参照してください。

## 管理操作

- `reactivate_claim`: 撤回またはstaleのClaimをactiveへ戻し、再確認日時を更新します。
- `delete_claim`: Claimを物理削除します。取り消せません。
- `update_relation_type`: RelationTypeの名称、カテゴリ、鮮度規則等を更新します。方向性は変更しません。
- `delete_relation_type`: 未使用のRelationTypeを物理削除します。使用中は`in_use`を返します。
- `merge_relation_type`: 明示的な統合依頼時だけ使用します。`input.sourceRelationType`のRelationとClaimを`input.targetRelationType`へ移し、targetに同じ主語・目的語（対称型は同じ組）のRelationがあればClaimをそちらへ付け替えて1つにまとめます。sourceの正規名と別名はtargetの別名として残り、`propose_claim`・`query_claims`・`remember_knowledge`で旧名を使い続けられます。最後にsourceを削除します。`dryRun`既定trueで`relationsMoved`、`relationsMerged`、`claimsMoved`、`aliasesMoved`（旧名1件を含む）、`totalAffected`、`conflicts`を返します。実行は`dryRun=false`と`expectedCount`（試算の`totalAffected`）が必須です。向きの不一致（`directionality_mismatch`）と、strength付きClaimをstrength非対応の型へ移す場合（`strength_not_allowed`）は`applied=false`で何も変更しません。予約型（`similar_to`、`equals`/`canonical_of`、`member_of`）は統合できません。全処理を1トランザクションで行い、外部キーとClaim検索投影を検査します。
- `merge_namespace`: 明示的な統合依頼時だけ使用します。`input.sourceNamespace`のEntity・知識入力・タグを`input.targetNamespace`へ移します。targetに同名・同classのEntityが1件ある場合は、Relation、語彙、Claimの認識主体、Source作成者、Eventの参照を付け替えてsource側を削除します。`dryRun`既定trueで移動・統合件数、`totalAffected`、衝突を返します。実行は`dryRun=false`と`expectedCount`（試算の`totalAffected`）が必須です。衝突（target候補が複数、Event本体どうしの統合、タグ名の重複）がある場合は`applied=false`で何も変更せず、件数が試算と異なる場合は入力エラーで拒否します。全処理を1トランザクションで行い、外部キーとClaim検索投影の整合を検査します。
- `move_knowledge_inputs`: 明示的な振り分け依頼時だけ使用します。`input.sourceNamespace`の知識入力のうち`input.inputIds`（1～1000件、すべてsourceにあること）と、その入力由来のClaim・Relation・語彙・Event・タグ付与を`input.targetNamespace`へ移します。移す対象だけが参照するEntityは移し、targetに同名・同classのEntityが1件あれば統合します。移さない知識からも参照されるEntityはsourceに残し、targetの同名Entityを使うか、なければ複製します。移さないClaimも持つRelationは分け、targetに同じ型・端点のRelationがあればClaimをそちらへまとめます。タグはtargetの同名タグへ付け替え、なければ別名ごと複製します。`dryRun`既定trueで、入力・Claim・Entity（移動・統合・再利用・複製）・Relation（分割・統合）・タグの件数、`totalAffected`、衝突を返します。実行は`dryRun=false`と`expectedCount`（試算の`totalAffected`）が必須です。衝突（target候補が複数、移せないEvent本体、source外のEntity）がある場合は`applied=false`で何も変更せず、件数が試算と異なる場合は入力エラーで拒否します。全処理を1トランザクションで行い、外部キー、Claim検索投影、移した知識がすべてtargetにあることを検査します。

## Server InstructionsとPrompt

MCP初期化時に、Kotodamaを永続的な構造化知識として利用するためのServer Instructionsを返します。対応クライアントはこの指針をAIのコンテキストへ追加できます。指針には、回答前の検索、再利用可能な事実だけの登録、Entityの重複確認、競合Claimの保持、Source・確信度・時点の記録、機密情報の登録前確認が含まれます。「覚えて」「記憶して」「今後参照して」等の明示依頼では、組み込みメモリやファイル作成より`remember_knowledge`を優先するよう指示します。

`prompts/list`と`prompts/get`により、次のMCP Promptも提供します。

| Prompt | 用途 |
|---|---|
| `use_kotodama` | 会話中の知識検索と、安全なClaim登録の手順をAIへ渡す |

Promptは利用者またはクライアントが選択して使用します。Server InstructionsとPromptの採用方法はMCPクライアントに依存し、Kotodamaへ接続しただけで会話が自動保存されることを保証しません。

| Tool | 主な入力 | 出力・状態変化 |
|---|---|---|
| `get_version` | なし | `{name, version}`。副作用なし |
| `create_entity` | `input` | Entityを追加し`EntityRecord`を返す |
| `get_entity` | `id` | Entityまたは`null` |
| `get_knowledge_input` | `id` | 本文を持たない入力Metadataと順序なし語彙 |
| `search_entities` | `query`, `limit`, `includeRelated` | 名前一致と類似・同値・グループ経由の関連候補。合計1～200件 |
| `get_equivalent_entities` | `entityId` | 現在有効な同値集合（自身を含む） |
| `merge_similarity_groups` | `groupAId`, `groupBId`, 任意canonicalName | 明示操作で加重thresholdの新グループを作成し、旧所属を撤回 |
| `list_relation_types` | 任意の`query`（名前・別名・説明の部分一致）、`category`、`afterId`、`limit`（1～500、既定200） | RelationTypeをID順に返す。別名、Relation件数、Claim件数、予約型かを含む。読み取り専用 |
| `create_relation_type` | `input` | RelationTypeを追加しIDを返す。`category`は固定語彙のみ |
| `merge_relation_type` | `input.sourceRelationType`、`input.targetRelationType`、`dryRun`、`expectedCount` | 試算または統合。旧名はtargetの別名として残る |
| `propose_claim` | `candidate` | 検証後にRelation、Source、Claimを原子的に保存 |
| `remember_knowledge` | 必須`input.statement/entities/relations`、任意reason・retryCount・namespace・確信度・Source・時点・Event | 原文をメモリ上だけで解析し、入力単位・語彙・概念・関係を一括保存 |
| `query_events` | 任意のactor・place・from・to・namespace | 構造化Eventを人物・場所・重複期間で検索 |
| `retract_claim` | `claimId` | active Claimをretractedへ変更 |
| `query_claims` | 任意の検索条件、`includeRetracted`、`includeStale` | Claim一覧。空配列はunknown |
| `query_relations` | Entity、RelationType | 関連Claim一覧 |
| `get_neighbors` | `entityId` | Entityへ接続するClaim一覧 |
| `get_knowledge_context` | `entityId` | 現在時点で有効なClaim一覧 |
| `create_event` | `input` | Event EntityとEvent行を追加 |
| `run_dream` | なし | `remembers`のconfidenceを段階減衰し、基準未満または期限超過Claimをstaleへ変更 |

## 代表的な入力

### create_entity

```json
{
  "input": {
    "canonicalName": "佐藤",
    "className": "Person",
    "namespace": "project:sample",
    "metadata": "{}"
  }
}
```

### create_relation_type

```json
{
  "input": {
    "canonicalName": "works_at",
    "category": "organizational",
    "kind": "Directed",
    "allowStrength": false,
    "freshnessPolicy": "Periodic",
    "refreshAfterSeconds": 86400
  }
}
```

`category`は次の固定語彙のいずれかです（大文字小文字・`-`・空白は正規化して小文字のアンダースコア区切りで保存）：`classification`、`configuration`、`dependency`、`deployment`、`domain`、`identity`、`operations`、`organizational`、`project`、`provenance`、`release`、`security`、`semantic`、`social`、`spatial`、`state`、`structure`、`technical`、`temporal`、`verification`。語彙外は`create_relation_type`ではToolエラー、`update_relation_type`では`rejected`です。0.23.0より前に登録された語彙外のカテゴリはそのまま残り、`update_relation_type`で語彙内へ直せます。新設前に`list_relation_types`で同じ意味の型（別名を含む）がないか確認してください。

`kind`は`Directed`または`Symmetric`、`freshnessPolicy`は`Permanent`、`Periodic`、`Volatile`です。`Periodic`と`Volatile`は、どちらも`refreshAfterSeconds`によりdream対象となり、現在の動作に差はありません。

### propose_claim

```json
{
  "candidate": {
    "subjectId": 1,
    "objectId": 2,
    "relationType": "works_at",
    "polarity": "Positive",
    "confidence": 0.9,
    "assertionType": "reported",
    "observedAt": "2026-08-25T00:00:00Z",
    "source": {
      "sourceType": "official_document",
      "uri": "https://example.invalid/document",
      "reliability": 0.95
    }
  }
}
```

`confidence`、`attributionConfidence`、`strength`は0以上1以下です。`strength`はRelationTypeの`allowStrength`がtrueの場合だけ指定できます。`validTo`は`validFrom`より前にできません。参照EntityまたはRelationTypeが存在しない場合は`status: rejected`です。

### remember_knowledge

```json
{
  "input": {
    "statement": "このプロジェクトの定例バックアップは毎週金曜日の18時に実行します。",
    "entities": [],
    "relations": [],
    "reason": "この例では予定をevent構造として指定します。",
    "namespace": "global",
    "confidence": 1,
    "event": {
      "actor": "バックアップジョブ",
      "action": "run",
      "place": "このプロジェクト",
      "startsAt": "2026-09-04T18:00:00+09:00",
      "endsAt": "2026-09-04T19:00:00+09:00"
    }
  }
}
```

`statement`へ解析対象、`entities/relations`へ抽出済みの概念・関係を渡します。原文はメモリ上だけで扱い、DB・ログ・応答には保存しません。各Entityは1つの固有名・名詞・短い名詞句・識別子へ分解します。文章や原文全体をEntity名にすると拒否されます。空配列は理由が必要です。構造エラーは再入力上限後も未保存です。

### query_events

`actor`と`place`はEntity名の部分一致です。`from`以上`to`未満と期間が重なるEventを返します。「今週の部長の予定」のような質問では、AIクライアントが質問時点とタイムゾーンから絶対期間を求め、`actor: "部長"`とともに指定します。

### query_claims

```json
{
  "entityId": 1,
  "relationType": "works_at",
  "validAt": "2026-08-25T00:00:00Z",
  "includeRetracted": false,
  "includeStale": false
}
```

`includeRetracted`と`includeStale`の既定値はfalseです。`validAt`を省略すると有効期間による絞り込みを行いません。

### create_event

`objectId`または`objectValue`の一方が必要です。Event自体は`className: Event`のEntityとして作成されます。

## 業務エラー

`propose_claim`と`retract_claim`の業務上の不成立はMCPプロトコルエラーではなく、`OperationResult`として返します。

| status | 意味 |
|---|---|
| `accepted` | Claim保存成功 |
| `rejected` | 入力規則、Entity、RelationType等の検証不成立 |
| `retracted` | 論理撤回成功 |
| `not_found` | 撤回対象となるactive Claimがない |

DBを開けない、スキーマ初期化失敗等はサーバー境界で標準エラーへ記録され、終了コード1で停止します。
