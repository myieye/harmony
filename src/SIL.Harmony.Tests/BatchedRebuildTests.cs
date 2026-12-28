using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Db;

namespace SIL.Harmony.Tests;

/// <summary>A rebuild replays history in batches; the result has to be exactly what one replay of all of history gives.</summary>
public class BatchedRebuildTests : DataModelTestBase
{
    private static readonly Guid[] Clients = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

    private static DataModelTestBase NewModel(int maxChangesBetweenCheckpoints, params IProjectedEntityInterceptor[] interceptors) => new(configure: services =>
    {
        services.Configure<HarmonyConfig>(config =>
        {
            config.MaxChangesBetweenSnapshotCheckpoints = maxChangesBetweenCheckpoints;
            config.ModelVersionBuilder.Add(config.ModelVersionBuilder.Versions[^1].Number + 1, "Batched rebuild tests", v => v
                .Change<ProjectionOrderTests.MoveWordTagChange>()
                .Change<DeleteChange<WordTag>>());
        });
        foreach (var interceptor in interceptors) services.AddSingleton(interceptor);
    });

    /// <summary>
    /// Several clients that create, edit, link, delete and revive entities, with several changes to a commit, some
    /// commits at the same time and some empty.
    /// </summary>
    private List<Commit> RandomHistory(Random random, int commitCount)
    {
        List<Guid> words = [], definitions = [], tags = [];
        //usable from the next date on: commits at the same time replay in the order of their random ids
        List<(List<Guid> Ids, Guid Id)> created = [];
        List<Commit> commits = [NextCommit(SetWord(New(words), "first word"), SetTag(New(tags), "first tag"))];
        MoveOn();
        commits.Add(NextCommit(NewDefinition(words[0], "first definition", "noun", definitionId: New(definitions))));
        MoveOn();
        while (commits.Count < commitCount)
        {
            if (random.Next(4) > 0) MoveOn();
            var changes = Enumerable.Range(0, random.Next(10) == 0 ? 0 : random.Next(1, 5)).Select(_ => NextChange()).ToArray();
            //several commits at one time are ordered by their counter, then by their id
            commits.Add(WithCounter(BuildCommit(Clients[random.Next(Clients.Length)], CurrentDate, changes), random.Next(3)));
        }

        return commits;

        void MoveOn()
        {
            NextDate();
            foreach (var (ids, id) in created) ids.Add(id);
            created.Clear();
        }

        Guid New(List<Guid> ids)
        {
            var id = Guid.NewGuid();
            created.Add((ids, id));
            return id;
        }

        Guid Pick(List<Guid> ids) => ids[random.Next(ids.Count)];

        IChange NextChange() => random.Next(16) switch
        {
            0 or 1 or 2 => SetWord(New(words), $"word {commits.Count}"),
            3 or 4 => SetWord(Pick(words), $"text {commits.Count}"),
            5 or 6 => new SetAntonymReferenceChange(Pick(words), Pick(words)),
            7 => DeleteWord(Pick(words)),
            8 or 9 => NewDefinition(Pick(words), $"definition {commits.Count}", "noun", definitionId: New(definitions)),
            10 => NewDefinition(Pick(words), "revived", "verb", definitionId: Pick(definitions)),
            11 => new DeleteChange<Definition>(Pick(definitions)),
            12 => NewExampleChange.FromString(Pick(definitions), $"example {commits.Count}", Guid.NewGuid()),
            13 => TagWord(Pick(words), Pick(tags), Guid.NewGuid()),
            14 => SetTag(random.Next(2) == 0 ? New(tags) : Pick(tags), $"tag {random.Next(20)}"),
            //an id that belongs to another type, which replay skips
            _ => SetTag(Pick(words), "not a tag"),
        };
    }

    private static Commit WithCounter(Commit commit, long counter) => new(commit.Id)
    {
        ClientId = commit.ClientId,
        HybridDateTime = new HybridDateTime(commit.DateTime, counter),
        ChangeEntities = commit.ChangeEntities
    };

    public static TheoryData<int> Seeds(int count) => [.. Enumerable.Range(0, count)];

