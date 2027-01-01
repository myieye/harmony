namespace SIL.Harmony.Tests;

/// <summary>For tests with a time limit: they run after all others, so that those don't slow them down.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class MeasuredAloneCollection
{
    public const string Name = "Measured alone";
}
