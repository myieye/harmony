using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace SIL.Harmony.Db;

internal interface ISnapshotView
{
    ValueTask<ObjectSnapshot?> GetAsync(Guid entityId);
    /// <summary>every entity's snapshot; enumerating it preloads the whole view</summary>
    IAsyncEnumerable<ObjectSnapshot> All();
    /// <summary>fetches these entities in one query so later <see cref="GetAsync"/> calls don't each hit the database</summary>
    Task PreloadAsync(IReadOnlyCollection<Guid> entityIds);
    /// <summary>fetches every entity in one query, so every later read is a cache hit</summary>
    Task PreloadAllAsync();

    /// <summary>snapshots whose entity holds a reference to <paramref name="entityId"/></summary>
    /// <param name="typeNames">
    /// only entities of these types, which are much faster to find when they are a small part of the snapshots. Null is every type
    /// </param>
    IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted, IReadOnlyCollection<string>? typeNames = null);

    /// <param name="typeName">the type's JSON name, as stored in <see cref="ObjectSnapshot.TypeName"/></param>
    IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted);
}

/// <summary>
/// Narrows <see cref="DbSnapshotView.CurrentSnapshotsQuery"/> before it picks each entity's newest snapshot. That
/// grouping is the expensive part, and SQLite won't push an outer filter into it.
/// </summary>
internal sealed class CandidateFilter
{
    private const string ValuePlaceholder = DbSnapshotView.CandidateValuePlaceholder;

    /// <summary>keeps whole entities by "s"."EntityId", with <see cref="DbSnapshotView.CandidateValuePlaceholder"/> for <see cref="Value"/></summary>
    public string Sql { get; }
    public object Value { get; }
    /// <summary>bound to <see cref="DbSnapshotView.CandidateTypeNamesPlaceholder"/>, null without one</summary>
    public string[]? TypeNames { get; }

    /// <param name="entityIdsSql">
    /// A subquery of entity ids. Whole entities only: a condition on single snapshot rows would make the grouping pick
    /// the newest matching row instead of the newest snapshot.
    /// </param>
    private CandidateFilter(string entityIdsSql, object value, string[]? typeNames = null)
    {
        Sql = $"\"s\".\"EntityId\" IN ({entityIdsSql})";
        Value = value;
        TypeNames = typeNames;
    }

    /// <summary>
    /// Entities with any snapshot whose references contain the id. The JSON array holds each id as EF writes a Guid,
    /// which is how EF binds the parameter, so the text match finds every snapshot json_each would.
    /// </summary>
    /// <param name="typeNames">
    /// the snapshot that matters has both the type and the reference, so an entity can't get lost by asking for both at once
    /// </param>
    public static CandidateFilter References(Guid entityId, IReadOnlyCollection<string>? typeNames = null)
    {
        const string hasReference = $"instr(\"References\", {ValuePlaceholder}) > 0";
        return typeNames is null
            ? AnySnapshot(hasReference, entityId)
            : AnySnapshot($"\"TypeName\" IN (SELECT \"value\" FROM json_each({DbSnapshotView.CandidateTypeNamesPlaceholder})) AND {hasReference}",
                entityId, [.. typeNames]);
    }

    public static CandidateFilter TypeName(string typeName) => AnySnapshot($"\"TypeName\" = {ValuePlaceholder}", typeName);

    //bound as one JSON parameter; EF 10+ would otherwise emit one parameter per id and overflow SQLite's limit
    public static CandidateFilter EntityIds(IReadOnlyCollection<Guid> entityIds) =>
        new($"SELECT \"value\" FROM json_each({ValuePlaceholder})", entityIds.ToArray());

    private static CandidateFilter AnySnapshot(string snapshotCondition, object value, string[]? typeNames = null) =>
        new($"SELECT \"EntityId\" FROM \"Snapshots\" WHERE {snapshotCondition}", value, typeNames);
}

/// <summary>the view before the first commit</summary>
internal sealed class EmptySnapshotView : ISnapshotView
{
    public static readonly EmptySnapshotView Instance = new();

    private EmptySnapshotView()
    {
    }

    public ValueTask<ObjectSnapshot?> GetAsync(Guid entityId) => ValueTask.FromResult<ObjectSnapshot?>(null);

    public IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted, IReadOnlyCollection<string>? typeNames = null) =>
        AsyncEnumerable.Empty<ObjectSnapshot>();

    public IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted) => AsyncEnumerable.Empty<ObjectSnapshot>();

    public IAsyncEnumerable<ObjectSnapshot> All() => AsyncEnumerable.Empty<ObjectSnapshot>();

    public Task PreloadAsync(IReadOnlyCollection<Guid> entityIds) => Task.CompletedTask;

    public Task PreloadAllAsync() => Task.CompletedTask;
}