    [Theory]
    [MemberData(nameof(Seeds), 25)]
    public async Task ARebuildInBatchesEqualsReplayingAllOfHistoryAtOnce(int seed)
    {
        var random = new Random(seed);
        await using var model = NewModel(maxChangesBetweenCheckpoints: random.Next(4) switch { 0 => 1, 1 => 3, 2 => 10, _ => 40 });
        await model.AddCommitsViaSync(RandomHistory(random, 150));
        await ReplayAllAtOnce(model);
        var expected = await Dump(model);

        foreach (var batchChanges in (int[])[1, 7, 60, 100_000])
        {
            await Rebuild(model, batchChanges);
            (await Dump(model)).Should().Be(expected, "batches of {0} changes", batchChanges);
        }

        await model.DataModel.RegenerateSnapshots();
        (await Dump(model)).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Seeds), 10)]
    public async Task ALateCommitAfterARebuildInBatchesGivesTheSameAsAfterOneReplay(int seed)
    {
        var random = new Random(seed);
        await using var model = NewModel(maxChangesBetweenCheckpoints: 5);
        var history = RandomHistory(random, 100);
        await model.AddCommitsViaSync(history);
        var word = history[0].ChangeEntities[0].EntityId;
        var late = BuildCommit(Clients[0], history[random.Next(10, 90)].DateTime.AddMinutes(1), [SetWord(word, "late"), DeleteWord(word)]);
        await using var atOnce = model.ForkDatabase();
        await ReplayAllAtOnce(atOnce);
        await Rebuild(model, batchChanges: 10);

        await model.AddCommitsViaSync([late]);
        await atOnce.AddCommitsViaSync([BuildCopy(late)]);

        (await Dump(model)).Should().Be(await Dump(atOnce));
    }

    [Fact]
    public async Task EachBatchHoldsFewCommitsAndEndsAtACheckpoint()
    {
        await using var model = NewModel(maxChangesBetweenCheckpoints: 10);
        await model.AddCommitsViaSync(Enumerable.Range(0, 300).Select(i => NextCommit(SetWord(Guid.NewGuid(), $"word {i}"))));

        await using var repo = model.CreateRepository();
        var batches = await repo.WholeHistoryInBatches(25).ToArrayAsync(TestContext.Current.CancellationToken);

        batches.Select(b => b.Count).Should().Equal(Enumerable.Repeat(30, 10));
        batches.Should().AllSatisfy(b => b.Max!.IsSnapshotCheckpoint.Should().BeTrue());
    }

    [Fact]
    public async Task ARebuildTracksOneBatchAtATime()
    {
        const int batches = 4;
        await using var model = NewModel(maxChangesBetweenCheckpoints: 100);
        await model.AddCommitsViaSync(Enumerable.Range(0, batches * SnapshotReplay.RebuildBatchChanges / 100)
            .Select(commit => NextCommit(Enumerable.Range(0, 100).Select(i => SetWord(Guid.NewGuid(), $"word {commit} {i}")))));
        var tracked = new List<int>();
        model.DbContext.SavedChanges += (_, _) => tracked.Add(model.DbContext.ChangeTracker.Entries().Count());

        await model.DataModel.RegenerateSnapshots();

        tracked.Should().HaveCount(batches);
        tracked.Should().AllSatisfy(count => count.Should().BeLessThan(SnapshotReplay.RebuildBatchChanges * 3 / 2));
        model.DbContext.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task ALargeFirstDownloadEqualsReplayingAllOfHistoryAtOnce()
    {
        var rebuilt = new RebuiltInterceptor();
        await using var model = NewModel(maxChangesBetweenCheckpoints: 100, rebuilt);
        await using var expected = NewModel(maxChangesBetweenCheckpoints: 100);
        var history = RandomHistory(new Random(1), SnapshotReplay.RebuildBatchChanges);
        history.Sum(c => c.ChangeEntities.Count).Should().BeGreaterThan(SnapshotReplay.RebuildBatchChanges);
        await using (var repo = expected.CreateRepository())
        {
            await repo.AddCommits(history.Select(BuildCopy));
        }

        await model.AddCommitsViaSync(history);

        rebuilt.WordsWhenRebuilt.Should().NotBeNull();
        await using (var repo = expected.CreateRepository())
        {
            await ReplayAllAtOnce(expected, repo, history[0]);
        }

        (await Dump(model)).Should().Be(await Dump(expected));
    }

    [Fact]
    public async Task AuthoringMoreChangesThanABatchIsStillStrict()
    {
        //the batches replay leniently: they would skip the change for an id of another type instead of refusing the commit
        var shared = Guid.NewGuid();
        IChange[] changes =
        [
            .. Enumerable.Range(0, SnapshotReplay.RebuildBatchChanges).Select(i => SetWord(Guid.NewGuid(), $"word {i}")),
            new NewWordChange(shared, "in"),
            NewDefinition(shared, "in", "preposition", definitionId: shared),
        ];

        var act = () => DataModel.AddManyChanges(_localClientId, changes, () => null);

        await act.Should().ThrowAsync<CommitValidationException>();
        (await DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task ProjectedRowsAreWrittenInTheOrderTheirEntitiesWereCreated()
    {
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1);
        var words = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();
        await model.AddCommitsViaSync(words.Select((id, i) => NextCommit(SetWord(id, $"word {i}"))));
        await model.AddCommitsViaSync([NextCommit(SetWord(words[20], "edited later"))]);

        await Rebuild(model, batchChanges: 7);

        var rows = await model.DbContext.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Word" ORDER BY rowid""")
            .ToArrayAsync(TestContext.Current.CancellationToken);
        rows.Should().Equal(words);
    }

    [Fact]
    public async Task AnEntityEditedInTheBatchThatCreatedItKeepsItsPlaceAmongTheRows()
    {
        //every commit is a required checkpoint, so the snapshot the edit supersedes is kept
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1);
        var words = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        await model.AddCommitsViaSync([.. words.Select((id, i) => NextCommit(SetWord(id, $"word {i}"))), NextCommit(SetWord(words[5], "edited"))]);

        await Rebuild(model, batchChanges: 100);

        var rows = await model.DbContext.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Word" ORDER BY rowid""")
            .ToArrayAsync(TestContext.Current.CancellationToken);
        rows.Should().Equal(words);
    }

    [Fact]
    public async Task RowsAsOfACommitInBetweenMayBreakAUniqueIndex()
    {
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1);
        Guid word1 = Guid.NewGuid(), word2 = Guid.NewGuid(), tag = Guid.NewGuid(), wordTag1 = Guid.NewGuid(), wordTag2 = Guid.NewGuid();
        await model.AddCommitsViaSync([
            NextCommit(SetWord(word1, "one"), SetWord(word2, "two"), SetTag(tag, "tag")),
            NextCommit(TagWord(word1, tag, wordTag1), TagWord(word2, tag, wordTag2)),
            //both word tags are on word 1 now
            NextCommit(new ProjectionOrderTests.MoveWordTagChange(wordTag2, word1)),
            NextCommit(new ProjectionOrderTests.MoveWordTagChange(wordTag1, word2)),
        ]);
        var expected = await Dump(model);

        await Rebuild(model, batchChanges: 1);

        (await Dump(model)).Should().Be(expected);
    }

    [Fact]
    public async Task ARebuildThatFailsHalfwayChangesNothing()
    {
        var failAfter = int.MaxValue;
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1);
        await model.AddCommitsViaSync(RandomHistory(new Random(1), 100));
        var before = await Dump(model);
        model.CrdtConfig.BeforeSaveObject = (_, _) => failAfter-- == 0
            ? throw new InvalidOperationException("the app was closed")
            : ValueTask.CompletedTask;

        failAfter = 60;
        var rebuild = () => Rebuild(model, batchChanges: 5);

        await rebuild.Should().ThrowAsync<InvalidOperationException>();
        (await Dump(model)).Should().Be(before);
    }

    [Fact]
    public async Task ARebuildTellsAnInterceptorThatWantsItOnceAndTheOthersInOneBatch()
    {
        var rebuilt = new RebuiltInterceptor();
        var batch = new BatchInterceptor();
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1, rebuilt, batch);
        Guid live = Guid.NewGuid(), deleted = Guid.NewGuid();
        await model.AddCommitsViaSync([NextCommit(SetWord(live, "live")), NextCommit(SetWord(deleted, "deleted")), NextCommit(DeleteWord(deleted))]);
        rebuilt.Batches = 0;
        batch.Changes.Clear();

        await Rebuild(model, batchChanges: 1);

        rebuilt.Batches.Should().Be(0);
        rebuilt.WordsWhenRebuilt.Should().Equal([live]);
        batch.Changes.Should().ContainSingle().Which.Should().BeEquivalentTo([(live, ProjectedChangeKind.Upsert), (deleted, ProjectedChangeKind.Delete)]);
    }

    [Fact]
    public async Task ARebuildTellsTheHandlerOfTheConfig()
    {
        await using var model = NewModel(maxChangesBetweenCheckpoints: 1);
        List<Guid[]> batches = [];
        model.CrdtConfig.OnProjectedEntitiesChanged = batch =>
        {
            batches.Add([.. batch.Changes.Select(c => c.EntityId)]);
            return ValueTask.CompletedTask;
        };
        Guid[] words = [Guid.NewGuid(), Guid.NewGuid()];
        await model.AddCommitsViaSync(words.Select(id => NextCommit(SetWord(id, "word"))));
        batches.Clear();

        await Rebuild(model, batchChanges: 1);

        batches.Should().ContainSingle().Which.Should().BeEquivalentTo(words);
    }

    private static async Task Rebuild(DataModelTestBase model, int batchChanges)
    {
        await using var repo = model.CreateRepository();
        repo.ClearChangeTracker();
        await using var transaction = await repo.BeginTransactionAsync();
        await model.SnapshotReplay.RegenerateAll(repo, batchChanges);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
    }

    private static async Task ReplayAllAtOnce(DataModelTestBase model)
    {
        await using var repo = model.CreateRepository();
        repo.ClearChangeTracker();
        await using var transaction = await repo.BeginTransactionAsync();
        var first = await repo.CurrentCommits().FirstAsync(TestContext.Current.CancellationToken);
        await ReplayAllAtOnce(model, repo, first);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        repo.ClearChangeTracker();
    }

    private static async Task ReplayAllAtOnce(DataModelTestBase model, CrdtRepository repo, Commit first)
    {
        await repo.DeleteSnapshotsAndProjectedTables();
        var (resumeFrom, commits) = await repo.ReplayWindowFrom(first);
        resumeFrom.Should().BeNull();
        var replay = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(EmptySnapshotView.Instance, commits, model.CrdtConfig, NullLogger.Instance);
        await repo.AddSnapshots(replay.Snapshots, replay.CheckpointFlags);
    }

    private static Commit BuildCopy(Commit commit) => new(commit.Id)
    {
        ClientId = commit.ClientId,
        HybridDateTime = commit.HybridDateTime,
        ChangeEntities = [.. commit.ChangeEntities.Select(c => new ChangeEntity<IChange>
        {
            Change = c.Change,
            CommitId = c.CommitId,
            EntityId = c.EntityId,
            Index = c.Index,
            AuthoredModelVersion = c.AuthoredModelVersion
        })]
    };

    /// <summary>every checkpoint flag, snapshot and projected row as stored; a snapshot's random id is replaced by its commit and entity</summary>
    private static async Task<string> Dump(DataModelTestBase model)
    {
        const string snapshotKey = """(SELECT "CommitId" || "EntityId" FROM "Snapshots" s WHERE s."Id" = t."SnapshotId")""";
        var dump = new StringBuilder();
        await Append("Commits", """SELECT "Id", "IsSnapshotCheckpoint" FROM "Commits" ORDER BY "Id" """);
        await Append("Snapshots", """
            SELECT "CommitId", "EntityId", "TypeName", "Entity", "References", "EntityIsDeleted", "IsRoot" FROM "Snapshots" ORDER BY "CommitId", "EntityId"
            """);
        foreach (var table in (string[])["Word", "Definition", "Example", "Tag", "WordTag"])
            await Append(table, $"""SELECT {snapshotKey}, t.* FROM "{table}" t ORDER BY t."Id" """);
        return dump.ToString();

        async Task Append(string name, string sql)
        {
            dump.AppendLine(name);
            await using var command = model.DbContext.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.GetName(i) != ObjectSnapshot.ShadowRefName) dump.Append(reader.GetValue(i)).Append('|');
                }

                dump.AppendLine();
            }
        }
    }

    private sealed class BatchInterceptor : IProjectedEntityInterceptor
    {
        public List<(Guid, ProjectedChangeKind)[]> Changes { get; } = [];

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            Changes.Add([.. batch.Changes.Select(c => (c.EntityId, c.Kind))]);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RebuiltInterceptor : IProjectedTablesRebuiltInterceptor
    {
        public int Batches { get; set; }
        public Guid[]? WordsWhenRebuilt { get; private set; }

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            Batches++;
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnProjectedTablesRebuilt(ICrdtDbContext dbContext)
        {
            WordsWhenRebuilt = await dbContext.Set<Word>().Select(w => w.Id).ToArrayAsync();
        }
    }
}
