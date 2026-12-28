using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIL.Harmony.Config;
using SIL.Harmony.Db;

namespace SIL.Harmony;

/// <summary>
/// How strictly a replay treats a change whose entity id already belongs to another type.
/// Only commits authored on this client are strict: the author can still fix the bug, and the surrounding
/// transaction rolls back. Commits arriving by sync, or replayed from history, are already shared,
/// so they are applied leniently (the change is skipped) rather than poisoning every client's replay.
/// A replay window usually contains older commits beside the new ones, which is why policy is per commit.
/// The default value is lenient.
/// </summary>
internal readonly record struct ReplayPolicy(IReadOnlySet<Guid>? StrictCommitIds)
{
    public static ReplayPolicy Lenient => default;

    /// <summary>Strict for <paramref name="authoredCommits"/>, lenient for every other commit in the window.</summary>
    public static ReplayPolicy StrictFor(IEnumerable<Commit> authoredCommits) =>
        new(authoredCommits.Select(c => c.Id).ToHashSet());

    public bool IsStrict(Guid commitId) => StrictCommitIds?.Contains(commitId) ?? false;
}

/// <summary>
/// Replays commits into snapshots, creating a <see cref="SnapshotWorker"/> per replay.
/// Callers of the persisting methods hold the repository lock and a transaction.
/// </summary>
internal class SnapshotReplay(IOptions<HarmonyConfig> config, ILogger<SnapshotWorker> logger)
{
    private HarmonyConfig Config => config.Value;

    /// <inheritdoc cref="SnapshotWorker.ReplayCommits"/>
    public Task<ISnapshotView> ReplayCommits(ISnapshotView baseline, SortedSet<Commit> commits)
    {
        return SnapshotWorker.ReplayCommits(baseline, commits, Config, logger);
    }

    /// <inheritdoc cref="SnapshotWorker.FindSkippedChange"/>
    public Task<SkippedChange?> FindSkippedChange(ISnapshotView baseline, SortedSet<Commit> commits)
    {
        return SnapshotWorker.FindSkippedChange(baseline, commits, Config, logger);
    }

    /// <summary>
    /// Rebuilds every snapshot the window covers by replaying its commits onto the state it resumes from.
    /// A window resuming from nothing rebuilds all of history.
    /// </summary>
    public async Task UpdateSnapshots(CrdtRepository repo, CrdtRepository.ReplayWindow window, ReplayPolicy policy)
    {
        var (checkpoint, commitsToApply) = window;
        if (commitsToApply.Count == 0) return;
        if (checkpoint is null && policy == ReplayPolicy.Lenient && commitsToApply.Sum(c => c.ChangeEntities.Count) > RebuildBatchChanges)
        {
            //all of history, usually a project's first download. The commits are saved, so it can be read back in batches
            repo.ClearChangeTracker();
            await RegenerateAll(repo);
            return;
        }

        //read before the delete below rewinds them. A replay from nothing skips this, it rebuilds every projected row anyway
        var rewoundIds = checkpoint is not null && repo.ProjectsTables ? await repo.EntityIdsRewoundBy(checkpoint) : [];
        var rewound = repo.ShouldNotifyProjectedChanges() ? await repo.CurrentSnapshots(rewoundIds) : [];

        ISnapshotView baseline;
        Dictionary<Guid, ObjectSnapshot> rewoundRoots = [];
        // A database with no checkpoints replays all of history,
        // which is what we want, because it will trigger creating checkpoints
        if (checkpoint is null)
        {
            await repo.DeleteSnapshotsAndProjectedTables();
            //the delete left the table empty, so there's nothing to query
            baseline = EmptySnapshotView.Instance;
        }
        else
        {
            rewoundRoots = await repo.DeleteSnapshotsAfter(checkpoint.Commit);
            //the current table is the state at the checkpoint, because the delete above just made it so
            baseline = repo.CurrentSnapshotView();
        }

        await PreloadTouched(baseline, commitsToApply);
        var replay = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(baseline, commitsToApply, Config, logger, policy);
        var staleRows = await RowsTheReplayLeftStale(baseline, rewoundIds, rewoundRoots, replay);
        await repo.AddSnapshots(replay.Snapshots, replay.CheckpointFlags, staleRows, PreBatchSnapshots(replay, rewound));
        await repo.RememberSkipped(replay.FirstSkipped);
    }

