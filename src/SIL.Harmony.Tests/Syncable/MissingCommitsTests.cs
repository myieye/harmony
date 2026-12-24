using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;

namespace SIL.Harmony.Tests.Syncable;

/// <summary>
/// Repairing a gap must stay cheap: a phone on a slow connection may not get a whole history through, and a gap that
/// can't be repaired is seen again on every sync.
/// </summary>
public class MissingCommitsTests : DataModelTestBase
{
    private static readonly DateTimeOffset Date = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Guid _clientId = Guid.NewGuid();

    private static Commit NewCommit(Guid clientId, DateTimeOffset dateTime, Guid? id = null)
    {
        var commit = new Commit(id ?? Guid.NewGuid()) { ClientId = clientId, HybridDateTime = new HybridDateTime(dateTime, 0) };
        var change = new SetWordTextChange(Guid.NewGuid(), "word");
        commit.ChangeEntities.Add(new ChangeEntity<IChange> { Change = change, CommitId = commit.Id, EntityId = change.EntityId, Index = 0 });
        return commit;
    }

    private Commit[] NewCommits(int count) => [.. Enumerable.Range(0, count).Select(i => NewCommit(_clientId, Date.AddSeconds(i)))];

    private static async Task<SyncState> StateOf(IEnumerable<Commit> commits) =>
        new(await QueryHelpers.BuildSyncState(commits.Select(c => new SimpleCommit(c.ClientId, c.Id, c.DateTime)).ToAsyncEnumerable()));

    /// <summary>checks the two implementations against each other</summary>
    private async Task<Guid[]> Sent(Commit[] commits, SyncState remote)
    {
        await ((ISyncable)DataModel).AddRangeFromSync(commits);
        var local = await StateOf(commits);
        var fromDb = await DbContext.Commits.GetCommitsMissingFromRemote<Commit, IChange>(local, remote)
            .Select(c => c.Id).ToArrayAsync(TestContext.Current.CancellationToken);
        commits.GetCommitsMissingFromRemote<Commit, IChange>(local, remote).Select(c => c.Id).Should().Equal(fromDb);
        return fromDb;
    }

