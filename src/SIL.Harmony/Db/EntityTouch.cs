using System.Diagnostics.CodeAnalysis;

namespace SIL.Harmony.Db;

/// <summary>
/// One row per entity per change that affected it, including cascade touches from a delete that no
/// <see cref="ChangeEntity{TChange}"/> names. Unlike snapshots, rows are never thinned out, only replayed on rewind.
/// </summary>
public class EntityTouch
{
    protected EntityTouch()
    {
    }

    [SetsRequiredMembers]
    public EntityTouch(ObjectSnapshot snapshot, int changeIndex)
    {
        EntityId = snapshot.EntityId;
        CommitId = snapshot.CommitId;
        Commit = snapshot.Commit;
        ChangeIndex = changeIndex;
        References = snapshot.References;
        EntityIsDeleted = snapshot.EntityIsDeleted;
    }

    public required Guid EntityId { get; init; }
    public required Guid CommitId { get; init; }
    public required Commit Commit { get; init; }
    /// <summary>index of the change that caused the touch; for a cascade, the causing change</summary>
    public required int ChangeIndex { get; init; }
    public required Guid[] References { get; init; }
    public required bool EntityIsDeleted { get; init; }
}
