using System.Runtime.ExceptionServices;
using System.Text.Json;
namespace SIL.Harmony;

internal class SyncService(JsonSerializerOptions serializerOptions)
{
    public async Task<SyncResults> SyncWithResourceUpload<TMetadata>(DataModel localModel,
        ISyncable remoteModel,
        ResourceService<TMetadata> resourceService,
        IRemoteResourceService<TMetadata> remoteResourceService,
        Guid localClientId) where TMetadata : class
    {
        await resourceService.UploadPendingResources(localClientId, remoteResourceService);
        return await localModel.SyncWith(remoteModel);
    }
    /// <summary>
    /// Syncs two ISyncables, each over the wire or in memory. Prefer the remote one to be over the wire for the best performance.
    /// </summary>
    public async Task<SyncResults> SyncWith(ISyncable localModel, ISyncable remoteModel)
    {
        if (!await localModel.ShouldSync() || !await remoteModel.ShouldSync()) return new SyncResults([], [], false);
        var localSyncState = await localModel.GetSyncState();
        var (missingFromLocal, remoteSyncState) = await remoteModel.GetChanges(localSyncState);
        //todo abort if local and remote heads are the same
        var (missingFromRemote, _) = await localModel.GetChanges(remoteSyncState);
        if (localModel is DataModel && remoteModel is DataModel)
        {
            //cloning just to simulate the objects going over the wire
            missingFromLocal = Clone(missingFromLocal);
            missingFromRemote = Clone(missingFromRemote);
        }
        var pullTask = TryAddRange(localModel, missingFromLocal);
        var pushTask = TryPush(remoteModel, missingFromRemote, remoteSyncState);
        var (pulled, pullError) = await pullTask;
        var (pushed, pushError) = await pushTask;
        ThrowIfAnyErrors([pullError, pushError]);
        return new SyncResults(pulled, pushed, true);
    }
    public async Task SyncMany(ISyncable localModel, ISyncable[] remotes)
    {
        var localSyncState = await localModel.GetSyncState();
        var remoteSyncStates = new SyncState[remotes.Length];
        List<Exception?> errors = [];
        for (var i = 0; i < remotes.Length; i++)
        {
            var remote = remotes[i];
            var (missingFromLocal, remoteSyncState) = await remote.GetChanges(localSyncState);
            if (localModel is DataModel && remote is DataModel)
            {
                //cloning just to simulate the objects going over the wire
                missingFromLocal = Clone(missingFromLocal);
            }
            remoteSyncStates[i] = remoteSyncState;
            errors.Add((await TryAddRange(localModel, missingFromLocal)).Error);
        }
        // Now the localModel has the changes it could apply from all remotes, so all remotes will get the changes from the localModel as well as all other remotes
        for (var i = 0; i < remotes.Length; i++)
        {
            var remote = remotes[i];
            var remoteSyncState = remoteSyncStates[i];
            var (missingFromRemote, _) = await localModel.GetChanges(remoteSyncState);
            if (localModel is DataModel && remote is DataModel)
            {
                //cloning just to simulate the objects going over the wire
                missingFromRemote = Clone(missingFromRemote);
            }
            errors.Add((await TryPush(remote, missingFromRemote, remoteSyncState)).Error);
        }
        ThrowIfAnyErrors(errors);
    }

    /// <summary>
    /// Commits up to the remote's head only repair a gap, and that can be a whole history. When the push fails because they are
    /// refused, or too many for the connection, the new commits are sent without them so that edits still arrive.
    /// </summary>
    private static async Task<(Commit[] Added, Exception? Error)> TryPush(ISyncable remote, Commit[] commits, SyncState remoteState)
    {
        var push = await TryAddRange(remote, commits);
        if (push.Error is null) return push;
        Commit[] newCommits = [.. commits.Where(c => remoteState.GetClientState(c.ClientId) is not { } state
                                                     || c.DateTime.ToUnixTimeMilliseconds() > state.MaxTimestamp)];
        if (newCommits.Length == 0 || newCommits.Length == commits.Length) return push;
        //the gap is still there, so the next sync tries again. One without new commits then reports the error,
        //this one doesn't when the new commits arrive, so the failure is traced
        using var activity = HarmonyActivitySource.Source.StartActivity(nameof(TryPush));
        activity?.AddException(push.Error);
        return await TryAddRange(remote, newCommits);
    }

    //don't fail fast: if neither direction lands, the next sync sends the same commits and fails the same way
    private static async Task<(Commit[] Added, Exception? Error)> TryAddRange(ISyncable model, Commit[] commits)
    {
        if (commits.Length == 0) return ([], null);
        try
        {
            return (await model.AddRangeFromSync(commits), null);
        }
        catch (Exception e)
        {
            return ([], e);
        }
    }

    private static void ThrowIfAnyErrors(IEnumerable<Exception?> errors)
    {
        Exception[] thrown = [.. errors.OfType<Exception>()];
        if (thrown.Length == 1) ExceptionDispatchInfo.Throw(thrown[0]);
        if (thrown.Length > 1) throw new AggregateException(thrown);
    }
    private T Clone<T>(T source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var json = JsonSerializer.Serialize(source, serializerOptions);
        var clone = JsonSerializer.Deserialize<T>(json, serializerOptions);
        return clone ?? throw new NullReferenceException("unable to clone object type " + typeof(T));
    }
}

