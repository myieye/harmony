using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>Uses the real clock, because all the commits are made at once and their times decide in which order they apply</summary>
public class AddManyChangesTests() : DataModelTestBase(configure: services => services
    .Replace(ServiceDescriptor.Singleton<IHybridDateTimeProvider>(new HybridDateTimeProvider(TimeProvider.System, HybridDateTimeProvider.DefaultLastDateTime))))
{
    [Theory]
    [InlineData(5, 2, new[] { 2, 2, 1 })]
    [InlineData(4, 2, new[] { 2, 2 })]
    [InlineData(2, 2, new[] { 2 })]
    [InlineData(3, 1, new[] { 1, 1, 1 })]
    public async Task SplitsChangesIntoCommitsOfMaxSize(int changeCount, int max, int[] commitSizes)
    {
        var wordIds = Enumerable.Range(0, changeCount).Select(_ => Guid.NewGuid()).ToArray();
        var metadataCount = 0;

        await DataModel.AddManyChanges(_localClientId,
            wordIds.Select((id, i) => SetWord(id, $"word {i}")),
            () => new CommitMetadata { AuthorName = $"author {metadataCount++}" },
            max);

        var commits = await Commits();
        commits.Select(c => c.ChangeEntities.Count).Should().Equal(commitSizes);
        commits.SelectMany(c => c.ChangeEntities.OrderBy(change => change.Index)).Select(c => c.EntityId).Should().Equal(wordIds);
        commits.Should().AllSatisfy(c =>
        {
            c.ClientId.Should().Be(_localClientId);
            c.ChangeEntities.Select(change => change.Index).Order().Should().Equal(Enumerable.Range(0, c.ChangeEntities.Count));
        });
        commits.Select(c => c.Metadata.AuthorName).Should().Equal(commitSizes.Select((_, i) => $"author {i}"), "each commit gets its own metadata");
        var words = await DataModel.QueryLatest<Word>().ToArrayAsync(TestContext.Current.CancellationToken);
        words.Select(w => w.Text).Should().BeEquivalentTo(Enumerable.Range(0, changeCount).Select(i => $"word {i}"));
    }

    [Fact]
    public async Task AppliesTheChangesInOrderAcrossCommits()
    {
        var wordId = Guid.NewGuid();

        await DataModel.AddManyChanges(_localClientId, Enumerable.Range(0, 25).Select(i => SetWord(wordId, $"text {i}")), () => null, 2);

        (await DataModel.GetLatest<Word>(wordId))!.Text.Should().Be("text 24");
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<Word>().SingleAsync(TestContext.Current.CancellationToken)).Text.Should().Be("text 24");
        await DataModel.RegenerateSnapshots();
        (await DataModel.GetLatest<Word>(wordId))!.Text.Should().Be("text 24");
    }

    [Fact]
    public async Task WithNoChangesDoesNothing()
    {
        await DataModel.AddManyChanges(_localClientId, [], () => throw new InvalidOperationException("there is no commit to describe"));

        (await Commits()).Should().BeEmpty();
    }

    [Fact]
    public async Task AFailureInALaterCommitPersistsNone()
    {
        IChange[] changes = [SetWord(Guid.NewGuid(), "word"), SetWordNote(Guid.NewGuid(), "a word that doesn't exist")];

        var act = () => DataModel.AddManyChanges(_localClientId, changes, () => null, 1);

        await act.Should().ThrowAsync<NotSupportedException>();
        (await Commits()).Should().BeEmpty();
        (await DbContext.Snapshots.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
        (await DbContext.Set<Word>().AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    private Task<Commit[]> Commits() =>
        DbContext.Commits.AsNoTracking().Include(c => c.ChangeEntities).DefaultOrder().ToArrayAsync(TestContext.Current.CancellationToken);
}
