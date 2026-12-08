using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kotodama;

/// <summary>RelationTypeの一覧条件です。queryは名前・別名・説明の部分一致、categoryは完全一致（大文字小文字無視）です。</summary>
public sealed record ListRelationTypesInput(string? Query = null, string? Category = null, long AfterId = 0, int Limit = 200);

/// <summary>RelationTypeと利用件数です。</summary>
public sealed record RelationTypeRecord(
    long Id, string CanonicalName, string Category, string Directionality, bool AllowStrength, string? InverseName,
    string FreshnessPolicy, long? RefreshAfterSeconds, string? Description, IReadOnlyList<string> Aliases,
    int RelationCount, int ClaimCount, bool Reserved);

/// <summary>RelationType統合の入力です。dryRun既定trueで、実行時はexpectedCountに試算のtotalAffectedを指定します。</summary>
public sealed record MergeRelationTypeInput(string SourceRelationType, string TargetRelationType, bool DryRun = true, int? ExpectedCount = null);

/// <summary>RelationType統合の試算・実行結果です。</summary>
public sealed record MergeRelationTypeResult(
    bool DryRun, bool Applied, string SourceRelationType, string TargetRelationType,
    int RelationsMoved, int RelationsMerged, int ClaimsMoved, int AliasesMoved, int TotalAffected,
    IReadOnlyList<string> Conflicts);

public sealed partial class KnowledgeStore
{
    /// <summary>create_relation_type・update_relation_typeで受け付けるカテゴリの固定語彙です。</summary>
    public static readonly IReadOnlyList<string> RelationTypeCategories =
    [
        "classification", "configuration", "dependency", "deployment", "domain", "identity", "operations",
        "organizational", "project", "provenance", "release", "security", "semantic", "social", "spatial",
        "state", "structure", "technical", "temporal", "verification",
    ];

    /// <summary>カテゴリを小文字・アンダースコア区切りへ正規化し、固定語彙に含まれることを検証します。</summary>
    public static string NormalizeRelationTypeCategory(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        var normalized = category.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (!RelationTypeCategories.Contains(normalized, StringComparer.Ordinal))
            throw new ArgumentException($"category must be one of: {string.Join(", ", RelationTypeCategories)}.", nameof(category));
        return normalized;
    }

    /// <summary>RelationTypeをID順に返します。新設前に既存の型を探すために使います。</summary>
    public async Task<IReadOnlyList<RelationTypeRecord>> ListRelationTypesAsync(ListRelationTypesInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Limit is < 1 or > 500) throw new ArgumentException("limit must be between 1 and 500.", nameof(input));
        if (input.AfterId < 0) throw new ArgumentException("afterId must not be negative.", nameof(input));

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT rt.id,rt.canonical_name,rt.category,rt.directionality,rt.allow_strength,rt.inverse_name,
                   rt.freshness_policy,rt.refresh_after_seconds,rt.description,
                   (SELECT group_concat(alias,char(31)) FROM (SELECT alias FROM relation_type_aliases WHERE relation_type_id=rt.id ORDER BY alias)),
                   (SELECT COUNT(*) FROM relations r WHERE r.relation_type_id=rt.id),
                   (SELECT COUNT(*) FROM claims c JOIN relations r ON r.id=c.relation_id WHERE r.relation_type_id=rt.id)
            FROM relation_types rt
            WHERE rt.id>$after
              AND ($category IS NULL OR lower(rt.category)=lower($category))
              AND ($query IS NULL
                   OR instr(lower(rt.canonical_name),lower($query))>0
                   OR instr(lower(COALESCE(rt.description,'')),lower($query))>0
                   OR EXISTS(SELECT 1 FROM relation_type_aliases a WHERE a.relation_type_id=rt.id AND instr(lower(a.alias),lower($query))>0))
            ORDER BY rt.id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$after", input.AfterId);
        command.Parameters.AddWithValue("$category", string.IsNullOrWhiteSpace(input.Category) ? DBNull.Value : input.Category.Trim());
        command.Parameters.AddWithValue("$query", string.IsNullOrWhiteSpace(input.Query) ? DBNull.Value : input.Query.Trim());
        command.Parameters.AddWithValue("$limit", input.Limit);

