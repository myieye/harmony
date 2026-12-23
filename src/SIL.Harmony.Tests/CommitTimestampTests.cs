using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>apps sync in one scope and edit in another, so these run on the real clock, which is per scope</summary>
public sealed class CommitTimestampTests : CommitTestBase, IAsyncLifetime
{
    private readonly TempDbFile _dbFile = new();
    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _editScope;
    private DataModel _editor = null!;

    public CommitTimestampTests()
    {
        _root = new ServiceCollection().AddCrdtDataSample(b => b.UseSqlite(_dbFile.ConnectionString)).BuildServiceProvider();
        _editScope = _root.CreateAsyncScope();
    }

    public async ValueTask InitializeAsync()
    {
        await _editScope.ServiceProvider.GetRequiredService<SampleDbContext>().Database
            .EnsureCreatedAsync(TestContext.Current.CancellationToken);
        //reads the clock's start from the database, so the tables have to exist
        _editor = _editScope.ServiceProvider.GetRequiredService<DataModel>();
    }

    public async ValueTask DisposeAsync()
    {
        await _editScope.DisposeAsync();
        await _root.DisposeAsync();
        _dbFile.Dispose();
    }

    private async Task SyncInAnotherScope(params Commit[] commits)
    {
        await using var scope = _root.CreateAsyncScope();
        await ((ISyncable)scope.ServiceProvider.GetRequiredService<DataModel>()).AddRangeFromSync(commits);
    }

