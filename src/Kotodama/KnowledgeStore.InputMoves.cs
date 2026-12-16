using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kotodama;

/// <summary>知識入力の移動の入力です。dryRun既定trueで、実行時はexpectedCountに試算のtotalAffectedを指定します。</summary>
public sealed record MoveKnowledgeInputsInput(
    string SourceNamespace, string TargetNamespace, IReadOnlyList<long> InputIds, bool DryRun = true, int? ExpectedCount = null);

/// <summary>知識入力の移動の試算・実行結果です。</summary>
public sealed record MoveKnowledgeInputsResult(
    bool DryRun, bool Applied, string SourceNamespace, string TargetNamespace,
    int InputsMoved, int ClaimsMoved, int EntitiesMoved, int EntitiesMerged, int EntitiesReused, int EntitiesCopied,
    int RelationsSplit, int RelationsMerged, int TagsMapped, int TotalAffected, IReadOnlyList<string> Conflicts);

public sealed partial class KnowledgeStore
{
    private const int MaxMovedInputs = 1000;

    /// <summary>
    /// 指定した知識入力と、その入力由来のClaim・Relation・Entity・タグ付与をtargetNamespaceへ移します。
    /// 移す対象だけが使うEntityは移し（targetに同名・同classがあれば統合し）、他からも使われるEntityはtargetの同名Entityを使うか複製します。
    /// 衝突がある場合と、実行時にexpectedCountが試算と異なる場合は何も変更しません。
    /// </summary>
    public async Task<MoveKnowledgeInputsResult> MoveKnowledgeInputsAsync(MoveKnowledgeInputsInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SourceNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TargetNamespace);
        if (string.Equals(input.SourceNamespace, input.TargetNamespace, StringComparison.Ordinal))
            throw new ArgumentException("sourceNamespace and targetNamespace must differ.");
        var inputIds = (input.InputIds ?? []).Distinct().ToArray();
        if (inputIds.Length is 0 or > MaxMovedInputs)
            throw new ArgumentException($"inputIds must contain 1 to {MaxMovedInputs} ids.");
        if (!input.DryRun && input.ExpectedCount is null or < 0)
            throw new ArgumentException("expectedCount is required when dryRun is false.");

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await PrepareInputMoveSetsAsync(connection, transaction, input.SourceNamespace, inputIds, cancellationToken);
        var plan = await PlanInputMoveAsync(connection, transaction, input.SourceNamespace, input.TargetNamespace, cancellationToken);

        MoveKnowledgeInputsResult Result(bool applied) => new(input.DryRun, applied, input.SourceNamespace, input.TargetNamespace,
            inputIds.Length, plan.ClaimCount, plan.Count(EntityMoveAction.Move), plan.Count(EntityMoveAction.Merge),
            plan.Count(EntityMoveAction.Reuse), plan.Count(EntityMoveAction.Copy), plan.SplitRelationCount, plan.MergedRelationCount,
            plan.TagCount, plan.TotalAffected(inputIds.Length), plan.Conflicts);

        if (input.DryRun || plan.Conflicts.Count > 0) return Result(false);
        if (input.ExpectedCount != plan.TotalAffected(inputIds.Length))
            throw new ArgumentException("expectedCount does not match the current totalAffected.");

        var now = Format(Now());
        var map = await ApplyEntityMappingAsync(connection, transaction, plan, input.TargetNamespace, now, cancellationToken);
        await MoveRelationsAsync(connection, transaction, map, now, cancellationToken);
        await RepointMovedReferencesAsync(connection, transaction, cancellationToken);
        await MoveTagsAsync(connection, transaction, input.TargetNamespace, cancellationToken);
        await ExecuteAsync(connection, transaction, $$"""
            DELETE FROM entities WHERE id IN(SELECT source_id FROM move_entities WHERE action='merge');
            UPDATE knowledge_inputs SET namespace=$target,updated_at=$now WHERE id IN(SELECT id FROM move_inputs);
            INSERT OR REPLACE INTO claim_search({{ClaimSearchColumns}})
            {{ClaimSearchSelect}} WHERE c.id IN(SELECT id FROM move_claims);
            """, cancellationToken, ("$target", input.TargetNamespace), ("$now", now));

