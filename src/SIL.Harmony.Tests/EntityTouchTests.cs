using Microsoft.EntityFrameworkCore;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

public class EntityTouchTests : DataModelTestBase
{
    private Task<EntityTouch[]> Touches(Guid? commitId = null)
    {
        IQueryable<EntityTouch> query = DbContext.Set<EntityTouch>().AsNoTracking();
        if (commitId is not null) query = query.Where(t => t.CommitId == commitId);
        return query.OrderBy(t => t.ChangeIndex).ThenBy(t => t.EntityId).ToArrayAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EachChangeRecordsATouchWithItsIndex()
    {
        var word1 = Guid.NewGuid();
        var word2 = Guid.NewGuid();
        var commit = await WriteNextChange([new NewWordChange(word1, "one"), new NewWordChange(word2, "two")]);

        var touches = await Touches(commit.Id);
        touches.Should().BeEquivalentTo([
            new { EntityId = word1, ChangeIndex = 0, EntityIsDeleted = false, References = Array.Empty<Guid>() },
            new { EntityId = word2, ChangeIndex = 1, EntityIsDeleted = false, References = Array.Empty<Guid>() },
        ]);
    }

    [Fact]
    public async Task CascadeTouchesCarryTheCausingChangeIndex()
    {
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        await WriteNextChange(new NewWordChange(wordId, "word"));
        await WriteNextChange(new NewDefinitionChange(definitionId) { Text = "def", PartOfSpeech = "noun", Order = 1, WordId = wordId });

        var commit = await WriteNextChange([new SetWordNoteChange(wordId, "note"), new DeleteChange<Word>(wordId)]);

        var touches = await Touches(commit.Id);
        touches.Select(t => (t.EntityId, t.ChangeIndex, t.EntityIsDeleted, t.References)).Should().BeEquivalentTo([
            (wordId, 0, false, Array.Empty<Guid>()),
            (wordId, 1, true, Array.Empty<Guid>()),
            (definitionId, 1, true, new[] { wordId }),
        ]);
        // the cascade is only in the ledger: no change names the definition
        commit.ChangeEntities.Should().NotContain(c => c.EntityId == definitionId);
    }

    [Fact]
    public async Task BackdatedCommitTrimsAndReplaysWithoutDuplicates()
    {
        var wordId = Guid.NewGuid();
        var first = await WriteNextChange(new NewWordChange(wordId, "first"));
        var second = await WriteNextChange(new SetWordNoteChange(wordId, "second"));
        var third = await WriteNextChange(new SetWordNoteChange(wordId, "third"));

        var backdated = await WriteChangeBefore(second, new SetWordNoteChange(wordId, "backdated"));

        var touches = await Touches();
        touches.Select(t => t.CommitId).Should().BeEquivalentTo([first.Id, backdated.Id, second.Id, third.Id]);
    }

    [Fact]
    public async Task EntityHistoryListsEveryTouchInOrderIncludingCascades()
    {
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var created = await WriteNextChange(new NewWordChange(wordId, "word"));
        var defined = await WriteNextChange(new NewDefinitionChange(definitionId) { Text = "def", PartOfSpeech = "noun", Order = 1, WordId = wordId });
        var noted = await WriteNextChange(new SetWordNoteChange(wordId, "note"));
        var deleted = await WriteNextChange(new DeleteChange<Word>(wordId));
        var backdated = await WriteChangeBefore(noted, new SetWordNoteChange(wordId, "earlier note"));

        var wordHistory = await DataModel.GetEntityHistory(wordId).ToArrayAsync();
        wordHistory.Select(h => (h.Commit.Id, h.IsCascade, h.Touch.EntityIsDeleted)).Should().Equal([
            (created.Id, false, false),
            (backdated.Id, false, false),
            (noted.Id, false, false),
            (deleted.Id, false, true),
        ]);

        var definitionHistory = await DataModel.GetEntityHistory(definitionId).ToArrayAsync();
        definitionHistory.Select(h => (h.Commit.Id, h.Change.EntityId, h.IsCascade, h.Touch.EntityIsDeleted)).Should().Equal([
            (defined.Id, definitionId, false, false),
            (deleted.Id, wordId, true, true),
        ]);
    }

    [Fact]
    public async Task GetBeforeCommitUsesTheSnapshotAtThePreviousTouch()
    {
        var wordId = Guid.NewGuid();
        await WriteNextChange(new NewWordChange(wordId, "word"));
        await WriteNextChange(new SetWordNoteChange(wordId, "first"));
        var second = await WriteNextChange(new SetWordNoteChange(wordId, "second"));
        for (var i = 0; i < 20; i++) await WriteNextChange(new NewWordChange(Guid.NewGuid(), $"other {i}"));

        var before = await DataModel.GetBeforeCommit<Word>(second.Id, wordId);
        var at = await DataModel.GetAtCommit<Word>(second.Id, wordId);

        before!.Note.Should().Be("first");
        at.Note.Should().Be("second");
    }

    [Fact]
    public async Task GetAtCommitReplaysWhenTheTouchSnapshotWasPruned()
    {
        var wordId = Guid.NewGuid();
        var created = await WriteNextChange(new NewWordChange(wordId, "word"), add: false);
        var middle = await WriteNextChange(new SetWordNoteChange(wordId, "middle"), add: false);
        var last = await WriteNextChange(new SetWordNoteChange(wordId, "last"), add: false);
        await AddCommitsViaSync([created, middle, last]);
        (await DbContext.Snapshots.AnyAsync(s => s.CommitId == middle.Id, TestContext.Current.CancellationToken))
            .Should().BeFalse("the batch keeps only the snapshots the checkpoint policy needs");

        var word = await DataModel.GetAtCommit<Word>(middle.Id, wordId);

        word.Note.Should().Be("middle");
    }

    [Fact]
    public async Task GetBeforeCommitIsNullForAnEntityNotYetCreated()
    {
        var wordId = Guid.NewGuid();
        await WriteNextChange(new NewWordChange(Guid.NewGuid(), "other"));
        var created = await WriteNextChange(new NewWordChange(wordId, "word"));

        (await DataModel.GetBeforeCommit<Word>(created.Id, wordId)).Should().BeNull();
    }

    [Fact]
    public async Task RegenerateSnapshotsRebuildsTheSameLedger()
    {
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        await WriteNextChange(new NewWordChange(wordId, "word"));
        await WriteNextChange(new NewDefinitionChange(definitionId) { Text = "def", PartOfSpeech = "noun", Order = 1, WordId = wordId });
        await WriteNextChange(new DeleteChange<Word>(wordId));
        var before = await Touches();
        before.Should().HaveCount(4);

        await DataModel.RegenerateSnapshots();

        var after = await Touches();
        after.Should().BeEquivalentTo(before, o => o.Excluding(t => t.Commit));
    }
}
