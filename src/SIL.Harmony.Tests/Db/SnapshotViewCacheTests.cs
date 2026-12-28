using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Db;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// A reaction asks who references an entity and emits a change to each of them. Replay then looks each one up, and
/// with one command per lookup a rename of something that thousands of entities copy took most of a minute.
/// </summary>
public class SnapshotViewCacheTests() : DataModelTestBase(configure: services =>
    services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(Commands)))
{
    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static readonly CommandCounter Commands = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookingUpAnEntityAQueryReturnedNeedsNoCommand(bool byType)
    {
        Guid hot = Guid.NewGuid(), cold = Guid.NewGuid();
        await WriteNextChange([SetWord(hot, "hot"), SetWord(cold, "cold")]);
        await WriteNextChange(new SetAntonymReferenceChange(cold, hot));
        var view = new DbSnapshotView(DbContext, null);
        var query = byType ? view.WhereTypeName(nameof(Word), includeDeleted: false) : view.WhereReferences(hot, includeDeleted: false);
        var found = await query.ToArrayAsync(TestContext.Current.CancellationToken);
        var before = Commands.Count;

        var snapshot = await view.GetAsync(cold);

        snapshot.Should().BeSameAs(found.Single(s => s.EntityId == cold));
        Commands.Count.Should().Be(before);
    }

    [Fact]
    public async Task AskingForATypeAgainNeedsNoCommand()
    {
        Guid live = Guid.NewGuid(), deleted = Guid.NewGuid();
        await WriteNextChange([SetWord(live, "live"), SetWord(deleted, "deleted")]);
        await WriteNextChange(DeleteWord(deleted));
        var view = new DbSnapshotView(DbContext, null);
        var token = TestContext.Current.CancellationToken;
        (await view.WhereTypeName(nameof(Word), includeDeleted: false).ToArrayAsync(token)).Select(s => s.EntityId).Should().Equal(live);
        (await view.WhereTypeName(nameof(Word), includeDeleted: true).ToArrayAsync(token)).Should().HaveCount(2);
        var before = Commands.Count;

        (await view.WhereTypeName(nameof(Word), includeDeleted: false).ToArrayAsync(token)).Select(s => s.EntityId).Should().Equal(live);

        Commands.Count.Should().Be(before);
    }
}
