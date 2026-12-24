using System.Diagnostics;
using System.IO.Hashing;
using Microsoft.EntityFrameworkCore;

namespace SIL.Harmony.Core;

public record struct SimpleCommit(Guid ClientId, Guid CommitId, DateTimeOffset DateTime);

public static class QueryHelpers
{
    public static async Task<SyncState> GetSyncState(this IQueryable<CommitBase> commits)
    {
        //one query, so the count, hash and timestamp can't disagree about which commits exist
        var simpleCommits = commits.AsNoTracking()
            .Select(c => new SimpleCommit(c.ClientId, c.Id, c.HybridDateTime.DateTime))
            .AsAsyncEnumerable();

        return new SyncState(await BuildSyncState(simpleCommits));
    }

    public static async Task<ClientState[]> BuildSyncState(IAsyncEnumerable<SimpleCommit> simpleCommits)
    {
        var builders = new Dictionary<Guid, ClientStateBuilder>();
        await foreach (var (clientId, commitId, dateTime) in simpleCommits)
        {
            if (!builders.TryGetValue(clientId, out var builder))
                builders[clientId] = builder = new ClientStateBuilder { ClientId = clientId };
            builder.Add(commitId, dateTime);
        }

        return builders.Values.Select(b => b.Build()).ToArray();
    }

    public static async Task<ChangesResult<TCommit>> GetChanges<TCommit, TChange>(this IQueryable<TCommit> commits,
        SyncState remoteState) where TCommit : CommitBase<TChange>
    {
        var localState = await commits.AsNoTracking().GetSyncState();
        return new ChangesResult<TCommit>(
            await GetCommitsMissingFromRemote<TCommit, TChange>(commits, localState, remoteState).ToArrayAsync(),
            localState);
    }

    public static async IAsyncEnumerable<TCommit> GetCommitsMissingFromRemote<TCommit, TChange>(
        this IQueryable<TCommit> commits,
        SyncState localState,
        SyncState remoteState, bool includeChangeEntities = true) where TCommit : CommitBase<TChange>
    {
        commits = commits.AsNoTracking();
        if (includeChangeEntities) commits = commits.Include(c => c.ChangeEntities);
        foreach (var (localClientState, remoteClientState, plan) in PlanClients(localState, remoteState))
        {
            var clientCommits = commits.Where(c => c.ClientId == localClientState.ClientId).DefaultOrder();
            switch (plan)
            {
                case SyncPlan.SendNothing:
                    break;
                case SyncPlan.SendAll:
                case SyncPlan.SendAfterRemoteTimestamp:
                    var (missing, newer) = await FindMissing(clientCommits, localClientState, remoteClientState, plan, record: true);
                    if (missing is null)
                    {
                        await foreach (var commit in clientCommits.AsAsyncEnumerable())
                            yield return commit;
                        break;
                    }

                    //in chunks, because each id can become a query parameter
                    foreach (var ids in missing.Chunk(500))
                    {
                        await foreach (var commit in clientCommits.Where(c => ids.Contains(c.Id)).AsAsyncEnumerable())
                            yield return commit;
                    }

                    if (newer == 0) break;
                    await foreach (var commit in NewerThanHead(clientCommits, remoteClientState!).AsAsyncEnumerable())
                        yield return commit;
                    break;
            }
        }
    }

    /// <summary>
    /// How many commits <see cref="GetCommitsMissingFromRemote{TCommit,TChange}(IQueryable{TCommit},SyncState,SyncState,bool)"/>
    /// returns for the same states, without loading them.
    /// </summary>
    public static async Task<int> CountCommitsMissingFromRemote(this IQueryable<CommitBase> commits,
        SyncState localState,
        SyncState remoteState)
    {
        commits = commits.AsNoTracking();
        var count = 0;
        foreach (var local in localState.ClientStates)
        {
            var remote = remoteState.GetClientState(local.ClientId);
            var plan = PlanFor(local, remote);
            if (plan is SyncPlan.SendNothing) continue;
            var clientCommits = commits.Where(c => c.ClientId == local.ClientId).DefaultOrder();
            //nothing is sent, so nothing is recorded as a recovery
            var (missing, newer) = await FindMissing(clientCommits, local, remote, plan, record: false);
            count += missing is null ? local.CommitCount : missing.Length + newer;
        }
        return count;
    }

