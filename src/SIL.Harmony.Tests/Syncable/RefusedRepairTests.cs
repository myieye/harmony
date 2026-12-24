using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;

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
        public Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits)
        {
            var list = commits.ToArray();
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
}
