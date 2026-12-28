using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>a reaction that writes the property it reacts to: it can tell a note somebody wrote from the one it emitted</summary>
public class IsDynamicTests() : DataModelTestBase(configure: services =>
{
    TestChanges.Register(services);
    services.Configure<HarmonyConfig>(config => config.Reactions.On<Word>("mark-written-notes", order: 200, (before, after, context) =>
    {
        if (before?.Note != after.Note && !context.IsDynamic()) context.Emit(new SetWordNoteChange(after.Id, after.Note + " (written)"));
        return ValueTask.CompletedTask;
    }));
})
{
    [Fact]
    public async Task OnlyTheAuthoredChangeIsNotDynamic()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        await WriteNextChange([SetWord(a, "a"), SetWord(b, "b")]);

        //the second change of a commit is authored again, after the dynamic ones of the first
        await WriteNextChange([new CascadeChange(a, "one", [Step.Append(b, "emitted")]), new CascadeChange(b, " two", [])]);

        (await DataModel.GetLatest<Word>(a))!.Note.Should().Be("one (written)");
        (await DataModel.GetLatest<Word>(b))!.Note.Should().Be("emitted two (written)");
        await this.AssertMatchesRegeneration();
    }
}
