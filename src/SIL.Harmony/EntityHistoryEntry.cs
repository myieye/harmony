using SIL.Harmony.Changes;
using SIL.Harmony.Db;

namespace SIL.Harmony;

/// <param name="Change">the change that caused the touch; for a cascade it names a different entity</param>
public record EntityHistoryEntry(EntityTouch Touch, ChangeEntity<IChange> Change)
{
    public Commit Commit => Touch.Commit;
    public bool IsCascade => Change.EntityId != Touch.EntityId;
}