    [Theory]
    //only the head is the same
    [InlineData(new[] { 0 }, 10)]
    [InlineData(new[] { 4 }, 10)]
    [InlineData(new[] { 3, 4, 5, 6 }, 10)]
    [InlineData(new[] { 1, 7 }, 10)]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 }, 10)]
    //the remote is behind too
    [InlineData(new[] { 0 }, 8)]
    [InlineData(new[] { 3, 4, 5, 6 }, 8)]
    [InlineData(new[] { 1, 6 }, 8)]
    public async Task SendsOnlyTheMissingCommits_WhenTheHashTellsWhichTheyAre(int[] missing, int remoteHead)
    {
        var commits = NewCommits(10);
        var remote = commits.Where((_, i) => i < remoteHead && !missing.Contains(i));

        var sent = await Sent(commits, await StateOf(remote));

        sent.Should().Equal(commits.Where((_, i) => i >= remoteHead || missing.Contains(i)).Select(c => c.Id));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(8)]
    public async Task SendsEverything_WhenTheHashDoesNotTell(int remoteHead)
    {
        var commits = NewCommits(10);
        int[] scattered = [1, 3, 6];
        var remote = commits.Where((_, i) => i < remoteHead && !scattered.Contains(i));

        (await Sent(commits, await StateOf(remote))).Should().Equal(commits.Select(c => c.Id));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(8)]
    public async Task SendsEverything_WhenTheRemoteAlsoHasACommitWeLack(int remoteHead)
    {
        var commits = NewCommits(10);
        var remote = commits.Where((_, i) => i < remoteHead && i is not (3 or 5)).Append(NewCommit(_clientId, Date.AddSeconds(2)));

        (await Sent(commits, await StateOf(remote))).Should().Equal(commits.Select(c => c.Id));
    }

    /// <summary>a file can hold a commit twice, and then the hash is the same without either</summary>
    [Fact]
    public async Task SendsEverything_WhenACommitStoredTwiceHidesWhichIsMissing()
    {
        var commits = NewCommits(4);
        Commit[] withDuplicates = [commits[0], commits[0], commits[1], commits[1], commits[2], commits[3]];
        Commit[] remote = [commits[0], commits[0], commits[2], commits[3]];

        withDuplicates.GetCommitsMissingFromRemote<Commit, IChange>(await StateOf(withDuplicates), await StateOf(remote))
            .Should().BeEquivalentTo(withDuplicates);
    }

    /// <summary>
    /// the pairs cancel out of both hashes, so the difference looks like one commit. Sending only that one would make the
    /// two states equal for good, while each side still lacks the other's pair
    /// </summary>
    [Fact]
    public async Task SendsEverything_WhenBothSidesStoredADifferentCommitTwice()
    {
        var commits = NewCommits(4);
        Commit[] local = [commits[0], commits[0], commits[1], commits[3]];
        Commit[] remote = [commits[2], commits[2], commits[3]];

        local.GetCommitsMissingFromRemote<Commit, IChange>(await StateOf(local), await StateOf(remote))
            .Should().BeEquivalentTo(local);
    }

    [Fact]
    public async Task ACommitStoredAfterTheStateWasRead_IsNotAGap()
    {
        var commits = NewCommits(10);
        await ((ISyncable)DataModel).AddRangeFromSync(commits);
        var staleState = await StateOf(commits[..8]);

        var sent = await DbContext.Commits.GetCommitsMissingFromRemote<Commit, IChange>(staleState, await StateOf(commits[..5]))
            .Select(c => c.Id).ToArrayAsync(TestContext.Current.CancellationToken);

        sent.Should().Equal(commits[5..].Select(c => c.Id));
    }

    [Theory]
    [InlineData(1, 0ul)]
    [InlineData(int.MaxValue, 5ul)]
    [InlineData(int.MinValue, 5ul)]
    [InlineData(-3, 5ul)]
    public async Task APeerThatReportsNonsense_GetsEverythingWeHave(int count, ulong hash)
    {
        var commits = NewCommits(10);
        var remote = new SyncState([new ClientState(_clientId, Date.AddSeconds(5).ToUnixTimeMilliseconds(), count, hash)]);

        (await Sent(commits, remote)).Should().Equal(commits.Select(c => c.Id));
    }

    /// <summary>
    /// once one clock was far ahead, every later commit has its time and a higher counter, so the heads never differ again
    /// </summary>
    [Fact]
    public async Task CommitsAtTheTimeOfAClockThatWasAhead_AreSentWithoutTheHistory()
    {
        Commit[] commits =
        [
            .. NewCommits(8),
            .. Enumerable.Range(0, 4).Select(i =>
                new Commit { ClientId = _clientId, HybridDateTime = new HybridDateTime(Date.AddYears(50), i) })
        ];

        (await Sent(commits, await StateOf(commits[..10]))).Should().Equal(commits[10..].Select(c => c.Id));
    }

    /// <summary>
    /// apps from 2026 gave a project's first commits the same id on every device. The server keeps the one it got first,
    /// so it never has the other device's and the two sides never agree
    /// </summary>
    [Fact]
    public async Task ACommitIdUnderTwoClientIds_CostsOneCommitPerSync()
    {
        var otherClientId = Guid.NewGuid();
        var seedId = Guid.NewGuid();
        await using var device = await new DataModelSyncBackend().CreateAsync();
        await using var server = await new JsonSyncableSyncBackend().CreateAsync();
        var history = NewCommits(50);
        var otherHistory = Enumerable.Range(0, 50).Select(i => NewCommit(otherClientId, Date.AddSeconds(i))).ToArray();
        await server.Syncable.AddRangeFromSync([.. history, .. otherHistory, NewCommit(otherClientId, Date.AddDays(-1), seedId)]);
        await device.Syncable.AddRangeFromSync([.. history, .. otherHistory, NewCommit(_clientId, Date.AddDays(-2), seedId)]);
        for (var i = 0; i < 3; i++)
        {
            await device.Syncable.AddRangeFromSync([NewCommit(_clientId, Date.AddDays(1 + i))]);

            var (_, serverState) = await server.Syncable.GetChanges(new([], []));
            var up = (await device.Syncable.GetChanges(serverState)).MissingFromClient;
            var down = (await server.Syncable.GetChanges(await device.Syncable.GetSyncState())).MissingFromClient;

            up.Should().HaveCount(2, "the edit and the one the server has under another client id");
            down.Should().ContainSingle().Which.Id.Should().Be(seedId);
            //a real server skips an id it has under any client id
            await server.Syncable.AddRangeFromSync(up.Where(c => c.Id != seedId));
        }
    }
}
