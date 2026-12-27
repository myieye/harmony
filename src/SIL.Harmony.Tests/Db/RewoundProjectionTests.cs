using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// A late commit rewinds snapshots that the replay after it doesn't always produce again, most often when the late commit
/// stops a cascade. The projected rows have to go back to those entities' older state too.
/// </summary>
public class RewoundProjectionTests : IAsyncDisposable
{
    /// <summary>moves a definition to another word, which no change of the sample does</summary>
    public class MoveDefinitionChange(Guid entityId, Guid wordId) : EditChange<Definition>(entityId), ISelfNamedType<MoveDefinitionChange>
    {
        public Guid WordId { get; } = wordId;

        public override async ValueTask ApplyChange(Definition entity, IChangeContext context)
        {
            //WordId is init-only because the sample never moves a definition
            typeof(Definition).GetProperty(nameof(Definition.WordId))!.SetValue(entity, WordId);
            if (await context.IsObjectDeleted(WordId)) entity.DeletedAt ??= context.Commit.DateTime;
        }
    }

    /// <summary>a delete that an earlier commit can stop without touching what refers to the word</summary>
    public class DeleteWordWithoutNoteChange(Guid entityId) : EditChange<Word>(entityId), ISelfNamedType<DeleteWordWithoutNoteChange>
    {
        public override ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            if (entity.Note is null) entity.DeletedAt = context.Commit.DateTime;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingInterceptor : IProjectedEntityInterceptor
    {
        public List<ProjectedEntityChange> LastBatch { get; private set; } = [];

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            LastBatch = [.. batch.Changes];
            return ValueTask.CompletedTask;
        }
    }

    private readonly RecordingInterceptor _interceptor = new();
    private readonly DataModelTestBase _client;
    private readonly DataModelTestBase _clientWithInterceptor;
    private readonly Guid _word = Guid.NewGuid();
    private readonly Guid _otherWord = Guid.NewGuid();
    private readonly Guid _definition = Guid.NewGuid();
    private readonly Guid _example = Guid.NewGuid();

    public RewoundProjectionTests()
    {
        _client = CreateClient();
        _clientWithInterceptor = CreateClient(services => services.AddScoped<IProjectedEntityInterceptor>(_ => _interceptor));
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _client.DisposeAsync();
        await _clientWithInterceptor.DisposeAsync();
    }

    private static DataModelTestBase CreateClient(Action<IServiceCollection>? configure = null) => new(configure: services =>
    {
        services.Configure<HarmonyConfig>(config => config.ModelVersionBuilder.Add(
            config.ModelVersionBuilder.Versions[^1].Number + 1, "Rewound projection tests", v => v
                .Change<MoveDefinitionChange>()
                .Change<DeleteWordWithoutNoteChange>()));
        configure?.Invoke(services);
    });

