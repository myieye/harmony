namespace SIL.Harmony.Db;

public enum ProjectedChangeKind
{
    Upsert,
    Delete
}

public interface IProjectedEntityInterceptor
{
    ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch);
}

/// <summary>
/// For an interceptor that can read what it needs from the projected tables after all of them were rebuilt. Otherwise
/// it gets a batch with every entity in the database, which has to be in memory at once.
/// </summary>
public interface IProjectedTablesRebuiltInterceptor : IProjectedEntityInterceptor
{
    /// <summary>
    /// Called inside the rebuild's transaction, instead of
    /// <see cref="IProjectedEntityInterceptor.OnProjectedEntitiesChanged"/>
    /// </summary>
    ValueTask OnProjectedTablesRebuilt(ICrdtDbContext dbContext);
}

public sealed class ProjectedEntityBatch
{
    public required ICrdtDbContext DbContext { get; init; }
    /// <summary>
    /// One change per projected row. An id that an out-of-order commit gave to another type has two: a delete of its
    /// row of the old type and an upsert of its row of the new one.
    /// </summary>
    public required IReadOnlyList<ProjectedEntityChange> Changes { get; init; }
}

public sealed class ProjectedEntityChange
{
    public required object Entity { get; init; }
    public required Guid EntityId { get; init; }
    public required Type ClrType { get; init; }
    public required ProjectedChangeKind Kind { get; init; }
    public required ObjectSnapshot Snapshot { get; init; }

    /// <summary>
    /// The state the projected tables held before this batch, even when an out-of-order commit made the replay resume
    /// from an earlier checkpoint. Null when the entity didn't exist, was deleted, or was another type.
    /// Always null when the batch replays all of history (e.g. a regenerate), which first empties the projected tables;
    /// an entity that replay no longer produces gets no change at all.
    /// Like <see cref="Entity"/>, this is the snapshot's copy: read its own scalar and foreign-key properties,
    /// not its navigation properties, which can hold stale copies of related entities.
    /// </summary>
    public object? Previous { get; init; }
}