    private enum SyncPlan
    {
        SendNothing,
        SendAll,
        SendAfterRemoteTimestamp
    }

    private static SyncPlan PlanFor(ClientState local, ClientState? remote)
    {
        //the remote has never seen this client, so push everything
        if (remote is null)
            return SyncPlan.SendAll;
        //an older peer reports a head and nothing else, so timestamps are all we can compare
        if (remote.OnlyHasTimestamp)
            return local.MaxTimestamp > remote.MaxTimestamp ? SyncPlan.SendAfterRemoteTimestamp : SyncPlan.SendNothing;
        //local and remote agree on this client, nothing to sync.
        //the hash alone isn't enough: a commit id stored twice XORs back out of it, so the count has to match too.
        if (local == remote)
            return SyncPlan.SendNothing;
        if (local.MaxTimestamp > remote.MaxTimestamp)
            return SyncPlan.SendAfterRemoteTimestamp;
        //same head but different commits: whoever has at least as many pushes everything.
        //if we have fewer we assume the remote has ours, which may be a false positive we catch next sync.
        return local.CommitCount >= remote.CommitCount ? SyncPlan.SendAll : SyncPlan.SendNothing;
    }

    //planning only reads the two states, so the span ends before either iterator yields and Activity.Current never crosses a yield
    private static (ClientState Local, ClientState? Remote, SyncPlan Plan)[] PlanClients(SyncState localState, SyncState remoteState)
    {
        using var activity = StartPlanActivity(remoteState);
        return [.. localState.ClientStates.Select(local =>
        {
            var remote = remoteState.GetClientState(local.ClientId);
            return (local, remote, PlanAndRecordRecovery(activity, local, remote));
        })];
    }

    private static Activity? StartPlanActivity(SyncState remoteState)
    {
        var activity = HarmonyActivitySource.Source.StartActivity(nameof(PlanClients));
        if (activity is { IsAllDataRequested: true } && remoteState.ClientStates.Any(c => c.OnlyHasTimestamp))
            activity.SetTag("harmony.sync.remote_heads_only", true);
        return activity;
    }

    private static SyncPlan PlanAndRecordRecovery(Activity? activity, ClientState local, ClientState? remote)
    {
        var plan = PlanFor(local, remote);
        if (activity is { IsAllDataRequested: true } && remote is { OnlyHasTimestamp: false } && IsRecovering(local, remote))
            RecordRecovery(activity, local, remote, plan);
        return plan;
    }

    //a side sends its whole history for this client only when PlanFor falls back to recovery
    private static bool IsRecovering(ClientState local, ClientState remote) =>
        local != remote
        && (PlanFor(local, remote) == SyncPlan.SendAll || PlanFor(remote, local) == SyncPlan.SendAll);

    private static void RecordRecovery(Activity activity, ClientState local, ClientState remote, SyncPlan plan)
    {
        activity.AddEvent(new ActivityEvent("harmony.sync.recovery", tags: new ActivityTagsCollection
        {
            ["harmony.client_id"] = local.ClientId.ToString(),
            ["harmony.plan"] = plan.ToString(),
            ["harmony.local.commit_count"] = local.CommitCount,
            ["harmony.local.max_timestamp"] = local.MaxTimestamp,
            //OTLP has no unsigned 64-bit attribute type
            ["harmony.local.hash"] = local.Hash.ToString("x16"),
            ["harmony.remote.commit_count"] = remote.CommitCount,
            ["harmony.remote.max_timestamp"] = remote.MaxTimestamp,
            ["harmony.remote.hash"] = remote.Hash.ToString("x16")
        }));
    }

    //heads are whole milliseconds and commits aren't, so everything in the head's millisecond counts as up to the head
    private static DateTimeOffset AfterHead(ClientState remote) =>
        DateTimeOffset.FromUnixTimeMilliseconds(remote.MaxTimestamp + 1);

