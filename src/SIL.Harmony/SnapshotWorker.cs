using Microsoft.Extensions.Logging;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;

namespace SIL.Harmony;

/// <summary>
/// Applies a batch of commits on top of a base state (the snapshots as of a checkpoint) and produces the snapshots
/// that result. Once <see cref="ReplayCommits"/> returns it is the <see cref="ISnapshotView"/> as of the last commit; before
/// that its reads show mid-batch state. Has mutable state, don't reuse.
/// </summary>
internal class SnapshotWorker : ISnapshotView
{
    private readonly ISnapshotView _baseline;
    private readonly HarmonyConfig _crdtConfig;
    private readonly SortedSet<Commit> _batchCommits;
    private readonly ReplayPolicy _replayPolicy;
    private readonly SnapshotCheckpointPolicy _checkpointPolicy;
    private readonly ILogger _logger;
    /// <summary>each entity's newest snapshot so far in this replay</summary>
    private readonly Dictionary<Guid, ObjectSnapshot> _latestSnapshots = [];
    /// <summary>has every snapshot of <see cref="_latestSnapshots"/></summary>
    private readonly SnapshotIndex _index = new();
    /// <summary>superseded snapshots the policy says must still be persisted</summary>
    private readonly List<ObjectSnapshot> _keptSupersededSnapshots = [];
    /// <summary>
    /// Snapshots of the cascade being applied: one authored change and the dynamic changes it caused. They move into
    /// <see cref="_latestSnapshots"/> when the cascade finishes and are dropped when it is skipped.
    /// </summary>
    private readonly Dictionary<Guid, ObjectSnapshot> _staged = [];
    /// <summary>
    /// Baselines of the entities the cascade being applied touched for the first time in this replay. They move into
    /// <see cref="_baselineSnapshots"/> with <see cref="_staged"/> and are dropped with it.
    /// </summary>
    private readonly Dictionary<Guid, ObjectSnapshot?> _stagedBaselines = [];
    /// <summary>each replayed entity's snapshot in the baseline, null when the baseline didn't have it</summary>
    private readonly Dictionary<Guid, ObjectSnapshot?> _baselineSnapshots = [];
    private readonly HashSet<string> _skippedTypes = [];
    private SkippedChange? _firstSkipped;

    /// <param name="baseline">the snapshots the commits are applied on top of</param>
    /// <param name="policy">which commits throw <see cref="CommitValidationException"/> when a change targets an
    /// entity id another type owns, instead of applying the replay rules</param>
    private SnapshotWorker(ISnapshotView baseline, SortedSet<Commit> commits, HarmonyConfig crdtConfig, ILogger logger, ReplayPolicy policy)
    {
        _logger = logger;
        _batchCommits = commits;
        _replayPolicy = policy;
        _checkpointPolicy = new SnapshotCheckpointPolicy(commits, crdtConfig.MaxChangesBetweenSnapshotCheckpoints);
        _baseline = baseline;
        _crdtConfig = crdtConfig;
    }

    /// <summary>
    /// The snapshots as of the last of <paramref name="commits"/>, applied on top of <paramref name="baseline"/>
    /// without persisting anything.
    /// </summary>
    internal static async Task<ISnapshotView> ReplayCommits(ISnapshotView baseline, SortedSet<Commit> commits, HarmonyConfig crdtConfig, ILogger logger)
    {
        if (commits.Count == 0) return baseline;
        var worker = new SnapshotWorker(baseline, commits, crdtConfig, logger, ReplayPolicy.Lenient);
        await worker.ApplyCommitChanges();
        return worker;
    }

    /// <summary>The first of the commits' changes that this version skips, found by replaying them without persisting anything.</summary>
    internal static async Task<SkippedChange?> FindSkippedChange(ISnapshotView baseline, SortedSet<Commit> commits, HarmonyConfig crdtConfig, ILogger logger)
    {
        var worker = new SnapshotWorker(baseline, commits, crdtConfig, logger, ReplayPolicy.Lenient);
        await worker.ApplyCommitChanges();
        return worker._firstSkipped;
    }