    /// <summary>a commit of a client whose clock is ahead of ours</summary>
    private static Commit AheadOfOurClock(IChange change) =>
        BuildCommit(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10), [change]);

    private Task Edit(IChange change, bool many) => many
        ? _editor.AddManyChanges(_localClientId, [change], () => null)
        : _editor.AddChange(_localClientId, change);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditSortsAfterACommitSyncedInAnotherScope(bool many)
    {
        var wordId = Guid.NewGuid();
        await Edit(SetWord(wordId, "original"), many);
        await SyncInAnotherScope(AheadOfOurClock(SetWord(wordId, "from the other client")));

        await Edit(SetWord(wordId, "correction of the other client's text"), many);

        (await _editor.GetLatest<Word>(wordId))!.Text.Should().Be("correction of the other client's text");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEntitySyncedInAnotherScopeCanBeEdited(bool many)
    {
        var wordId = Guid.NewGuid();
        await Edit(SetWord(Guid.NewGuid(), "starts the clock"), many);
        await SyncInAnotherScope(AheadOfOurClock(SetWord(wordId, "from the other client")));

        await Edit(SetWordNote(wordId, "note"), many);

        (await _editor.GetLatest<Word>(wordId))!.Note.Should().Be("note");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditSortsAfterACommitStoredWhileItWaitedForTheLock(bool many)
    {
        var wordId = Guid.NewGuid();
        await Edit(SetWord(wordId, "original"), many);

        Task edit;
        await using (var otherScope = _root.CreateAsyncScope())
        {
            await using var repo = await otherScope.ServiceProvider.GetRequiredService<CrdtRepositoryFactory>().CreateRepository();
            using (await repo.Lock())
            {
                edit = Edit(SetWord(wordId, "edited last"), many);
                await repo.AddCommit(AheadOfOurClock(SetWord(wordId, "stored first")));
            }
        }
        await edit;

        (await _editor.GetLatest<Word>(wordId))!.Text.Should().Be("edited last");
    }

    /// <summary>another process doesn't share our lock, only the file's; a different connection string gets its own lock too</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditSortsAfterACommitAnotherProcessStoredWhileItWaitedForTheFile(bool many)
    {
        var wordId = Guid.NewGuid();
        await Edit(SetWord(wordId, "original"), many);
        await using var otherProcess = new ServiceCollection()
            .AddCrdtDataSample(b => b.UseSqlite(_dbFile.ConnectionString + ";Default Timeout=29")).BuildServiceProvider();

        Task edit;
        await using (var otherScope = otherProcess.CreateAsyncScope())
        {
            await using var repo = await otherScope.ServiceProvider.GetRequiredService<CrdtRepositoryFactory>().CreateRepository();
            await using var transaction = await repo.BeginTransactionAsync();
            edit = Task.Run(() => Edit(SetWord(wordId, "edited last"), many), TestContext.Current.CancellationToken);
            //long enough to get to the file's lock; if it isn't there yet the test still passes
            await Task.Delay(500, TestContext.Current.CancellationToken);
            edit.IsCompleted.Should().BeFalse("the other process holds the file");
            await repo.AddCommit(AheadOfOurClock(SetWord(wordId, "stored first")));
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await edit;

        (await _editor.GetLatest<Word>(wordId))!.Text.Should().Be("edited last");
    }

    [Fact]
    public async Task EveryCommitOfABatchSortsAfterTheStoredHistoryInTheOrderWritten()
    {
        await Edit(SetWord(Guid.NewGuid(), "starts the clock"), many: false);
        var synced = AheadOfOurClock(SetWord(Guid.NewGuid(), "from the other client"));
        await SyncInAnotherScope(synced);
        Guid[] wordIds = [.. Enumerable.Range(0, 3).Select(_ => Guid.NewGuid())];

        await _editor.AddManyChanges(_localClientId, wordIds.Select(id => SetWord(id, "word")), () => null, changesPerCommitMax: 1);

        (await StoredCommits()).SkipWhile(c => c.Id != synced.Id).Skip(1)
            .Select(c => c.ChangeEntities.Single().EntityId).Should().Equal(wordIds);
    }

    /// <summary>two scopes of one app share a client id, and peers take a client's newest commit to mean they have all before it</summary>
    [Fact]
    public async Task TwoScopesWriteAClientsCommitsInOrder()
    {
        List<Guid> written = [(await _editor.AddChange(_localClientId, SetWord(Guid.NewGuid(), "1"))).Id];
        await using (var scope = _root.CreateAsyncScope())
        {
            var other = scope.ServiceProvider.GetRequiredService<DataModel>();
            await ((ISyncable)other).AddRangeFromSync([AheadOfOurClock(SetWord(Guid.NewGuid(), "from the other client"))]);
            written.Add((await other.AddChange(_localClientId, SetWord(Guid.NewGuid(), "2"))).Id);
        }
        written.Add((await _editor.AddChange(_localClientId, SetWord(Guid.NewGuid(), "3"))).Id);

        (await StoredCommits()).Where(c => c.ClientId == _localClientId).Select(c => c.Id).Should().Equal(written);
    }

    [Fact]
    public async Task AddChange_ReturnsTheTimeItStored()
    {
        await Edit(SetWord(Guid.NewGuid(), "starts the clock"), many: false);
        await SyncInAnotherScope(AheadOfOurClock(SetWord(Guid.NewGuid(), "from the other client")));

        var commit = await _editor.AddChange(_localClientId, SetWord(Guid.NewGuid(), "word"));

        (await StoredCommits()).Single(c => c.Id == commit.Id).HybridDateTime.Should().Be(commit.HybridDateTime);
    }

    /// <summary>the lock isn't reentrant, so the caller's code has to run before it is taken</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesAndMetadataCanUseTheDataModelWhileTheyAreRead(bool many)
    {
        var wordId = Guid.NewGuid();
        IEnumerable<IChange> Changes()
        {
            UseTheLock();
            yield return SetWord(wordId, "word");
        }
        CommitMetadata Metadata()
        {
            UseTheLock();
            return new CommitMetadata { AuthorName = "author" };
        }
        void UseTheLock() => Task.Run(() => _editor.SetLocalState("test", 1)).Wait(TestContext.Current.CancellationToken);

        await Task.Run(() => many
            ? _editor.AddManyChanges(_localClientId, Changes(), Metadata)
            : _editor.AddChanges(_localClientId, Changes(), Metadata()), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var commit = (await StoredCommits()).Should().ContainSingle().Subject;
        commit.Metadata.AuthorName.Should().Be("author");
        commit.ChangeEntities.Should().ContainSingle().Which.EntityId.Should().Be(wordId);
    }

    [Fact]
    public async Task EditsInACallersTransactionStayInOrder_AlsoAfterARollback()
    {
        var wordId = Guid.NewGuid();
        var database = _editScope.ServiceProvider.GetRequiredService<SampleDbContext>().Database;
        await using (var transaction = await database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            var first = await _editor.AddChange(_localClientId, SetWord(wordId, "first"));
            var second = await _editor.AddChange(_localClientId, SetWord(wordId, "second"));
            second.Should().BeGreaterThan(first);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        await _editor.AddChange(_localClientId, SetWord(wordId, "after the rollback"));

        (await StoredCommits()).Should().ContainSingle();
        (await _editor.GetLatest<Word>(wordId))!.Text.Should().Be("after the rollback");
    }

    private async Task<Commit[]> StoredCommits() =>
        await _editScope.ServiceProvider.GetRequiredService<SampleDbContext>().Commits.AsNoTracking()
            .Include(c => c.ChangeEntities).DefaultOrder().ToArrayAsync(TestContext.Current.CancellationToken);
}