        var result = new List<RelationTypeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);
            var aliases = reader.IsDBNull(9) ? [] : reader.GetString(9).Split('\u001f');
            result.Add(new(reader.GetInt64(0), name, reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), aliases, reader.GetInt32(10), reader.GetInt32(11),
                IsReservedRelation(name) || aliases.Any(IsReservedRelation)));
        }
        return result;
    }

    /// <summary>
    /// sourceのRelationをtargetへ移し、sourceの名前と別名をtargetの別名として残してsourceを削除します。
    /// targetに同じ主語・目的語のRelationがあればClaimをそちらへ付け替えて1つにまとめます。
    /// 衝突がある場合と、実行時にexpectedCountが試算と異なる場合は何も変更しません。
    /// </summary>
    public async Task<MergeRelationTypeResult> MergeRelationTypeAsync(MergeRelationTypeInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SourceRelationType);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TargetRelationType);
        if (!input.DryRun && input.ExpectedCount is null or < 0)
            throw new ArgumentException("expectedCount is required when dryRun is false.");

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var source = await GetRelationTypeAsync(connection, transaction, input.SourceRelationType, cancellationToken)
            ?? throw new ArgumentException($"sourceRelationType '{input.SourceRelationType}' was not found.");
        var target = await GetRelationTypeAsync(connection, transaction, input.TargetRelationType, cancellationToken)
            ?? throw new ArgumentException($"targetRelationType '{input.TargetRelationType}' was not found.");
        if (source.Id == target.Id) throw new ArgumentException("sourceRelationType and targetRelationType must differ.");
        if (IsReservedRelation(source.Name) || IsReservedRelation(target.Name))
            throw new ArgumentException("Reserved relation types cannot be merged.");

        var plan = await PlanRelationTypeMergeAsync(connection, transaction, source, target, cancellationToken);
        MergeRelationTypeResult Result(bool applied) => new(input.DryRun, applied, source.Name, target.Name,
            plan.MoveCount, plan.Merges.Count, plan.ClaimCount, plan.AliasCount, plan.TotalAffected, plan.Conflicts);

        if (input.DryRun || plan.Conflicts.Count > 0) return Result(false);
        if (input.ExpectedCount != plan.TotalAffected) throw new ArgumentException("expectedCount does not match the current totalAffected.");

        var parameters = new (string, object)[] { ("$source", source.Id), ("$target", target.Id), ("$sourceName", source.Name) };
        await ExecuteAsync(connection, transaction, """
            CREATE TEMP TABLE IF NOT EXISTS relation_type_merge_claims(claim_id INTEGER PRIMARY KEY);
            DELETE FROM relation_type_merge_claims;
            INSERT INTO relation_type_merge_claims(claim_id)
                SELECT c.id FROM claims c JOIN relations r ON r.id=c.relation_id WHERE r.relation_type_id=$source;
            """, cancellationToken, parameters);

        foreach (var (sourceRelation, targetRelation) in plan.Merges)
        {
            await ExecuteAsync(connection, transaction, """
                UPDATE claims SET relation_id=$targetRelation WHERE relation_id=$sourceRelation;
                DELETE FROM claim_search WHERE relation_id=$sourceRelation;
                DELETE FROM directed_relations WHERE relation_id=$sourceRelation;
                DELETE FROM symmetric_relations WHERE relation_id=$sourceRelation;
                DELETE FROM relations WHERE id=$sourceRelation;
                """, cancellationToken, ("$sourceRelation", sourceRelation), ("$targetRelation", targetRelation));
        }

        await ExecuteAsync(connection, transaction, $$"""
            UPDATE relations SET relation_type_id=$target WHERE relation_type_id=$source;
            UPDATE relation_type_aliases SET relation_type_id=$target WHERE relation_type_id=$source;
            INSERT INTO relation_type_aliases(relation_type_id,alias) VALUES($target,$sourceName);
            INSERT OR REPLACE INTO claim_search({{ClaimSearchColumns}})
            {{ClaimSearchSelect}} WHERE c.id IN(SELECT claim_id FROM relation_type_merge_claims);
            DELETE FROM relation_types WHERE id=$source;
            """, cancellationToken, parameters);

        await VerifyRelationTypeMergeAsync(connection, transaction, source.Id, target.Id, cancellationToken);
        await ExecuteAsync(connection, transaction, "DELETE FROM relation_type_merge_claims;", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Result(true);
    }

    private sealed record RelationTypeMergePlan(int MoveCount, IReadOnlyList<(long SourceRelation, long TargetRelation)> Merges,
        int ClaimCount, int AliasCount, IReadOnlyList<string> Conflicts)
    {
        public int TotalAffected => MoveCount + Merges.Count + ClaimCount + AliasCount;
    }

    private static async Task<RelationTypeMergePlan> PlanRelationTypeMergeAsync(SqliteConnection connection, SqliteTransaction transaction,
        (long Id, RelationKind Kind, bool AllowStrength, string Name) source, (long Id, RelationKind Kind, bool AllowStrength, string Name) target,
        CancellationToken token)
    {
        var conflicts = new List<string>();
        if (source.Kind != target.Kind)
            conflicts.Add($"directionality_mismatch {source.Name}={source.Kind.ToString().ToLowerInvariant()} {target.Name}={target.Kind.ToString().ToLowerInvariant()}");

        await using (var strength = Command(connection, transaction, """
            SELECT COUNT(*) FROM claims c JOIN relations r ON r.id=c.relation_id
            WHERE r.relation_type_id=$source AND c.strength IS NOT NULL
            """, ("$source", source.Id)))
        {
            var count = Convert.ToInt32(await strength.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
            if (count > 0 && !target.AllowStrength) conflicts.Add($"strength_not_allowed {count} claims");
        }

        // 向きが一致する場合だけ、targetに同じ端点のRelationがあるかを調べます。
        var merges = new List<(long, long)>();
        var moveCount = 0;
        var duplicateSql = source.Kind == RelationKind.Directed
            ? """
              SELECT r.id,(SELECT MIN(r2.id) FROM relations r2 JOIN directed_relations d2 ON d2.relation_id=r2.id
                           WHERE r2.relation_type_id=$target AND d2.subject_id=d.subject_id AND d2.object_id=d.object_id)
              FROM relations r JOIN directed_relations d ON d.relation_id=r.id WHERE r.relation_type_id=$source ORDER BY r.id
              """
            : """
              SELECT r.id,(SELECT MIN(r2.id) FROM relations r2 JOIN symmetric_relations s2 ON s2.relation_id=r2.id
                           WHERE r2.relation_type_id=$target AND s2.entity_a_id=s.entity_a_id AND s2.entity_b_id=s.entity_b_id)
              FROM relations r JOIN symmetric_relations s ON s.relation_id=r.id WHERE r.relation_type_id=$source ORDER BY r.id
              """;
        await using (var command = Command(connection, transaction, duplicateSql, ("$source", source.Id), ("$target", target.Id)))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (source.Kind != target.Kind || reader.IsDBNull(1)) moveCount++;
                else merges.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
        }

        var claimCount = await CountByIdAsync(connection, transaction,
            "SELECT COUNT(*) FROM claims c JOIN relations r ON r.id=c.relation_id WHERE r.relation_type_id=$id", source.Id, token);
        // 統合元の正規名を別名として追加する1件を含めます。
        var aliasCount = 1 + await CountByIdAsync(connection, transaction,
            "SELECT COUNT(*) FROM relation_type_aliases WHERE relation_type_id=$id", source.Id, token);
        return new(moveCount, merges, claimCount, aliasCount, conflicts);
    }

    private static async Task VerifyRelationTypeMergeAsync(SqliteConnection connection, SqliteTransaction transaction, long sourceId, long targetId, CancellationToken token)
    {
        var remaining = await CountByIdAsync(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM relation_types WHERE id=$id)
                 + (SELECT COUNT(*) FROM relations WHERE relation_type_id=$id)
                 + (SELECT COUNT(*) FROM relation_type_aliases WHERE relation_type_id=$id)
                 + (SELECT COUNT(*) FROM claim_search WHERE relation_type_id=$id)
            """, sourceId, token);
        if (remaining != 0) throw new InvalidOperationException("Relation type merge left rows that reference the source type.");

        await using (var fk = Command(connection, transaction, "PRAGMA foreign_key_check"))
        await using (var reader = await fk.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token)) throw new InvalidOperationException("Relation type merge failed foreign key validation.");
        }

        // 付け替えたClaimがすべて統合先の型で検索投影に載っていることを確認します。
        var unprojected = await CountByIdAsync(connection, transaction, """
            SELECT COUNT(*) FROM relation_type_merge_claims m
            WHERE NOT EXISTS(SELECT 1 FROM claim_search cs WHERE cs.claim_id=m.claim_id AND cs.relation_type_id=$id)
            """, targetId, token);
        if (unprojected != 0) throw new InvalidOperationException("Relation type merge left an inconsistent claim_search projection.");
    }

    private static async Task<int> CountByIdAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, long id, CancellationToken token)
    {
        await using var command = Command(connection, transaction, sql, ("$id", id));
        return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }
}