    /// <summary>
    /// The snapshots to persist, and which of the batch commits a later replay can resume from.
    /// Persisting both is the caller's job.
    /// </summary>
    /// <returns>also each replayed entity's baseline snapshot, see <see cref="ReplayResult.BaselineSnapshots"/></returns>
    internal static async Task<ReplayResult> ComputeNewSnapshotsAndCheckpoints(
        ISnapshotView baseline, SortedSet<Commit> commits, HarmonyConfig crdtConfig, ILogger logger, ReplayPolicy policy = default)
    {
        var worker = new SnapshotWorker(baseline, commits, crdtConfig, logger, policy);
        await worker.ApplyCommitChanges();
        IReadOnlyList<ObjectSnapshot> snapshots = [.. worker._keptSupersededSnapshots, .. worker._latestSnapshots.Values];
        return new ReplayResult(snapshots, worker._checkpointPolicy.CheckpointFlags(), worker._baselineSnapshots, worker._firstSkipped);
    }

    /// <param name="BaselineSnapshots">for every entity in <paramref name="Snapshots"/>, its snapshot in the baseline;
    /// null when the baseline didn't have it</param>
    /// <param name="FirstSkipped">the first change that this version left out</param>
    internal sealed record ReplayResult(
        IReadOnlyList<ObjectSnapshot> Snapshots,
        CheckpointFlag[] CheckpointFlags,
        IReadOnlyDictionary<Guid, ObjectSnapshot?> BaselineSnapshots,
        SkippedChange? FirstSkipped = null)
    {
        public void Deconstruct(out IReadOnlyList<ObjectSnapshot> snapshots, out CheckpointFlag[] checkpointFlags)
        {
            snapshots = Snapshots;
            checkpointFlags = CheckpointFlags;
        }
    }

    private async ValueTask ApplyCommitChanges()
    {
        foreach (var commit in _batchCommits)
        {
            foreach (var commitChange in commit.ChangeEntities.OrderBy(c => c.Index))
            {
                UnreadableChangeException.ThrowIfNotFromNewerVersion(commitChange, _crdtConfig.CurrentModelVersion);
                if (commitChange.Change is OpaqueChange { ReadError: { } readError })
                {
                    LogSkippedFutureChange(commitChange, commit, "read", readError);
                    continue;
                }
                if (commitChange.Change is OpaqueChange) _firstSkipped ??= Skipped(commitChange, commit, null);

                try
                {
                    await ApplyCascade(commitChange, commit);
                }
                catch (Exception e) when (commitChange.AuthoredModelVersion > _crdtConfig.CurrentModelVersion)
                {
                    LogSkippedFutureChange(commitChange, commit, "apply", e);
                    DropStaged();
                    continue;
                }

                PromoteStaged();
            }
        }
    }

    /// <summary>
    /// Applies an authored change and then every dynamic change it causes, first in first out: a dynamic change that
    /// emits joins the back of the same queue, except that the delete cascade finishes a branch before it takes the
    /// next, see <see cref="ChangeContext.EmitReferenceRemovals"/>. The whole cascade runs before the next authored change of the commit.
    /// Its snapshots are staged, so a cascade that throws part way leaves nothing behind.
    /// </summary>
    private async ValueTask ApplyCascade(ChangeEntity<IChange> commitChange, Commit commit)
    {
        var authoredChange = commitChange.Change;
        var changeContext = new ChangeContext(commit, commitChange.AuthoredModelVersion, this, _crdtConfig);
        await ApplyAndStage(authoredChange, changeContext, isDynamic: false);
        var loggedTooDeep = false;
        while (changeContext.TryTakeEmitted(out var emitted))
        {
            if (emitted.Depth > _crdtConfig.MaxCascadeDepth)
            {
                // The caller of a commit being authored can still fix the change that emits without end. A commit in
                // shared history has to replay, and the same way on every client, so the changes past the cap are dropped.
                if (_replayPolicy.IsStrict(commit.Id)) ThrowCascadeTooDeep(authoredChange, emitted.Change, commit);
                if (!loggedTooDeep) LogCascadeTooDeep(authoredChange, emitted.Change, commit);
                loggedTooDeep = true;
                continue;
            }

            changeContext.ApplyingDepth = emitted.Depth;
            await ApplyAndStage(emitted.Change, changeContext, isDynamic: true);
        }
    }

