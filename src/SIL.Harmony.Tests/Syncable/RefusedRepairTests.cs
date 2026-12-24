using System.Diagnostics;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;

namespace SIL.Harmony.Tests.Syncable;

/// <summary>a gap whose repair never gets through (refused, or too big for the connection) must not hold back new edits</summary>
public class RefusedRepairTests
{
    private static readonly DateTimeOffset Date = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Commit NewCommit(Guid clientId, DateTimeOffset dateTime)
    {
        var commit = new Commit { ClientId = clientId, HybridDateTime = new HybridDateTime(dateTime, 0) };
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditsStillReachARemoteThatRefusesTheRepair(bool syncMany)
    {
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var refused = NewCommit(clientId, Date.AddSeconds(-1));
        var edit = NewCommit(clientId, Date.AddSeconds(1));
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([refused, head, edit]);
        var refusing = new RefusingSyncable(remote.Syncable, refused.Id);
        Func<Task> sync = syncMany ? () => local.Syncable.SyncMany([refusing]) : () => local.Syncable.SyncWith(refusing);

        await sync.Should().NotThrowAsync("everything new arrived");

        (await remote.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id).Should().BeEquivalentTo([head.Id, edit.Id]);
        //nothing new to send, so the failure is the result of the sync
        await sync.Should().ThrowExactlyAsync<HttpRequestException>();
    }

    /// <summary>that sync reports success, so the trace is the only place the failure shows</summary>
    [Fact]
    public async Task ARepairThatFailedIsTraced_WhenTheEditsArrive()
    {
        using var testSource = new ActivitySource(nameof(RefusedRepairTests));
        List<Activity> stopped = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is HarmonyActivitySource.ActivitySourceName or nameof(RefusedRepairTests),
            Sample = (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => { lock (stopped) stopped.Add(activity); }
        };
        ActivitySource.AddActivityListener(listener);
        await using var local = await new DataModelSyncBackend().CreateAsync();
        await using var remote = await new JsonSyncableSyncBackend().CreateAsync();
        var clientId = Guid.NewGuid();
        var head = NewCommit(clientId, Date);
        var refused = NewCommit(clientId, Date.AddSeconds(-1));
        await remote.Syncable.AddRangeFromSync([head]);
        await local.Syncable.AddRangeFromSync([refused, head, NewCommit(clientId, Date.AddSeconds(1))]);

        //other tests run at the same time, the trace id tells this sync from theirs
        ActivityTraceId traceId;
        using (var sync = testSource.StartActivity("sync"))
        {
            traceId = sync!.TraceId;
            await local.Syncable.SyncWith(new RefusingSyncable(remote.Syncable, refused.Id));
        }

        Activity[] mine;
        lock (stopped) mine = [.. stopped.Where(a => a.TraceId == traceId)];
        var failure = mine.SelectMany(a => a.Events).Should().ContainSingle(e => e.Name == "exception").Subject;
        failure.Tags.Should().Contain(new KeyValuePair<string, object?>("exception.type", typeof(HttpRequestException).FullName));
    }
}
