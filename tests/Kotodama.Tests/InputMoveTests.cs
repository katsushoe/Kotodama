using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kotodama.Tests;

public sealed class InputMoveTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"kotodama-input-move-{Guid.NewGuid():N}.db");
    private KnowledgeStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = new(_path, TimeProvider.System);
        await _store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" }) File.Delete(path);
        return Task.CompletedTask;
    }

    private Task<RememberKnowledgeResult> RememberAsync(string ns, string text, string a, string b, params string[] tags) =>
        _store.RememberStructuredKnowledgeAsync(new(text, [new("a", a), new("b", b)], [new("a", "b", "member_of")],
            Namespace: ns, Tags: tags));

    [Fact]
    public async Task DryRun_ReportsCopiesAndMovesWithoutChanges()
    {
        var moved = await RememberAsync("project", "Kelpie uses shared", "KelpieApp", "SharedLib");
        await RememberAsync("project", "Site uses shared", "SiteApp", "SharedLib");
        var before = await CountsAsync();

        var result = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId]));

        result.DryRun.Should().BeTrue();
        result.Applied.Should().BeFalse();
        result.InputsMoved.Should().Be(1);
        result.ClaimsMoved.Should().Be(1);
        // SharedLibともう一方の入力と共通の語彙は残る入力でも使うため複製し、KelpieAppは移します。
        result.EntitiesCopied.Should().BeGreaterThanOrEqualTo(1);
        result.EntitiesMoved.Should().BeGreaterThanOrEqualTo(1);
        result.TotalAffected.Should().Be(result.InputsMoved + result.ClaimsMoved + result.EntitiesMoved + result.EntitiesMerged
            + result.EntitiesReused + result.EntitiesCopied + result.RelationsSplit + result.RelationsMerged + result.TagsMapped);
        result.Conflicts.Should().BeEmpty();
        (await CountsAsync()).Should().Be(before);
    }

    [Fact]
    public async Task Execute_MovesOnlySelectedInputAndKeepsTheOtherIntact()
    {
        var moved = await RememberAsync("project", "Kelpie uses shared", "KelpieApp", "SharedLib", "licensing");
        var kept = await RememberAsync("project", "Site uses shared", "SiteApp", "SharedLib");
        var dryRun = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId]));

        var result = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId], DryRun: false, ExpectedCount: dryRun.TotalAffected));

        result.Applied.Should().BeTrue();
        (await _store.GetKnowledgeInputAsync(moved.InputId))!.Namespace.Should().Be("KelpiePro");
        (await _store.GetKnowledgeInputAsync(kept.InputId))!.Namespace.Should().Be("project");
        (await _store.GetEntityAsync(moved.EntityIds["a"]))!.Namespace.Should().Be("KelpiePro");
        var sharedInSource = await _store.GetEntityAsync(kept.EntityIds["b"]);
        sharedInSource!.Namespace.Should().Be("project");
        (await _store.QueryClaimsAsync(kept.EntityIds["a"])).Should().ContainSingle()
            .Which.ObjectId.Should().Be(sharedInSource.Id);
        var movedClaim = (await _store.QueryClaimsAsync(moved.EntityIds["a"])).Should().ContainSingle().Subject;
        movedClaim.ObjectId.Should().NotBe(sharedInSource.Id);
        (await _store.GetEntityAsync(movedClaim.ObjectId))!.Namespace.Should().Be("KelpiePro");
        (await _store.QueryTaggedInputsAsync(new(Tags: ["licensing"], Namespace: "KelpiePro")))
            .Should().ContainSingle().Which.Input.Id.Should().Be(moved.InputId);
        (await CrossNamespaceRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Execute_SharedRelationIsSplitAndExistingTargetEntityIsMerged()
    {
        var target = await RememberAsync("KelpiePro", "Existing target", "KelpieApp", "Other");
        var moved = await RememberAsync("project", "First", "KelpieApp", "SharedLib");
        var kept = await RememberAsync("project", "Second", "KelpieApp", "SharedLib");
        // 2つの入力が同じRelationを使うため、移す側のClaimだけ新しいRelationへ分かれます。
        var dryRun = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId]));
        dryRun.RelationsSplit.Should().Be(1);
        dryRun.EntitiesReused.Should().BeGreaterThanOrEqualTo(1);

        var result = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId], DryRun: false, ExpectedCount: dryRun.TotalAffected));

        result.Applied.Should().BeTrue();
        (await _store.QueryClaimsAsync(target.EntityIds["a"])).Should().HaveCount(2);
        (await _store.QueryClaimsAsync(kept.EntityIds["a"])).Should().ContainSingle()
            .Which.SourceInputId.Should().Be(kept.InputId);
        (await CrossNamespaceRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Execute_ExclusiveEntityIsMergedAndDuplicateRelationIsJoined()
    {
        var target = await RememberAsync("KelpiePro", "Target fact", "KelpieApp", "SharedLib", "licensing");
        var moved = await RememberAsync("project", "Same fact", "KelpieApp", "SharedLib", "licensing");
        var dryRun = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId]));
        dryRun.EntitiesMerged.Should().BeGreaterThanOrEqualTo(2);
        dryRun.RelationsMerged.Should().Be(1);

        var result = await _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId], DryRun: false, ExpectedCount: dryRun.TotalAffected));

        result.Applied.Should().BeTrue();
        (await _store.GetEntityAsync(moved.EntityIds["a"])).Should().BeNull();
        var claims = await _store.QueryClaimsAsync(target.EntityIds["a"]);
        claims.Should().HaveCount(2);
        claims.Select(claim => claim.RelationId).Distinct().Should().ContainSingle();
        (await _store.ListTagsAsync("KelpiePro")).Should().ContainSingle(tag => tag.Name == "licensing");
        (await CountAsync("SELECT COUNT(*) FROM entities WHERE namespace='project'")).Should().Be(0);
        (await CrossNamespaceRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Execute_WithWrongExpectedCount_RejectsWithoutChanges()
    {
        var moved = await RememberAsync("project", "Only", "KelpieApp", "SharedLib");
        var before = await CountsAsync();

        var action = () => _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [moved.InputId], DryRun: false, ExpectedCount: 999));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*expectedCount*");
        (await CountsAsync()).Should().Be(before);
    }

    [Fact]
    public async Task Move_InputOutsideSourceNamespace_Throws()
    {
        var other = await RememberAsync("Moyai", "Elsewhere", "A", "B");

        var action = () => _store.MoveKnowledgeInputsAsync(new("project", "KelpiePro", [other.InputId]));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*do not exist in sourceNamespace*");
    }

    [Theory]
    [InlineData("project", "project", "*must differ*")]
    [InlineData("project", "KelpiePro", "*inputIds*")]
    public async Task Move_InvalidArguments_Throws(string source, string target, string message)
    {
        var action = () => _store.MoveKnowledgeInputsAsync(new(source, target, []));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage(message);
    }

    /// <summary>端点・語彙・タグがnamespaceをまたぐ行の数です。</summary>
    private Task<int> CrossNamespaceRowsAsync() => CountAsync("""
        SELECT (SELECT COUNT(*) FROM directed_relations d JOIN entities a ON a.id=d.subject_id JOIN entities b ON b.id=d.object_id
                    WHERE a.namespace<>b.namespace)
             + (SELECT COUNT(*) FROM input_terms t JOIN knowledge_inputs i ON i.id=t.input_id JOIN entities e ON e.id=t.term_entity_id
                    WHERE i.namespace<>e.namespace)
             + (SELECT COUNT(*) FROM input_tags x JOIN knowledge_inputs i ON i.id=x.input_id JOIN tags t ON t.id=x.tag_id
                    WHERE i.namespace<>t.namespace)
             + (SELECT COUNT(*) FROM claim_search WHERE subject_namespace<>object_namespace)
        """);

    private async Task<int> CountAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var count = Convert.ToInt32(await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA foreign_key_check";
        (await command.ExecuteScalarAsync()).Should().BeNull();
        return count;
    }

    private async Task<string> CountsAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT group_concat(namespace || ':' || n, ',') FROM (
                SELECT namespace, COUNT(*) n FROM entities GROUP BY namespace
                UNION ALL SELECT 'inputs-' || namespace, COUNT(*) FROM knowledge_inputs GROUP BY namespace
                UNION ALL SELECT 'tags-' || namespace, COUNT(*) FROM tags GROUP BY namespace
                UNION ALL SELECT 'relations', COUNT(*) FROM relations
                UNION ALL SELECT 'claims', COUNT(*) FROM claims
                ORDER BY 1)
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