    private void ThrowCascadeTooDeep(IChange authoredChange, IChange emittedChange, Commit commit)
    {
        throw new CommitValidationException(
            $"{authoredChange.GetType().Name} on entity {authoredChange.EntityId} started a chain of dynamic changes deeper than " +
            $"{nameof(HarmonyConfig)}.{nameof(HarmonyConfig.MaxCascadeDepth)} ({_crdtConfig.MaxCascadeDepth}), reaching " +
            $"{emittedChange.GetType().Name} on entity {emittedChange.EntityId}. A change or reaction is probably emitting without end. CommitId: {commit.Id}");
    }

    private void LogCascadeTooDeep(IChange authoredChange, IChange emittedChange, Commit commit)
    {
        _logger.LogError(
            "Dropped dynamic changes of commit {CommitId}: {AuthoredChangeType} on entity {AuthoredEntityId} started a chain deeper than MaxCascadeDepth ({MaxCascadeDepth}), reaching {EmittedChangeType} on entity {EmittedEntityId}",
            commit.Id, authoredChange.GetType().Name, authoredChange.EntityId, _crdtConfig.MaxCascadeDepth,
            emittedChange.GetType().Name, emittedChange.EntityId);
    }

    private void LogSkippedEditOfMissingEntity(IChange change, Commit commit)
    {
        _logger.LogWarning(
            "Skipped change {ChangeType} of commit {CommitId}: entity {EntityId} never existed and the change can't create it",
            change.GetType().Name, commit.Id, change.EntityId);
    }

    private async ValueTask ApplyAndStage(IChange change, ChangeContext changeContext, bool isDynamic)
    {
        var commit = changeContext.Commit;
        var prevSnapshot = await GetAsync(change.EntityId);
        if (prevSnapshot is null && !change.SupportsNewEntity() && change is not OpaqueChange)
        {
            // A dynamic edit of an entity that never existed is skipped, so a change that emits to every id it finds,
            // some of them pointing at nothing, doesn't fail its commit.
            if (isDynamic) return;
            // An authored one throws below unless the app chose to skip it in commits that are already in history.
            if (_crdtConfig.MissingEntityHandling == MissingEntityHandling.Skip && !_replayPolicy.IsStrict(commit.Id))
            {
                LogSkippedEditOfMissingEntity(change, commit);
                return;
            }
        }

        // The delete cascade listed its referrers when the entity was deleted. A change that ran since, earlier in the
        // cascade, may have dropped the reference already, and then the referrer is left as it is.
        if (change is RemoveReferenceChange removeReference && prevSnapshot is not null &&
            !prevSnapshot.References.Contains(removeReference.DeletedEntityId))
        {
            return;
        }

        if (prevSnapshot is not null && !DeclaredTypeMatches(change, prevSnapshot))
        {
            if (_replayPolicy.IsStrict(commit.Id)) ThrowEntityTypeMismatch(change, prevSnapshot, commit);
            return; // an id belongs to one type, so replay ignores a change of another type on it
        }

        var emittedBefore = changeContext.EmittedMark;
        var entity = await ApplyChange(change, prevSnapshot, changeContext);
        if (entity is null) return;
        if (prevSnapshot is not null && !ProducedTypeMatches(entity, prevSnapshot))
        {
            if (_replayPolicy.IsStrict(commit.Id)) ThrowEntityTypeMismatch(change, prevSnapshot, entity, commit);
            // the change is ignored, and what it emitted while it ran goes with it
            changeContext.DiscardEmittedSince(emittedBefore);
            return;
        }

        await StageSnapshot(entity, prevSnapshot, changeContext);
        await RunReactions(change, prevSnapshot, entity, changeContext);
    }

