using System.Runtime.CompilerServices;
using Argon;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample;

namespace SIL.Harmony.Tests;

public class ModuleInit
{
    [ModuleInitializer]
    public static void Initialize()
    {
        var services = new ServiceCollection()
            .AddCrdtDataSample(":memory:")
            .BuildServiceProvider();
        var model = services.GetRequiredService<SampleDbContext>().Model;
        VerifyEntityFramework.Initialize(model);
        VerifierSettings.AddExtraSettings(s =>
        {
            s.TypeNameHandling = TypeNameHandling.Objects;
        });
        //the sample's latest model version, which grows whenever the sample gains a feature; tests that care assert it directly
        VerifierSettings.IgnoreMember<ChangeEntity<IChange>>(c => c.AuthoredModelVersion);
        VerifyDiffPlex.Initialize();
    }
}
