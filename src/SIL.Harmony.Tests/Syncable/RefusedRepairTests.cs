using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Syncable;

/// <summary>a gap whose repair never gets through (refused, or too big for the connection) must not hold back new edits</summary>
public class RefusedRepairTests
{
    private static readonly DateTimeOffset Date = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Commit NewCommit(Guid clientId, DateTimeOffset dateTime, int counter = 0)
    {
        var commit = new Commit { ClientId = clientId, HybridDateTime = new HybridDateTime(dateTime, counter) };
        var change = new SetWordTextChange(Guid.NewGuid(), "word");
        commit.ChangeEntities.Add(new ChangeEntity<IChange> { Change = change, CommitId = commit.Id, EntityId = change.EntityId, Index = 0 });
        return commit;
    }

    private class RefusingSyncable(ISyncable inner, Guid refusedId) : ISyncable
    {
        /// <summary>the commits of every push, refused or not</summary>
        public List<Guid[]> Pushes { get; } = [];

        public Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits)
        {
            var list = commits.ToArray();
            Pushes.Add([.. list.Select(c => c.Id)]);
            return list.Any(c => c.Id == refusedId) ? throw new HttpRequestException("refused") : inner.AddRangeFromSync(list);
        }

        public Task<SyncState> GetSyncState() => inner.GetSyncState();
        public Task<ChangesResult<Commit>> GetChanges(SyncState otherHeads) => inner.GetChanges(otherHeads);
        public Task<SyncResults> SyncWith(ISyncable remoteModel) => throw new NotSupportedException();
        public Task SyncMany(ISyncable[] remotes) => throw new NotSupportedException();
        public ValueTask<bool> ShouldSync() => inner.ShouldSync();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    //a clock that was set back repeats the head's time with a higher counter
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    public async Task EditsStillReachARemoteThatRefusesTheRepair(bool syncMany, int secondsAfterHead)
    {
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var refused = NewCommit(clientId, Date.AddSeconds(-1));
        var edit = NewCommit(clientId, Date.AddSeconds(secondsAfterHead), counter: 1);
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([refused, head, edit]);
        var refusing = new RefusingSyncable(remote.Syncable, refused.Id);
        Func<Task> sync = syncMany ? () => local.Syncable.SyncMany([refusing]) : () => local.Syncable.SyncWith(refusing);

        //the remote still lacks a commit, so the sync is no success
        await sync.Should().ThrowExactlyAsync<HttpRequestException>();

        (await remote.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id).Should().BeEquivalentTo([head.Id, edit.Id]);
        await sync.Should().ThrowExactlyAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditsStillReachARemoteThatRefusesARepairInTheHeadsMillisecond(bool syncMany)
    {
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var refused = NewCommit(clientId, Date, counter: 1);
        var edit = NewCommit(clientId, Date.AddSeconds(1));
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([head, refused, edit]);
        var refusing = new RefusingSyncable(remote.Syncable, refused.Id);
        Func<Task> sync = syncMany ? () => local.Syncable.SyncMany([refusing]) : () => local.Syncable.SyncWith(refusing);

        await sync.Should().ThrowExactlyAsync<HttpRequestException>();

        (await remote.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id).Should().BeEquivalentTo([head.Id, edit.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedRepairOfOneClientDoesNotHoldBackTheOthers(bool syncMany)
    {
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        await using var healthyRemote = await new JsonSyncableSyncBackend().CreateAsync();
        var (clientId, otherClientId, unknownClientId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var head = NewCommit(clientId, Date);
        var refused = NewCommit(clientId, Date, counter: 1);
        var otherHead = NewCommit(otherClientId, Date);
        Commit[] edits =
        [
            //older than every head, but the remote never saw this client
            NewCommit(unknownClientId, Date.AddDays(-1)),
            NewCommit(clientId, Date.AddSeconds(1)),
            NewCommit(otherClientId, Date.AddSeconds(2)),
        ];
        await remote.Syncable.AddRangeFromSync([head, otherHead]);
        await local.Syncable.AddRangeFromSync([head, refused, otherHead, .. edits]);
        var refusing = new RefusingSyncable(remote.Syncable, refused.Id);
        Func<Task> sync = syncMany
            ? () => local.Syncable.SyncMany([refusing, healthyRemote.Syncable])
            : () => local.Syncable.SyncWith(refusing);

        await sync.Should().ThrowExactlyAsync<HttpRequestException>();

        (await remote.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id)
            .Should().BeEquivalentTo([head.Id, otherHead.Id, .. edits.Select(c => c.Id)]);
        if (syncMany) (await healthyRemote.Syncable.GetSyncState()).Should().BeEquivalentTo(await local.Syncable.GetSyncState());
    }

    [Fact]
    public async Task ARefusedPushIsNotRepeatedWithTheSameCommits()
    {
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var gap = NewCommit(clientId, Date.AddSeconds(-1));
        var edit = NewCommit(clientId, Date.AddSeconds(1));
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([gap, head, edit]);
        var refusing = new RefusingSyncable(remote.Syncable, edit.Id);

        await FluentActions.Awaiting(() => local.Syncable.SyncWith(refusing)).Should().ThrowExactlyAsync<HttpRequestException>();

        //without the gap once, but no third time for the head's millisecond, which has nothing to leave out
        refusing.Pushes.Should().HaveCount(2);
        refusing.Pushes[0].Should().Equal(gap.Id, edit.Id);
        refusing.Pushes[1].Should().Equal(edit.Id);
    }

    /// <summary>a database applies what it gets, so here the refusal comes from replaying the commit, after it was stored</summary>
    [Fact]
    public async Task EditsStillReachADatabaseThatCannotApplyTheRepair()
    {
        await using var local = await new JsonSyncableSyncBackend().CreateAsync();
        await using var remote = await new DataModelSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var orphan = new Commit { ClientId = clientId, HybridDateTime = new HybridDateTime(Date, 1) };
        var change = new SetDefinitionPartOfSpeechChange(Guid.NewGuid(), "noun");
        orphan.ChangeEntities.Add(new ChangeEntity<IChange> { Change = change, CommitId = orphan.Id, EntityId = change.EntityId, Index = 0 });
        var edit = NewCommit(clientId, Date.AddSeconds(1));
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([head, orphan, edit]);

        await FluentActions.Awaiting(() => local.Syncable.SyncWith(remote.Syncable)).Should().ThrowExactlyAsync<NotSupportedException>();

        (await remote.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id).Should().BeEquivalentTo([head.Id, edit.Id]);
        (await remote.ReadModel.GetLatest<Word>(edit.ChangeEntities[0].EntityId)).Should().NotBeNull();
    }
}
