namespace SIL.Harmony.Core;

public interface IChangeContext
{
    public CommitBase Commit { get; }
    ValueTask<IObjectSnapshot?> GetSnapshot(Guid entityId);
    /// <returns>null when the entity never existed, or the id belongs to an entity of another type</returns>
    public async ValueTask<T?> GetCurrent<T>(Guid entityId) where T : class
    {
        var snapshot = await GetSnapshot(entityId);
        if (snapshot is null) return null;
        return snapshot.Entity.DbObject as T;
    }

    public async ValueTask<bool> IsObjectDeleted(Guid entityId) => (await GetSnapshot(entityId))?.EntityIsDeleted ?? true;
    internal IObjectBase Adapt(object obj) => throw new NotImplementedException(); /* allow mocking IChangeContext */
    IAsyncEnumerable<object> GetObjectsReferencing(Guid entityId, bool includeDeleted = false);
    /// <summary>
    /// Only the objects of these types, in the same order. Prefer it to filtering what the other one returns when they are few:
    /// that one goes through every snapshot, this one only through those of these types.
    /// </summary>
    IAsyncEnumerable<object> GetObjectsReferencing(Guid entityId, IReadOnlyCollection<string> jsonTypeNames, bool includeDeleted = false) =>
        GetObjectsReferencing(entityId, includeDeleted).Where(o => jsonTypeNames.Contains((o as IObjectBase ?? Adapt(o)).GetObjectTypeName()));
    /// <summary>The objects that return this key from <see cref="IObjectBase.GetLookupKeys"/>, ordered by id</summary>
    IAsyncEnumerable<object> GetObjectsWithKey(string key, bool includeDeleted = false) => GetObjectsReferencing(LookupKey.ToId(key), includeDeleted);
    /// <inheritdoc cref="GetObjectsReferencing(Guid, IReadOnlyCollection{string}, bool)"/>
    IAsyncEnumerable<object> GetObjectsWithKey(string key, IReadOnlyCollection<string> jsonTypeNames, bool includeDeleted = false) =>
        GetObjectsReferencing(LookupKey.ToId(key), jsonTypeNames, includeDeleted);
    IAsyncEnumerable<T> GetObjectsOfType<T>(string jsonTypeName, bool includeDeleted = false) where T : class;
}