    private static IQueryable<TCommit> NewerThanHead<TCommit>(IQueryable<TCommit> clientCommits, ClientState remote)
        where TCommit : CommitBase
    {
        var afterHead = AfterHead(remote);
        return clientCommits.Where(c => c.HybridDateTime.DateTime >= afterHead);
    }

    /// <returns>
    /// The ids the remote lacks up to its head, null when it needs the whole history, and how many commits come after its head.
    /// </returns>
    private static async Task<(Guid[]? Missing, int Newer)> FindMissing<TCommit>(IQueryable<TCommit> clientCommits,
        ClientState local,
        ClientState? remote,
        SyncPlan plan,
        bool record) where TCommit : CommitBase
    {
        if (remote is null) return (null, 0);
        //a remote with the same head has nothing after it
        if (plan is SyncPlan.SendAll)
            return (MissingCommits.Find(local, remote, [], await Simplify(clientCommits)), 0);

        var newer = await Simplify(NewerThanHead(clientCommits, remote));
        if (!HasGapToRecover(local, remote, newer, plan, record)) return ([], newer.Length);
        var afterHead = AfterHead(remote);
        var older = await Simplify(clientCommits.Where(c => c.HybridDateTime.DateTime < afterHead));
        return (MissingCommits.Find(local, remote, newer, older), newer.Length);
    }

    private static Task<SimpleCommit[]> Simplify<TCommit>(IQueryable<TCommit> commits) where TCommit : CommitBase =>
        commits.Select(c => new SimpleCommit(c.ClientId, c.Id, c.HybridDateTime.DateTime)).ToArrayAsync();

    private static SimpleCommit[] Simplify(CommitBase[] commits) =>
        Array.ConvertAll(commits, c => new SimpleCommit(c.ClientId, c.Id, c.DateTime));

    private static bool HasGapToRecover(ClientState local, ClientState remote, SimpleCommit[] newer, SyncPlan plan, bool record = true)
    {
        //PlanClients found and recorded this one
        if (plan is SyncPlan.SendAll) return true;
        if (!MissingCommits.HasGap(local, remote, newer)) return false;
        if (!record) return true;
        using var activity = HarmonyActivitySource.Source.StartActivity(nameof(MissingCommits.HasGap));
        if (activity is { IsAllDataRequested: true }) RecordRecovery(activity, local, remote, SyncPlan.SendAll);
        return true;
    }

    public static SortedSet<T> ToSortedSet<T>(this IEnumerable<T> queryable) where T : CommitBase
    {
        return [.. queryable];
    }

    public static async Task<SortedSet<T>> ToSortedSetAsync<T>(this IQueryable<T> queryable) where T : CommitBase
    {
        var set = new SortedSet<T>();
        await foreach (var item in queryable.AsAsyncEnumerable())
        {
            set.Add(item);
        }
        return set;
    }

    public static IEnumerable<TCommit> GetCommitsMissingFromRemote<TCommit, TChange>(
        this IEnumerable<TCommit> commits,
        SyncState localState,
        SyncState remoteState) where TCommit : CommitBase<TChange>
    {
        foreach (var (localClientState, remoteClientState, plan) in PlanClients(localState, remoteState))
        {
            var clientCommits = commits.Where(c => c.ClientId == localClientState.ClientId).DefaultOrder();
            switch (plan)
            {
                case SyncPlan.SendNothing:
                    break;
                case SyncPlan.SendAll:
                case SyncPlan.SendAfterRemoteTimestamp:
                    var ordered = clientCommits.ToArray();
                    var newerCommits = plan is SyncPlan.SendAll ? [] : NewerThanHead(ordered.AsQueryable(), remoteClientState!).ToArray();
                    var older = ordered[..^newerCommits.Length];
                    var newer = Simplify(newerCommits);
                    //null means the remote needs the whole history
                    Guid[]? missing = [];
                    if (remoteClientState is null) missing = null;
                    else if (HasGapToRecover(localClientState, remoteClientState, newer, plan))
                        missing = MissingCommits.Find(localClientState, remoteClientState, newer, Simplify(older));

                    IEnumerable<TCommit> toSend = missing is null ? ordered : [.. older.IntersectBy(missing, c => c.Id), .. newerCommits];
                    foreach (var commit in toSend)
                        yield return commit;
                    break;
            }
        }
    }

