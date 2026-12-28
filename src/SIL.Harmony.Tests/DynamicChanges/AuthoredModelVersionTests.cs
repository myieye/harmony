using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>a reaction that answers a delete by an app that is too old to know better: it brings the word back</summary>
public class AuthoredModelVersionTests() : DataModelTestBase(configure: services =>
{
    TestChanges.Register(services);
    services.Configure<HarmonyConfig>(config => config.Reactions
        .On<Word>("answer-delete", order: 210, (before, after, context) =>
        {
            if (before is { DeletedAt: null } && after.DeletedAt is not null) context.Emit(new AnswerDeleteChange(after.Id));
            return ValueTask.CompletedTask;
        }));
})
{
    private readonly Guid _word = Guid.NewGuid();

    private class AnswerDeleteChange(Guid entityId) : EditChange<Word>(entityId)
    {
        public override ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            entity.Note = $"deleted by version {context.AuthoredModelVersion()}";
            if (context.AuthoredModelVersion() == 1) entity.DeletedAt = null;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AReactionKnowsWhichVersionAuthoredTheChange(int version, bool isDeleted)
    {
        await WriteNextChange(SetWord(_word, "word"));
        var delete = BuildCommit(Guid.NewGuid(), NextDate(), [DeleteWord(_word)]);
        foreach (var change in delete.ChangeEntities) change.AuthoredModelVersion = version;

        await AddCommitsViaSync([delete]);

        await ShouldBe(isDeleted, version);
    }

    [Fact]
    public async Task AChangeAuthoredHereHasTheCurrentVersion()
    {
        await WriteNextChange(SetWord(_word, "word"));

        await WriteNextChange(DeleteWord(_word));

        await ShouldBe(isDeleted: true, HarmonyConfig.CurrentModelVersion);
    }

    private async Task ShouldBe(bool isDeleted, int version)
    {
        var word = (await DataModel.GetLatest<Word>(_word))!;
        word.DeletedAt.HasValue.Should().Be(isDeleted);
        word.Note.Should().Be($"deleted by version {version}");
        await this.AssertMatchesRegeneration();
    }
}
