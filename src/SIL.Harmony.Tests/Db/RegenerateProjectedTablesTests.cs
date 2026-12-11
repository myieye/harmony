using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

public class RegenerateProjectedTablesTests() : DataModelTestBase(configure: services => services
    .AddSingleton<RecordingInterceptor>()
    .AddScoped<IProjectedEntityInterceptor>(sp => sp.GetRequiredService<RecordingInterceptor>()))
{
    public sealed class RecordingInterceptor : IProjectedEntityInterceptor
    {
        public List<ProjectedEntityBatch> Batches { get; } = [];

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            Batches.Add(batch);
            return ValueTask.CompletedTask;
        }
    }

    private RecordingInterceptor Interceptor => _services.GetRequiredService<RecordingInterceptor>();

    private readonly Guid _word = Guid.NewGuid();
    private readonly Guid _antonym = Guid.NewGuid();
    private readonly Guid _deletedWord = Guid.NewGuid();
    private readonly Guid _definition = Guid.NewGuid();
    private readonly Guid _example = Guid.NewGuid();
    private readonly Guid _deletedTag = Guid.NewGuid();
    private readonly Guid _tag = Guid.NewGuid();

    private async Task WriteHistory()
    {
        await WriteNextChange(SetWord(_word, "word"));
        await WriteNextChange(SetWord(_antonym, "antonym"));
        await WriteNextChange(new SetAntonymReferenceChange(_word, _antonym));
        await WriteNextChange(new SetAntonymReferenceChange(_antonym, _word));
        await WriteNextChange(SetWord(_deletedWord, "deleted"));
        await WriteNextChange(NewDefinition(_word, "a definition", "noun", definitionId: _definition));
        await WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));
        //a live tag reuses a deleted tag's text, so writing the deleted row would break the unique index on Tag.Text
        await WriteNextChange(SetTag(_deletedTag, "reused"));
        await WriteNextChange(DeleteTag(_deletedTag));
        await WriteNextChange(SetTag(_tag, "reused"));
        await WriteNextChange(TagWord(_word, _tag));
        await WriteNextChange(DeleteWord(_deletedWord));
    }

    private async Task CorruptProjectedTables()
    {
        await DbContext.Set<Example>().Where(e => e.Id == _example).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        await DbContext.Set<Word>().Where(w => w.Id == _word)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.Text, "stale"), TestContext.Current.CancellationToken);
        DbContext.Set<Tag>().Add(new Tag { Id = Guid.NewGuid(), Text = "ghost" });
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        DbContext.ChangeTracker.Clear();
    }

    /// <summary>every projected row as text, sorted so two dumps compare regardless of insert order</summary>
    private async Task<List<string>> DumpProjectedTables(bool includeSnapshotId = true)
    {
        var rows = new List<string>();
        var connection = DbContext.Database.GetDbConnection();
        await DbContext.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        foreach (var type in HarmonyConfig.ObjectTypes)
        {
            var table = DbContext.Model.FindEntityType(type)!.GetTableName();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                var columns = Enumerable.Range(0, reader.FieldCount)
                    .Where(i => includeSnapshotId || reader.GetName(i) != ObjectSnapshot.ShadowRefName)
                    .Select(i => $"{reader.GetName(i)}={reader.GetValue(i)}");
                rows.Add($"{table}: {string.Join(", ", columns)}");
            }
        }
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    [Fact]
    public async Task RestoresWhatTheIncrementalWritesProjected()
    {
        await WriteHistory();
        var expected = await DumpProjectedTables();
        await CorruptProjectedTables();
        (await DumpProjectedTables()).Should().NotEqual(expected);

        await DataModel.RegenerateProjectedTables();

        (await DumpProjectedTables()).Should().Equal(expected);
    }

    [Fact]
    public async Task MatchesRegenerateSnapshots()
    {
        await WriteHistory();
        await CorruptProjectedTables();

        await DataModel.RegenerateProjectedTables();
        var rebuilt = await DumpProjectedTables(includeSnapshotId: false);
        await DataModel.RegenerateSnapshots();

        //a regenerate makes new snapshots, so only the snapshot ids differ
        (await DumpProjectedTables(includeSnapshotId: false)).Should().Equal(rebuilt);
    }

    [Fact]
    public async Task LeavesTheSnapshotsAlone()
    {
        await WriteHistory();
        var snapshotIds = await DbContext.Snapshots.Select(s => s.Id).ToArrayAsync(TestContext.Current.CancellationToken);

        await DataModel.RegenerateProjectedTables();

        (await DbContext.Snapshots.Select(s => s.Id).ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo(snapshotIds);
    }

    [Fact]
    public async Task NotifiesTheSameBatchAsRegenerateSnapshots()
    {
        await WriteHistory();

        await DataModel.RegenerateSnapshots();
        var regenerated = Interceptor.Batches[^1];
        await DataModel.RegenerateProjectedTables();
        var rebuilt = Interceptor.Batches[^1];

        rebuilt.Should().NotBeSameAs(regenerated);
        rebuilt.IsFullRebuild.Should().BeTrue();
        regenerated.IsFullRebuild.Should().BeTrue();
        rebuilt.Changes.Select(c => (c.EntityId, c.Kind, c.ClrType, c.Previous))
            .Should().BeEquivalentTo(regenerated.Changes.Select(c => (c.EntityId, c.Kind, c.ClrType, c.Previous)));
        rebuilt.Changes.Should().Contain(c => c.EntityId == _deletedWord && c.Kind == ProjectedChangeKind.Delete);
    }

    [Fact]
    public async Task EmptiesTheTablesOfAProjectWithoutSnapshots()
    {
        DbContext.Set<Tag>().Add(new Tag { Id = Guid.NewGuid(), Text = "ghost" });
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await DataModel.RegenerateProjectedTables();

        (await DumpProjectedTables()).Should().BeEmpty();
        Interceptor.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(new { IsFullRebuild = true, Changes = Array.Empty<ProjectedEntityChange>() },
            options => options.ExcludingMissingMembers());
    }
}