    /// <summary>
    /// Runs the reactions to an entity's new state, which emit into the cascade's queue behind whatever the change
    /// itself emitted. Harmony's own reaction, the delete cascade, goes first, then the app's in their registered order.
    /// </summary>
    private async ValueTask RunReactions(IChange change, ObjectSnapshot? prevSnapshot, IObjectBase entity, ChangeContext context)
    {
        if (prevSnapshot is { EntityIsDeleted: false } && entity.DeletedAt.HasValue)
        {
            await EmitReferenceRemovals(entity.Id, nested: change is RemoveReferenceChange, context);
        }

        foreach (var reaction in _crdtConfig.Reactions.For(entity.DbObject.GetType()))
        {
            await reaction.Invoke(prevSnapshot?.Entity.DbObject, entity.DbObject, context);
        }
    }

    /// <summary>
    /// The delete cascade: a live entity was just deleted, so every entity referencing it is told to drop the
    /// reference. An entity that was created deleted never had referrers to tell. A referrer that deletes itself in
    /// response sets off the same reaction, which is how a delete travels down a tree.
    /// </summary>
    private async ValueTask EmitReferenceRemovals(Guid deletedEntityId, bool nested, ChangeContext context)
    {
        // Including deleted shouldn't be necessary, because change objects are responsible for not adding references to deleted entities.
        // But maybe it's a good fallback.
        // An entity that a change deleted keeps what it references, itself included, also when a referrer that goes with
        // it is one of them. An entity that a removal deleted doesn't. Databases hold both, so replay sticks to it.
        if (!nested) context.DeletedByChange.Add(deletedEntityId);
        var removals = await ChangeContext.OrderedByEntityId(WhereReferences(deletedEntityId, includeDeleted: true))
            .Where(referrer => !(referrer.EntityIsDeleted && context.DeletedByChange.Contains(referrer.EntityId)))
            .Select(referrer => new RemoveReferenceChange(referrer.EntityId, deletedEntityId))
            .ToArrayAsync();
        context.EmitReferenceRemovals(removals, nested);
    }

    /// <returns>the entity's new state, or null when the change doesn't apply to it</returns>
    private static async ValueTask<IObjectBase?> ApplyChange(IChange change, ObjectSnapshot? prevSnapshot, ChangeContext changeContext)
    {
        if (prevSnapshot is null)
        {
            if (change is OpaqueChange)
            {
                // Keep unknown changes in history until this client understands how to apply them.
                return null;
            }

            // create brand new entity - this will (and should) throw if the change doesn't support NewEntity
            return await change.NewEntity(changeContext.Commit, changeContext);
        }

        if (prevSnapshot.EntityIsDeleted && change.SupportsNewEntity())
        {
            // revive deleted entity
            return await change.NewEntity(changeContext.Commit, changeContext);
        }

        if (change.SupportsApplyChange())
        {
            var entity = prevSnapshot.Entity.Copy();
            await change.ApplyChange(entity, changeContext);
            return entity;
        }

        // Entity already exists (and is not deleted)
        // and change does not support updating existing entities,
        // so do nothing.
        return null;
    }

    private SkippedChange Skipped(ChangeEntity<IChange> commitChange, Commit commit, Exception? reason) =>
        new(_crdtConfig.ChangeTypeName(commitChange.Change), commit.Id, commitChange.Index, commitChange.AuthoredModelVersion, reason);

