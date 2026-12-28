using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Core;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Db;
using SIL.Harmony.Tests.DynamicChanges;

namespace SIL.Harmony.Tests;

/// <summary>
/// An old and a new app share a project. The new one writes the note "verified", which the old one can't read, like a
/// value that was added to a fixed list. The new app is one model version ahead, and lists the types that can hold it.
/// </summary>
public class UnreadableChangeTests : IAsyncLifetime
{
    private const string NewValue = "verified";
    private readonly CollectingLogger _oldLog = new();
    private readonly DataModelTestBase _old;
    private readonly DataModelTestBase _new = new(configure: NewApp);
    private readonly Guid _newClient = Guid.NewGuid();
    private readonly Guid _oldClient = Guid.NewGuid();
    private DateTimeOffset _time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public UnreadableChangeTests()
    {
        _old = new DataModelTestBase(configure: services =>
        {
            OldApp(services);
            services.AddLogging(b => b.AddProvider(_oldLog));
        });
    }

    public async ValueTask InitializeAsync()
    {
        await _old.DataModel.ReconcileModelVersions();
        await _new.DataModel.ReconcileModelVersions();
    }

    public async ValueTask DisposeAsync()
    {
        await _old.DisposeAsync();
        await _new.DisposeAsync();
    }

    private static void OldApp(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
        {
            config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
            config.SampleAtVersionZero();
            config.ConfigureJsonOptions(options => options.Converters.Add(new FixedList()));
        });
    }

    private static void AddNewValue(ModelVersionChanges version) => version.Change<SetWordNoteChange>().Change<NewWordChange>();

    private static void NewApp(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
        {
            config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
            config.SampleAtVersionZero().Add(1, "New value", AddNewValue);
        });
    }

    /// <summary>the converter of a fixed list that doesn't have the new value yet</summary>
    private sealed class FixedList(Func<string, Exception>? error = null) : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = reader.GetString()!;
            return value != NewValue ? value : throw error?.Invoke(value) ?? new JsonException($"Unknown value '{value}'");
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    private sealed class CollectingLogger : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>another app behind a server: each side reads and writes with its own code, in camelCase</summary>
    private sealed class OverHttp(DataModelTestBase remote, DataModelTestBase local) : ISyncable
    {
        private readonly JsonSerializerOptions _remote = WireOptions(remote);
        private readonly JsonSerializerOptions _local = WireOptions(local);

        public static JsonSerializerOptions WireOptions(DataModelTestBase app)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            app.CrdtConfig.ConfigureExternalJsonOptions(options);
            return options;
        }

        private static T Send<T>(T value, JsonSerializerOptions from, JsonSerializerOptions to) =>
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, from), to)!;

        public async Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits) =>
            await ((ISyncable)remote.DataModel).AddRangeFromSync(Send(commits.ToArray(), _local, _remote));

        public Task<SyncState> GetSyncState() => remote.DataModel.GetSyncState();

        public async Task<ChangesResult<Commit>> GetChanges(SyncState otherHeads) =>
            Send(await remote.DataModel.GetChanges(otherHeads), _remote, _local);

        public Task<SyncResults> SyncWith(ISyncable remoteModel) => throw new NotSupportedException();
        public Task SyncMany(ISyncable[] remotes) => throw new NotSupportedException();
        public ValueTask<bool> ShouldSync() => new(true);
    }

    private static Task Sync(DataModelTestBase local, DataModelTestBase remote) =>
        local.DataModel.SyncWith(new OverHttp(remote, local));

    private Task<Commit> Write(DataModelTestBase app, params IChange[] changes)
    {
        _time = _time.AddMinutes(1);
        return app.WriteChange(app == _new ? _newClient : _oldClient, _time, changes).AsTask();
    }

    /// <summary>everything that a user or another device can see of a project</summary>
    private static async Task<string> State(DataModelTestBase app)
    {
        var ct = TestContext.Current.CancellationToken;
        var snapshots = new List<string>();
        await foreach (var s in app.DataModel.GetLatestSnapshots().WithCancellation(ct))
            snapshots.Add($"{s.EntityId} {s.CommitId} {s.EntityIsDeleted} {JsonSerializer.Serialize(s.Entity.DbObject, s.Entity.DbObject.GetType())}");
        snapshots.Sort(StringComparer.Ordinal);
        var words = await app.DbContext.Set<Word>().AsNoTracking().OrderBy(w => w.Id).ToArrayAsync(ct);
        var definitions = await app.DbContext.Set<Definition>().AsNoTracking().OrderBy(d => d.Id).ToArrayAsync(ct);
        return string.Join('\n', snapshots) + JsonSerializer.Serialize(words) + JsonSerializer.Serialize(definitions);
    }

    /// <summary>the changes as the app sends them on, with the model version they carry</summary>
    private static async Task<string[]> SentChanges(DataModelTestBase app)
    {
        var all = (await app.DataModel.GetChanges(new SyncState(new Dictionary<Guid, long>()))).MissingFromClient;
        return all.DefaultOrder().SelectMany(c => c.ChangeEntities.OrderBy(e => e.Index))
            .Select(e => JsonSerializer.Serialize(e, OverHttp.WireOptions(app))).ToArray();
    }

    private static NewDefinitionChange Definition(Guid wordId, string text = "a definition") =>
        new(Guid.NewGuid()) { WordId = wordId, Text = text, Order = 1, PartOfSpeech = "noun" };

    private async Task<DataModelTestBase> Update(DataModelTestBase app)
    {
        var updated = app.ForkDatabase(NewApp);
        await updated.DataModel.ReconcileModelVersions();
        return updated;
    }

    [Fact]
    public async Task AnOldAppGoesOnSyncingAndHasEverythingAfterItsUpdate()
    {
        var shared = Guid.NewGuid();
        await Write(_old, new NewWordChange(shared, "shared"));
        await Sync(_old, _new);

        var added = Guid.NewGuid();
        await Write(_new, new SetWordNoteChange(shared, NewValue), new SetWordTextChange(shared, "renamed"));
        await Write(_new, new NewWordChange(added, "added", NewValue));
        //these depend on the word that the old app can't read
        await Write(_new, Definition(added), new SetWordNoteChange(added, "added é"));
        await Write(_old, Definition(shared, "from the old app"));
        await Sync(_old, _new);
        await Write(_old, new SetWordTextChange(shared, "renamed again"));
        await Sync(_new, _old);

        var word = await _old.DataModel.GetLatest<Word>(shared);
        word!.Note.Should().BeNull("the old app can't read the note");
        word.Text.Should().Be("renamed again", "everything else is up to date");
        (await _old.DataModel.GetLatest<Word>(added)).Should().BeNull();
        (await SentChanges(_old)).Should().Equal(await SentChanges(_new), "the old app sends on exactly what it received");

        await using var third = new DataModelTestBase(configure: NewApp);
        await third.DataModel.ReconcileModelVersions();
        await Sync(third, _old);
        (await State(third)).Should().Be(await State(_new), "what went through the old app is complete");

        await using var updated = await Update(_old);
        (await updated.DataModel.GetLatest<Word>(shared))!.Note.Should().Be(NewValue);
        (await State(updated)).Should().Be(await State(_new));
    }

    [Fact]
    public async Task AUsbFolderCarriesIt()
    {
        var folder = Directory.CreateTempSubdirectory("harmony-unreadable-");
        try
        {
            ISyncable Folder(DataModelTestBase app) => new JsonSyncable(folder, app.CrdtConfig.JsonSerializerOptions,
                new SyncService(app.CrdtConfig.JsonSerializerOptions), _oldLog);
            var wordId = Guid.NewGuid();
            await Write(_new, new NewWordChange(wordId, "word"));
            await Write(_new, new SetWordNoteChange(wordId, NewValue));
            await _new.DataModel.SyncWith(Folder(_new));
            await _old.DataModel.SyncWith(Folder(_old));
            await Write(_old, new SetWordTextChange(wordId, "renamed"));
            await _old.DataModel.SyncWith(Folder(_old));
            await _new.DataModel.SyncWith(Folder(_new));

            await using var updated = await Update(_old);
            (await updated.DataModel.GetLatest<Word>(wordId)).Should().BeEquivalentTo(new { Text = "renamed", Note = NewValue });
            (await State(updated)).Should().Be(await State(_new));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    public enum Error { Argument, Format, NotSupported, Uri }

    /// <summary>a constructor or converter doesn't always throw a JsonException, e.g. for an id it considers invalid</summary>
    [Theory]
    [InlineData(Error.Argument)]
    [InlineData(Error.Format)]
    [InlineData(Error.NotSupported)]
    [InlineData(Error.Uri)]
    public async Task AnyErrorWhileReadingCounts(Error error)
    {
        await using var old = new DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
        {
            config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
            config.SampleAtVersionZero();
            config.ConfigureJsonOptions(options => options.Converters.Add(new FixedList(value => error switch
            {
                Error.Argument => new ArgumentException(value),
                Error.Format => new FormatException(value),
                Error.NotSupported => new NotSupportedException(value),
                _ => new UriFormatException(value)
            })));
        }));
        var wordId = Guid.NewGuid();
        await Write(_new, new NewWordChange(wordId, "word"));
        await Write(_new, new SetWordNoteChange(wordId, NewValue));

        await Sync(old, _new);

        (await old.DataModel.GetLatest<Word>(wordId))!.Note.Should().BeNull();
        (await SentChanges(old)).Should().Equal(await SentChanges(_new));
    }

    /// <summary>once for each type, not thousands of times</summary>
    [Fact]
    public async Task SkippedChangesAreLogged()
    {
        var wordId = Guid.NewGuid();
        await Write(_new, new NewWordChange(wordId, "word"));
        var commit = await Write(_new, new SetWordTextChange(wordId, "renamed"), new SetWordNoteChange(wordId, NewValue));
        await Write(_new, new SetWordNoteChange(wordId, NewValue));

        await Sync(_old, _new);

        _oldLog.Warnings.Where(w => w.StartsWith("Skipped")).Should().ContainSingle().Which.Should()
            .Contain(nameof(SetWordNoteChange)).And.Contain($"at index 1 of commit {commit.Id}").And.Contain("model version 1");
    }

    private static async Task Damage(DataModelTestBase app, Commit commit)
    {
        (await app.DbContext.Database.ExecuteSqlAsync(
            $"UPDATE ChangeEntities SET Change = replace(Change, 'fine', {NewValue}) WHERE CommitId = {commit.Id}",
            TestContext.Current.CancellationToken)).Should().Be(1);
        app.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Nobody could ever read it, and the server doesn't look. Sent on, it would stop everybody else's sync for good.
    /// </summary>
    [Fact]
    public async Task ADamagedChangeIsNotSentOn()
    {
        var wordId = Guid.NewGuid();
        await Write(_old, new NewWordChange(wordId, "word"));
        await Sync(_old, _new);
        var damaged = await Write(_old, new SetWordNoteChange(wordId, "fine"));
        await Damage(_old, damaged);

        var sync = () => Sync(_old, _new);

        (await sync.Should().ThrowAsync<UnreadableChangeException>()).Which.Message.Should()
            .Contain(damaged.Id.ToString()).And.Contain(nameof(SetWordNoteChange));
        _new.DbContext.Commits.Should().HaveCount(1);
    }

    [Fact]
    public async Task AChangeOfTheSameVersionThatCantBeReadStopsTheSyncAndIsNotStored()
    {
        var wordId = Guid.NewGuid();
        await Write(_old, new NewWordChange(wordId, "word"));
        var before = await State(_old);
        await using var sameVersion = new DataModelTestBase(configure: services => services.Configure<HarmonyConfig>(config =>
        {
            config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
            config.SampleAtVersionZero();
        }));
        await Sync(sameVersion, _old);
        await sameVersion.WriteChange(_newClient, _time.AddMinutes(1), new SetWordNoteChange(wordId, NewValue));

        var sync = () => Sync(_old, sameVersion);

        //a JsonException, because apps already know that as "can't be read"
        (await sync.Should().ThrowAsync<JsonException>()).WithInnerException<JsonException>().WithMessage("*verified*");
        _old.DbContext.Commits.Should().HaveCount(1);
        (await State(_old)).Should().Be(before);
    }

    [Fact]
    public async Task AChangeThatTheUpdateStillCantReadFailsTheUpdateAndKeepsTheOldState()
    {
        var wordId = Guid.NewGuid();
        await Write(_new, new NewWordChange(wordId, "word"));
        await Write(_new, new SetWordNoteChange(wordId, NewValue));
        await Sync(_old, _new);
        var before = await State(_old);
        await using var updated = _old.ForkDatabase(services =>
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config => config.SampleAtVersionZero().Add(1, "New value", AddNewValue));
        });

        for (var start = 0; start < 2; start++)
        {
            await updated.DataModel.Invoking(m => m.ReconcileModelVersions()).Should().ThrowAsync<UnreadableChangeException>();
            (await State(updated)).Should().Be(before);
        }
    }

    [Fact]
    public async Task GoingBackAVersionAndForthAgain()
    {
        var wordId = Guid.NewGuid();
        await Write(_new, new NewWordChange(wordId, "word"));
        await Write(_new, new SetWordNoteChange(wordId, NewValue));
        var state = await State(_new);
        var sent = await SentChanges(_new);

        //its snapshots and tables have the value too
        await using var back = _new.ForkDatabase(OldApp);
        (await back.DataModel.ReconcileModelVersions()).FullRegeneration.Should().BeTrue();
        var word = await back.DataModel.GetLatest<Word>(wordId);
        word!.Text.Should().Be("word");
        word.Note.Should().BeNull();
        //stored in the casing of the app's own changes, which every app reads
        (await SentChanges(back)).Should().Equal(sent, (a, b) => a.Equals(b, StringComparison.OrdinalIgnoreCase));

        await using var forth = await Update(back);
        (await State(forth)).Should().Be(state);
    }

    [Fact]
    public async Task AnUpdateThatIsStillTooOldKeepsWaiting()
    {
        static void Middle(IServiceCollection services)
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config => config.SampleAtVersionZero().Add(1, "Tags", v => v.Change<SetTagChange>()));
        }
        static void Newest(IServiceCollection services) => services.Configure<HarmonyConfig>(config => config.SampleAtVersionZero()
            .Add(1, "Tags", v => v.Change<SetTagChange>())
            .Add(2, "New value", AddNewValue));
        await using var newest = new DataModelTestBase(configure: Newest);
        var wordId = Guid.NewGuid();
        await Write(newest, new NewWordChange(wordId, "word"), new SetWordNoteChange(wordId, NewValue));
        await Sync(_old, newest);

        await using var middle = _old.ForkDatabase(Middle);
        await middle.DataModel.ReconcileModelVersions();
        (await middle.DataModel.GetLatest<Word>(wordId))!.Note.Should().BeNull();

        await using var updated = middle.ForkDatabase(Newest);
        await updated.DataModel.ReconcileModelVersions();
        (await State(updated)).Should().Be(await State(newest));
    }

    /// <summary>
    /// A definition is moved to the unreadable word, so the old app hides it together with its example. No change after
    /// the skipped one touches the example.
    /// </summary>
    [Fact]
    public async Task WhatWasHiddenWithASkippedChangeIsBackAfterTheUpdate()
    {
        static void Before(IServiceCollection services)
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config => config.SampleAtVersionZero().Add(1, "Moves", v => v.Change<RewoundProjectionTests.MoveDefinitionChange>()));
        }
        static void After(IServiceCollection services) => services.Configure<HarmonyConfig>(config => config.SampleAtVersionZero()
            .Add(1, "Moves", v => v.Change<RewoundProjectionTests.MoveDefinitionChange>())
            .Add(2, "New value", AddNewValue));
        await using var newer = new DataModelTestBase(configure: After);
        await using var old = new DataModelTestBase(configure: Before);
        await newer.DataModel.ReconcileModelVersions();
        await old.DataModel.ReconcileModelVersions();
        var (wordId, added) = (Guid.NewGuid(), Guid.NewGuid());
        var definition = Definition(wordId);
        var example = NewExampleChange.FromString(definition.EntityId, "an example", Guid.NewGuid());
        await Write(old, new NewWordChange(wordId, "word"));
        await Write(old, definition);
        await Write(old, example);
        await Sync(old, newer);
        await Write(newer, new NewWordChange(added, "added", NewValue));
        await Write(newer, new RewoundProjectionTests.MoveDefinitionChange(definition.EntityId, added));
        await Sync(old, newer);
        (await old.DbContext.Set<Example>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        await using var updated = old.ForkDatabase(After);
        await updated.DataModel.ReconcileModelVersions();

        (await State(updated)).Should().Be(await State(newer));
        (await updated.DbContext.Set<Example>().Select(e => e.Id).ToArrayAsync(TestContext.Current.CancellationToken)).Should().Equal(example.EntityId);
    }

    /// <summary>the version that can read the value forgot to list the types that hold it</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AForgottenTypeIsAppliedAfterTheUpdateToo(bool rebuilt)
    {
        static void Forgetful(IServiceCollection services) => services.Configure<HarmonyConfig>(config =>
            config.SampleAtVersionZero().Add(1, "Forgot the new value", v => v.Change<SetTagChange>()));
        var wordId = await WriteBefore();
        await Write(_new, new SetWordNoteChange(wordId, NewValue));
        //what is skipped first counts, not what is skipped last
        await Sync(_old, _new);
        var added = Guid.NewGuid();
        await Write(_new, new NewWordChange(added, "added", NewValue));
        await Write(_new, new SetWordTextChange(added, "renamed"));
        await Sync(_old, _new);
        //a type that it did list, but only later in the history
        await Write(_new, new SetTagChange(Guid.NewGuid(), "a tag"));
        await Sync(_old, _new);
        await Write(_old, new SetWordTextChange(wordId, "later"));
        await Sync(_new, _old);
        await using var before = (rebuilt ? _new : _old).ForkDatabase(OldApp);
        //going back a version rebuilds everything
        (await before.DataModel.ReconcileModelVersions()).FullRegeneration.Should().Be(rebuilt);

        await using var updated = before.ForkDatabase(Forgetful);
        await updated.DataModel.ReconcileModelVersions();

        (await State(updated)).Should().Be(await State(_new));
        (await updated.DataModel.FindSkippedChange()).Should().BeNull();
        await using var next = updated.ForkDatabase(services =>
        {
            Forgetful(services);
            services.Configure<HarmonyConfig>(config => config.ModelVersionBuilder.Add(2, "Next", _ => { }));
        });
        (await next.DataModel.ReconcileModelVersions()).OldestInvalidatedCommit.Should().BeNull("nothing is left to apply");
    }

    /// <summary>
    /// The new version lists a type, but the first change of it isn't always before what was skipped and isn't listed.
    /// The replay has to begin at the older one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheReplayAfterTheUpdateStartsAtTheOldestOfSkippedAndListedChanges(bool skippedFirst)
    {
        static void Forgetful(IServiceCollection services) => services.Configure<HarmonyConfig>(config =>
            config.SampleAtVersionZero().Add(1, "Forgot the new value", v => v.Change<SetTagChange>()));
        var wordId = await WriteBefore();
        IChange[] changes = [new SetWordNoteChange(wordId, NewValue), new SetTagChange(Guid.NewGuid(), "listed")];
        if (!skippedFirst) Array.Reverse(changes);
        var first = await Write(_new, changes[0]);
        await Write(_new, changes[1]);
        await Sync(_old, _new);

        await using var updated = _old.ForkDatabase(Forgetful);

        (await updated.DataModel.ReconcileModelVersions()).OldestInvalidatedCommit!.Id.Should().Be(first.Id);
        (await State(updated)).Should().Be(await State(_new));
    }

    /// <summary>
    /// The first one counts, for the message and for what is replayed after the update, no matter how many are skipped
    /// at once, whether each is of an unknown type or can't be read, and in which order they arrive.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheFirstSkippedChangeIsRemembered(bool unknownType, bool arrivesLast)
    {
        var wordId = await WriteBefore();
        IChange Skipped() => JsonSerializer.Deserialize<IChange>(unknownType
            ? $$"""{"$type":"FromTheFuture","EntityId":"{{wordId}}"}"""
            : $$"""{"$type":"SetWordNoteChange","Note":"{{NewValue}}","EntityId":"{{wordId}}"}""", _old.CrdtConfig.JsonSerializerOptions)!;
        Commit[] commits = [.. Enumerable.Range(1, 3).Select(i =>
        {
            var commit = new Commit { ClientId = _newClient, HybridDateTime = new HybridDateTime(_time.AddMinutes(i), 0) };
            commit.ChangeEntities.Add(new ChangeEntity<IChange>
            { Change = Skipped(), CommitId = commit.Id, EntityId = wordId, Index = 0, AuthoredModelVersion = 1 });
            return commit;
        })];

        if (arrivesLast) foreach (var commit in commits.Reverse()) await _old.AddCommitsViaSync([commit]);
        else await _old.AddCommitsViaSync(commits);

        (await _old.DataModel.FindSkippedChange())!.CommitId.Should().Be(commits[0].Id);
        await using var repo = _old.CreateRepository();
        (await repo.FindOldestSkippedCommit())!.Id.Should().Be(commits[0].Id);
    }

    /// <summary>a build from a branch wrote it before the release that has the type, and used a lower number</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ATypeIsAppliedOnceItIsKnownWhateverVersionWroteIt(int version)
    {
        static void WithoutTags(HarmonyConfig config)
        {
            var versions = config.SampleAtVersionZero();
            var known = versions.ChangeTypes.Where(c => c.Discriminator != nameof(SetTagChange)).ToArray();
            versions.Clear();
            versions.Add(0, "Before", v =>
            {
                v.RemoteResourceChanges<MediaMetadata>();
                foreach (var type in known.Where(c => !v.Changes.ContainsKey(c.Discriminator))) v.Change(type);
            });
        }
        static void Without(IServiceCollection services)
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config => WithoutTags(config));
        }
        static void With(IServiceCollection services)
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config =>
            {
                WithoutTags(config);
                config.ModelVersionBuilder.Add(1, "Other", _ => { }).Add(2, "Tags", v => v.Change<SetTagChange>());
            });
        }
        var tagId = Guid.NewGuid();
        await using var old = new DataModelTestBase(configure: Without);
        await old.DataModel.ReconcileModelVersions();
        var change = JsonSerializer.Deserialize<IChange>($$"""{"$type":"SetTagChange","Text":"a tag","EntityId":"{{tagId}}"}""", old.CrdtConfig.JsonSerializerOptions)!;
        var commit = new Commit { ClientId = _newClient, HybridDateTime = new HybridDateTime(_time, 0) };
        commit.ChangeEntities.Add(new ChangeEntity<IChange>
        { Change = change, CommitId = commit.Id, EntityId = tagId, Index = 0, AuthoredModelVersion = version });
        await old.AddCommitsViaSync([commit]);
        (await old.DataModel.GetLatest<Tag>(tagId)).Should().BeNull();

        await using var updated = old.ForkDatabase(With);
        await updated.DataModel.ReconcileModelVersions();

        (await updated.DataModel.GetLatest<Tag>(tagId))!.Text.Should().Be("a tag");
        (await updated.DataModel.FindSkippedChange()).Should().BeNull();
    }

    /// <summary>a word that the old app has changes on top of, whether it is there or not</summary>
    private async Task<Guid> WriteBefore()
    {
        var wordId = Guid.NewGuid();
        await Write(_new, new NewWordChange(wordId, "word"));
        for (var i = 0; i < 5; i++) await Write(_new, new SetWordTextChange(wordId, $"text {i}"));
        await Sync(_old, _new);
        return wordId;
    }

    [Fact]
    public async Task NothingIsSkippedWhenEverythingCouldBeApplied()
    {
        //also not a change that a newer version wrote
        await WriteBefore();

        (await _old.DataModel.FindSkippedChange()).Should().BeNull();
        (await _new.DataModel.FindSkippedChange()).Should().BeNull();
        //also when it needs a word that is older than anything the newer version wrote
        await using var old = new DataModelTestBase(configure: OldApp);
        var wordId = Guid.NewGuid();
        await Write(old, new NewWordChange(wordId, "word"));
        await using var newer = await Update(old);
        await Write(newer, new SetWordNoteChange(wordId, "readable"));
        await Sync(old, newer);
        (await old.DataModel.GetLatest<Word>(wordId))!.Note.Should().Be("readable");
        (await old.DataModel.FindSkippedChange()).Should().BeNull();
    }

    [Fact]
    public async Task ASkippedChangeIsFoundUntilTheUpdate()
    {
        var wordId = await WriteBefore();
        var commit = await Write(_new, new SetWordNoteChange(wordId, NewValue));
        await Sync(_old, _new);
        await Write(_old, new SetWordTextChange(wordId, "later"));
        //a newer version wrote these too, but they can be read
        for (var i = 0; i < 3; i++)
        {
            await Write(_new, new SetWordTextChange(wordId, $"readable {i}"));
            await Sync(_old, _new);
        }
        var before = await State(_old);

        var skipped = await _old.DataModel.FindSkippedChange();

        skipped!.Reason.Should().BeAssignableTo<JsonException>();
        skipped.Should().Be(new SkippedChange(nameof(SetWordNoteChange), commit.Id, 0, 1, skipped.Reason));
        (await State(_old)).Should().Be(before, "it only looks");
        await using var updated = await Update(_old);
        (await updated.DataModel.FindSkippedChange()).Should().BeNull();
    }

    /// <summary>the update can read it now, but as long as it wasn't replayed the model doesn't have it</summary>
    [Fact]
    public async Task AModelOfAnotherVersionIsNeverCalledComplete()
    {
        await WriteBefore();
        await using var updated = _old.ForkDatabase(NewApp);

        await updated.DataModel.Invoking(m => m.FindSkippedChange()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*ReconcileModelVersions*");
        await updated.DataModel.ReconcileModelVersions();
        (await updated.DataModel.FindSkippedChange()).Should().BeNull();

        await using var back = updated.ForkDatabase(OldApp);
        await back.DataModel.Invoking(m => m.FindSkippedChange()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*ReconcileModelVersions*");

        await using var neverReconciled = new DataModelTestBase(configure: NewApp);
        await neverReconciled.DataModel.Invoking(m => m.FindSkippedChange()).Should().ThrowAsync<InvalidOperationException>("its snapshots may be from before model versions");
    }

    /// <summary>a rebuild goes through the history in batches, and each can have skipped changes</summary>
    [Fact]
    public async Task ARebuildInBatchesRemembersTheFirstSkippedChange()
    {
        var wordId = await WriteBefore();
        await Write(_new, new SetWordNoteChange(wordId, NewValue));
        for (var i = 0; i < 5; i++) await Write(_new, new SetWordTextChange(wordId, $"later {i}"));
        await Write(_new, new NewWordChange(Guid.NewGuid(), "added", NewValue));
        await Sync(_old, _new);
        await using var rebuilt = _old.ForkDatabase(services =>
        {
            OldApp(services);
            services.Configure<HarmonyConfig>(config => config.MaxChangesBetweenSnapshotCheckpoints = 1);
        });
        await using (var repo = rebuilt.CreateRepository())
        {
            await using var transaction = await repo.BeginTransactionAsync();
            await repo.ForgetSkipped();
            await rebuilt.SnapshotReplay.RegenerateAll(repo, 1);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        await using var updated = rebuilt.ForkDatabase(services => services.Configure<HarmonyConfig>(config =>
            config.SampleAtVersionZero().Add(1, "Forgot the new value", _ => { })));
        await updated.DataModel.ReconcileModelVersions();

        (await State(updated)).Should().Be(await State(_new));
    }

    /// <summary>whatever version it says wrote it</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AnUnknownTypeIsFound(int version)
    {
        //nothing else that a newer version wrote, or that would be replayed anyway
        await Write(_old, new NewWordChange(Guid.NewGuid(), "word"));
        var change = JsonSerializer.Deserialize<IChange>("""{"$type":"FromTheFuture"}""", _old.CrdtConfig.JsonSerializerOptions)!;
        var commit = new Commit { ClientId = _newClient, HybridDateTime = new HybridDateTime(_time.AddMinutes(1), 0) };
        commit.ChangeEntities.Add(new ChangeEntity<IChange>
        { Change = change, CommitId = commit.Id, EntityId = Guid.NewGuid(), Index = 0, AuthoredModelVersion = version });
        await _old.AddCommitsViaSync([commit]);

        (await _old.DataModel.FindSkippedChange()).Should().Be(new SkippedChange("FromTheFuture", commit.Id, 0, version, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeThatCantBeAppliedIsFound(bool wordIsThereLater)
    {
        //an edit of a word that isn't there
        var commit = await _new.DataModel.AddChange(_newClient, new NewWordChange(Guid.NewGuid(), "word"));
        var edit = new Commit { ClientId = _newClient, HybridDateTime = new HybridDateTime(commit.HybridDateTime.DateTime.AddMinutes(1), 0) };
        var change = new SetWordNoteChange(Guid.NewGuid(), "note");
        edit.ChangeEntities.Add(new ChangeEntity<IChange>
        { Change = change, CommitId = edit.Id, EntityId = change.EntityId, Index = 0, AuthoredModelVersion = 1 });
        await Sync(_old, _new);
        await _old.AddCommitsViaSync([edit]);
        if (wordIsThereLater)
        {
            await _old.WriteChange(_oldClient, edit.DateTime.AddMinutes(1), new SetWordTextChange(change.EntityId, "word"));
            (await _old.DataModel.GetLatest<Word>(change.EntityId))!.Note.Should().BeNull("the edit came too early");
        }

        (await _old.DataModel.FindSkippedChange())!.Reason.Should().BeOfType<NotSupportedException>();
    }

    /// <summary>
    /// The same history arrives in different orders and portions. The old app always has the state that a rebuild gives it, and
    /// once updated all have the state of the new app.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task AnyOrderOfArrivalGivesTheSameState(int seed)
    {
        var random = new Random(seed);
        List<Guid> words = [];
        for (var i = 0; i < 60; i++)
        {
            string Note() => random.Next(3) == 0 ? NewValue : $"note {i}";
            Guid Word() => words[random.Next(words.Count)];
            IChange change = (words.Count == 0 ? 0 : random.Next(7)) switch
            {
                0 or 1 => new NewWordChange(Guid.NewGuid(), $"word {i}", Note()),
                2 => new SetWordTextChange(Word(), $"text {i}"),
                3 => Definition(Word(), $"definition {i}"),
                4 => new DeleteChange<Word>(Word()),
                _ => new SetWordNoteChange(Word(), Note())
            };
            if (change is NewWordChange) words.Add(change.EntityId);
            await Write(_new, change);
        }
        var expected = await State(_new);
        var commits = (await _new.DataModel.GetChanges(new SyncState(new Dictionary<Guid, long>()))).MissingFromClient;

        var json = JsonSerializer.Serialize(commits, OverHttp.WireOptions(_new));
        var received = JsonSerializer.Deserialize<Commit[]>(json, OverHttp.WireOptions(_old))!;
        random.Shuffle(received);
        foreach (var portion in received.Chunk(random.Next(1, 20))) await _old.AddCommitsViaSync(portion);

        await using (var rebuilt = _old.ForkDatabase(OldApp))
        {
            await rebuilt.DataModel.RegenerateSnapshots();
            (await State(rebuilt)).Should().Be(await State(_old));
        }
        await using var updated = await Update(_old);
        (await State(updated)).Should().Be(expected);
    }
}
