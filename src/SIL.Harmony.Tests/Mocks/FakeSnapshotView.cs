using SIL.Harmony.Db;

namespace SIL.Harmony.Tests.Mocks;

/// <summary>an in-memory baseline: one snapshot per entity, no database</summary>
internal sealed class FakeSnapshotView(params ObjectSnapshot[] snapshots) : ISnapshotView
{
    private readonly Dictionary<Guid, ObjectSnapshot> _snapshots = snapshots.ToDictionary(s => s.EntityId);

    public ValueTask<ObjectSnapshot?> GetAsync(Guid entityId) => ValueTask.FromResult(_snapshots.GetValueOrDefault(entityId));

    public IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted, IReadOnlyCollection<string>? typeNames = null) =>
        Where(s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId) && (typeNames is null || typeNames.Contains(s.TypeName)));

    public IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted) =>
        Where(s => (includeDeleted || !s.EntityIsDeleted) && s.TypeName == typeName);

    private IAsyncEnumerable<ObjectSnapshot> Where(Func<ObjectSnapshot, bool> predicate) =>
        _snapshots.Values.Where(predicate).ToAsyncEnumerable();

    public IAsyncEnumerable<ObjectSnapshot> All() => _snapshots.Values.ToAsyncEnumerable();

    public Task PreloadAsync(IReadOnlyCollection<Guid> entityIds) => Task.CompletedTask;

    public Task PreloadAllAsync() => Task.CompletedTask;
}
