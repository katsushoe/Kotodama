using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kotodama.Tests;

public sealed class RelationTypeToolsTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"kotodama-relation-types-{Guid.NewGuid():N}.db");
    private KnowledgeStore _store = null!;
    private long _a;
    private long _b;
    private long _c;

    public async Task InitializeAsync()
    {
        _store = new(_path, TimeProvider.System);
        await _store.InitializeAsync();
        _a = (await _store.CreateEntityAsync(new("A"))).Id;
        _b = (await _store.CreateEntityAsync(new("B"))).Id;
        _c = (await _store.CreateEntityAsync(new("C"))).Id;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" }) File.Delete(path);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task List_ReturnsUsageAliasesAndReservedFlag()
    {
        await _store.CreateRelationTypeAsync(new("has_result", "verification", RelationKind.Directed, Description: "verified outcome"));
        await _store.ProposeClaimAsync(new(_a, _b, "has_result"));
        await _store.ProposeClaimAsync(new(_a, _b, "has_result", Polarity.Negative));

        var all = await _store.ListRelationTypesAsync(new());

        var hasResult = all.Single(type => type.CanonicalName == "has_result");
        hasResult.RelationCount.Should().Be(1);
        hasResult.ClaimCount.Should().Be(2);
        hasResult.Category.Should().Be("verification");
        hasResult.Reserved.Should().BeFalse();
        var equals = all.Single(type => type.CanonicalName == "equals");
        equals.Aliases.Should().Equal("canonical_of");
        equals.Reserved.Should().BeTrue();
    }

    [Fact]
    public async Task List_FiltersByQueryCategoryAndPages()
    {
        var first = await _store.CreateRelationTypeAsync(new("has_result", "verification", RelationKind.Directed, Description: "verified outcome"));
        await _store.CreateRelationTypeAsync(new("uses", "technical", RelationKind.Directed));

        (await _store.ListRelationTypesAsync(new(Query: "OUTCOME"))).Select(type => type.CanonicalName).Should().Equal("has_result");
        (await _store.ListRelationTypesAsync(new(Query: "canonical"))).Select(type => type.CanonicalName).Should().Equal("equals");
        (await _store.ListRelationTypesAsync(new(Category: "Technical"))).Select(type => type.CanonicalName).Should().Equal("uses");
        (await _store.ListRelationTypesAsync(new(AfterId: first))).Should().OnlyContain(type => type.Id > first);
        (await _store.ListRelationTypesAsync(new(Limit: 1))).Should().HaveCount(1);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(501, 0)]
    [InlineData(10, -1)]
    public async Task List_WhenPagingIsInvalid_Throws(int limit, long afterId)
    {
        var act = () => _store.ListRelationTypesAsync(new(Limit: limit, AfterId: afterId));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Create_NormalizesCategoryAndRejectsUnknownCategory()
    {
        await _store.CreateRelationTypeAsync(new("deployed_to", " Deployment ", RelationKind.Directed));
        var unknown = () => _store.CreateRelationTypeAsync(new("custom", "SoftwareDevelopment", RelationKind.Directed));

        (await _store.ListRelationTypesAsync(new(Query: "deployed_to"))).Single().Category.Should().Be("deployment");
        await unknown.Should().ThrowAsync<ArgumentException>().WithMessage("*category must be one of*");
    }

    [Fact]
    public async Task Update_WhenCategoryIsUnknown_IsRejected()
    {
        var id = await _store.CreateRelationTypeAsync(new("uses", "technical", RelationKind.Directed));

        var result = await _store.UpdateRelationTypeAsync(id, new("uses", "Technical behavior"));

        result.Ok.Should().BeFalse();
        result.Status.Should().Be("rejected");
        (await _store.ListRelationTypesAsync(new(Query: "uses"))).Single().Category.Should().Be("technical");
    }

    [Fact]
    public async Task MergeDryRun_ReportsMovesMergesAndAliasesWithoutChanges()
    {
        await CreateVerificationTypesAsync();
        var before = await _store.ListRelationTypesAsync(new());

        var result = await _store.MergeRelationTypeAsync(new("has_validation_result", "has_result"));

        result.DryRun.Should().BeTrue();
        result.Applied.Should().BeFalse();
        result.RelationsMoved.Should().Be(1, "A->C has no counterpart in the target");
        result.RelationsMerged.Should().Be(1, "A->B already exists in the target");
        result.ClaimsMoved.Should().Be(2);
        result.AliasesMoved.Should().Be(1);
        result.TotalAffected.Should().Be(5);
        result.Conflicts.Should().BeEmpty();
        (await _store.ListRelationTypesAsync(new())).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task MergeExecute_MovesClaimsKeepsOldNameAsAliasAndRemovesSource()
    {
        await CreateVerificationTypesAsync();
        var dryRun = await _store.MergeRelationTypeAsync(new("has_validation_result", "has_result"));

        var result = await _store.MergeRelationTypeAsync(new("has_validation_result", "has_result", DryRun: false, ExpectedCount: dryRun.TotalAffected));

        result.Applied.Should().BeTrue();
        var types = await _store.ListRelationTypesAsync(new());
        types.Should().NotContain(type => type.CanonicalName == "has_validation_result");
        var target = types.Single(type => type.CanonicalName == "has_result");
        target.Aliases.Should().Equal("has_validation_result");
        target.RelationCount.Should().Be(2, "the duplicate A->B relation was folded into the target");
        target.ClaimCount.Should().Be(3);
        (await _store.QueryClaimsAsync(relationType: "has_result")).Should().HaveCount(3)
            .And.OnlyContain(claim => claim.RelationType == "has_result");
        (await _store.QueryClaimsAsync(relationType: "has_validation_result")).Should().HaveCount(3, "the old name resolves through the alias");

        var proposed = await _store.ProposeClaimAsync(new(_b, _c, "has_validation_result"));
        proposed.Ok.Should().BeTrue();
        (await _store.QueryClaimsAsync(_b, "has_result")).Should().ContainSingle(claim => claim.SubjectId == _b && claim.ObjectId == _c)
            .Which.RelationType.Should().Be("has_result");
    }

    [Fact]
    public async Task MergeExecute_WhenExpectedCountDiffers_ChangesNothing()
    {
        await CreateVerificationTypesAsync();

        var act = () => _store.MergeRelationTypeAsync(new("has_validation_result", "has_result", DryRun: false, ExpectedCount: 1));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*expectedCount*");
        (await _store.ListRelationTypesAsync(new(Query: "has_validation_result"))).Should().ContainSingle();
    }

    [Fact]
    public async Task Merge_WhenExpectedCountIsMissing_Throws()
    {
        await CreateVerificationTypesAsync();

        var act = () => _store.MergeRelationTypeAsync(new("has_validation_result", "has_result", DryRun: false));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*expectedCount is required*");
    }

    [Fact]
    public async Task Merge_WhenDirectionalityDiffers_ReportsConflictAndDoesNotApply()
    {
        await _store.CreateRelationTypeAsync(new("linked_with", "technical", RelationKind.Symmetric));
        await _store.CreateRelationTypeAsync(new("uses", "technical", RelationKind.Directed));
        await _store.ProposeClaimAsync(new(_a, _b, "linked_with"));
        var dryRun = await _store.MergeRelationTypeAsync(new("linked_with", "uses"));

        var result = await _store.MergeRelationTypeAsync(new("linked_with", "uses", DryRun: false, ExpectedCount: dryRun.TotalAffected));

        result.Applied.Should().BeFalse();
        result.Conflicts.Should().ContainSingle(conflict => conflict.StartsWith("directionality_mismatch", StringComparison.Ordinal));
        (await _store.QueryClaimsAsync(relationType: "linked_with")).Should().ContainSingle();
    }

    [Fact]
    public async Task Merge_WhenTargetDisallowsStrength_ReportsConflict()
    {
        await _store.CreateRelationTypeAsync(new("weighted", "semantic", RelationKind.Directed, AllowStrength: true));
        await _store.CreateRelationTypeAsync(new("plain", "semantic", RelationKind.Directed));
        await _store.ProposeClaimAsync(new(_a, _b, "weighted", Strength: 0.4));

        var result = await _store.MergeRelationTypeAsync(new("weighted", "plain"));

        result.Conflicts.Should().ContainSingle().Which.Should().StartWith("strength_not_allowed");
    }

    [Theory]
    [InlineData("similar_to", "uses")]
    [InlineData("uses", "equals")]
    [InlineData("uses", "canonical_of")]
    public async Task Merge_WhenReservedTypeIsInvolved_Throws(string source, string target)
    {
        await _store.CreateRelationTypeAsync(new("uses", "technical", RelationKind.Directed));

        var act = () => _store.MergeRelationTypeAsync(new(source, target));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Reserved*");
    }

    [Theory]
    [InlineData("missing", "uses")]
    [InlineData("uses", "missing")]
    [InlineData("uses", "uses")]
    public async Task Merge_WhenTypesAreMissingOrSame_Throws(string source, string target)
    {
        await _store.CreateRelationTypeAsync(new("uses", "technical", RelationKind.Directed));

        var act = () => _store.MergeRelationTypeAsync(new(source, target));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private async Task CreateVerificationTypesAsync()
    {
        await _store.CreateRelationTypeAsync(new("has_result", "verification", RelationKind.Directed));
        await _store.CreateRelationTypeAsync(new("has_validation_result", "verification", RelationKind.Directed));
        await _store.ProposeClaimAsync(new(_a, _b, "has_result"));
        await _store.ProposeClaimAsync(new(_a, _b, "has_validation_result"));
        await _store.ProposeClaimAsync(new(_a, _c, "has_validation_result"));
    }
}
