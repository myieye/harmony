using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Config;
using SIL.Harmony.Sample;

namespace SIL.Harmony.Tests.DynamicChanges;

public static class TestChanges
{
    /// <summary>adds a model version listing the change types these tests author; what they emit needs no listing</summary>
    public static void Register(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
            config.ModelVersionBuilder.AddNext("Dynamic change tests", v => v
                .Change<CascadeChange>()
                .Change<MoveNoteChange>()
                .Change<MoveDefinitionChange>()));
    }

    /// <summary>appends a version after whatever the sample has, so a test doesn't break when the sample gains one</summary>
    public static ModelVersionBuilder AddNext(this ModelVersionBuilder builder, string name, Action<ModelVersionChanges> changes) =>
        builder.Add(builder.Versions[^1].Number + 1, name, changes);

    /// <summary>makes the config the sample as it was at model version 0, for a test that adds its own versions 1 and up</summary>
    public static ModelVersionBuilder SampleAtVersionZero(this HarmonyConfig config)
    {
        config.Reactions.Clear();
        config.ModelVersionBuilder.Clear();
        return config.ModelVersionBuilder.Add(0, "Before model versions", CrdtSampleKernel.VersionZero);
    }
}
