using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Syncable;

/// <summary>
/// Random histories of several devices and a server: skewed clocks, a copied project (two devices with one client id),
/// a commit id stored under several client ids, lost replies and lost requests.
/// </summary>
public class RandomSyncTests
{
    private static readonly DateTimeOffset Date = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>like the lexbox server: only stores commits, one per id, and doesn't say which were new</summary>
    private class Server(Random random) : ISyncable
    {
        private static readonly JsonSerializerOptions Options = new ServiceCollection()
            .AddCrdtDataSample(":memory:")
            .BuildServiceProvider()
            .GetRequiredService<JsonSerializerOptions>();

        public Dictionary<Guid, Commit> Commits { get; } = [];
        public bool Unreliable { get; set; } = true;
        public int Sent { get; set; }

        public Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits)
        {
            var list = Clone(commits);
            Fail();
            foreach (var commit in list) Commits.TryAdd(commit.Id, commit);
            Sent += list.Length;
            Fail();
            return Task.FromResult(list);
        }

        public async Task<SyncState> GetSyncState() => new(await QueryHelpers.BuildSyncState(
            Commits.Values.Select(c => new SimpleCommit(c.ClientId, c.Id, c.DateTime)).ToAsyncEnumerable()));

        public async Task<ChangesResult<Commit>> GetChanges(SyncState otherHeads)
        {
            Fail();
            var state = await GetSyncState();
            Commit[] missing = [.. Commits.Values.GetCommitsMissingFromRemote<Commit, IChange>(state, otherHeads)];
            Sent += missing.Length;
            return new ChangesResult<Commit>(Clone(missing), state);
        }

        //a commit object keeps state of the database it's in
        private static Commit[] Clone(IEnumerable<Commit> commits) =>
            JsonSerializer.Deserialize<Commit[]>(JsonSerializer.Serialize(commits, Options), Options)!;

        private void Fail()
        {
            if (Unreliable && random.Next(6) == 0) throw new HttpRequestException("connection lost");
        }

        public Task<SyncResults> SyncWith(ISyncable remoteModel) => throw new NotSupportedException();
        public Task SyncMany(ISyncable[] remotes) => throw new NotSupportedException();
        public ValueTask<bool> ShouldSync() => ValueTask.FromResult(true);
    }

    private static Commit NewCommit(Guid clientId, HybridDateTime dateTime, IChange change, Guid? id = null)
    {
        var commit = new Commit(id ?? Guid.NewGuid()) { ClientId = clientId, HybridDateTime = dateTime };
        commit.ChangeEntities.Add(new ChangeEntity<IChange> { Change = change, CommitId = commit.Id, EntityId = change.EntityId, Index = 0 });
        return commit;
    }

    public static IEnumerable<object[]> Cases =>
        from seed in Enumerable.Range(0, 20)
        from sharedCommitId in new[] { false, true }
        select new object[] { seed, sharedCommitId };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryoneConverges_ThenAlmostNothingIsSent(int seed, bool sharedCommitId)
    {
        var random = new Random(seed);
        var server = new Server(random);
        var copied = Guid.NewGuid();
        Guid[] clientIds = [copied, copied, Guid.NewGuid(), Guid.NewGuid()];
        var devices = new List<SyncableTestContext>();
        foreach (var _ in clientIds) devices.Add(await new DataModelSyncBackend().CreateAsync());
        TimeSpan[] skews = [.. clientIds.Select(_ => TimeSpan.FromSeconds(random.Next(-60, 60)))];
        var seedId = Guid.NewGuid();
        var words = new List<Guid>();
        //a commit lost by everyone would still leave them all the same
        var written = new HashSet<Guid>();
        try
        {
            if (sharedCommitId)
            {
                var seedWord = Guid.NewGuid();
                for (var i = 1; i < devices.Count; i++)
                    await devices[i].Syncable.AddRangeFromSync([NewCommit(clientIds[i], new HybridDateTime(Date.AddDays(-1), 0), new SetWordTextChange(seedWord, "seed"), seedId)]);
                written.Add(seedId);
            }

            for (var step = 0; step < 60; step++)
            {
                var i = random.Next(devices.Count);
                if (random.Next(3) == 0)
                {
                    await TrySync(devices[i], server);
                    continue;
                }

                if (random.Next(8) == 0) skews[i] = TimeSpan.FromSeconds(random.Next(-60, 60));
                IChange change;
                if (words.Count > 0 && random.Next(2) == 0)
                {
                    //only a word this device has, like a user would
                    var word = words[random.Next(words.Count)];
                    if (await devices[i].ReadModel.GetLatest<Word>(word) is null) continue;
                    change = new SetWordNoteChange(word, $"note {step}");
                }
                else
                {
                    words.Add(Guid.NewGuid());
                    change = new SetWordTextChange(words[^1], $"word {step}");
                }

                var newest = (await devices[i].Syncable.GetChanges(new([], []))).MissingFromClient.Max(c => c.HybridDateTime);
                var now = new HybridDateTime(Date.AddSeconds(step) + skews[i], 0);
                //what the provider does with a clock that is behind
                if (newest is not null && newest.CompareTo(now) >= 0) now = new HybridDateTime(newest.DateTime, newest.Counter + 1);
                var commit = NewCommit(clientIds[i], now, change);
                await devices[i].Syncable.AddRangeFromSync([commit]);
                written.Add(commit.Id);
            }

            server.Unreliable = false;
            //the server can't tell a device with newer commits that it lacks older ones of the copied client id, so an edit
            //of those fails until the sync after
            for (var round = 0; round < 3; round++)
            {
                foreach (var device in devices) await TrySync(device, server);
            }

            for (var round = 0; round < 2; round++)
            {
                server.Sent = 0;
                foreach (var device in devices) await device.Syncable.SyncWith(server);
            }

            //a device and the server can each lack the id under one client id
            server.Sent.Should().BeLessThanOrEqualTo(sharedCommitId ? 2 * devices.Count : 0);
            server.Commits.Keys.Should().BeEquivalentTo(written);
            var expected = await State(devices[0]);
            foreach (var device in devices)
            {
                (await Ids(device)).Should().BeEquivalentTo(server.Commits.Keys);
                (await State(device)).Should().BeEquivalentTo(expected);
                await device.ReadModel.RegenerateSnapshots();
                (await State(device)).Should().BeEquivalentTo(expected);
            }
        }
        finally
        {
            foreach (var device in devices) await device.DisposeAsync();
        }
    }

    private static async Task TrySync(SyncableTestContext device, Server server)
    {
        try { await device.Syncable.SyncWith(server); }
        catch (Exception e) when (e is HttpRequestException or NotSupportedException or AggregateException) { }
    }

    private static async Task<IEnumerable<Guid>> Ids(SyncableTestContext device) =>
        (await device.Syncable.GetChanges(new([], []))).MissingFromClient.Select(c => c.Id);

    private static async Task<Dictionary<Guid, (string, string?)>> State(SyncableTestContext device) =>
        await device.ReadModel.QueryLatest<Word>().ToDictionaryAsync(w => w.Id, w => (w.Text, w.Note));
}
