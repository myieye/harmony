using Microsoft.EntityFrameworkCore;
using SIL.Harmony.Changes;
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
}