/// <summary>
/// Finds the entities that reference an id or are of a type, without going through every snapshot. Entries are never
/// removed, so the result can hold entities whose newest snapshot no longer matches.
/// </summary>
internal sealed class SnapshotIndex
{
    private readonly Dictionary<Guid, HashSet<Guid>> _byReference = [];
    private readonly Dictionary<string, HashSet<Guid>> _byTypeName = [];

    public void Add(ObjectSnapshot snapshot) => Add(snapshot.EntityId, snapshot.TypeName, snapshot.References);

    public void Add(Guid entityId, string typeName, IEnumerable<Guid> references)
    {
        foreach (var reference in references) Add(_byReference, reference, entityId);
        Add(_byTypeName, typeName, entityId);
    }

    public IReadOnlyCollection<Guid> Referencing(Guid entityId) => _byReference.GetValueOrDefault(entityId) ?? [];

    public IReadOnlyCollection<Guid> OfType(string typeName) => _byTypeName.GetValueOrDefault(typeName) ?? [];

    private static void Add<TKey>(Dictionary<TKey, HashSet<Guid>> index, TKey key, Guid entityId) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var entityIds)) index[key] = entityIds = [];
        entityIds.Add(entityId);
    }
}

/// <param name="upToInclusive">null means the current table</param>
/// <param name="index">
/// has every snapshot in the table, so finding references doesn't read the whole table, which is too slow for the
/// thousands of lookups a rebuild makes. Without one the view makes its own once it has done
/// <see cref="LookupsBeforeIndexing"/> lookups: reactions look up references for every entity a sync changes
/// </param>
internal sealed class DbSnapshotView(ICrdtDbContext dbContext, Commit? upToInclusive, SnapshotIndex? index = null) : ISnapshotView
{
    /// <summary>a null value is an entity known to have no snapshot</summary>
    private readonly Dictionary<Guid, ObjectSnapshot?> _cache = [];
    /// <summary>set once <see cref="PreloadAllAsync"/> has run: from then on anything missing from <see cref="_cache"/> does not exist</summary>
    private bool _complete;

    /// <summary>the format item <see cref="CurrentSnapshotsQuery"/> binds <see cref="CandidateFilter.Value"/> to</summary>
    internal const string CandidateValuePlaceholder = "{3}";
    /// <summary>the same for <see cref="CandidateFilter.TypeNames"/></summary>
    internal const string CandidateTypeNamesPlaceholder = "{4}";

    public async ValueTask<ObjectSnapshot?> GetAsync(Guid entityId)
    {
        if (_cache.TryGetValue(entityId, out var snapshot)) return snapshot;
        if (_complete) return null;
        var query = dbContext.Snapshots.AsNoTracking();
        if (upToInclusive is not null)
            query = query.WhereBefore(upToInclusive, inclusive: true);
        snapshot = await query
            .Include(s => s.Commit)
            .DefaultOrder()
            .LastOrDefaultAsync(s => s.EntityId == entityId);
        _cache[entityId] = snapshot;
        return snapshot;
    }

    /// <summary>a lookup reads the whole table about as long as making the index takes for a few dozen of them</summary>
    internal const int LookupsBeforeIndexing = 30;
    private SnapshotIndex? _index = index;
    private int _lookups;

    private async ValueTask<SnapshotIndex?> IndexIfWorthwhile()
    {
        if (_index is not null || _complete || ++_lookups <= LookupsBeforeIndexing) return _index;
        var newIndex = new SnapshotIndex();
        var rows = dbContext.Snapshots.AsNoTracking().Select(s => new { s.EntityId, s.TypeName, s.References });
        await foreach (var row in rows.AsAsyncEnumerable()) newIndex.Add(row.EntityId, row.TypeName, row.References);
        return _index = newIndex;
    }

