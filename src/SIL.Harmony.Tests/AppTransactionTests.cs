using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Core;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>An app can store several writes together, by opening the transaction itself</summary>
public class AppTransactionTests() : DataModelTestBase(saveToDisk: true)
{
    private readonly Guid _firstId = Guid.NewGuid();
    private readonly Guid _secondId = Guid.NewGuid();
    private readonly Guid _thirdId = Guid.NewGuid();

    private async Task WriteThreeTimes()
    {
        await DataModel.AddChange(_localClientId, SetWord(_firstId, "one"));
        await DataModel.AddChanges(_localClientId, [SetWord(_secondId, "two")]);
        IEnumerable<IChange> many = [SetWord(_firstId, "one again"), SetWord(_thirdId, "three")];
        await DataModel.AddManyChanges(_localClientId, many, () => null, changesPerCommitMax: 1);
    }

    [Fact]
    public async Task Commit_KeepsEveryWrite()
    {
        using (await DataModel.LockForTransaction())
        {
            await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await WriteThreeTimes();
            (await DataModel.GetLatest<Word>(_firstId))!.Text.Should().Be("one again", "later writes need what earlier ones wrote");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        (await DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(4);
        var words = await DataModel.QueryLatest<Word>().ToDictionaryAsync(w => w.Id, w => w.Text, cancellationToken: TestContext.Current.CancellationToken);
        await DataModel.RegenerateSnapshots();
        (await DataModel.QueryLatest<Word>().ToDictionaryAsync(w => w.Id, w => w.Text, cancellationToken: TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo(words).And.HaveCount(3);
    }

    [Fact]
    public async Task Rollback_TakesBackEveryWrite()
    {
        await WriteNextChange(SetWord(_firstId, "before"));
        using (await DataModel.LockForTransaction())
        {
            await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await WriteThreeTimes();
        }

        DbContext.ChangeTracker.Clear();
        (await DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        (await DataModel.GetLatest<Word>(_firstId))!.Text.Should().Be("before");
        (await DataModel.GetLatest<Word>(_thirdId)).Should().BeNull();

        await WriteThreeTimes();
        (await DataModel.GetLatest<Word>(_thirdId))!.Text.Should().Be("three");
    }

    [Fact]
    public async Task OtherWritesWaitForTheLock()
    {
        var locked = await DataModel.LockForTransaction();
        var write = DataModel.AddChange(_localClientId, SetWord(_firstId, "one"));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        write.IsCompleted.Should().BeFalse();

        locked.Dispose();

        await write.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteThatWaited_IsNotMissedByAServerThatOnlyComparesTimes(bool many)
    {
        await using var server = new DataModelTestBase();
        await using var otherWindow = _services.CreateAsyncScope();
        var otherModel = otherWindow.ServiceProvider.GetRequiredService<DataModel>();
        await otherModel.AddChange(_localClientId, SetWord(_thirdId, "before"));
        await DataModel.SyncWith(server.DataModel);
        Task write;
        using (await DataModel.LockForTransaction())
        {
            await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            write = many
                ? otherModel.AddManyChanges(_localClientId, [SetWord(_secondId, "waited")], () => null)
                : otherModel.AddChange(_localClientId, SetWord(_secondId, "waited"));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            await DataModel.AddChange(_localClientId, SetWord(_firstId, "in the transaction"));
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await write.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        //a sync just before the waiting write was stored
        var inTransaction = await DbContext.Commits.AsNoTracking().Include(c => c.ChangeEntities)
            .Where(c => c.ChangeEntities.Any(e => e.EntityId == _firstId)).ToArrayAsync(TestContext.Current.CancellationToken);
        await ((ISyncable)server.DataModel).AddRangeFromSync(inTransaction);

        var serverKnows = new SyncState((await server.DataModel.GetSyncState()).ClientHeads);
        var missing = (await DataModel.GetChanges(serverKnows)).MissingFromClient;

        missing.SelectMany(c => c.ChangeEntities).Should().ContainSingle().Which.EntityId.Should().Be(_secondId);
    }

    [Fact]
    public async Task ANestedLock_ThrowsInsteadOfWaitingForever()
    {
        await using var otherWindow = _services.CreateAsyncScope();
        var otherModel = otherWindow.ServiceProvider.GetRequiredService<DataModel>();
        var nested = async () =>
        {
            using var _ = await otherModel.LockForTransaction().WaitAsync(TimeSpan.FromSeconds(5));
        };
        using (await DataModel.LockForTransaction())
        {
            await nested.Should().ThrowAsync<InvalidOperationException>();
            await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);

            await nested.Should().ThrowAsync<InvalidOperationException>();
            await WriteThreeTimes();
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        (await DataModel.GetLatest<Word>(_thirdId))!.Text.Should().Be("three");
        await nested.Should().NotThrowAsync("it was released");
    }

    [Fact]
    public async Task SeveralCallersAtOnce_TakeTurns()
    {
        async Task Write()
        {
            using var _ = await DataModel.LockForTransaction();
            await Task.Yield();
        }

        await Task.WhenAll(Write(), Write(), Write()).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ATransactionWithoutTheLock_StillWaitsForOtherWrites()
    {
        await using var other = CreateRepository();
        var otherWrite = await other.Lock();
        await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var write = DataModel.AddChange(_localClientId, SetWord(_firstId, "one"));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        write.IsCompleted.Should().BeFalse();
        otherWrite.Dispose();

        await write.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AfterTheLockIsReleased_ATransactionWaitsAgain()
    {
        (await DataModel.LockForTransaction()).Dispose();

        await ATransactionWithoutTheLock_StillWaitsForOtherWrites();
    }

    [Fact]
    public async Task ReleasingALockTwice_LeavesTheNextOneAlone()
    {
        var first = await DataModel.LockForTransaction();
        first.Dispose();
        using var second = await DataModel.LockForTransaction();
        first.Dispose();
        await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);

        await WriteThreeTimes().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ASyncBeforeTheCommit_IsRefused()
    {
        await using var peer = new DataModelTestBase();
        using (await DataModel.LockForTransaction())
        {
            await using var transaction = await DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await WriteThreeTimes();

            var sync = () => DataModel.SyncWith(peer.DataModel);
            await sync.Should().ThrowAsync<InvalidOperationException>("the peer would keep what can still be rolled back");
            var syncMany = () => DataModel.SyncMany([peer.DataModel]);
            await syncMany.Should().ThrowAsync<InvalidOperationException>();
            (await peer.DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        await DataModel.SyncWith(peer.DataModel);
        (await peer.DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(4);
    }

    [Fact]
    public async Task ASync_WhileAnotherProcessStoresTheSameCommits_SkipsThem()
    {
        //a different connection string has a different lock, like another process
        var connectionString = DbContext.Database.GetDbConnection().ConnectionString + ";Pooling=False";
        await using var otherProcess = new DataModelTestBase(new SqliteConnection(connectionString));
        Task<Commit[]> sync;
        using (await otherProcess.DataModel.LockForTransaction())
        {
            await using var transaction = await otherProcess.DbContext.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var commit = await otherProcess.DataModel.AddChange(_localClientId, SetWord(_firstId, "one"));
            sync = Task.Run(() => ((ISyncable)DataModel).AddRangeFromSync([commit]), TestContext.Current.CancellationToken);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        (await sync).Should().BeEmpty();
        (await DataModel.GetLatest<Word>(_firstId))!.Text.Should().Be("one");
    }
}
