using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using SIL.Harmony.Changes;

namespace SIL.Harmony;

internal class JsonSyncable : ISyncable
{
    private readonly DirectoryInfo _rootDir;
    private readonly JsonSerializerOptions _serializerOptions;
    private readonly ILogger _logger;
    private readonly SyncService _syncService;
    private static readonly ConcurrentDictionary<Guid, AsyncLock> ClientLocks = new();

    public const string FilenamePrefix = "client_";
    public const string FilenameExtension = ".jsonl";

    public JsonSyncable(DirectoryInfo dir, JsonSerializerOptions serializerOptions, SyncService syncService, ILogger logger)
    {
        if (!dir.Exists) dir.Create();
        _rootDir = dir;
        _serializerOptions = serializerOptions;
        _logger = logger;
        _syncService = syncService;
    }

    public async Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits)
    {
        var incoming = commits.ToArray();
        if (incoming.Length == 0) return [];

        //GetSyncState already claims the commits in stray files, so a sender leaves them out. Saving them here keeps the
        //client files complete by themselves, for when a stray file is deleted and for versions that can't read one
        var strayFiles = AllClientFiles().Where(f => !IsNamedForAClient(f)).ToArray();
        var strayCommits = await ReadFilesAsync(strayFiles, c => c, c => c.Id);
        var strayIds = strayCommits.Select(c => c.Id).ToHashSet();
        var groups = strayCommits.Concat(incoming).GroupBy(c => c.ClientId);

        var added = new ConcurrentBag<Commit>();
        await Parallel.ForEachAsync(groups, async (group, ct) =>
        {
            using (await ClientLocks.GetOrAdd(group.Key, _ => new AsyncLock()).LockAsync())
            {
                var file = FileForClientId(group.Key);
                await RepairTrailingFragmentAsync(file, ct);
                var existingIds = await GetExistingCommitIdsAsync(file, ct);
                var newCommits = group.Where(c => existingIds.Add(c.Id)).DefaultOrder().ToArray();
                if (newCommits.Length == 0) return;

                await using var stream = new StreamWriter(file.FullName, append: true);
                foreach (var commit in newCommits)
                {
                    WriteCommit(stream, commit);
                    if (!strayIds.Contains(commit.Id)) added.Add(commit);
                }
            }
        });
        return [.. added.DefaultOrder()];
    }

    public async Task<SyncState> GetSyncState()
    {
        var commits = await ReadFilesAsync(AllClientFiles(), ToSimpleCommit, c => c.CommitId);
        return await BuildSyncState(commits);
    }

    public async Task<ChangesResult<Commit>> GetChanges(SyncState otherHeads)
    {
        var allCommits = await ReadFilesAsync(AllClientFiles(), c => c, c => c.Id);
        var localState = await BuildSyncState(allCommits.Select(ToSimpleCommit));
        var missing = allCommits.GetCommitsMissingFromRemote<Commit, IChange>(localState, otherHeads).ToArray();
        return new ChangesResult<Commit>(missing, localState);
    }

    public Task<SyncResults> SyncWith(ISyncable remoteModel)
    {
        return _syncService.SyncWith(this, remoteModel);
    }

    public Task SyncMany(ISyncable[] remotes)
    {
        return _syncService.SyncMany(this, remotes);
    }

    public ValueTask<bool> ShouldSync()
    {
        return new ValueTask<bool>(true);
    }

    private IEnumerable<FileInfo> AllClientFiles()
    {
        return _rootDir.EnumerateFiles($"{FilenamePrefix}*{FilenameExtension}");
    }

    private FileInfo FileForClientId(Guid clientId)
    {
        return new FileInfo(Path.Join(_rootDir.FullName, FileNameForClientId(clientId)));
    }

    private static string FileNameForClientId(Guid clientId) => $"{FilenamePrefix}{clientId}{FilenameExtension}";

    /// <summary>
    /// False for a stray file, like the "client_{id} (1).jsonl" that copy tools and cloud folders make when both sides changed.
    /// It can hold commits that no other file has, so it's read too, but never written. An id in upper case is stray too:
    /// where file names are case-sensitive, that's another file than the one <see cref="FileForClientId"/> writes.
    /// </summary>
    private static bool IsNamedForAClient(FileInfo file)
    {
        return Guid.TryParseExact(file.Name[FilenamePrefix.Length..^FilenameExtension.Length], "D", out var clientId)
            && file.Name == FileNameForClientId(clientId);
    }

    private static SimpleCommit ToSimpleCommit(Commit commit) => new(commit.ClientId, commit.Id, commit.DateTime);

    private static async Task<SyncState> BuildSyncState(IEnumerable<SimpleCommit> commits)
    {
        return new SyncState(await QueryHelpers.BuildSyncState(commits.ToAsyncEnumerable()));
    }

    /// <summary>Reads each commit once, however many files hold it. The files named for a client win over stray ones.</summary>
    private async Task<T[]> ReadFilesAsync<T>(IEnumerable<FileInfo> files, Func<Commit, T> select, Func<T, Guid> commitId)
    {
        var ordered = files.OrderByDescending(IsNamedForAClient).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var commits = new T[ordered.Length][];
        await Parallel.ForAsync(0, ordered.Length, async (i, ct) =>
        {
            commits[i] = await ReadAllCommitsAsync(ordered[i], ct).Select(select).ToArrayAsync(ct);
        });
        return [.. commits.SelectMany(c => c).DistinctBy(commitId)];
    }

    private async IAsyncEnumerable<Commit> ReadAllCommitsAsync(FileInfo file, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!file.Exists)
            yield break;

        await using var stream = file.OpenRead();
        if (stream.Length == 0)
            yield break;
        var endsWithNewline = await EndsWithNewlineAsync(stream, cancellationToken);
        using var reader = new StreamReader(stream);
        var line = await reader.ReadLineAsync(cancellationToken);
        while (line is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = await reader.ReadLineAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(line))
            {
                Commit? commit;
                //an unterminated last line is most likely a write that was interrupted (e.g. a drive pulled mid-sync),
                //the commit still exists on the client that wrote it, so it will be re-sent on the next sync
                if (next is null && !endsWithNewline)
                {
                    if (!TryDeserializeCommit(line, out commit))
                    {
                        _logger.LogWarning("Ignoring incomplete trailing line in {File}", file.FullName);
                        yield break;
                    }
                }
                else if (!TryDeserializeCommit(line, out commit))
                {
                    //a stray file may never have been ours, so junk in it must not stop the sync. A commit we can't
                    //understand must, or its changes would go missing unnoticed
                    if (IsNamedForAClient(file) || LooksLikeACommit(line))
                        commit = JsonSerializer.Deserialize<Commit>(line, _serializerOptions);
                    else
                        _logger.LogWarning("Ignoring a line that isn't a commit in {File}", file.FullName);
                }

                if (commit is not null)
                    yield return commit;
            }
            line = next;
        }
    }

    /// <summary>
    /// Ensures the file ends with a newline so the next append starts on its own line.
    /// A complete commit missing only its newline gets one; an incomplete fragment is truncated away.
    /// Must be called while holding the client lock.
    /// </summary>
    private async Task RepairTrailingFragmentAsync(FileInfo file, CancellationToken cancellationToken)
    {
        if (!file.Exists)
            return;

        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var fragmentStart = await FindEndOfLastCompleteLineAsync(stream, cancellationToken);
        if (fragmentStart == stream.Length)
            return;

        var fragment = new byte[stream.Length - fragmentStart];
        stream.Position = fragmentStart;
        await stream.ReadExactlyAsync(fragment, cancellationToken);
        if (TryDeserializeCommit(fragment, out _))
        {
            stream.Position = stream.Length;
            await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
        }
        else
        {
            _logger.LogWarning("Truncating incomplete trailing line ({Length} bytes) from {File}", fragment.Length, file.FullName);
            stream.SetLength(fragmentStart);
        }
    }

    private static async Task<bool> EndsWithNewlineAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var lastByte = new byte[1];
        stream.Position = stream.Length - 1;
        await stream.ReadExactlyAsync(lastByte, cancellationToken);
        stream.Position = 0;
        return lastByte[0] == (byte)'\n';
    }

    /// <returns>The position just past the last '\n' in the file, or 0 if there is none.</returns>
    private static async Task<long> FindEndOfLastCompleteLineAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var end = stream.Length;
        while (end > 0)
        {
            var start = Math.Max(0, end - buffer.Length);
            var count = (int)(end - start);
            stream.Position = start;
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
            //'\n' never occurs inside a multi-byte UTF-8 sequence, so a byte search is safe
            var index = buffer.AsSpan(0, count).LastIndexOf((byte)'\n');
            if (index >= 0)
                return start + index + 1;
            end = start;
        }
        return 0;
    }

    private static bool LooksLikeACommit(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(nameof(Commit.ChangeEntities), out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TryDeserializeCommit(string json, out Commit? commit)
    {
        try
        {
            commit = JsonSerializer.Deserialize<Commit>(json, _serializerOptions);
            return true;
        }
        catch (JsonException)
        {
            commit = null;
            return false;
        }
    }

    private bool TryDeserializeCommit(ReadOnlySpan<byte> utf8Json, out Commit? commit)
    {
        try
        {
            commit = JsonSerializer.Deserialize<Commit>(utf8Json, _serializerOptions);
            return true;
        }
        catch (JsonException)
        {
            commit = null;
            return false;
        }
    }

    private async Task<HashSet<Guid>> GetExistingCommitIdsAsync(FileInfo file, CancellationToken cancellationToken)
    {
        return await ReadAllCommitsAsync(file, cancellationToken).Select(c => c.Id)
            .ToHashSetAsync(cancellationToken: cancellationToken);
    }

    private void WriteCommit(StreamWriter stream, Commit commit)
    {
        var json = JsonSerializer.Serialize(commit, _serializerOptions);
        stream.WriteLine(json);
    }
}