    public async IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted, IReadOnlyCollection<string>? typeNames = null)
    {
        var candidates = (await IndexIfWorthwhile())?.Referencing(entityId);
        await foreach (var snapshot in Where(s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId),
                           candidates, CandidateFilter.References(entityId, typeNames)))
        {
            //here and not in the query: an entity can have a newer snapshot of another type
            if (typeNames is null || typeNames.Contains(snapshot.TypeName)) yield return snapshot;
        }
    }

    /// <summary>
    /// What <see cref="WhereTypeName"/> returned. A reaction can need the same few settings for every change of a batch, and finding
    /// them goes through every snapshot. This view never changes, and <see cref="_cache"/> holds the snapshots anyway.
    /// </summary>
    private readonly Dictionary<(string TypeName, bool IncludeDeleted), ObjectSnapshot[]> _byTypeName = [];

    public async IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted)
    {
        if (!_byTypeName.TryGetValue((typeName, includeDeleted), out var snapshots))
        {
            var candidates = (await IndexIfWorthwhile())?.OfType(typeName);
            _byTypeName[(typeName, includeDeleted)] = snapshots = await Where(s => (includeDeleted || !s.EntityIsDeleted) && s.TypeName == typeName,
                candidates, CandidateFilter.TypeName(typeName)).ToArrayAsync();
        }

        foreach (var snapshot in snapshots) yield return snapshot;
    }

    /// <param name="indexed">entities that include every match, null without an index</param>
    /// <param name="notIndexed">finds them without an index, which lets the database skip the rest cheaply</param>
    private async IAsyncEnumerable<ObjectSnapshot> Where(Expression<Func<ObjectSnapshot, bool>> predicate,
        IReadOnlyCollection<Guid>? indexed, CandidateFilter notIndexed)
    {
        if (indexed is { Count: 0 }) yield break;
        var candidates = indexed is null ? notIndexed : CandidateFilter.EntityIds(indexed);
        if (_complete)
        {
            var matches = predicate.Compile();
            foreach (var snapshot in _cache.Values)
            {
                if (snapshot is not null && matches(snapshot)) yield return snapshot;
            }

            yield break;
        }

        await foreach (var snapshot in CurrentSnapshotsQuery(dbContext, upToInclusive, candidates).Where(predicate)
            .Include(s => s.Commit).AsAsyncEnumerable())
        {
            // It is the entity's newest snapshot, so a lookup of the entity needn't ask again: a reaction emits a
            // change to each entity it finds here, and replay then looks every one of them up.
            if (_cache.TryGetValue(snapshot.EntityId, out var cached) && cached is not null) yield return cached;
            else yield return _cache[snapshot.EntityId] = snapshot;
        }
    }

    public async IAsyncEnumerable<ObjectSnapshot> All()
    {
        await PreloadAllAsync();
        foreach (var snapshot in _cache.Values)
        {
            if (snapshot is not null) yield return snapshot;
        }
    }

    public async Task PreloadAllAsync()
    {
        if (_complete) return;
        await foreach (var snapshot in CurrentSnapshotsQuery(dbContext, upToInclusive).Include(s => s.Commit).AsAsyncEnumerable())
        {
            _cache[snapshot.EntityId] = snapshot;
        }

        _complete = true;
    }

    public async Task PreloadAsync(IReadOnlyCollection<Guid> entityIds)
    {
        if (_complete || entityIds.Count == 0) return;
        var found = await CurrentSnapshotsQuery(dbContext, upToInclusive, CandidateFilter.EntityIds(entityIds))
            .Include(s => s.Commit)
            .ToDictionaryAsync(s => s.EntityId);
        foreach (var entityId in entityIds)
        {
            _cache[entityId] = found.GetValueOrDefault(entityId);
        }
    }

    internal static IQueryable<ObjectSnapshot> CurrentSnapshotsQuery(ICrdtDbContext dbContext, Commit? upToInclusive,
        CandidateFilter? candidates = null)
    {
        var ignoreAfterDate = upToInclusive?.HybridDateTime.DateTime.UtcDateTime;
        var ignoreAfterCounter = upToInclusive?.HybridDateTime.Counter;
        var ignoreAfterCommitId = upToInclusive?.Id;
        // Newest snapshot per entity in a single grouped pass (SQLite only, not valid on Postgres).
        // Scanning via IX_Snapshots_EntityId arrives pre-grouped and max() streams, so nothing sorts.
        // With exactly one max(), SQLite returns the bare "s".* columns from the row that produced it
        // (https://sqlite.org/lang_select.html#bareagg). The commit order (DateTime, Counter, Id) is
        // packed into one sortable text key (Counter zero-padded to cover the long range); the trailing
        // max(...) column is unmapped and ignored by EF.
        // The separator '!' (0x21) has to sort below '.' and every digit: SQLite trims trailing zeros off the datetime, so
        // "00:00:00" vs "00:00:00.5" is decided by the separator.
        // Format items, not named parameters: EF binds each argument through its type mapping, which is what stores a
        // Guid as the text the columns hold. Each argument is bound once however often its item appears.
        const string date = "{0}", counter = "{1}", commitId = "{2}";
        var sql = $$"""
             SELECT "s".*,
                    max("c"."DateTime" || '!' || printf('%020d', "c"."Counter") || '!' || "c"."Id")
             FROM "Snapshots" AS "s"
                      INNER JOIN "Commits" AS "c" ON "s"."CommitId" = "c"."Id"
             WHERE ({{date}} IS NULL
                OR ("c"."DateTime" < {{date}} OR ("c"."DateTime" = {{date}} AND "c"."Counter" < {{counter}}) OR
                    ("c"."DateTime" = {{date}} AND "c"."Counter" = {{counter}} AND "c"."Id" < {{commitId}}) OR "c"."Id" = {{commitId}}))
               {{(candidates is null ? "" : "AND " + candidates.Sql)}}
             GROUP BY "s"."EntityId"
             """;
        object?[] args = [ignoreAfterDate, ignoreAfterCounter, ignoreAfterCommitId];
        if (candidates is not null) args = [.. args, candidates.Value];
        if (candidates?.TypeNames is { } typeNames) args = [.. args, typeNames];
        return dbContext.Set<ObjectSnapshot>().FromSql(FormattableStringFactory.Create(sql, args)).AsNoTracking();
    }
}