    public static IQueryable<T> DefaultOrder<T>(this IQueryable<T> queryable) where T : CommitBase
    {
        return queryable
            .OrderBy(c => c.HybridDateTime.DateTime)
            .ThenBy(c => c.HybridDateTime.Counter)
            .ThenBy(c => c.Id);
    }

    public static IEnumerable<T> DefaultOrder<T>(this IEnumerable<T> queryable) where T : CommitBase
    {
        return queryable
            .OrderBy(c => c.HybridDateTime.DateTime)
            .ThenBy(c => c.HybridDateTime.Counter)
            .ThenBy(c => c.Id);
    }

    public static IQueryable<T> DefaultOrderDescending<T>(this IQueryable<T> queryable) where T : CommitBase
    {
        return queryable
            .OrderByDescending(c => c.HybridDateTime.DateTime)
            .ThenByDescending(c => c.HybridDateTime.Counter)
            .ThenByDescending(c => c.Id);
    }

    //the leading DateTime bound in WhereAfter and WhereBefore is implied by the terms after it. It's there because a database
    //can seek the (DateTime, Counter, Id) index on a plain range, but often scans every commit for the OR alone
    public static IQueryable<T> WhereAfter<T>(this IQueryable<T> queryable, T after, bool inclusive = false) where T : CommitBase
    {
        if (inclusive)
        {
            return queryable.Where(c => (after.HybridDateTime.DateTime <= c.HybridDateTime.DateTime
                && (after.HybridDateTime.DateTime < c.HybridDateTime.DateTime
                || (after.HybridDateTime.DateTime == c.HybridDateTime.DateTime && after.HybridDateTime.Counter < c.HybridDateTime.Counter)
                || (after.HybridDateTime.DateTime == c.HybridDateTime.DateTime && after.HybridDateTime.Counter == c.HybridDateTime.Counter && after.Id < c.Id)))
            || c.Id == after.Id);
        }
        return queryable.Where(c => after.HybridDateTime.DateTime <= c.HybridDateTime.DateTime
        && (after.HybridDateTime.DateTime < c.HybridDateTime.DateTime
        || (after.HybridDateTime.DateTime == c.HybridDateTime.DateTime && after.HybridDateTime.Counter < c.HybridDateTime.Counter)
        || (after.HybridDateTime.DateTime == c.HybridDateTime.DateTime && after.HybridDateTime.Counter == c.HybridDateTime.Counter && after.Id < c.Id)));
    }

    public static IQueryable<T> WhereBefore<T>(this IQueryable<T> queryable, T before, bool inclusive = false) where T : CommitBase
    {
        if (inclusive)
        {
            return queryable.Where(c => (c.HybridDateTime.DateTime <= before.HybridDateTime.DateTime
                && (c.HybridDateTime.DateTime < before.HybridDateTime.DateTime
                || (c.HybridDateTime.DateTime == before.HybridDateTime.DateTime && c.HybridDateTime.Counter < before.HybridDateTime.Counter)
                || (c.HybridDateTime.DateTime == before.HybridDateTime.DateTime && c.HybridDateTime.Counter == before.HybridDateTime.Counter && c.Id < before.Id)))
            || c.Id == before.Id);
        }
        return queryable.Where(c => c.HybridDateTime.DateTime <= before.HybridDateTime.DateTime
        && (c.HybridDateTime.DateTime < before.HybridDateTime.DateTime
        || (c.HybridDateTime.DateTime == before.HybridDateTime.DateTime && c.HybridDateTime.Counter < before.HybridDateTime.Counter)
        || (c.HybridDateTime.DateTime == before.HybridDateTime.DateTime && c.HybridDateTime.Counter == before.HybridDateTime.Counter && c.Id < before.Id)));
    }
}
