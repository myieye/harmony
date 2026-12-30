using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

public class SnapshotViewTests : DataModelTestBase
{
    [Fact]
    public async Task WhereReferences_SkipsAnEntityWhoseOlderSnapshotHadTheReference()
    {
        var oldAntonym = Guid.NewGuid();
        var newAntonym = Guid.NewGuid();
        var wordId = Guid.NewGuid();
        await WriteNextChange(SetWord(oldAntonym, "hot"));
        await WriteNextChange(SetWord(newAntonym, "warm"));
        await WriteNextChange(SetWord(wordId, "cold"));
        await WriteNextChange(new SetAntonymReferenceChange(wordId, oldAntonym));
        await WriteNextChange(new SetAntonymReferenceChange(wordId, newAntonym));
        (await DbContext.Snapshots.AnyAsync(s => s.EntityId == wordId && s.References.Contains(oldAntonym),
            TestContext.Current.CancellationToken)).Should().BeTrue("the older snapshot is what makes this test meaningful");

        await using var repo = CreateRepository();
        var view = repo.CurrentSnapshotView();

        (await view.WhereReferences(oldAntonym, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().BeEmpty();
        (await view.WhereReferences(newAntonym, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken))
            .Select(s => s.EntityId).Should().Equal(wordId);
    }

    [Fact]
    public async Task WhereReferences_SkipsDeletedUnlessIncluded()
    {
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        await WriteNextChange(SetWord(wordId, "word"));
        await WriteNextChange(NewDefinition(wordId, "definition", "noun", definitionId: definitionId));
        await WriteNextChange(new DeleteChange<Definition>(definitionId));

        await using var repo = CreateRepository();
        var view = repo.CurrentSnapshotView();

        (await view.WhereReferences(wordId, includeDeleted: false).ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().BeEmpty();
        (await view.WhereReferences(wordId, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken))
            .Select(s => s.EntityId).Should().Equal(definitionId);
    }

    /// <summary>before and after the view has made its index</summary>
    [Fact]
    public async Task WhereReferences_OfTypes_FindsWhatFilteringAllOfThemDoes()
    {
        Guid word = Guid.NewGuid(), antonym = Guid.NewGuid(), definition = Guid.NewGuid(), deletedDefinition = Guid.NewGuid(), formerAntonym = Guid.NewGuid();
        await WriteNextChange([SetWord(word, "hot"), SetWord(antonym, "cold"), SetWord(formerAntonym, "warm")]);
        await WriteNextChange([
            new SetAntonymReferenceChange(antonym, word), new SetAntonymReferenceChange(formerAntonym, word),
            NewDefinition(word, "definition", "noun", definitionId: definition), NewDefinition(word, "deleted", "noun", definitionId: deletedDefinition)
        ]);
        await WriteNextChange([new SetAntonymReferenceChange(formerAntonym, antonym), new DeleteChange<Definition>(deletedDefinition)]);

        var view = new DbSnapshotView(DbContext, null);
        for (var i = 0; i < DbSnapshotView.LookupsBeforeIndexing / 3; i++)
        {
            (await Ids(view.WhereReferences(word, includeDeleted: false, [nameof(Word)]))).Should().Equal(antonym);
            (await Ids(view.WhereReferences(word, includeDeleted: false, [nameof(Definition), nameof(Tag)]))).Should().Equal(definition);
            (await Ids(view.WhereReferences(word, includeDeleted: true, [nameof(Definition)]))).Should().BeEquivalentTo([definition, deletedDefinition]);
            (await Ids(view.WhereReferences(word, includeDeleted: false, [nameof(Word), nameof(Definition)]))).Should().BeEquivalentTo([antonym, definition]);
            (await Ids(view.WhereReferences(word, includeDeleted: true, [nameof(Tag)]))).Should().BeEmpty();
        }

        static async Task<Guid[]> Ids(IAsyncEnumerable<ObjectSnapshot> snapshots) =>
            await snapshots.Select(s => s.EntityId).ToArrayAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>a view that is asked often makes an index, also of snapshots that a later one superseded or that are after the view's commit</summary>
    [Fact]
    public async Task ManyLookupsFindWhatTheFirstOneDid()
    {
        Guid hot = Guid.NewGuid(), warm = Guid.NewGuid(), cold = Guid.NewGuid(), cool = Guid.NewGuid();
        await WriteNextChange([SetWord(hot, "hot"), SetWord(warm, "warm"), SetWord(cold, "cold"), SetWord(cool, "cool")]);
        await WriteNextChange([new SetAntonymReferenceChange(cold, hot), new SetAntonymReferenceChange(cool, hot)]);
        await WriteNextChange(new SetAntonymReferenceChange(cold, warm));
        var viewedAt = await WriteNextChange(DeleteWord(cool));
        await WriteNextChange(new SetAntonymReferenceChange(cold, hot));

        var view = new DbSnapshotView(DbContext, viewedAt);
        for (var i = 0; i < DbSnapshotView.LookupsBeforeIndexing + 5; i++)
        {
            (await Ids(view.WhereReferences(hot, includeDeleted: false))).Should().BeEmpty();
            (await Ids(view.WhereReferences(hot, includeDeleted: true))).Should().Equal(cool);
            (await Ids(view.WhereReferences(warm, includeDeleted: false))).Should().Equal(cold);
            (await Ids(view.WhereReferences(cold, includeDeleted: true))).Should().BeEmpty();
            (await Ids(view.WhereTypeName(nameof(Word), includeDeleted: false))).Should().BeEquivalentTo([hot, warm, cold]);
        }

        static async Task<Guid[]> Ids(IAsyncEnumerable<ObjectSnapshot> snapshots) =>
            await snapshots.Select(s => s.EntityId).ToArrayAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>by time, then counter, then id, like everywhere else</summary>
    [Fact]
    public async Task AView_HasWhatIsBeforeItsCommitInCommitOrder()
    {
        await using var client = new DataModelTestBase(configure: services =>
            services.Configure<HarmonyConfig>(config => config.MaxChangesBetweenSnapshotCheckpoints = 1));
        var editedByAll = Guid.NewGuid();
        var time = NextDate();
        (DateTimeOffset Time, long Counter)[] times =
        [
            (time, 0), (time, 0), (time, 0), (time, 2), (time, 9), (time, 10), (time, 10), (time, 10), (time, 100),
            (time.AddMilliseconds(500), 0), (time.AddSeconds(1), 0), (time.AddSeconds(1), 1)
        ];
        Commit[] commits = [.. times.Select((t, i) =>
        {
            var commit = CommitAt(t.Time, SetWord(editedByAll, $"{i}"), SetWord(Guid.NewGuid(), "only in this commit"));
            return new Commit(commit.Id) { ClientId = commit.ClientId, HybridDateTime = new HybridDateTime(t.Time, t.Counter), ChangeEntities = commit.ChangeEntities };
        }).Order()];
        await client.AddCommitsViaSync(commits);

        await using var repo = client.CreateRepository();
        foreach (var commit in commits)
        {
            var checkpoint = await repo.FindCheckpointAtOrBefore(commit);
            checkpoint!.Commit.Id.Should().Be(commit.Id);
            var commitsUpToHere = commits.TakeWhile(c => c != commit).Append(commit).ToArray();
            var view = repo.SnapshotViewAsOf(checkpoint);

            //one by one, then all at once
            (await view.GetAsync(editedByAll))!.CommitId.Should().Be(commit.Id);
            var all = await view.All().ToArrayAsync(TestContext.Current.CancellationToken);
            all.Single(s => s.EntityId == editedByAll).CommitId.Should().Be(commit.Id);
            all.Where(s => s.EntityId != editedByAll).Select(s => s.CommitId).Should().BeEquivalentTo(commitsUpToHere.Select(c => c.Id));
        }

        (await repo.CurrentSnapshotView().All().SingleAsync(s => s.EntityId == editedByAll, TestContext.Current.CancellationToken))
            .CommitId.Should().Be(commits[^1].Id);
    }

    [Fact]
    public async Task WhereTypeName_ReturnsOnlyThatType()
    {
        var tagId = Guid.NewGuid();
        var deletedTagId = Guid.NewGuid();
        await WriteNextChange(SetWord(Guid.NewGuid(), "word"));
        await WriteNextChange(SetTag(tagId, "tag"));
        await WriteNextChange(SetTag(deletedTagId, "deleted tag"));
        await WriteNextChange(DeleteTag(deletedTagId));

        await using var repo = CreateRepository();
        var view = repo.CurrentSnapshotView();

        (await view.WhereTypeName("Tag", includeDeleted: false).ToArrayAsync(TestContext.Current.CancellationToken))
            .Select(s => s.EntityId).Should().Equal(tagId);
        (await view.WhereTypeName("Tag", includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken))
            .Select(s => s.EntityId).Should().BeEquivalentTo([tagId, deletedTagId]);
    }

    [Fact]
    public async Task PreloadAsync_FindsTheNewestSnapshotOfEachEntity()
    {
        var wordId = Guid.NewGuid();
        var otherWordId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        await WriteNextChange(SetWord(wordId, "first"));
        await WriteNextChange(SetWord(wordId, "second"));
        await WriteNextChange(SetWord(otherWordId, "other"));

        await using var repo = CreateRepository();
        var view = repo.CurrentSnapshotView();
        await view.PreloadAsync([wordId, otherWordId, missingId]);

        //PreloadAsync caches misses as null, so a broken id filter shows up here as a missing entity, not as a query
        ((Word)(await view.GetAsync(wordId))!.Entity.DbObject).Text.Should().Be("second");
        (await view.GetAsync(otherWordId)).Should().NotBeNull();
        (await view.GetAsync(missingId)).Should().BeNull();
    }
}