    /// <summary>
    /// A newer app authored the change, so this app's code may not be able to read or apply it, e.g. a patch of a property
    /// this model doesn't have. Skipped like an <see cref="OpaqueChange"/>: the next model version
    /// replays the change, see <see cref="CrdtRepository.RememberSkipped"/>, and a throw then is a bug and isn't caught.
    /// There can be thousands, so only the first of each type is a warning.
    /// </summary>
    private void LogSkippedFutureChange(ChangeEntity<IChange> commitChange, Commit commit, string failedTo, Exception exception)
    {
        _firstSkipped ??= Skipped(commitChange, commit, exception);
        var changeType = _crdtConfig.ChangeTypeName(commitChange.Change);
        _logger.Log(_skippedTypes.Add(changeType) ? LogLevel.Warning : LogLevel.Debug, exception,
            "Skipped change {ChangeType} at index {Index} of commit {CommitId}: authored with model version {AuthoredModelVersion}, this app is on {CurrentModelVersion} and failed to {FailedTo} it",
            changeType, commitChange.Index, commit.Id, commitChange.AuthoredModelVersion, _crdtConfig.CurrentModelVersion, failedTo);
    }

    /// <summary>
    /// An entity id belongs to one type for its whole life, deleted or not: snapshots chain by entity id, so a change of
    /// another type on that id would corrupt the chain, and later changes referencing the id would find the wrong type.
    /// Replay skips such a change, because the commit is already in shared history and every client must replay it the
    /// same way. A strict commit is being authored on this client, where the caller can still fix the bug and the
    /// transaction rolls back, so it throws instead. Checked from the type the change declares, before it runs.
    /// </summary>
    private static bool DeclaredTypeMatches(IChange change, ObjectSnapshot prevSnapshot)
    {
        if (change.EntityType is not { } changeEntityType) return true; // declares no type: checked on the entity it produces instead
        return prevSnapshot.Entity.DbObject.GetType().IsAssignableTo(changeEntityType);
    }

    /// <summary>
    /// The same rule as <see cref="DeclaredTypeMatches"/>, applied to the entity the change produced, which is the only
    /// type a change that declares no <see cref="IChange.EntityType"/> has.
    /// </summary>
    private static bool ProducedTypeMatches(IObjectBase entity, ObjectSnapshot prevSnapshot)
    {
        var existingType = prevSnapshot.Entity.DbObject.GetType();
        var producedType = entity.DbObject.GetType();
        return existingType.IsAssignableTo(producedType);
    }

    private static void ThrowEntityTypeMismatch(IChange change, ObjectSnapshot prevSnapshot, Commit commit)
    {
        throw new CommitValidationException(
            $"Entity {change.EntityId} is a {prevSnapshot.Entity.DbObject.GetType().Name}, but {change.GetType().Name} targets a {change.EntityType?.Name}. " +
            $"An entity id belongs to one type. CommitId: {commit.Id}");
    }

    private static void ThrowEntityTypeMismatch(IChange change, ObjectSnapshot prevSnapshot, IObjectBase entity, Commit commit)
    {
        throw new CommitValidationException(
            $"Entity {change.EntityId} is a {prevSnapshot.Entity.DbObject.GetType().Name}, but {change.GetType().Name} produced a {entity.DbObject.GetType().Name}. " +
            $"An entity id belongs to one type. CommitId: {commit.Id}");
    }

    /// <summary>Records the entity's new state in <see cref="_staged"/>, where the rest of the cascade reads it.</summary>
    private async Task StageSnapshot(IObjectBase entity, ObjectSnapshot? prevSnapshot, ChangeContext context)
    {
        //when both snapshots are for the same commit we don't want to keep the previous, therefore the new snapshot should be root
        var isRoot = prevSnapshot is null || (prevSnapshot.IsRoot && prevSnapshot.CommitId == context.Commit.Id);
        var newSnapshot = new ObjectSnapshot(entity, context.Commit, isRoot);

        await _crdtConfig.BeforeSaveObject.Invoke(entity.DbObject, newSnapshot);

        // The first touch's prevSnapshot is the baseline's. It is only known here, but it is recorded in
        // _baselineSnapshots when the cascade is promoted: a skipped cascade leaves no snapshot of the entity, so it
        // must not leave a baseline for it either. An entity an earlier cascade touched already has its baseline.
        if (!_baselineSnapshots.ContainsKey(newSnapshot.EntityId))
        {
            _stagedBaselines.TryAdd(newSnapshot.EntityId, prevSnapshot);
        }

        _staged[newSnapshot.EntityId] = newSnapshot;
        _index.Add(newSnapshot);
    }

