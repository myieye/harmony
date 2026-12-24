namespace SIL.Harmony.Core;

/// <summary>
/// Finds which commits of one client a remote lacks up to its head, from no more than its commit count and hash. Without
/// that its whole history would have to be sent, again on every sync if the remote can never store what it lacks
/// (e.g. because it has the commit id under another client id).
/// </summary>
internal static class MissingCommits
{
    /// <param name="older">all commits of the client up to the remote's head, in <see cref="QueryHelpers.DefaultOrder{T}(IQueryable{T})"/></param>
    /// <returns>the ids the remote lacks, or null when that can't be told</returns>
    public static Guid[]? Find(ClientState local, ClientState remote, SimpleCommit[] newer, SimpleCommit[] older)
    {
        var (count, hash) = Difference(local, remote, newer);
        return FindByHash(older, count, hash);
    }

    /// <summary>
    /// A head doesn't prove the remote has everything before it: a client whose clock was set back, or that has two clocks,
    /// can still write a commit at or before a head it already sent. So the remote's count and hash have to match ours
    /// without the commits after its head. Subtracting those is cheaper than reading the ones before it, which can be the whole history.
    /// </summary>
    public static bool HasGap(ClientState local, ClientState remote, SimpleCommit[] newer)
    {
        //an older peer reports nothing to compare
        if (remote.OnlyHasTimestamp) return false;
        var (count, hash) = Difference(local, remote, newer);
        if (count == 0 && hash == 0) return false;
        //commits stored since the local state was read are only in newer, which is no gap
        return FindByHash(newer, -count, hash) is null;
    }

    //a long, so a remote that reports nonsense can't overflow it
    private static (long Count, ulong Hash) Difference(ClientState local, ClientState remote, SimpleCommit[] newer)
    {
        //XOR takes a commit back out of the hash
        var hash = local.Hash ^ remote.Hash;
        foreach (var commit in newer) hash ^= ClientStateBuilder.HashOf(commit.CommitId);
        return ((long)local.CommitCount - newer.Length - remote.CommitCount, hash);
    }

    /// <summary>
    /// The commits that make up the hash. Trying every combination would take forever, so it looks for a run of commits
    /// (written while a clock was behind, or lost from the end) and for any two. Without a commit stored twice a match
    /// means the remote has exactly the others, a wrong one would need a 64-bit collision.
    /// </summary>
    private static Guid[]? FindByHash(SimpleCommit[] commits, long count, ulong hash)
    {
        if (count <= 0 || count > commits.Length) return null;
        var hashes = Array.ConvertAll(commits, c => ClientStateBuilder.HashOf(c.CommitId));
        //a commit stored twice is in the count and not in the hash, so the two no longer tell which commits differ
        if (hashes.Distinct().Count() != hashes.Length) return null;

        var runHash = 0ul;
        for (var i = 0; i < hashes.Length; i++)
        {
            runHash ^= hashes[i];
            if (i >= count) runHash ^= hashes[i - count];
            if (i >= count - 1 && runHash == hash)
                return [.. commits.Skip(i + 1 - (int)count).Take((int)count).Select(c => c.CommitId)];
        }

        if (count != 2) return null;
        var indexByHash = new Dictionary<ulong, int>(hashes.Length);
        for (var i = 0; i < hashes.Length; i++)
        {
            if (indexByHash.TryGetValue(hash ^ hashes[i], out var other))
                return [commits[other].CommitId, commits[i].CommitId];
            indexByHash[hashes[i]] = i;
        }
        return null;
    }
}
