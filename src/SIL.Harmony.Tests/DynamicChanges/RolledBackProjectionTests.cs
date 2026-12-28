using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// A commit that arrives late rolls the snapshots back to a checkpoint and replays. An entity the first replay changed
/// and the second one doesn't gets no new snapshot, so its projected row has to be put back from what is left.
/// </summary>
public class RolledBackProjectionTests : DataModelTestBase
{
    private sealed class RecordingInterceptor : IProjectedEntityInterceptor
    {
        public List<(Guid Id, ProjectedChangeKind Kind, string? Note)[]> Batches { get; } = [];

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            Batches.Add([.. batch.Changes.Select(c => (c.EntityId, c.Kind, (c.Entity as Word)?.Note))]);
            return ValueTask.CompletedTask;
        }
    }

    private static readonly RecordingInterceptor Interceptor = new();

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();
    private Commit _noteSet = null!;

    public RolledBackProjectionTests() : base(configure: services =>
    {
        services.AddScoped<IProjectedEntityInterceptor>(_ => Interceptor);
        TestChanges.Register(services);
    })
    {
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(_a, "a"));
        await WriteNextChange(SetWord(_b, "b"));
        await WriteNextChange(SetWord(_c, "c"));
        _noteSet = await WriteNextChange(SetWordNote(_a, "the note"));
    }

    private async Task<Word?> ProjectedWord(Guid id) =>
        await DbContext.Set<Word>().AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, TestContext.Current.CancellationToken);

    private async Task<Definition?> ProjectedDefinition(Guid id) =>
        await DbContext.Set<Definition>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, TestContext.Current.CancellationToken);

    /// <summary>a move of the note that sorts before every other move, and arrives after them</summary>
    private Task LateMoveToB() => AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(1), new MoveNoteChange(_a, _b))]);

    [Fact]
    public async Task AnEntityTheReplayStopsChangingGetsItsProjectedRowBack()
    {
        await WriteNextChange(new MoveNoteChange(_a, _c));
        (await ProjectedWord(_c))!.Note.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(_c))!.Note.Should().BeNull();
        (await ProjectedWord(_c))!.Note.Should().BeNull("the move to b took the note first, so the move to c found none");
        (await ProjectedWord(_b))!.Note.Should().Be("the note");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEntityTheReplayNoLongerCreatesLosesItsProjectedRow()
    {
        var created = Guid.NewGuid();
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true));
        (await ProjectedWord(created))!.Text.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(created)).Should().BeNull();
        (await ProjectedWord(created)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdTheReplayGivesToAnotherTypeLosesItsOldRow(bool withADefinitionOfTheWord)
    {
        var created = Guid.NewGuid();
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true));
        (await ProjectedWord(created))!.Text.Should().Be("the note");
        var definitionOfTheWord = Guid.NewGuid();
        if (withADefinitionOfTheWord) await WriteNextChange(NewDefinition(created, "loses its word", "noun", definitionId: definitionOfTheWord));

        //sorts before the move, so the id is a definition's by the time the move would create a word on it
        await AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(1), NewDefinition(_c, "a definition", "noun", definitionId: created))]);

        (await DataModel.GetLatest<Definition>(created)).Should().NotBeNull();
        (await ProjectedDefinition(created)).Should().NotBeNull();
        (await ProjectedWord(created)).Should().BeNull("the id is a definition's now, and replay created no word on it");
        (await ProjectedDefinition(definitionOfTheWord)).Should().BeNull("there is no such word");
        await this.AssertMatchesRegeneration();
    }

    /// <summary>
    /// Only possible when an app gives one id to two types. The old row goes, so a change that creates a child must not
    /// take the other entity for its parent: that row would break the foreign key, now and in every later sync.
    /// </summary>
    [Fact]
    public async Task AnIdALateCommitGivesToAnotherTypeTakesTheChildrenOfItsOldTypeWithIt()
    {
        var tag = Guid.NewGuid();
        await WriteNextChange(new SetTagChange(tag, "tag"));
        Guid word = Guid.NewGuid(), wordTag = Guid.NewGuid(), definition = Guid.NewGuid(), example = Guid.NewGuid();
        await WriteNextChange(SetWord(word, "a word"));
        await WriteNextChange(new TagWordChange(new WordTag { Id = wordTag, WordId = word, TagId = tag }));
        await WriteNextChange(NewDefinition(_c, "a definition", "noun", definitionId: definition));
        await WriteNextChange(NewExampleChange.FromString(definition, "an example", example));

        await AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(1), new SetTagChange(word, "no word"), new SetTagChange(definition, "no definition"))]);
        //the next sync replays it all again
        await AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(2), new SetTagChange(tag, "renamed"))]);

        (await DataModel.GetLatest<Tag>(word))!.Text.Should().Be("no word");
        (await DataModel.GetLatest<WordTag>(wordTag))!.DeletedAt.Should().NotBeNull();
        (await DataModel.GetLatest<Example>(example))!.DeletedAt.Should().NotBeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ARowUnderAParentTheReplayNoLongerCreatesKeepsItsChildren()
    {
        var created = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var example = Guid.NewGuid();
        await WriteNextChange(NewDefinition(_c, "a definition", "noun", definitionId: definition));
        await WriteNextChange(NewExampleChange.FromString(definition, "an example", example));
        _noteSet = await WriteNextChange(SetWordNote(_a, "another note"));
        //the definition moves to a word this change creates, and its row follows. The replay then removes that word's
        //row, which the definition's row still points at unless the same batch writes it back under its old word
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true, adoptDefinitionId: definition));
        (await ProjectedDefinition(definition))!.WordId.Should().Be(created);

        await LateMoveToB();

        (await ProjectedWord(created)).Should().BeNull();
        (await ProjectedDefinition(definition))!.WordId.Should().Be(_c);
        (await DbContext.Set<Example>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == example, TestContext.Current.CancellationToken))
            .Should().NotBeNull("the replay never touched the example, so nothing would write its row again");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEntityTheReplayNoLongerRevivesLosesItsProjectedRow()
    {
        await WriteNextChange(DeleteWord(_c));
        await WriteNextChange(new MoveNoteChange(_a, _c, createTarget: true));
        (await ProjectedWord(_c))!.Text.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(_c))!.DeletedAt.Should().NotBeNull();
        (await ProjectedWord(_c)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task RestoredAndRemovedRowsAreReportedWithTheRestOfTheBatch()
    {
        var created = Guid.NewGuid();
        await WriteNextChange(new MoveNoteChange(_a, _c));
        await WriteNextChange(new SetWordNoteChange(_a, "second note"));
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true));
        Interceptor.Batches.Clear();

        //takes both notes: the first move leaves a without one, and the second note is set after this
        await AddCommitsViaSync([
            CommitAt(_noteSet.DateTime.AddHours(1), new MoveNoteChange(_a, _b)),
            CommitAt(_noteSet.DateTime.AddDays(2).AddHours(1), new MoveNoteChange(_a, _b)),
        ]);

        Interceptor.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo([
            (_a, ProjectedChangeKind.Upsert, (string?)null),
            (_b, ProjectedChangeKind.Upsert, "second note"),
            (_c, ProjectedChangeKind.Upsert, (string?)null),
            (created, ProjectedChangeKind.Delete, (string?)null),
        ]);
        await this.AssertMatchesRegeneration();
    }
}