    /// <summary>
    /// The projected rows of the rewound entities the replay didn't produce again, e.g. because a late commit stopped the
    /// cascade or the dynamic change that had changed them. Such a row still holds the rewound state, so it is rewritten
    /// from the entity's baseline snapshot, which is current again. An entity without one was created by a dynamic change
    /// that no longer happens, so its row goes, and so does the row of an entity whose id is another type's now.
    /// </summary>
    private static async Task<List<ProjectedWrite>> RowsTheReplayLeftStale(
        ISnapshotView baseline,
        List<Guid> rewoundIds,
        Dictionary<Guid, ObjectSnapshot> rewoundRoots,
        SnapshotWorker.ReplayResult replay)
    {
        //ordered, so the batch an app is notified with is the same on every run
        var staleIds = rewoundIds.Where(id => !replay.BaselineSnapshots.ContainsKey(id)).Order().ToArray();
        await baseline.PreloadAsync(staleIds);
        var rows = new List<ProjectedWrite>(staleIds.Length);
        //a late commit can claim the id of an entity a dynamic change created, or that sorted before, for another type.
        //The new row is in another table then
        foreach (var replayed in replay.Snapshots.DistinctBy(s => s.EntityId).OrderBy(s => s.EntityId))
        {
            if (rewoundRoots.TryGetValue(replayed.EntityId, out var root) &&
                root.Entity.DbObject.GetType() != replayed.Entity.DbObject.GetType())
            {
                rows.Add(new ProjectedWrite(root, IsDelete: true));
            }
        }

        foreach (var entityId in staleIds)
        {
            if (await baseline.GetAsync(entityId) is { } snapshot)
            {
                rows.Add(new ProjectedWrite(snapshot, IsDelete: snapshot.EntityIsDeleted));
            }
            else
            {
                rows.Add(new ProjectedWrite(rewoundRoots[entityId], IsDelete: true));
            }
        }
        return rows;
    }

    /// <summary>
    /// Each changed entity's snapshot from before this batch: the current one the rewind deleted if there was one,
    /// otherwise the one in the checkpoint baseline. A rewound entity is included even when the replay gave it no
    /// snapshot, because its projected row is still rewritten.
    /// </summary>
    private static Dictionary<Guid, ObjectSnapshot?> PreBatchSnapshots(
        SnapshotWorker.ReplayResult replay,
        Dictionary<Guid, ObjectSnapshot> rewound)
    {
        var preBatch = new Dictionary<Guid, ObjectSnapshot?>(replay.BaselineSnapshots);
        foreach (var (entityId, snapshot) in rewound) preBatch[entityId] = snapshot;
        return preBatch;
    }

    /// <summary>How many changes a rebuild loads and applies at once.</summary>
    internal const int RebuildBatchChanges = 2000;

    /// <summary>
    /// Rebuilds every snapshot from all of history, a batch of commits at a time so memory doesn't grow with the history.
    /// The projected tables are filled at the end: rows as of a commit in between can break a unique index that the
    /// final ones don't.
    /// </summary>
    public async Task RegenerateAll(CrdtRepository repo, int batchChanges = RebuildBatchChanges)
    {
        await repo.DeleteSnapshotsAndProjectedTables();
        var index = new SnapshotIndex();
        List<Guid> entityIds = [];
        SkippedChange? firstSkipped = null;
        ISnapshotView baseline = EmptySnapshotView.Instance;
        await foreach (var commits in repo.WholeHistoryInBatches(batchChanges))
        {
            await PreloadTouched(baseline, commits);
            var replay = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(baseline, commits, Config, logger);
            await repo.AddSnapshotsWithoutProjecting(replay.Snapshots, replay.CheckpointFlags);
            foreach (var snapshot in replay.Snapshots) index.Add(snapshot);
            //an entity the baseline doesn't have is new, and the replay lists them in the order it first touched them
            entityIds.AddRange(replay.BaselineSnapshots.Where(e => e.Value is null).Select(e => e.Key));
            firstSkipped ??= replay.FirstSkipped;
            repo.ClearChangeTracker();
            baseline = repo.CurrentSnapshotView(index);
        }

        await repo.ProjectCurrentSnapshots(entityIds);
        await repo.RememberSkipped(firstSkipped);
    }

    /// <summary>
    /// One query for every entity the commits touch. Not worth skipping for small batches: a lookup per entity saves
    /// at most ~0.2ms on a single-entity write and is slower from 2 entities up.
    /// </summary>
    public async Task PreloadTouched(ISnapshotView baseline, IEnumerable<Commit> commits)
    {
        var entityIds = commits.SelectMany(c => c.ChangeEntities.Select(ce => ce.EntityId)).ToHashSet();
        await baseline.PreloadAsync(entityIds);
    }
}
