using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>clocks are finer than Postgres, which keeps whole microseconds, so a commit's time must survive a server that stores it there</summary>
public sealed class CommitTimePrecisionTests : CommitTestBase
{
    private static readonly DateTimeOffset _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(7);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Client(DateTimeOffset now) : IAsyncDisposable
    {
        private readonly TempDbFile _dbFile = new();
        private ServiceProvider? _services;
        private readonly Guid _clientId = Guid.NewGuid();

        /// <summary>a new scope, like after a restart</summary>
        public async Task<T> Use<T>(Func<DataModel, Task<T>> use)
        {
            if (_services is null)
            {
                _services = new ServiceCollection()
                    .AddCrdtDataSample(b => b.UseSqlite(_dbFile.ConnectionString))
                    .AddSingleton<TimeProvider>(new Clock(now))
                    .BuildServiceProvider();
                await using var setup = _services.CreateAsyncScope();
                await setup.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureCreatedAsync();
            }
            await using var scope = _services.CreateAsyncScope();
            return await use(scope.ServiceProvider.GetRequiredService<DataModel>());
        }

        public Task<Commit> Write(IChange change) => Use(model => model.AddChange(_clientId, change));
        public Task Receive(params Commit[] commits) => Use(model => ((ISyncable)model).AddRangeFromSync(commits));
        public async Task<string?> Text(Guid wordId) => (await Use(model => model.GetLatest<Word>(wordId)))?.Text;

        public async ValueTask DisposeAsync()
        {
            if (_services is not null) await _services.DisposeAsync();
            _dbFile.Dispose();
        }
    }

    private static Commit StoredInPostgres(Commit commit)
    {
        var stored = new Commit(commit.Id)
        {
            ClientId = commit.ClientId,
            HybridDateTime = commit.HybridDateTime with { DateTime = new DateTimeOffset(commit.DateTime.Ticks / 10 * 10, TimeSpan.Zero) }
        };
        stored.ChangeEntities.AddRange(commit.ChangeEntities);
        return stored;
    }

    [Fact]
    public async Task ACorrectionByAClientWhoseClockIsBehind_ReachesTheAuthor()
    {
        await using var author = new Client(_now);
        await using var corrector = new Client(_now.AddSeconds(-30));
        var wordId = Guid.NewGuid();

        await corrector.Receive(StoredInPostgres(await author.Write(SetWord(wordId, "original"))));
        await author.Receive(StoredInPostgres(await corrector.Write(SetWord(wordId, "correction"))));

        (await corrector.Text(wordId)).Should().Be("correction");
        (await author.Text(wordId)).Should().Be("correction");
    }

    [Fact]
    public async Task EditsAfterAFinerTimeFromAnOlderVersion_KeepTheirOrderAndTheirTime()
    {
        await using var author = new Client(_now.AddSeconds(-30));
        var wordId = Guid.NewGuid();
        var fromOlderVersion = BuildCommit(Guid.NewGuid(), _now, [SetWord(wordId, "original")]);
        await author.Receive(fromOlderVersion);

        var first = await author.Write(SetWord(wordId, "first edit"));
        var second = await author.Write(SetWord(wordId, "second edit"));

        first.Should().BeGreaterThan(fromOlderVersion);
        second.Should().BeGreaterThan(first);
        (await author.Text(wordId)).Should().Be("second edit");
        StoredInPostgres(first).HybridDateTime.Should().Be(first.HybridDateTime);
        StoredInPostgres(second).HybridDateTime.Should().Be(second.HybridDateTime);
    }
}
