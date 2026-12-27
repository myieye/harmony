namespace SIL.Harmony;

/// <summary>A change that this version leaves out of the model, because a newer one wrote it</summary>
/// <param name="ChangeType">the change's <c>$type</c></param>
/// <param name="Reason">why it can't be read or applied, null when its type isn't registered</param>
public sealed record SkippedChange(string ChangeType, Guid CommitId, int Index, int AuthoredModelVersion, Exception? Reason);
