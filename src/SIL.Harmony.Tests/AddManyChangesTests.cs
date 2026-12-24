using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

//a clock behind the last stored time, so only the counter of the real time provider keeps the commits in order
public class AddManyChangesTests() : DataModelTestBase(configure: services =>
    services.Replace(ServiceDescriptor.Singleton<IHybridDateTimeProvider>(
        new HybridDateTimeProvider(TimeProvider.System, new HybridDateTime(FarFuture, 0)))))
{
    private static readonly DateTimeOffset FarFuture = new(2200, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private Task<Commit[]> StoredCommits() => DbContext.Commits.AsNoTracking().Include(c => c.ChangeEntities)
        .DefaultOrder().ToArrayAsync(TestContext.Current.CancellationToken);

    private IChange[] NewWords(int count) => [.. Enumerable.Range(0, count).Select(i => SetWord(Guid.NewGuid(), $"word {i}"))];

    [Theory]
    [InlineData(1, 2, new[] { 1 })]
    [InlineData(4, 2, new[] { 2, 2 })]
    [InlineData(5, 2, new[] { 2, 2, 1 })]
    [InlineData(3, 1, new[] { 1, 1, 1 })]
    public async Task SplitsChangesIntoCommitsOfTheMaximumSize(int changeCount, int max, int[] expectedSizes)
    {
        var changes = NewWords(changeCount);
        var authors = new Queue<string>(["a", "b", "c"]);

        await DataModel.AddManyChanges(_localClientId, changes, () => new CommitMetadata { AuthorName = authors.Dequeue() }, max);

        var commits = await StoredCommits();
        commits.Select(c => c.ChangeEntities.Count).Should().Equal(expectedSizes);
        commits.Should().AllSatisfy(c => c.ClientId.Should().Be(_localClientId));
        commits.Select(c => c.Metadata.AuthorName).Should().Equal(new[] { "a", "b", "c" }.Take(expectedSizes.Length));
        commits.Should().AllSatisfy(c => c.ChangeEntities.Select(e => e.Index).Should().BeEquivalentTo(Enumerable.Range(0, c.ChangeEntities.Count)));
        commits.SelectMany(c => c.ChangeEntities.OrderBy(e => e.Index)).Select(e => e.EntityId).Should().Equal(changes.Select(c => c.EntityId));
    }

    [Theory]
    [InlineData(100, new[] { 100 })]
    [InlineData(101, new[] { 100, 1 })]
    public async Task ACommitHoldsAHundredChangesByDefault(int changeCount, int[] expectedSizes)
    {
        await DataModel.AddManyChanges(_localClientId, NewWords(changeCount), () => null);

        (await StoredCommits()).Select(c => c.ChangeEntities.Count).Should().Equal(expectedSizes);
        (await DataModel.QueryLatest<Word>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(changeCount);
    }

    [Fact]
    public async Task NoChangesWriteNothing()
    {
        await WriteNextChange(SetWord(Guid.NewGuid(), "existing"));
        var before = await ((ISyncable)DataModel).GetSyncState();

        await DataModel.AddManyChanges(_localClientId, [], () => throw new InvalidOperationException("no commit needs metadata"));

        (await ((ISyncable)DataModel).GetSyncState()).ClientStates.Should().Equal(before.ClientStates);
    }

    [Fact]
    public async Task TheSnapshotsMatchAFullReplay()
    {
        var existing = Guid.NewGuid();
        await WriteNextChange(SetWord(existing, "existing"));
        var changes = NewWords(5);

        await DataModel.AddManyChanges(_localClientId,
            [.. changes, SetWordNote(existing, "note"), .. changes.Select(c => SetWordNote(c.EntityId, "note")), DeleteWord(changes[0].EntityId)],
            () => null, changesPerCommitMax: 5);
        (await StoredCommits()).Select(c => c.ChangeEntities.Count).Should().Equal(1, 5, 5, 2);

        var words = await DataModel.QueryLatest<Word>().ToArrayAsync(TestContext.Current.CancellationToken);
        words.Select(w => w.Text).Should().BeEquivalentTo(["existing", "word 1", "word 2", "word 3", "word 4"]);
        words.Should().AllSatisfy(w => w.Note.Should().Be("note"));
        await DataModel.RegenerateSnapshots();
        (await DataModel.QueryLatest<Word>().ToArrayAsync(TestContext.Current.CancellationToken)).Should().BeEquivalentTo(words);
    }

    [Fact]
    public async Task AFailureInALaterCommitStoresNoneOfThem()
    {
        var word = SetWord(Guid.NewGuid(), "word");
        //an id can't belong to a word and a definition
        var conflicting = NewDefinition(word.EntityId, "in", "preposition", definitionId: word.EntityId);

        var act = () => DataModel.AddManyChanges(_localClientId, [word, conflicting], () => null, changesPerCommitMax: 1);

        await act.Should().ThrowAsync<CommitValidationException>();
        (await StoredCommits()).Should().BeEmpty();
        (await DataModel.QueryLatest<Word>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }
}