    /// <summary>deletes a word, which cascades to its definition and example, then syncs in an older move of the definition to another word</summary>
    private async Task StopACascadeWithALateCommit(DataModelTestBase client)
    {
        await client.WriteNextChange(client.SetWord(_word, "word"));
        await client.WriteNextChange(client.SetWord(_otherWord, "other word"));
        await client.WriteNextChange(client.NewDefinition(_word, "a definition", "noun", definitionId: _definition));
        await client.WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));
        var delete = await client.WriteNextChange(client.DeleteWord(_word));
        (await ProjectedRows(client)).Keys.Should().BeEquivalentTo([_otherWord]);

        await client.AddCommitsViaSync([client.CommitBefore(delete, new MoveDefinitionChange(_definition, _otherWord))]);
    }

    /// <summary>every projected row and the snapshot it points at, by entity id</summary>
    private static async Task<Dictionary<Guid, Guid?>> ProjectedRows(DataModelTestBase client)
    {
        var rows = new Dictionary<Guid, Guid?>();
        await AddRows<Word>();
        await AddRows<Definition>();
        await AddRows<Example>();
        await AddRows<Tag>();
        await AddRows<WordTag>();
        return rows;

        async Task AddRows<T>() where T : class
        {
            var table = await client.DbContext.Set<T>()
                .Select(e => new { Id = EF.Property<Guid>(e, "Id"), SnapshotId = EF.Property<Guid?>(e, ObjectSnapshot.ShadowRefName) })
                .ToArrayAsync(TestContext.Current.CancellationToken);
            foreach (var row in table) rows.Add(row.Id, row.SnapshotId);
        }
    }

    private static async Task<Dictionary<Guid, Guid?>> LiveSnapshots(DataModelTestBase client) =>
        await client.DataModel.GetLatestSnapshots().Where(s => !s.EntityIsDeleted)
            .ToDictionaryAsync(s => s.EntityId, s => (Guid?)s.Id, cancellationToken: TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsComeBackWhenALateCommitStopsACascade(bool withInterceptor)
    {
        var client = withInterceptor ? _clientWithInterceptor : _client;

        await StopACascadeWithALateCommit(client);

        var rows = await ProjectedRows(client);
        rows.Keys.Should().BeEquivalentTo([_otherWord, _definition, _example]);
        rows.Should().BeEquivalentTo(await LiveSnapshots(client));
    }

    [Fact]
    public async Task InterceptorsHearOnceAboutEachRowThatComesBack()
    {
        await StopACascadeWithALateCommit(_clientWithInterceptor);

        var change = _interceptor.LastBatch.Should().ContainSingle(c => c.EntityId == _example).Subject;
        change.Kind.Should().Be(ProjectedChangeKind.Upsert);
        change.Entity.Should().BeOfType<Example>().Which.DefinitionId.Should().Be(_definition);
        change.Previous.Should().BeNull("the cascade had deleted it");
    }

    /// <summary>the word whose antonym was deleted keeps its row throughout, so the row has to be updated rather than come back</summary>
    [Fact]
    public async Task AReferenceComesBackWhenALateCommitStopsItBeingCleared()
    {
        var client = _clientWithInterceptor;
        await client.WriteNextChange(client.SetWord(_word, "hot"));
        await client.WriteNextChange(client.SetWord(_otherWord, "cold"));
        await client.WriteNextChange(new SetAntonymReferenceChange(_word, _otherWord));
        var delete = await client.WriteNextChange(new DeleteWordWithoutNoteChange(_otherWord));
        (await ProjectedAntonym()).Should().BeNull();

        await client.AddCommitsViaSync([client.CommitBefore(delete, client.SetWordNote(_otherWord, "a note"))]);

        (await ProjectedAntonym()).Should().Be(_otherWord);
        (await ProjectedRows(client)).Should().BeEquivalentTo(await LiveSnapshots(client));
        _interceptor.LastBatch.Should().ContainSingle(c => c.EntityId == _word)
            .Which.Previous.Should().BeOfType<Word>().Which.AntonymId.Should().BeNull("that's what the row held");

        async Task<Guid?> ProjectedAntonym() => (await client.DbContext.Set<Word>().AsNoTracking()
            .SingleAsync(w => w.Id == _word, TestContext.Current.CancellationToken)).AntonymId;
    }

    /// <summary>
    /// Random histories, synced in random order and batches. After every batch each row has to show its entity's newest
    /// snapshot, and at the end the tables have to equal what a regenerate makes of the same commits.
    /// Unique values never move between rows, because a batch that does that by edits can still fail.
    /// </summary>
    [Fact]
    public async Task ProjectedTablesMatchARegenerateWhateverOrderCommitsArriveIn()
    {
        //few histories stop a cascade; these seeds include three that do (19, 24 and 25)
        for (var seed = 17; seed < 29; seed++)
        {
            var random = new Random(seed);
            await using var client = CreateClient(services => services.Configure<HarmonyConfig>(config =>
                config.MaxChangesBetweenSnapshotCheckpoints = 1 + seed % 7));
            var (creates, edits) = RandomHistory(random);
            await client.AddCommitsViaSync(creates);
            random.Shuffle(edits);

            for (var synced = 0; synced < edits.Length;)
            {
                var batch = edits.Skip(synced).Take(random.Next(1, 7)).ToArray();
                await client.AddCommitsViaSync(batch);
                synced += batch.Length;
                (await ProjectedRows(client)).Should().BeEquivalentTo(await LiveSnapshots(client), "seed {0} after {1} edits", seed, synced);
            }

            var incremental = await DumpProjectedTables(client);
            await client.DataModel.RegenerateSnapshots();
            incremental.Should().Equal(await DumpProjectedTables(client), "seed {0}", seed);
        }
    }

    /// <summary>creates come first, so every edit has its entity</summary>
    private static (Commit[] Creates, Commit[] Edits) RandomHistory(Random random)
    {
        Guid[] words = Ids(), definitions = Ids(), examples = Ids(), tags = Ids(), wordTags = Ids();
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        IChange[] creates =
        [
            .. words.Select(id => new NewWordChange(id, "word")),
            .. definitions.Select(id => CreateDefinition(id, Pick(words))),
            .. examples.Select(id => NewExampleChange.FromString(Pick(definitions), "example", id)),
            .. tags.Select(CreateTag),
            .. wordTags.Select(CreateWordTag),
        ];
        return ([.. creates.Select((change, i) => RandomCommit(start.AddSeconds(i), [change]))],
            [.. Enumerable.Range(0, 15).Select(_ => RandomCommit(
                //few distinct times, so ties are common
                start.AddDays(1).AddTicks(random.Next(6) * TimeSpan.TicksPerSecond / 2 + random.Next(2)),
                [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => RandomEdit())]))]);

        //mostly moves and deletes, the edits that start and stop cascades
        IChange RandomEdit() => random.Next(18) switch
        {
            0 => new NewWordChange(Pick(words), "revived", antonymId: Pick(words)),
            1 => new SetWordTextChange(Pick(words), $"word {random.Next(5)}"),
            2 => new SetAntonymReferenceChange(Pick(words), Pick(words), setObject: false),
            3 => new DeleteChange<Definition>(Pick(definitions)),
            4 => CreateDefinition(Pick(definitions), Pick(words)),
            5 => NewExampleChange.FromString(Pick(definitions), "revived", Pick(examples)),
            6 => new DeleteChange<Tag>(Pick(tags)),
            7 => CreateTag(Pick(tags)),
            8 => CreateWordTag(Pick(wordTags)),
            < 13 => new DeleteChange<Word>(Pick(words)),
            _ => new MoveDefinitionChange(Pick(definitions), Pick(words)),
        };

        Guid[] Ids() => [.. Enumerable.Range(0, 3).Select(_ => RandomId())];
        Guid RandomId()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
        Guid Pick(Guid[] ids) => ids[random.Next(ids.Length)];
        IChange CreateDefinition(Guid id, Guid wordId) =>
            new NewDefinitionChange(id) { WordId = wordId, Text = "definition", PartOfSpeech = "noun", Order = 1 };
        IChange CreateTag(Guid id) => new SetTagChange(id, $"tag {id}");
        IChange CreateWordTag(Guid id)
        {
            var i = Array.IndexOf(wordTags, id);
            return new TagWordChange(new WordTag { Id = id, WordId = words[i], TagId = tags[i] });
        }
        Commit RandomCommit(DateTimeOffset dateTime, IChange[] changes)
        {
            var id = RandomId();
            return new Commit(id)
            {
                ClientId = RandomId(),
                HybridDateTime = new HybridDateTime(dateTime, random.Next(12)),
                ChangeEntities = [.. changes.Select((change, i) => new ChangeEntity<IChange>
                    { Change = change, Index = i, CommitId = id, EntityId = change.EntityId })]
            };
        }
    }

    /// <summary>every column of every row, without the snapshot link, which a regenerate replaces</summary>
    private static async Task<List<string>> DumpProjectedTables(DataModelTestBase client)
    {
        var rows = new List<string>();
        foreach (var type in new[] { typeof(Word), typeof(Definition), typeof(Example), typeof(Tag), typeof(WordTag) })
        {
            var table = client.DbContext.Model.FindEntityType(type)!.GetTableName();
            await using var command = client.DbContext.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY \"Id\"";
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                rows.Add($"{table}: " + string.Join(", ", Enumerable.Range(0, reader.FieldCount)
                    .Where(i => reader.GetName(i) != ObjectSnapshot.ShadowRefName)
                    .Select(i => $"{reader.GetName(i)}={reader.GetValue(i)}")));
            }
        }
        return rows;
    }
}
