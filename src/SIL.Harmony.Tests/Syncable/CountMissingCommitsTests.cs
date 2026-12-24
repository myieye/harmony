using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Changes;

namespace SIL.Harmony.Tests.Syncable;

public class CountMissingCommitsTests : DataModelTestBase
{
    private static readonly DateTimeOffset Date = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Commit NewCommit(Guid clientId, DateTimeOffset dateTime)
    {
        var commit = new Commit { ClientId = clientId, HybridDateTime = new HybridDateTime(dateTime, 0) };
        var change = new SetWordTextChange(Guid.NewGuid(), "word");
        commit.ChangeEntities.Add(new ChangeEntity<IChange> { Change = change, CommitId = commit.Id, EntityId = change.EntityId, Index = 0 });
        return commit;
    }

    private static async Task<SyncState> StateOf(IEnumerable<Commit> commits) =>
        new(await QueryHelpers.BuildSyncState(commits.Select(c => new SimpleCommit(c.ClientId, c.Id, c.DateTime)).ToAsyncEnumerable()));

    [Fact]
    public async Task CountsWhatIsSent_ForEverySubsetTheRemoteCanHave()
    {
        var clientId = Guid.NewGuid();
        Commit[] commits =
        [
            NewCommit(clientId, Date),
            NewCommit(clientId, Date.AddTicks(1)),
            NewCommit(clientId, Date.AddSeconds(1)),
            NewCommit(clientId, Date.AddSeconds(2)),
            NewCommit(Guid.NewGuid(), Date.AddSeconds(1)),
        ];
        await ((ISyncable)DataModel).AddRangeFromSync(commits);
        var localState = await DbContext.Commits.GetSyncState();
        //one we don't have, so the remote can also be ahead or have a different commit at the same head
        Commit[] possible = [.. commits, NewCommit(clientId, Date.AddSeconds(2))];

        for (var subset = 0; subset < 1 << possible.Length; subset++)
        {
            var remoteState = await StateOf(possible.Where((_, i) => (subset & 1 << i) != 0));
            //an older peer reports its heads only
            foreach (var remote in new[] { remoteState, new SyncState(remoteState.ClientHeads) })
            {
                var sent = await DbContext.Commits.GetCommitsMissingFromRemote<Commit, IChange>(localState, remote)
                    .ToArrayAsync(TestContext.Current.CancellationToken);
                var count = await DbContext.Commits.CountCommitsMissingFromRemote(localState, remote);
                count.Should().Be(sent.Length, "remote state {0}", remote);
            }
        }
    }
}
