using System.Text.Json;

namespace SIL.Harmony.Changes;

/// <summary>
/// The change's type is registered and it was authored at this model version or an older one, so this client should be able
/// to read it. That it can't is a bug or damaged data, not a newer client's change. Skipping it would hide that, and sending
/// it on would stop everybody else.
/// </summary>
public class UnreadableChangeException : JsonException
{
    private UnreadableChangeException(string message, Exception innerException) : base(message, innerException)
    {
    }

    internal static void ThrowIfNotFromNewerVersion(ChangeEntity<IChange> changeEntity, int currentModelVersion)
    {
        if (changeEntity.Change is not OpaqueChange { ReadError: { } readError } change) return;
        if (changeEntity.AuthoredModelVersion > currentModelVersion) return;
        throw new UnreadableChangeException(
            $"Can't read change {change.TypeName} at index {changeEntity.Index} of commit {changeEntity.CommitId}: authored with model version {changeEntity.AuthoredModelVersion}, this app is on {currentModelVersion}",
            readError);
    }
}