        await VerifyInputMoveAsync(connection, transaction, input.TargetNamespace, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Result(true);
    }

    private enum EntityMoveAction { Move, Merge, Reuse, Copy }

    private sealed record InputMovePlan(IReadOnlyList<(long SourceId, long? TargetId, EntityMoveAction Action)> Entities,
        int ClaimCount, int SplitRelationCount, int MergedRelationCount, int TagCount, IReadOnlyList<string> Conflicts)
    {
        public int Count(EntityMoveAction action) => Entities.Count(entity => entity.Action == action);

        public int TotalAffected(int inputCount) =>
            inputCount + ClaimCount + Entities.Count + SplitRelationCount + MergedRelationCount + TagCount;
    }

    /// <summary>移す入力・Claim・Relation・使用Entity・残る参照を一時表へ集めます。</summary>
    private static async Task PrepareInputMoveSetsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string source, IReadOnlyList<long> inputIds, CancellationToken token)
    {
        await ExecuteAsync(connection, transaction, """
            CREATE TEMP TABLE IF NOT EXISTS move_inputs(id INTEGER PRIMARY KEY);
            CREATE TEMP TABLE IF NOT EXISTS move_claims(id INTEGER PRIMARY KEY);
            CREATE TEMP TABLE IF NOT EXISTS move_relations(id INTEGER PRIMARY KEY, exclusive INTEGER NOT NULL);
            CREATE TEMP TABLE IF NOT EXISTS move_used(id INTEGER PRIMARY KEY);
            CREATE TEMP TABLE IF NOT EXISTS move_entities(source_id INTEGER PRIMARY KEY, target_id INTEGER, action TEXT NOT NULL);
            DELETE FROM move_inputs; DELETE FROM move_claims; DELETE FROM move_relations; DELETE FROM move_used; DELETE FROM move_entities;
            """, token);

        foreach (var id in inputIds)
            await ExecuteAsync(connection, transaction, "INSERT INTO move_inputs(id) VALUES($id)", token, ("$id", id));

        var invalid = await CountAsync(connection, transaction, """
            SELECT COUNT(*) FROM move_inputs m LEFT JOIN knowledge_inputs i ON i.id=m.id
            WHERE i.id IS NULL OR i.namespace<>$source
            """, source, token);
        if (invalid > 0) throw new ArgumentException($"{invalid} inputIds do not exist in sourceNamespace '{source}'.");

        await ExecuteAsync(connection, transaction, """
            INSERT INTO move_claims(id)
                SELECT c.id FROM claims c JOIN sources s ON s.id=c.source_id WHERE s.source_input_id IN(SELECT id FROM move_inputs);
            INSERT INTO move_relations(id,exclusive)
                SELECT DISTINCT c.relation_id,
                       NOT EXISTS(SELECT 1 FROM claims o WHERE o.relation_id=c.relation_id AND o.id NOT IN(SELECT id FROM move_claims))
                FROM claims c WHERE c.id IN(SELECT id FROM move_claims);
            INSERT OR IGNORE INTO move_used(id)
                SELECT subject_id FROM directed_relations WHERE relation_id IN(SELECT id FROM move_relations)
                UNION SELECT object_id FROM directed_relations WHERE relation_id IN(SELECT id FROM move_relations)
                UNION SELECT entity_a_id FROM symmetric_relations WHERE relation_id IN(SELECT id FROM move_relations)
                UNION SELECT entity_b_id FROM symmetric_relations WHERE relation_id IN(SELECT id FROM move_relations)
                UNION SELECT knowledge_subject_id FROM claims WHERE id IN(SELECT id FROM move_claims) AND knowledge_subject_id IS NOT NULL
                UNION SELECT term_entity_id FROM input_terms WHERE input_id IN(SELECT id FROM move_inputs)
                UNION SELECT entity_id FROM events WHERE source_input_id IN(SELECT id FROM move_inputs)
                UNION SELECT actor_id FROM events WHERE source_input_id IN(SELECT id FROM move_inputs) AND actor_id IS NOT NULL
                UNION SELECT object_id FROM events WHERE source_input_id IN(SELECT id FROM move_inputs) AND object_id IS NOT NULL
                UNION SELECT author_entity_id FROM sources WHERE source_input_id IN(SELECT id FROM move_inputs) AND author_entity_id IS NOT NULL;
            """, token);
    }

    private static async Task<InputMovePlan> PlanInputMoveAsync(SqliteConnection connection, SqliteTransaction transaction,
        string source, string target, CancellationToken token)
    {
        var conflicts = new List<string>();
        var entities = new List<(long, long?, EntityMoveAction)>();

        // sharedは、移さない入力・Claim・Relation・Event・出典から参照されているEntityです。
        await using (var command = Command(connection, transaction, """
            SELECT e.id,e.class_name,e.canonical_name,e.namespace,
                   (SELECT COUNT(*) FROM entities t WHERE t.namespace=$target AND t.canonical_name=e.canonical_name AND t.class_name=e.class_name),
                   (SELECT MIN(t.id) FROM entities t WHERE t.namespace=$target AND t.canonical_name=e.canonical_name AND t.class_name=e.class_name),
                   EXISTS(SELECT 1 FROM directed_relations d WHERE (d.subject_id=e.id OR d.object_id=e.id)
                              AND d.relation_id NOT IN(SELECT id FROM move_relations WHERE exclusive=1))
                OR EXISTS(SELECT 1 FROM symmetric_relations s WHERE (s.entity_a_id=e.id OR s.entity_b_id=e.id)
                              AND s.relation_id NOT IN(SELECT id FROM move_relations WHERE exclusive=1))
                OR EXISTS(SELECT 1 FROM claims c WHERE c.knowledge_subject_id=e.id AND c.id NOT IN(SELECT id FROM move_claims))
                OR EXISTS(SELECT 1 FROM input_terms t WHERE t.term_entity_id=e.id AND t.input_id NOT IN(SELECT id FROM move_inputs))
                OR EXISTS(SELECT 1 FROM events v WHERE (v.entity_id=e.id OR v.actor_id=e.id OR v.object_id=e.id)
                              AND (v.source_input_id IS NULL OR v.source_input_id NOT IN(SELECT id FROM move_inputs)))
                OR EXISTS(SELECT 1 FROM sources s WHERE s.author_entity_id=e.id
                              AND (s.source_input_id IS NULL OR s.source_input_id NOT IN(SELECT id FROM move_inputs))),
                   EXISTS(SELECT 1 FROM events v WHERE v.entity_id=e.id),
                   EXISTS(SELECT 1 FROM events v WHERE v.entity_id=(SELECT MIN(t.id) FROM entities t
                              WHERE t.namespace=$target AND t.canonical_name=e.canonical_name AND t.class_name=e.class_name))
            FROM move_used m JOIN entities e ON e.id=m.id ORDER BY e.id
            """, ("$target", target)))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetInt64(0);
                var label = $"{reader.GetString(1)}:{reader.GetString(2)} (id {id})";
                if (!string.Equals(reader.GetString(3), source, StringComparison.Ordinal))
                {
                    conflicts.Add($"entity_outside_source_namespace {label}");
                    continue;
                }

                var matches = reader.GetInt64(4);
                var shared = reader.GetBoolean(6);
                var isEvent = reader.GetBoolean(7);
                if (matches > 1) conflicts.Add($"ambiguous_target_entity {label}");
                else if (isEvent && (shared || reader.GetBoolean(8))) conflicts.Add($"event_entity_not_movable {label}");

                long? targetId = matches == 1 ? reader.GetInt64(5) : null;
                var action = (shared, targetId.HasValue) switch
                {
                    (false, false) => EntityMoveAction.Move,
                    (false, true) => EntityMoveAction.Merge,
                    (true, true) => EntityMoveAction.Reuse,
                    _ => EntityMoveAction.Copy,
                };
                entities.Add((id, targetId, action));
            }
        }

        foreach (var (id, targetId, action) in entities)
        {
            await ExecuteAsync(connection, transaction, "INSERT INTO move_entities(source_id,target_id,action) VALUES($source,$target,$action)", token,
                ("$source", id), ("$target", (object?)targetId ?? DBNull.Value), ("$action", action.ToString().ToLowerInvariant()));
        }

        var claimCount = await CountAsync(connection, transaction, "SELECT COUNT(*) FROM move_claims", source, token);
        var splitCount = await CountAsync(connection, transaction, "SELECT COUNT(*) FROM move_relations WHERE exclusive=0", source, token);
        var mergedRelations = await CountRelationsToMergeAsync(connection, transaction, token);
        var tagCount = await CountAsync(connection, transaction, """
            SELECT COUNT(*) FROM (SELECT tag_id FROM input_tags WHERE input_id IN(SELECT id FROM move_inputs)
                                  UNION SELECT tag_id FROM claim_tags WHERE claim_id IN(SELECT id FROM move_claims))
            """, source, token);
        return new(entities, claimCount, splitCount, mergedRelations, tagCount, conflicts);
    }

    /// <summary>付け替え後の端点と型がtargetの既存Relationと一致し、統合されるRelationの数を数えます。</summary>
    private static Task<int> CountRelationsToMergeAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token) =>
        CountAsync(connection, transaction, """
            SELECT COUNT(*) FROM move_relations m JOIN relations r ON r.id=m.id
            LEFT JOIN directed_relations d ON d.relation_id=r.id
            LEFT JOIN symmetric_relations s ON s.relation_id=r.id
            WHERE EXISTS(
                SELECT 1 FROM relations r2
                LEFT JOIN directed_relations d2 ON d2.relation_id=r2.id
                LEFT JOIN symmetric_relations s2 ON s2.relation_id=r2.id
                WHERE r2.relation_type_id=r.relation_type_id AND r2.id NOT IN(SELECT id FROM move_relations)
                  AND ((d.relation_id IS NOT NULL
                        AND d2.subject_id=(SELECT target_id FROM move_entities WHERE source_id=d.subject_id AND action IN('merge','reuse'))
                        AND d2.object_id=(SELECT target_id FROM move_entities WHERE source_id=d.object_id AND action IN('merge','reuse')))
                    OR (s.relation_id IS NOT NULL
                        AND s2.entity_a_id=MIN((SELECT target_id FROM move_entities WHERE source_id=s.entity_a_id AND action IN('merge','reuse')),
                                               (SELECT target_id FROM move_entities WHERE source_id=s.entity_b_id AND action IN('merge','reuse')))
                        AND s2.entity_b_id=MAX((SELECT target_id FROM move_entities WHERE source_id=s.entity_a_id AND action IN('merge','reuse')),
                                               (SELECT target_id FROM move_entities WHERE source_id=s.entity_b_id AND action IN('merge','reuse'))))))
            """, string.Empty, token);

    /// <summary>移すEntityのnamespaceを変え、複製が必要なEntityを作り、元ID→移動先IDの対応を返します。</summary>
    private static async Task<Dictionary<long, long>> ApplyEntityMappingAsync(SqliteConnection connection, SqliteTransaction transaction,
        InputMovePlan plan, string target, string now, CancellationToken token)
    {
        var map = new Dictionary<long, long>();
        foreach (var (sourceId, targetId, action) in plan.Entities)
        {
            switch (action)
            {
                case EntityMoveAction.Move:
                    await ExecuteAsync(connection, transaction, "UPDATE entities SET namespace=$target,updated_at=$now WHERE id=$id", token,
                        ("$target", target), ("$now", now), ("$id", sourceId));
                    map[sourceId] = sourceId;
                    break;
                case EntityMoveAction.Copy:
                    await using (var insert = Command(connection, transaction, """
                        INSERT INTO entities(class_name,canonical_name,namespace,metadata,created_at,updated_at)
                        SELECT class_name,canonical_name,$target,metadata,$now,$now FROM entities WHERE id=$id;
                        SELECT last_insert_rowid();
                        """, ("$target", target), ("$now", now), ("$id", sourceId)))
                    {
                        map[sourceId] = Convert.ToInt64(await insert.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                    }

                    break;
                default:
                    map[sourceId] = targetId!.Value;
                    break;
            }

            await ExecuteAsync(connection, transaction, "UPDATE move_entities SET target_id=$target WHERE source_id=$source", token,
                ("$target", map[sourceId]), ("$source", sourceId));
        }

        return map;
    }

    /// <summary>移すRelationの端点を付け替えます。移さないClaimも持つRelationは分け、targetに同じRelationがあればClaimをそちらへ移します。</summary>
    private static async Task MoveRelationsAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyDictionary<long, long> map, string now, CancellationToken token)
    {
        var relations = new List<(long Id, bool Exclusive, long TypeId, string Kind, long A, long B)>();
        await using (var command = Command(connection, transaction, """
            SELECT m.id,m.exclusive,r.relation_type_id,r.relation_kind,
                   COALESCE(d.subject_id,s.entity_a_id),COALESCE(d.object_id,s.entity_b_id)
            FROM move_relations m JOIN relations r ON r.id=m.id
            LEFT JOIN directed_relations d ON d.relation_id=r.id LEFT JOIN symmetric_relations s ON s.relation_id=r.id
            ORDER BY m.id
            """))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
                relations.Add((reader.GetInt64(0), reader.GetBoolean(1), reader.GetInt64(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5)));
        }

        foreach (var relation in relations)
        {
            var directed = relation.Kind == "directed";
            var (a, b) = (map[relation.A], map[relation.B]);
            if (!directed) (a, b) = (Math.Min(a, b), Math.Max(a, b));

            var existing = await FindRelationAsync(connection, transaction, relation.TypeId, directed, a, b, relation.Id, token);
            if (existing is { } targetRelation)
            {
                await ExecuteAsync(connection, transaction, "UPDATE claims SET relation_id=$target WHERE relation_id=$source AND id IN(SELECT id FROM move_claims)", token,
                    ("$target", targetRelation), ("$source", relation.Id));
                if (relation.Exclusive) await DeleteRelationAsync(connection, transaction, relation.Id, token);
                continue;
            }

            if (relation.Exclusive)
            {
                await ExecuteAsync(connection, transaction, directed
                    ? "UPDATE directed_relations SET subject_id=$a,object_id=$b WHERE relation_id=$id"
                    : "UPDATE symmetric_relations SET entity_a_id=$a,entity_b_id=$b WHERE relation_id=$id", token,
                    ("$a", a), ("$b", b), ("$id", relation.Id));
                continue;
            }

            await using var insert = Command(connection, transaction, """
                INSERT INTO relations(relation_type_id,relation_kind,created_at) VALUES($type,$kind,$now);
                SELECT last_insert_rowid();
                """, ("$type", relation.TypeId), ("$kind", relation.Kind), ("$now", now));
            var newId = Convert.ToInt64(await insert.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
            await ExecuteAsync(connection, transaction, directed
                ? "INSERT INTO directed_relations(relation_id,subject_id,object_id) VALUES($id,$a,$b)"
                : "INSERT INTO symmetric_relations(relation_id,entity_a_id,entity_b_id) VALUES($id,$a,$b)", token,
                ("$id", newId), ("$a", a), ("$b", b));
            await ExecuteAsync(connection, transaction, "UPDATE claims SET relation_id=$target WHERE relation_id=$source AND id IN(SELECT id FROM move_claims)", token,
                ("$target", newId), ("$source", relation.Id));
        }
    }

    private static async Task<long?> FindRelationAsync(SqliteConnection connection, SqliteTransaction transaction,
        long typeId, bool directed, long a, long b, long exceptId, CancellationToken token)
    {
        await using var command = Command(connection, transaction, directed
            ? """
              SELECT MIN(r.id) FROM relations r JOIN directed_relations d ON d.relation_id=r.id
              WHERE r.relation_type_id=$type AND d.subject_id=$a AND d.object_id=$b AND r.id<>$except AND r.id NOT IN(SELECT id FROM move_relations)
              """
            : """
              SELECT MIN(r.id) FROM relations r JOIN symmetric_relations s ON s.relation_id=r.id
              WHERE r.relation_type_id=$type AND s.entity_a_id=$a AND s.entity_b_id=$b AND r.id<>$except AND r.id NOT IN(SELECT id FROM move_relations)
              """, ("$type", typeId), ("$a", a), ("$b", b), ("$except", exceptId));
        var value = await command.ExecuteScalarAsync(token);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static Task DeleteRelationAsync(SqliteConnection connection, SqliteTransaction transaction, long relationId, CancellationToken token) =>
        ExecuteAsync(connection, transaction, """
            DELETE FROM directed_relations WHERE relation_id=$id;
            DELETE FROM symmetric_relations WHERE relation_id=$id;
            DELETE FROM relations WHERE id=$id;
            """, token, ("$id", relationId));

    /// <summary>移す入力・Claim・Event・出典からのEntity参照だけを移動先IDへ付け替えます。</summary>
    private static Task RepointMovedReferencesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token) =>
        ExecuteAsync(connection, transaction, """
            INSERT INTO input_terms(input_id,term_entity_id,occurrence_count)
                SELECT t.input_id,m.target_id,t.occurrence_count FROM input_terms t JOIN move_entities m ON m.source_id=t.term_entity_id
                WHERE t.input_id IN(SELECT id FROM move_inputs) AND m.target_id<>m.source_id
                ON CONFLICT(input_id,term_entity_id) DO UPDATE SET occurrence_count=occurrence_count+excluded.occurrence_count;
            DELETE FROM input_terms WHERE input_id IN(SELECT id FROM move_inputs)
                AND term_entity_id IN(SELECT source_id FROM move_entities WHERE target_id<>source_id);
            UPDATE claims SET knowledge_subject_id=(SELECT target_id FROM move_entities WHERE source_id=knowledge_subject_id)
                WHERE id IN(SELECT id FROM move_claims) AND knowledge_subject_id IN(SELECT source_id FROM move_entities WHERE target_id<>source_id);
            UPDATE sources SET author_entity_id=(SELECT target_id FROM move_entities WHERE source_id=author_entity_id)
                WHERE source_input_id IN(SELECT id FROM move_inputs) AND author_entity_id IN(SELECT source_id FROM move_entities WHERE target_id<>source_id);
            UPDATE events SET actor_id=(SELECT target_id FROM move_entities WHERE source_id=actor_id)
                WHERE source_input_id IN(SELECT id FROM move_inputs) AND actor_id IN(SELECT source_id FROM move_entities WHERE target_id<>source_id);
            UPDATE events SET object_id=(SELECT target_id FROM move_entities WHERE source_id=object_id)
                WHERE source_input_id IN(SELECT id FROM move_inputs) AND object_id IN(SELECT source_id FROM move_entities WHERE target_id<>source_id);
            UPDATE events SET entity_id=(SELECT target_id FROM move_entities WHERE source_id=entity_id)
                WHERE source_input_id IN(SELECT id FROM move_inputs) AND entity_id IN(SELECT source_id FROM move_entities WHERE action='merge');
            """, token);

    /// <summary>移す入力・Claimに付いたタグを、targetの同名タグ（なければ別名ごと複製したタグ）へ付け替えます。</summary>
    private static async Task MoveTagsAsync(SqliteConnection connection, SqliteTransaction transaction, string target, CancellationToken token)
    {
        var tags = new List<(long Id, string Name)>();
        await using (var command = Command(connection, transaction, """
            SELECT t.id,t.name FROM tags t WHERE t.id IN(
                SELECT tag_id FROM input_tags WHERE input_id IN(SELECT id FROM move_inputs)
                UNION SELECT tag_id FROM claim_tags WHERE claim_id IN(SELECT id FROM move_claims))
            ORDER BY t.id
            """))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token)) tags.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        foreach (var (tagId, name) in tags)
        {
            await using var find = Command(connection, transaction,
                "SELECT tag_id FROM tag_names WHERE namespace=$target AND normalized_name=$normalized",
                ("$target", target), ("$normalized", NormalizeTagName(name).ToUpperInvariant()));
            var found = await find.ExecuteScalarAsync(token);
            long targetTag;
            if (found is long existing) targetTag = existing;
            else
            {
                await using var insert = Command(connection, transaction, """
                    INSERT INTO tags(namespace,name) VALUES($target,$name);
                    SELECT last_insert_rowid();
                    """, ("$target", target), ("$name", name));
                targetTag = Convert.ToInt64(await insert.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                await ExecuteAsync(connection, transaction, """
                    INSERT OR IGNORE INTO tag_names(namespace,normalized_name,name,tag_id)
                    SELECT $target,normalized_name,name,$new FROM tag_names WHERE tag_id=$old
                    """, token, ("$target", target), ("$new", targetTag), ("$old", tagId));
            }

            await ExecuteAsync(connection, transaction, """
                INSERT OR IGNORE INTO input_tags(input_id,tag_id,origin)
                    SELECT input_id,$new,origin FROM input_tags WHERE tag_id=$old AND input_id IN(SELECT id FROM move_inputs);
                DELETE FROM input_tags WHERE tag_id=$old AND input_id IN(SELECT id FROM move_inputs);
                INSERT OR IGNORE INTO claim_tags(claim_id,tag_id,origin,source_input_id)
                    SELECT claim_id,$new,origin,source_input_id FROM claim_tags WHERE tag_id=$old AND claim_id IN(SELECT id FROM move_claims);
                DELETE FROM claim_tags WHERE tag_id=$old AND claim_id IN(SELECT id FROM move_claims);
                """, token, ("$new", targetTag), ("$old", tagId));
        }
    }

    private static async Task VerifyInputMoveAsync(SqliteConnection connection, SqliteTransaction transaction, string target, CancellationToken token)
    {
        await using (var fk = Command(connection, transaction, "PRAGMA foreign_key_check"))
        await using (var reader = await fk.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token)) throw new InvalidOperationException("Input move failed foreign key validation.");
        }

        // 移したClaimの端点・知識主体・入力の語彙・タグがすべてtargetにあることを確認します（CountAsyncの$sourceにtargetを渡します）。
        var outside = await CountAsync(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM claim_search WHERE claim_id IN(SELECT id FROM move_claims)
                        AND (subject_namespace<>$source OR object_namespace<>$source))
                 + (SELECT COUNT(*) FROM move_claims m WHERE NOT EXISTS(SELECT 1 FROM claim_search cs WHERE cs.claim_id=m.id))
                 + (SELECT COUNT(*) FROM claims c JOIN entities e ON e.id=c.knowledge_subject_id
                        WHERE c.id IN(SELECT id FROM move_claims) AND e.namespace<>$source)
                 + (SELECT COUNT(*) FROM input_terms t JOIN entities e ON e.id=t.term_entity_id
                        WHERE t.input_id IN(SELECT id FROM move_inputs) AND e.namespace<>$source)
                 + (SELECT COUNT(*) FROM input_tags x JOIN tags t ON t.id=x.tag_id
                        WHERE x.input_id IN(SELECT id FROM move_inputs) AND t.namespace<>$source)
                 + (SELECT COUNT(*) FROM claim_tags x JOIN tags t ON t.id=x.tag_id
                        WHERE x.claim_id IN(SELECT id FROM move_claims) AND t.namespace<>$source)
                 + (SELECT COUNT(*) FROM knowledge_inputs WHERE id IN(SELECT id FROM move_inputs) AND namespace<>$source)
            """, target, token);
        if (outside != 0) throw new InvalidOperationException("Input move left moved knowledge outside the target namespace.");
    }
}
