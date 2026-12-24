using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

/// <summary>batches of projected writes whose rows only satisfy their foreign keys once the whole batch is written</summary>
public class ProjectionOrderTests() : DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
    config.ModelVersionBuilder.Add(config.ModelVersionBuilder.Versions[^1].Number + 1, "Projection order tests", v => v
        .Change<MoveDefinitionChange>()
        .Change<MoveWordTagChange>()
        .Change<DeleteChange<WordTag>>())))
{
    /// <summary>moves a definition to another word, which no change of the sample does</summary>
    public class MoveDefinitionChange(Guid entityId, Guid wordId) : EditChange<Definition>(entityId), ISelfNamedType<MoveDefinitionChange>
    {
        public Guid WordId { get; } = wordId;

        public override ValueTask ApplyChange(Definition entity, IChangeContext context)
        {
            //WordId is init-only because the sample never moves a definition
            typeof(Definition).GetProperty(nameof(Definition.WordId))!.SetValue(entity, WordId);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>moves a word's tag to another word, which no change of the sample does</summary>
    public class MoveWordTagChange(Guid entityId, Guid wordId) : EditChange<WordTag>(entityId), ISelfNamedType<MoveWordTagChange>
    {
        public Guid WordId { get; } = wordId;

        public override ValueTask ApplyChange(WordTag entity, IChangeContext context)
        {
            //WordId is init-only because the sample never moves a tag
            typeof(WordTag).GetProperty(nameof(WordTag.WordId))!.SetValue(entity, WordId);
            return ValueTask.CompletedTask;
        }
    }

    private readonly Guid _oldWord = Guid.NewGuid();
    private readonly Guid _newWord = Guid.NewGuid();
    private readonly Guid _definition = Guid.NewGuid();
    private readonly Guid _example = Guid.NewGuid();

    private async Task<Example?> ProjectedExample() =>
        await DbContext.Set<Example>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == _example, TestContext.Current.CancellationToken);

    private async Task<Word?> ProjectedWord(Guid id) =>
        await DbContext.Set<Word>().AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, TestContext.Current.CancellationToken);

    private async Task<Definition?> ProjectedDefinition() =>
        await DbContext.Set<Definition>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == _definition, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowMovedOffAParentTheSameBatchDeletesKeepsItsChildren(bool newParentIsCreatedInTheBatch)
    {
        await WriteNextChange(SetWord(_oldWord, "old"));
        if (!newParentIsCreatedInTheBatch) await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(NewDefinition(_oldWord, "a definition", "noun", definitionId: _definition));
        await WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));

        List<Commit> batch = [];
        if (newParentIsCreatedInTheBatch) batch.Add(NextCommit(SetWord(_newWord, "new")));
        batch.Add(NextCommit(new MoveDefinitionChange(_definition, _newWord)));
        batch.Add(NextCommit(DeleteWord(_oldWord)));
        await AddCommitsViaSync(batch);

        (await ProjectedWord(_oldWord)).Should().BeNull();
        (await ProjectedDefinition())!.WordId.Should().Be(_newWord);
        (await ProjectedExample()).Should().NotBeNull("its definition moved to another word in the batch that deleted the old word");
    }

    /// <summary>WordTag has a unique index over its foreign keys, which the moved tag's new keys only fit once the delete ran</summary>
    [Fact]
    public async Task ARowMovedOffADeletedParentCanTakeAUniqueValueADeleteFreesInTheSameBatch()
    {
        var tag = Guid.NewGuid();
        var movedTag = Guid.NewGuid();
        var deletedTag = Guid.NewGuid();
        await WriteNextChange(SetWord(_oldWord, "old"));
        await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(SetTag(tag, "tag"));
        await WriteNextChange(TagWord(_oldWord, tag, movedTag));
        await WriteNextChange(TagWord(_newWord, tag, deletedTag));

        await AddCommitsViaSync([
            NextCommit(new DeleteChange<WordTag>(deletedTag)),
            NextCommit(new MoveWordTagChange(movedTag, _newWord)),
            NextCommit(DeleteWord(_oldWord)),
        ]);

        var wordTag = (await DbContext.Set<WordTag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().ContainSingle().Subject;
        wordTag.Id.Should().Be(movedTag);
        wordTag.WordId.Should().Be(_newWord);
    }

    /// <summary>no order of upserts can write this</summary>
    [Fact]
    public async Task TwoRowsCanSwapAUniqueValueInTheSameBatch()
    {
        var tag = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await WriteNextChange(SetWord(_oldWord, "old"));
        await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(SetTag(tag, "tag"));
        await WriteNextChange(TagWord(_oldWord, tag, first));
        await WriteNextChange(TagWord(_newWord, tag, second));

        await AddCommitsViaSync([
            NextCommit(new MoveWordTagChange(first, _newWord)),
            NextCommit(new MoveWordTagChange(second, _oldWord)),
        ]);

        var wordTags = await DbContext.Set<WordTag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        wordTags.Select(t => (t.Id, t.WordId)).Should().BeEquivalentTo([(first, _newWord), (second, _oldWord)]);
    }

    /// <summary>tags have a unique text and word tags point at them, so rewriting them must not disturb the word tags</summary>
    [Fact]
    public async Task ReferencedRowsCanRotateAUniqueValueInTheSameBatch()
    {
        Guid[] tags = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        await WriteNextChange(SetWord(_oldWord, "word"));
        await WriteNextChange([SetTag(tags[0], "a"), SetTag(tags[1], "b"), SetTag(tags[2], "c")]);
        await WriteNextChange(tags.Select(tag => TagWord(_oldWord, tag)));

        //through a free text, because SetTagChange deletes a tag whose text another one has at that moment
        await AddCommitsViaSync([
            NextCommit(SetTag(tags[0], "free")),
            NextCommit(SetTag(tags[2], "a")),
            NextCommit(SetTag(tags[1], "c")),
            NextCommit(SetTag(tags[0], "b")),
        ]);

        var projected = await DbContext.Set<Tag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        projected.Select(t => (t.Id, t.Text)).Should().BeEquivalentTo([(tags[0], "b"), (tags[1], "c"), (tags[2], "a")]);
        (await DbContext.Set<WordTag>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(3);
    }

    [Fact]
    public async Task TwoRowsCanSwapAnAlternateKeyInTheSameBatch()
    {
        await using var model = new DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
            config.ObjectTypeListBuilder.ModelConfigurations.Add((builder, _) => builder.Entity<Word>().HasAlternateKey(w => w.Text))));
        await model.WriteNextChange([SetWord(_oldWord, "a"), SetWord(_newWord, "b")]);

        await model.AddCommitsViaSync([model.NextCommit(SetWord(_oldWord, "b"), SetWord(_newWord, "a"))]);

        var words = await model.DbContext.Set<Word>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        words.Select(w => (w.Id, w.Text)).Should().BeEquivalentTo([(_oldWord, "b"), (_newWord, "a")]);
    }

    /// <summary>every projected table has a unique index on SnapshotId, but a new snapshot never takes over another's id</summary>
    [Fact]
    public async Task RowsWithoutUniqueValuesOfTheirOwnAreUpdatedInPlace()
    {
        await WriteNextChange([SetWord(_oldWord, "a"), SetWord(_newWord, "b")]);
        await DbContext.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER NoWordDeletes BEFORE DELETE ON Word BEGIN SELECT RAISE(ABORT, 'a live word was deleted'); END;",
            TestContext.Current.CancellationToken);

        await AddCommitsViaSync([NextCommit(SetWord(_oldWord, "b"), SetWord(_newWord, "a"))]);

        (await ProjectedWord(_oldWord))!.Text.Should().Be("b");
        (await ProjectedWord(_newWord))!.Text.Should().Be("a");
    }

    [Fact]
    public async Task ARowLeftWithoutItsParentRollsBackTheBatch()
    {
        await WriteNextChange(SetWord(_oldWord, "old"));
        await WriteNextChange(SetWord(_newWord, "new"));
        await WriteNextChange(NewDefinition(_newWord, "a definition", "noun", definitionId: _definition));

        //no change of the sample points a row at a word that doesn't exist, so the database is the last check
        Commit[] batch = [
            NextCommit(new MoveDefinitionChange(_definition, Guid.NewGuid())),
            NextCommit(DeleteWord(_oldWord)),
        ];
        var act = () => AddCommitsViaSync(batch);

        await act.Should().ThrowAsync<SqliteException>();
        var batchIds = batch.Select(c => c.Id).ToArray();
        (await DbContext.Commits.AnyAsync(c => batchIds.Contains(c.Id), TestContext.Current.CancellationToken)).Should().BeFalse();
        (await DbContext.Snapshots.AnyAsync(s => batchIds.Contains(s.CommitId), TestContext.Current.CancellationToken)).Should().BeFalse();
        (await ProjectedWord(_oldWord)).Should().NotBeNull();
        (await ProjectedDefinition())!.WordId.Should().Be(_newWord);
    }

    [Fact]
    public async Task TwoNewRowsThatPointAtEachOtherProjectInOneBatch()
    {
        //an empty project replays from nothing, which defers the checks whatever the batch holds
        await WriteNextChange(SetTag(Guid.NewGuid(), "tag"));
        await AddCommitsViaSync([
            NextCommit(SetWord(_oldWord, "hot")),
            NextCommit(SetWord(_newWord, "cold")),
            NextCommit(new SetAntonymReferenceChange(_oldWord, _newWord)),
            NextCommit(new SetAntonymReferenceChange(_newWord, _oldWord)),
        ]);

        (await ProjectedWord(_oldWord))!.AntonymId.Should().Be(_newWord);
        (await ProjectedWord(_newWord))!.AntonymId.Should().Be(_oldWord);
    }

    [Fact]
    public async Task RegenerateEmptiesTablesThatPointAtEachOther()
    {
        var tag = Guid.NewGuid();
        await WriteNextChange(SetWord(_oldWord, "hot"));
        await WriteNextChange(SetWord(_newWord, "cold"));
        await WriteNextChange(new SetAntonymReferenceChange(_oldWord, _newWord));
        await WriteNextChange(new SetAntonymReferenceChange(_newWord, _oldWord));
        await WriteNextChange(NewDefinition(_oldWord, "a definition", "noun", definitionId: _definition));
        await WriteNextChange(NewExampleChange.FromString(_definition, "an example", _example));
        await WriteNextChange(SetTag(tag, "tag"));
        await WriteNextChange(TagWord(_oldWord, tag));

        await DataModel.RegenerateSnapshots();

        (await ProjectedWord(_oldWord))!.AntonymId.Should().Be(_newWord);
        (await ProjectedExample()).Should().NotBeNull();
        (await DbContext.Set<WordTag>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>the reason the deletes run before the upserts</summary>
    [Fact]
    public async Task AUniqueValueFreedByADeleteCanBeReusedInTheSameBatch()
    {
        var oldTag = Guid.NewGuid();
        var newTag = Guid.NewGuid();
        await WriteNextChange(new SetTagChange(oldTag, "tag"));

        await AddCommitsViaSync([
            NextCommit(new DeleteChange<Tag>(oldTag)),
            NextCommit(new SetTagChange(newTag, "tag")),
        ]);

        var tags = await DbContext.Set<Tag>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        tags.Should().ContainSingle().Which.Id.Should().Be(newTag);
    }
}
