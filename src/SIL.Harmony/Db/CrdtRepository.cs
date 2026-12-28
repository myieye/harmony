using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nito.AsyncEx;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Resource;

namespace SIL.Harmony.Db;

internal class CrdtRepositoryFactory(IServiceProvider serviceProvider, ICrdtDbContextFactory dbContextFactory)
{
    public async Task<CrdtRepository> CreateRepository()
    {
        return ActivatorUtilities.CreateInstance<CrdtRepository>(serviceProvider, await dbContextFactory.CreateDbContextAsync());
    }

    public CrdtRepository CreateRepositorySync()
    {
        return ActivatorUtilities.CreateInstance<CrdtRepository>(serviceProvider, dbContextFactory.CreateDbContext());
    }

    public async Task<T> Execute<T>(Func<CrdtRepository, Task<T>> func)
    {
        await using var repo = await CreateRepository();
        return await func(repo);
    }
    public async Task Execute(Func<CrdtRepository, Task> func)
    {
        await using var repo = await CreateRepository();
        await func(repo);
    }

    public async ValueTask<T> Execute<T>(Func<CrdtRepository, ValueTask<T>> func)
    {
        await using var repo = await CreateRepository();
        return await func(repo);
    }
}

internal class CrdtRepository : IDisposable, IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, AsyncLock> Locks = new();

    private readonly AsyncLock _lock;
    private readonly ICrdtDbContext _dbContext;
    private readonly IOptions<HarmonyConfig> _crdtConfig;
    private readonly ILogger<CrdtRepository> _logger;
    private readonly FastProjection _fastProjection;
    private readonly IProjectedEntityInterceptor[] _interceptors;

    public CrdtRepository(ICrdtDbContext dbContext, IOptions<HarmonyConfig> crdtConfig,
        ILogger<CrdtRepository> logger,
        FastProjection fastProjection,
        IEnumerable<IProjectedEntityInterceptor> interceptors)
    {
        _crdtConfig = crdtConfig;
        _dbContext = dbContext;
        _logger = logger;
        _fastProjection = fastProjection;
        _interceptors = interceptors as IProjectedEntityInterceptor[] ?? interceptors.ToArray();
        _lock = Locks.GetOrAdd(DatabaseIdentifier, _ => new AsyncLock());
    }

    /// <summary>
    /// A commit at which every entity's newest snapshot is its complete state, so the snapshots as of it are a sound
    /// base to replay from. Exists so a plain commit can't be handed to <see cref="SnapshotViewAsOf"/> or a
    /// <see cref="ReplayWindow"/>; only as fresh as the query behind it.
    /// </summary>
    internal sealed record CheckpointCommit
    {
        private CheckpointCommit(Commit commit)
        {
            if (!commit.IsSnapshotCheckpoint) throw new ArgumentException($"Commit {commit.Id} is not a snapshot checkpoint", nameof(commit));
            Commit = commit;
        }

        public Commit Commit { get; }

        internal static CheckpointCommit? From(Commit? commit) => commit is null ? null : new CheckpointCommit(commit);
    }

    /// <summary>
    /// Everything a replay needs: the state it resumes from and the commits to apply on top of it.
    /// Only this class builds one, so the resume point and the commits can never disagree.
    /// </summary>
    /// <param name="ResumeFrom">null is the state before the first commit, so <paramref name="Commits"/> is every commit there is</param>
    /// <param name="Commits">empty means there is nothing to replay, whatever <paramref name="ResumeFrom"/> says</param>
    internal readonly record struct ReplayWindow(CheckpointCommit? ResumeFrom, SortedSet<Commit> Commits);

    public AwaitableDisposable<IDisposable> Lock()
    {
        return _lock.LockAsync();
    }

    /// <summary>
    /// used to ensure that multiple instances of the same database don't try to access the same lock
    /// may be the connection string so it could contain sensitive information
    /// if it's in memory we'll just use a random guid
    /// </summary>
    private string DatabaseIdentifier
    {
        get
        {
            var connection = _dbContext.Database.GetDbConnection();
            if (connection.ConnectionString is ":memory:") return Guid.NewGuid().ToString();
            return connection.ConnectionString;
        }
    }

    //doesn't really do anything when using a dbcontext factory since it will likely just have been created
    //but when not using the factory it is still useful
    internal void ClearChangeTracker()
    {
        _dbContext.ChangeTracker.Clear();
    }

    private IQueryable<ObjectSnapshot> Snapshots => _dbContext.Snapshots.AsNoTracking();

    /// <summary>tracking on purpose: rewritten hashes and checkpoint flags are persisted by mutating the commits it loaded</summary>
    private IQueryable<Commit> Commits => _dbContext.Commits;

    public Task<IDbContextTransaction> BeginTransactionAsync()
    {
        return _dbContext.Database.BeginTransactionAsync();
    }

    public bool IsInTransaction => _dbContext.Database.CurrentTransaction is not null;


    public async Task<bool> HasCommit(Guid commitId)
    {
        return await Commits.AnyAsync(c => c.Id == commitId);
    }

    public async Task<(Commit? oldestChange, Commit[] newCommits)> FilterExistingCommits(ICollection<Commit> commits)
    {
        Commit? oldestChange = null;
        //EF.Parameter forces a single JSON parameter; without it EF 10+ emits one parameter per id and overflows SQLite's parameter limit
        var commitIds = commits.Select(c => c.Id);
        var commitIdsToExclude = await Commits
            .Where(c => EF.Parameter(commitIds).Contains(c.Id))
            .Select(c => c.Id)
            .ToArrayAsync();
        var newCommits = commits.ExceptBy(commitIdsToExclude, c => c.Id).Select(commit =>
        {
            if (oldestChange is null || commit.CompareKey.CompareTo(oldestChange.CompareKey) < 0) oldestChange = commit;
            return commit;
        }).ToArray(); //need to use ToArray because the select has side effects that must trigger before this method returns
        return (oldestChange, newCommits);
    }

    private IQueryable<Commit> CheckpointCommits => Commits.Where(c => c.IsSnapshotCheckpoint);

    public async Task<CheckpointCommit?> FindCheckpointBefore(Commit commit)
    {
        return CheckpointCommit.From(await CheckpointCommits
            .WhereBefore(commit, inclusive: false)
            .DefaultOrderDescending()
            .FirstOrDefaultAsync());
    }

    public async Task<CheckpointCommit?> FindCheckpointAtOrBefore(Commit commit)
    {
        return CheckpointCommit.From(await CheckpointCommits
            .WhereBefore(commit, inclusive: true)
            .DefaultOrderDescending()
            .FirstOrDefaultAsync());
    }

    public async Task<CheckpointCommit?> FindCheckpointAtOrAfter(Commit commit)
    {
        return CheckpointCommit.From(await CheckpointCommits
            .WhereAfter(commit, inclusive: true)
            .DefaultOrder()
            .FirstOrDefaultAsync());
    }

    /// <param name="checkpoint">null is the state before the first commit, i.e. no snapshots at all</param>
    public ISnapshotView SnapshotViewAsOf(CheckpointCommit? checkpoint)
    {
        return checkpoint is null ? EmptySnapshotView.Instance : new DbSnapshotView(_dbContext, checkpoint.Commit);
    }

    public ISnapshotView CurrentSnapshotView(SnapshotIndex? index = null)
    {
        return new DbSnapshotView(_dbContext, null, index);
    }

    /// <returns>
    /// by entity id, the first snapshot of each entity created after the commit, which therefore has no snapshot left.
    /// Empty without projected tables, whose stale rows are all it is for
    /// </returns>
    public async Task<Dictionary<Guid, ObjectSnapshot>> DeleteSnapshotsAfter(Commit commit)
    {
        var rewoundRoots = ProjectsTables
            ? await SnapshotsAfter(commit).AsNoTracking().Where(s => s.IsRoot).Include(s => s.Commit).ToDictionaryAsync(s => s.EntityId)
            : [];
        await SnapshotsAfter(commit).ExecuteDeleteAsync();
        return rewoundRoots;
    }

    private IQueryable<ObjectSnapshot> SnapshotsAfter(Commit commit)
    {
        //going through the commits the snapshots hang off beats filtering the snapshots themselves: the sort key lives
        //on Commits, so the direct form has to join every snapshot row to its commit
        var staleCommitIds = Commits.WhereAfter(commit).Select(c => c.Id);
        return Snapshots.Where(s => staleCommitIds.Contains(s.CommitId));
    }

    public async Task DeleteSnapshotsAndProjectedTables()
    {
        if (_crdtConfig.Value.EnableProjectedTables)
        {
            //the tables are emptied in no particular order, so a row can point at one already deleted until its own delete
            await FastProjection.DeferForeignKeyChecks(_dbContext);
            await EmptyUnknownProjectedTables();
            //tables nothing points at first: deleting a row looks for the rows that point at it, which reads their whole
            //table when the app has no index for it
            foreach (var objectType in _crdtConfig.Value.ObjectTypes
                         .OrderBy(t => _dbContext.Model.FindEntityType(t)?.GetReferencingForeignKeys().Any()))
            {
                await (Task)deleteProjectedTableMethod.MakeGenericMethod(objectType)
                    .Invoke(null, [_dbContext])!;
            }
        }
        await Snapshots.ExecuteDeleteAsync();
    }

    /// <summary>
    /// Empties the projected tables of a newer build, which this one doesn't know: nothing here would update their rows,
    /// and a row left behind makes deleting what it points at fail. Upgrading again fills them.
    /// </summary>
    private async Task EmptyUnknownProjectedTables()
    {
        if (_dbContext.Database.ProviderName != FastProjection.SqliteProviderName) return;
        var tablesInModel = _dbContext.Model.GetEntityTypes().Select(t => t.GetTableName()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshotsTable = _dbContext.Model.FindEntityType(typeof(ObjectSnapshot))!.GetTableName();
        //the key ObjectTypeListBuilder gives every projected table and nothing else: one to one, set null
        var projectedTables = await _dbContext.Database.SqlQuery<string>(
            $"""
             SELECT DISTINCT t.name AS "Value"
             FROM sqlite_master t JOIN pragma_foreign_key_list(t.name) fk
             WHERE t.type = 'table'
               AND fk."from" = {ObjectSnapshot.ShadowRefName} AND fk."table" = {snapshotsTable} AND fk.on_delete = 'SET NULL'
               AND EXISTS (
                 SELECT 1 FROM pragma_index_list(t.name) i
                 WHERE i."unique" AND NOT i.partial AND (SELECT group_concat(ifnull(c.name, '')) FROM pragma_index_info(i.name) c) = {ObjectSnapshot.ShadowRefName})
             """).ToListAsync();
        var sqlHelper = _dbContext.Database.GetService<ISqlGenerationHelper>();
        foreach (var table in projectedTables.Where(t => !tablesInModel.Contains(t)))
        {
            await using var command = _dbContext.Database.GetDbConnection().CreateCommand();
            command.Transaction = _dbContext.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = $"DELETE FROM {sqlHelper.DelimitIdentifier(table)}";
            var rows = await command.ExecuteNonQueryAsync();
            _logger.LogInformation("Emptied projected table {Table}, which this build doesn't know, of {Rows} rows", table, rows);
        }
    }

    /// <summary>
    /// Reclaims the space a mass delete left behind and refreshes the query planner statistics. SQLite only: on every
    /// other provider it does nothing. Best effort: it only ever runs after the work it cleans up for has committed,
    /// so a failure here (disk full, another connection holding the file) is logged and never surfaced.
    /// Can't run inside a transaction, VACUUM refuses to.
    /// </summary>
    public async Task CompactDatabase()
    {
        if (_dbContext.Database.ProviderName != FastProjection.SqliteProviderName) return;
        if (IsInTransaction) throw new InvalidOperationException("The database can't be compacted inside a transaction");
        try
        {
            //TruncateWal uses the raw connection, which EF closes after each command it opened it for
            await _dbContext.Database.OpenConnectionAsync();
            //optimize first: it's cheap, and VACUUM keeps the statistics it refreshes.
            //see https://gist.github.com/phiresky/978d8e204f77feaa0ab5cca08d2d5b27
            await _dbContext.Database.ExecuteSqlRawAsync("PRAGMA optimize;");
            //VACUUM rewrites the whole file: freed pages go back to the OS and the rows written in replay order get
            //laid out contiguously. Expensive, but so was the rewrite that made it worthwhile
            await _dbContext.Database.ExecuteSqlRawAsync("VACUUM;");
            await TruncateWal();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to compact the database, the data is intact but the file may be larger than it needs to be");
        }
        finally
        {
            await _dbContext.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// In WAL mode VACUUM writes the whole new file through the write ahead log, so the log is now about as big as
    /// the database. The automatic checkpoint after the commit copies it back but never shrinks the file, only a
    /// TRUNCATE checkpoint does. Nothing to do in any other journal mode
    /// </summary>
    private async Task TruncateWal()
    {
        var connection = _dbContext.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        var journalMode = await command.ExecuteScalarAsync() as string;
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase)) return;

        //returns one row: busy (1 when it couldn't wait out the readers), log pages, checkpointed pages
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync() && reader.GetInt64(0) == 1)
        {
            _logger.LogWarning("Could not truncate the write ahead log after compacting because another connection is reading, {LogPages} pages stay in it until the next checkpoint", reader.GetInt64(1));
        }
    }

    private static readonly MethodInfo deleteProjectedTableMethod = new Func<ICrdtDbContext, Task>(DeleteProjectedTable<object>).Method.GetGenericMethodDefinition();

    private static async Task DeleteProjectedTable<T>(ICrdtDbContext dbContext) where T : class
    {
        await dbContext.Set<T>().ExecuteDeleteAsync();
    }

    /// <summary>
    /// Every entity whose current snapshot <see cref="DeleteSnapshotsAfter"/> is about to delete when a replay resumes
    /// from <paramref name="resumeFrom"/>. Every other entity's current snapshot survives the delete.
    /// </summary>
    public async Task<List<Guid>> EntityIdsRewoundBy(CheckpointCommit resumeFrom)
    {
        return await SnapshotsAfter(resumeFrom.Commit).Select(s => s.EntityId).Distinct().ToListAsync();
    }

    public async Task<Dictionary<Guid, ObjectSnapshot>> CurrentSnapshots(IReadOnlyCollection<Guid> entityIds)
    {
        if (entityIds.Count == 0) return [];
        return await DbSnapshotView.CurrentSnapshotsQuery(_dbContext, upToInclusive: null, CandidateFilter.EntityIds(entityIds))
            .ToDictionaryAsync(s => s.EntityId);
    }

    public IQueryable<Commit> CurrentCommits()
    {
        return Commits.DefaultOrder();
    }

    public IQueryable<ObjectSnapshot> CurrentSnapshots()
    {
        return DbSnapshotView.CurrentSnapshotsQuery(_dbContext, upToInclusive: null);
    }

    public IAsyncEnumerable<SimpleSnapshot> CurrenSimpleSnapshots(bool includeDeleted = false)
    {
        var queryable = CurrentSnapshots();
        if (!includeDeleted) queryable = queryable.Where(s => !s.EntityIsDeleted);
        var snapshots = queryable.Select(s =>
            new SimpleSnapshot(s.Id,
                s.TypeName,
                s.EntityId,
                s.CommitId,
                s.IsRoot,
                s.Commit.HybridDateTime,
                s.EntityIsDeleted))
            .AsNoTracking()
            .AsAsyncEnumerable();
        return snapshots;
    }

    public async Task<Commit?> FindPreviousCommit(Commit commit)
    {
        return await Commits.WhereBefore(commit)
            .DefaultOrderDescending()
            .AsNoTracking()
            .FirstOrDefaultAsync();
    }

    private Task<SortedSet<Commit>> GetCommitsAfter(CheckpointCommit? checkpoint)
    {
        return GetCommitsBetween(checkpoint?.Commit, upToInclusive: null);
    }

    /// <summary>The commits in <c>(afterExclusive, upToInclusive]</c>. Null <paramref name="afterExclusive"/> starts at the beginning.</summary>
    public Task<SortedSet<Commit>> GetCommitsBetween(CheckpointCommit? afterExclusive, Commit upToInclusive)
    {
        return GetCommitsBetween(afterExclusive?.Commit, upToInclusive);
    }

    /// <summary>The commits in <c>(afterExclusive, upToInclusive]</c>; a null bound is open.</summary>
    private async Task<SortedSet<Commit>> GetCommitsBetween(Commit? afterExclusive, Commit? upToInclusive)
    {
        IQueryable<Commit> commits = Commits.Include(c => c.ChangeEntities);
        if (afterExclusive is not null) commits = commits.WhereAfter(afterExclusive);
        if (upToInclusive is not null) commits = commits.WhereBefore(upToInclusive, inclusive: true);
        //the result is sorted in memory anyway, the order is for the query plan: without it the Include orders by Id alone,
        //and SQLite walks every commit by primary key to get that order
        return await commits.DefaultOrder().ToSortedSetAsync();
    }

    public async Task<ObjectSnapshot?> GetCurrentSnapshotByObjectId(Guid objectId)
    {
        return await Snapshots
            .Include(s => s.Commit)
            .DefaultOrder()
            .LastOrDefaultAsync(s => s.EntityId == objectId);
    }

    public async Task<T> GetObjectBySnapshotId<T>(Guid snapshotId)
    {
        var entity = await Snapshots
                         .Where(s => s.Id == snapshotId)
                         .Select(s => s.Entity)
                         .SingleOrDefaultAsync()
                     ?? throw new ArgumentException($"unable to find snapshot with id {snapshotId}");
        return (T)entity;
    }

    public async Task<T?> GetCurrent<T>(Guid objectId) where T : class
    {
        var snapshot = await GetCurrentSnapshotByObjectId(objectId);
        return (T?)snapshot?.Entity.DbObject;
    }

    public IQueryable<T> GetCurrentObjects<T>() where T : class
    {
        if (_crdtConfig.Value.EnableProjectedTables)
        {
            return _dbContext.Set<T>().AsNoTracking();
        }
        throw new NotSupportedException("GetCurrentObjects is not supported when not using projected tables");
    }

    public async Task<SyncState> GetCurrentSyncState()
    {
        return await Commits.GetSyncState();
    }

    public async Task<ChangesResult<Commit>> GetChanges(SyncState remoteState)
    {
        return await _dbContext.Commits.GetChanges<Commit, IChange>(remoteState);
    }

    /// <summary>
    /// Saves the snapshots and, with them, which commits a later replay can resume from.
    /// </summary>
    /// <param name="staleRows">projected rows to rewrite or remove besides those of <paramref name="snapshots"/></param>
    /// <param name="preBatchSnapshots">becomes <see cref="ProjectedEntityChange.Previous"/>; null leaves it null</param>
    public Task AddSnapshots(IEnumerable<ObjectSnapshot> snapshots,
        IReadOnlyList<CheckpointFlag> checkpointFlags,
        IReadOnlyCollection<ProjectedWrite>? staleRows = null,
        IReadOnlyDictionary<Guid, ObjectSnapshot?>? preBatchSnapshots = null)
    {
        SetCheckpointFlags(checkpointFlags);
        var snapshotList = snapshots as IReadOnlyCollection<ObjectSnapshot> ?? snapshots.ToArray();
        var notify = ShouldNotifyProjectedChanges();
        return _fastProjection.AddSnapshotsRawAsync(
            _dbContext,
            snapshotList,
            staleRows,
            notify ? writes => NotifyProjectedChanges(writes, preBatchSnapshots, _interceptors) : null);
    }

    /// <summary>the commits are tracked, so the flags ride along on the next save</summary>
    private static void SetCheckpointFlags(IReadOnlyList<CheckpointFlag> checkpointFlags)
    {
        foreach (var (commit, isCheckpoint) in checkpointFlags)
        {
            commit.IsSnapshotCheckpoint = isCheckpoint;
        }
    }

    /// <summary>Saves the snapshots and checkpoint flags without projecting them, see <see cref="ProjectCurrentSnapshots"/>.</summary>
    public async Task AddSnapshotsWithoutProjecting(IReadOnlyCollection<ObjectSnapshot> snapshots, IReadOnlyList<CheckpointFlag> checkpointFlags)
    {
        SetCheckpointFlags(checkpointFlags);
        await _dbContext.SaveChangesAsync();
        await _fastProjection.InsertSnapshotRowsAsync(_dbContext, snapshots);
    }

    /// <summary>
    /// Fills the projected tables, which the caller just emptied, from each entity's current snapshot. Interceptors get
    /// one batch with every entity, unless they are an <see cref="IProjectedTablesRebuiltInterceptor"/>.
    /// </summary>
    /// <param name="entityIds">
    /// every entity in the database, in the order to write the rows in: a query that doesn't sort returns them like that
    /// </param>
    public async Task ProjectCurrentSnapshots(IReadOnlyList<Guid> entityIds)
    {
        if (!ProjectsTables) return;
        var rebuiltInterceptors = _interceptors.OfType<IProjectedTablesRebuiltInterceptor>().ToArray();
        var batchInterceptors = _interceptors.Where(i => i is not IProjectedTablesRebuiltInterceptor).ToArray();
        List<ObjectSnapshot>? notified = batchInterceptors.Length > 0 || HasProjectedEntitiesChangedHandler ? [] : null;
        var current = CurrentSnapshotsInOrder(entityIds);
        if (notified is not null)
        {
            current = current.Select(s =>
            {
                notified.Add(s);
                return s;
            });
        }

        await _fastProjection.RefillAsync(_dbContext, current);
        foreach (var interceptor in rebuiltInterceptors)
            await interceptor.OnProjectedTablesRebuilt(_dbContext);
        if (notified is { Count: > 0 }) await NotifyProjectedChanges(
            [.. notified.Select(s => new ProjectedWrite(s, IsDelete: s.EntityIsDeleted))], preBatchSnapshots: null, batchInterceptors);
    }

    private async IAsyncEnumerable<ObjectSnapshot> CurrentSnapshotsInOrder(IReadOnlyList<Guid> entityIds)
    {
        foreach (var chunk in entityIds.Chunk(1000))
        {
            var snapshots = await DbSnapshotView.CurrentSnapshotsQuery(_dbContext, upToInclusive: null, CandidateFilter.EntityIds(chunk))
                .Include(s => s.Commit)
                .ToDictionaryAsync(s => s.EntityId);
            foreach (var entityId in chunk) yield return snapshots[entityId];
        }
    }

    internal bool ProjectsTables => _crdtConfig.Value.EnableProjectedTables;

    internal bool ShouldNotifyProjectedChanges()
    {
        if (!ProjectsTables) return false;
        return _interceptors.Length > 0 || HasProjectedEntitiesChangedHandler;
    }

    private bool HasProjectedEntitiesChangedHandler => !ReferenceEquals(
        _crdtConfig.Value.OnProjectedEntitiesChanged,
        HarmonyConfig.DefaultOnProjectedEntitiesChanged);

    private async ValueTask NotifyProjectedChanges(IReadOnlyCollection<ProjectedWrite> writes,
        IReadOnlyDictionary<Guid, ObjectSnapshot?>? preBatchSnapshots,
        IReadOnlyList<IProjectedEntityInterceptor> interceptors)
    {
        var changes = new List<ProjectedEntityChange>(writes.Count);
        foreach (var (snapshot, isDelete) in writes)
        {
            var entity = snapshot.Entity.DbObject;
            changes.Add(new ProjectedEntityChange
            {
                Entity = entity,
                EntityId = snapshot.EntityId,
                ClrType = entity.GetType(),
                Kind = isDelete ? ProjectedChangeKind.Delete : ProjectedChangeKind.Upsert,
                Snapshot = snapshot,
                Previous = preBatchSnapshots?.GetValueOrDefault(snapshot.EntityId) is { EntityIsDeleted: false } previous
                    && previous.Entity.DbObject.GetType() == entity.GetType()
                    ? previous.Entity.DbObject
                    : null
            });
        }

        var batch = new ProjectedEntityBatch { DbContext = _dbContext, Changes = changes };
        foreach (var interceptor in interceptors)
            await interceptor.OnProjectedEntitiesChanged(batch);
        await _crdtConfig.Value.OnProjectedEntitiesChanged(batch);
    }

    /// <summary>
    /// All of history, oldest first, in batches of at least <paramref name="minChanges"/> changes. Each batch but the
    /// last ends at a commit a replay of all of history makes a required checkpoint. Every entity's state is persisted
    /// there, so replaying batch by batch gives the same snapshots and checkpoints as replaying it all at once.
    /// The commits are tracked until the caller clears the change tracker.
    /// </summary>
    public async IAsyncEnumerable<SortedSet<Commit>> WholeHistoryInBatches(int minChanges)
    {
        var history = await Commits.AsNoTracking().DefaultOrder()
            .Select(c => new { c.Id, c.HybridDateTime, c.ClientId, Changes = c.ChangeEntities.Count })
            .ToArrayAsync();
        var requiredCheckpoints = new RequiredCheckpoints(_crdtConfig.Value.MaxChangesBetweenSnapshotCheckpoints);
        Commit? previousEnd = null;
        var changes = 0L;
        foreach (var commit in history)
        {
            changes += commit.Changes;
            if (!requiredCheckpoints.IsRequired(commit.Changes) || changes < minChanges) continue;
            var end = new Commit(commit.Id) { HybridDateTime = commit.HybridDateTime, ClientId = commit.ClientId };
            yield return await GetCommitsBetween(previousEnd, end);
            previousEnd = end;
            changes = 0;
        }

        var rest = await GetCommitsBetween(previousEnd, upToInclusive: null);
        if (rest.Count > 0) yield return rest;
    }

    /// <summary>The window that rebuilds every snapshot from <paramref name="commit"/> onwards.</summary>
    public async Task<ReplayWindow> ReplayWindowFrom(Commit commit)
    {
        var resumeFrom = await FindCheckpointBefore(commit);
        return new ReplayWindow(resumeFrom, await GetCommitsAfter(resumeFrom));
    }

    /// <summary>
    /// The oldest commit with a change whose <c>$type</c> is one of <paramref name="fromVersions"/>
    /// and whose <see cref="ChangeEntity{TChange}.AuthoredModelVersion"/> is at least the model version given for that type.
    /// Reads every change, so it's slow, only use it for rare operations. SQLite only.
    /// </summary>
    public async Task<Commit?> FindOldestCommitWithModelVersions(
        IReadOnlyCollection<(string ChangeType, int FromVersion)> fromVersions)
    {
        if (fromVersions.Count == 0) return null;
        if (!_dbContext.Database.IsSqlite())
            throw new NotSupportedException(
                $"Querying changes by type is only supported on SQLite, not {_dbContext.Database.ProviderName}");
        //the key must be quoted in the path, because $ has a special meaning in json paths
        var typeDiscriminatorPath = $"$.\"{CrdtConstants.ChangeDiscriminatorProperty}\"";
        //one json array parameter, so the parameter count doesn't depend on how many types there are
        var fromVersionsJson = JsonSerializer.Serialize(fromVersions.Select(fv => new { t = fv.ChangeType, v = fv.FromVersion }));
        var commitIds = await _dbContext.Database.SqlQuery<Guid>($"""
            SELECT c.Id AS Value FROM Commits c
            WHERE EXISTS (
                SELECT 1 FROM ChangeEntities ce, json_each({fromVersionsJson}) fv
                WHERE ce.CommitId = c.Id
                  AND json_extract(ce.Change, {typeDiscriminatorPath}) = json_extract(fv.value, '$.t')
                  AND ce.AuthoredModelVersion >= json_extract(fv.value, '$.v')
            )
            ORDER BY c.DateTime, c.Counter, c.Id
            LIMIT 1
            """).ToListAsync();
        if (commitIds is not [var commitId]) return null;
        return await Commits.SingleAsync(c => c.Id == commitId);
    }

    /// <summary>
    /// The oldest commit with a change that a newer model version authored, or whose <c>$type</c> isn't registered.
    /// Only those can be skipped. Reads every change, SQLite only.
    /// </summary>
    public async Task<Commit?> FindOldestCommitThatMayBeSkipped(HarmonyConfig config)
    {
        if (!_dbContext.Database.IsSqlite())
            throw new NotSupportedException(
                $"Querying changes by type is only supported on SQLite, not {_dbContext.Database.ProviderName}");
        var typeDiscriminatorPath = $"$.\"{CrdtConstants.ChangeDiscriminatorProperty}\"";
        var knownTypesJson = JsonSerializer.Serialize(config.ChangeTypes.Select(ct => ct.Discriminator));
        var commitIds = await _dbContext.Database.SqlQuery<Guid>($"""
            SELECT c.Id AS Value FROM Commits c
            WHERE c.Id IN (
                SELECT ce.CommitId FROM ChangeEntities ce
                WHERE ce.AuthoredModelVersion > {config.CurrentModelVersion}
                   OR json_extract(ce.Change, {typeDiscriminatorPath}) NOT IN (SELECT value FROM json_each({knownTypesJson}))
            )
            ORDER BY c.DateTime, c.Counter, c.Id
            LIMIT 1
            """).ToListAsync();
        if (commitIds is not [var commitId]) return null;
        return await Commits.SingleAsync(c => c.Id == commitId);
    }

    private const string OldestSkippedCommitKey = "harmony:oldestSkippedCommit";

    /// <summary>
    /// Remembers the oldest commit with a change that this version left out of the snapshots, so that the next version
    /// replays from there, whether or not it lists the change's type.
    /// </summary>
    public async Task RememberSkipped(SkippedChange? skipped)
    {
        if (skipped is null) return;
        var commit = await Commits.AsNoTracking().SingleAsync(c => c.Id == skipped.CommitId);
        if (await FindOldestSkippedCommit() is { } oldest && oldest <= commit) return;
        await SetLocalState(OldestSkippedCommitKey, commit.Id);
    }

    /// <summary>The commit of <see cref="RememberSkipped"/>. It can have been applied since.</summary>
    public async Task<Commit?> FindOldestSkippedCommit()
    {
        var commitId = await GetLocalState<Guid?>(OldestSkippedCommitKey);
        return commitId is null ? null : await Commits.AsNoTracking().SingleOrDefaultAsync(c => c.Id == commitId);
    }

    public Task ForgetSkipped() => RemoveLocalState(OldestSkippedCommitKey);

    /// <inheritdoc cref="AddCommits"/>
    public Task<ReplayWindow> AddCommit(Commit commit) => AddCommits([commit]);

    /// <summary>Adds commits to the database.</summary>
    /// <returns>what the caller must replay to bring the snapshots back in line: it reaches back past the oldest new commit</returns>
    public async Task<ReplayWindow> AddCommits(IEnumerable<Commit> commits)
    {
        var newCommits = commits as IReadOnlyCollection<Commit> ?? commits.ToArray();
        if (newCommits.Count == 0) return new ReplayWindow(null, []);
        _dbContext.AddRange(newCommits);
        await _dbContext.SaveChangesAsync();
        return await ReplayWindowFrom(newCommits.MinBy(c => c.CompareKey)!);
    }

    public HybridDateTime? GetLatestDateTime()
    {
        return Commits
            .DefaultOrderDescending()
            .AsNoTracking()
            .Select(c => c.HybridDateTime)
            .FirstOrDefault();
    }


    private DbSet<LocalStateEntry> LocalState => _dbContext.Set<LocalStateEntry>();

    public async Task<T?> GetLocalState<T>(string key)
    {
        var value = await LocalState.AsNoTracking()
            .Where(e => e.Key == key)
            .Select(e => e.Value)
            .SingleOrDefaultAsync();
        return value is null ? default : JsonSerializer.Deserialize<T>(value);
    }

    public async Task SetLocalState<T>(string key, T value)
    {
        var json = JsonSerializer.Serialize(value);
        var entry = await LocalState.SingleOrDefaultAsync(e => e.Key == key);
        if (entry is null) LocalState.Add(new LocalStateEntry { Key = key, Value = json });
        else entry.Value = json;
        await _dbContext.SaveChangesAsync();
    }

    public async Task RemoveLocalState(string key)
    {
        //a tracked removal, not ExecuteDelete: the db context can be shared between calls, and ExecuteDelete would leave
        //a tracked entry behind, so setting the key again would fail
        var entry = await LocalState.FindAsync(key);
        if (entry is null) return;
        LocalState.Remove(entry);
        await _dbContext.SaveChangesAsync();
    }

    /// <summary>
    /// stores the resource; the caller's instance keeps its absolute path, only the stored row is relativized
    /// </summary>
    public async Task AddLocalResource(LocalResource localResource)
    {
        _dbContext.Set<LocalResource>().Add(new LocalResource
        {
            Id = localResource.Id,
            LocalPath = LocalResourcePaths.ToStored(_crdtConfig.Value, localResource.LocalPath)
        });
        await _dbContext.SaveChangesAsync();
    }

    public async Task UpdateLocalResource(LocalResource localResource)
    {
        var storedPath = LocalResourcePaths.ToStored(_crdtConfig.Value, localResource.LocalPath);
        await _dbContext.Set<LocalResource>()
            .Where(r => r.Id == localResource.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LocalPath, storedPath));
    }

    public async Task DeleteLocalResource(Guid id)
    {
        await _dbContext.Set<LocalResource>().Where(r => r.Id == id).ExecuteDeleteAsync();
    }

    public IAsyncEnumerable<LocalResource> LocalResourcesByIds(IEnumerable<Guid> resourceIds)
    {
        return ResolvePaths(_dbContext.Set<LocalResource>().Where(r => resourceIds.Contains(r.Id)));
    }
    public IAsyncEnumerable<LocalResource> LocalResources()
    {
        return ResolvePaths(_dbContext.Set<LocalResource>());
    }

    //no tracking so rewriting LocalPath to its absolute form is never flushed back to the database
    private IAsyncEnumerable<LocalResource> ResolvePaths(IQueryable<LocalResource> query)
    {
        return query.AsNoTracking().AsAsyncEnumerable().Select(ResolvePath);
    }

    private LocalResource ResolvePath(LocalResource resource)
    {
        resource.LocalPath = LocalResourcePaths.FromStored(_crdtConfig.Value, resource.LocalPath);
        return resource;
    }

    /// <summary>
    /// primarily for filtering other queries
    /// </summary>
    public IQueryable<Guid> LocalResourceIds()
    {
        return _dbContext.Set<LocalResource>().Select(r => r.Id);
    }

    public async Task<LocalResource?> GetLocalResource(Guid resourceId)
    {
        var resource = await _dbContext.Set<LocalResource>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == resourceId);
        return resource is null ? null : ResolvePath(resource);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
    }
}