    /// <summary>The cascade finished, so its snapshots become each entity's newest.</summary>
    private void PromoteStaged()
    {
        foreach (var (entityId, baselineSnapshot) in _stagedBaselines)
        {
            _baselineSnapshots.TryAdd(entityId, baselineSnapshot);
        }

        foreach (var newSnapshot in _staged.Values)
        {
            if (_latestSnapshots.TryGetValue(newSnapshot.EntityId, out var superseded) && _checkpointPolicy.Supersede(superseded, by: newSnapshot))
            {
                _keptSupersededSnapshots.Add(superseded);
            }

            _latestSnapshots[newSnapshot.EntityId] = newSnapshot;
        }

        DropStaged();
    }

    /// <summary>
    /// Forgets the cascade being applied, as if none of its changes had run. Its entities stay in <see cref="_index"/>,
    /// which may list more than match.
    /// </summary>
    private void DropStaged()
    {
        _staged.Clear();
        _stagedBaselines.Clear();
    }

    public async ValueTask<ObjectSnapshot?> GetAsync(Guid entityId)
    {
        if (_staged.TryGetValue(entityId, out var staged))
        {
            return staged;
        }

        if (_latestSnapshots.TryGetValue(entityId, out var latest))
        {
            return latest;
        }

        return await _baseline.GetAsync(entityId);
    }

    public IAsyncEnumerable<ObjectSnapshot> WhereReferences(Guid entityId, bool includeDeleted, IReadOnlyCollection<string>? typeNames = null) =>
        Merge(_index.Referencing(entityId),
            s => (includeDeleted || !s.EntityIsDeleted) && s.References.Contains(entityId) && (typeNames is null || typeNames.Contains(s.TypeName)),
            _baseline.WhereReferences(entityId, includeDeleted, typeNames));

    public IAsyncEnumerable<ObjectSnapshot> WhereTypeName(string typeName, bool includeDeleted) =>
        Merge(_index.OfType(typeName), s => (includeDeleted || !s.EntityIsDeleted) && s.TypeName == typeName,
            _baseline.WhereTypeName(typeName, includeDeleted));

    private async IAsyncEnumerable<ObjectSnapshot> Merge(IReadOnlyCollection<Guid> candidates, Func<ObjectSnapshot, bool> matches,
        IAsyncEnumerable<ObjectSnapshot> fromBaseline)
    {
        // newest first: the cascade in progress, then this run's snapshots, then the baseline,
        // so we don't return an out of date copy of an entity we've already updated
        foreach (var entityId in candidates)
        {
            // neither has it when only a dropped cascade touched the entity
            var snapshot = _staged.GetValueOrDefault(entityId) ?? _latestSnapshots.GetValueOrDefault(entityId);
            if (snapshot is not null && matches(snapshot)) yield return snapshot;
        }

        await foreach (var snapshot in fromBaseline)
        {
            if (IsReplayed(snapshot.EntityId)) continue;
            yield return snapshot;
        }
    }

    public async IAsyncEnumerable<ObjectSnapshot> All()
    {
        foreach (var snapshot in _staged.Values)
        {
            yield return snapshot;
        }

        foreach (var snapshot in _latestSnapshots.Values)
        {
            if (_staged.ContainsKey(snapshot.EntityId)) continue;
            yield return snapshot;
        }

        await foreach (var snapshot in _baseline.All())
        {
            if (IsReplayed(snapshot.EntityId)) continue;
            yield return snapshot;
        }
    }

    /// <summary>whether this replay holds a newer snapshot of the entity than the baseline does</summary>
    private bool IsReplayed(Guid entityId) => _staged.ContainsKey(entityId) || _latestSnapshots.ContainsKey(entityId);

    public Task PreloadAsync(IReadOnlyCollection<Guid> entityIds) => _baseline.PreloadAsync(entityIds);

    public Task PreloadAllAsync() => _baseline.PreloadAllAsync();
}
