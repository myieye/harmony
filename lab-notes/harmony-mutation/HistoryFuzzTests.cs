using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Db;

namespace SIL.Harmony.Tests;

/// <summary>
/// Random histories of several devices, in random order and portions, with changes that an old app can't read, doesn't know or
/// applies differently, killed writes and rebuilds, updates and downgrades. After each step the device has to equal a plain
/// replay of its commits in memory: every snapshot, checkpoint, projected row and read at a commit.
/// Env: FUZZ=seeds, FIRST, JOB=ids of planted mutants, OUT. Without FUZZ it does nothing.
/// </summary>
public class HistoryFuzzTests
{
    private const string NewValue = "verified";
    private static readonly JsonSerializerOptions Plain = new() { ReferenceHandler = ReferenceHandler.IgnoreCycles };

    public class Upper(Guid entityId, string text) : EditChange<Word>(entityId), IPolyType
    {
        public static string TypeName => "Upper";
        public string Text { get; } = text;
        public override ValueTask ApplyChange(Word entity, IChangeContext context) { entity.Text = Text; return default; }
    }
    public class UpperNew(Guid entityId, string text) : EditChange<Word>(entityId), IPolyType
    {
        public static string TypeName => "Upper";
        public string Text { get; } = text;
        public override ValueTask ApplyChange(Word entity, IChangeContext context) { entity.Text = Text.ToUpperInvariant(); return default; }
    }
    /// <summary>depends on what refers to the word and on all words, so on the lookups of a replay</summary>
    public class CountChange(Guid entityId) : EditChange<Word>(entityId), ISelfNamedType<CountChange>
    {
        public override async ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            var live = await context.GetObjectsReferencing(EntityId).CountAsync();
            var all = await context.GetObjectsReferencing(EntityId, true).CountAsync();
            var words = await context.GetObjectsOfType<Word>(nameof(Word)).CountAsync();
            var allWords = await context.GetObjectsOfType<Word>(nameof(Word), true).CountAsync();
            entity.Note = $"{live}/{all} {words}/{allWords}";
        }
    }

    private sealed class FixedList : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = reader.GetString()!;
            return value.StartsWith(NewValue) ? throw (value.Length % 2 == 0 ? new JsonException(value) : new NotSupportedException(value)) : value;
        }
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    /// <summary>keeps a copy of the rows from what it's told, as an app's search table does</summary>
    private sealed class Mirror : IProjectedTablesRebuiltInterceptor
    {
        public Dictionary<Guid, string> Rows = [];
        private static string Text(object o)
        {
            //a navigation property isn't part of the row
            if (o is Word word) { word = (Word)word.Copy(); word.Antonym = null; o = word; }
            return o.GetType().Name + JsonSerializer.Serialize(o, o.GetType(), Plain);
        }
        public async ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            if (batch.Changes.DistinctBy(c => c.EntityId).Count() != batch.Changes.Count) throw new Wrong("an entity is told twice");
            //a replay of all of history starts from empty tables, and has everything
            if (batch.Changes.All(c => c.Previous is null) && await batch.DbContext.Snapshots.Select(s => s.EntityId).Distinct().CountAsync() == batch.Changes.Count) Rows = [];
            foreach (var c in batch.Changes)
            {
                var had = Rows.GetValueOrDefault(c.EntityId);
                var previous = c.Previous is null ? null : Text(c.Previous);
                if (had != previous) throw new Wrong($"the row before was {had}, not {previous}");
                if (c.Kind == ProjectedChangeKind.Delete) Rows.Remove(c.EntityId); else Rows[c.EntityId] = Text(c.Entity);
            }
        }
        public async ValueTask OnProjectedTablesRebuilt(ICrdtDbContext dbContext) => Rows = await Read(dbContext);
        public static async Task<Dictionary<Guid, string>> Read(ICrdtDbContext db)
        {
            List<object> all = [.. await db.Set<Word>().AsNoTracking().ToArrayAsync(), .. await db.Set<Definition>().AsNoTracking().ToArrayAsync(), .. await db.Set<Example>().AsNoTracking().ToArrayAsync(),
                .. await db.Set<Tag>().AsNoTracking().ToArrayAsync(), .. await db.Set<WordTag>().AsNoTracking().ToArrayAsync()];
            return all.ToDictionary(o => ((IObjectBase)o).Id, Text);
        }
    }

    private sealed class Rules { public int Max; public int Listing; public bool Major; public bool Resurrect; }

    /// <summary>version 0 doesn't know tags, can't read the new value and has the old Upper; 1 has something else; 2 is complete</summary>
    private static Action<IServiceCollection> App(int version, Rules rules, int? max = null, Mirror? mirror = null) => services =>
    {
        if (mirror is not null) services.AddSingleton<IProjectedEntityInterceptor>(mirror);
        services.Configure<HarmonyConfig>(config =>
    {
        config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
        config.MaxChangesBetweenSnapshotCheckpoints = max ?? rules.Max;
        if (version < 2) config.ConfigureJsonOptions(o => o.Converters.Add(new FixedList()));
        var known = config.ModelVersionBuilder.ChangeTypes.Where(c => c.Discriminator is not (nameof(SetTagChange) or nameof(TagWordChange))).ToArray();
        config.ModelVersionBuilder.Clear();
        var upper = new RegisteredChangeType(version < 2 ? typeof(Upper) : typeof(UpperNew), "Upper");
        config.ModelVersionBuilder.Add(0, "Before", v =>
        {
            v.RemoteResourceChanges<MediaMetadata>();
            foreach (var t in known.Where(ct => !v.Changes.ContainsKey(ct.Discriminator))) v.Change(t);
            v.Change(upper).Change<CountChange>().Change<RewoundProjectionTests.MoveDefinitionChange>().Change<RewoundProjectionTests.DeleteWordWithoutNoteChange>();
        });
        if (version >= 1) config.ModelVersionBuilder.Add(1, "One", _ => { });
        if (version >= 2)
        {
            void Two(ModelVersionChanges v)
            {
                v.Change<SetTagChange>().Change<TagWordChange>().Change(upper, 0);
                if (rules.Listing > 0) v.Change<SetWordNoteChange>();
                if (rules.Listing > 1) v.Change<NewWordChange>().Change<NewDefinitionChange>();
            }
            if (rules.Major) config.ModelVersionBuilder.AddMajor(2, "Two", Two); else config.ModelVersionBuilder.Add(2, "Two", Two);
        }
    });
    };

    private static JsonSerializerOptions Wire(DataModelTestBase app)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        app.CrdtConfig.ConfigureExternalJsonOptions(options);
        return options;
    }

    private sealed class OverHttp(DataModelTestBase remote, DataModelTestBase local) : ISyncable
    {
        private readonly JsonSerializerOptions _remote = Wire(remote), _local = Wire(local);
        private static T Send<T>(T value, JsonSerializerOptions from, JsonSerializerOptions to) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, from), to)!;
        public async Task<Commit[]> AddRangeFromSync(IEnumerable<Commit> commits) => await ((ISyncable)remote.DataModel).AddRangeFromSync(Send(commits.ToArray(), _local, _remote));
        public Task<SyncState> GetSyncState() => remote.DataModel.GetSyncState();
        public async Task<ChangesResult<Commit>> GetChanges(SyncState otherHeads) => Send(await remote.DataModel.GetChanges(otherHeads), _remote, _local);
        public Task<SyncResults> SyncWith(ISyncable remoteModel) => throw new NotSupportedException();
        public Task SyncMany(ISyncable[] remotes) => throw new NotSupportedException();
        public ValueTask<bool> ShouldSync() => new(true);
    }

    private sealed class Killed : Exception;
    private sealed class Wrong(string what) : Exception(what);

    private sealed class Device
    {
        public required DataModelTestBase App; public required Mirror? Mirror; public int Version; public Guid Client; public string Log = "";
    }

    private static Guid NewId(Random r) { var b = new byte[16]; r.NextBytes(b); return new Guid(b); }

    [Fact]
    public async Task Random()
    {
        if (Environment.GetEnvironmentVariable("FUZZ") is not { } env) return;
        int seeds = int.Parse(env), first = int.TryParse(Environment.GetEnvironmentVariable("FIRST"), out var f) ? f : 1;
        var outFile = Environment.GetEnvironmentVariable("OUT")!;
        var jobs = Environment.GetEnvironmentVariable("JOB") is { } j ? j.Split(',').Select(int.Parse).ToArray() : [0];
        foreach (var mutant in jobs)
        {
            var time = System.Diagnostics.Stopwatch.StartNew(); var bad = 0; var done = 0; var stats = new int[8];
            for (var seed = first; seed < first + seeds; seed++, done++)
            {
                try { await Round(seed, mutant, stats); }
                catch (Exception e)
                {
                    M.Current = 0; bad++;
                    if (bad <= (mutant == 0 ? 20 : 1)) File.AppendAllText(outFile, $"{mutant} seed {seed} {e.GetType().Name} {e.Message[..Math.Min(e.Message.Length, mutant == 0 ? 1500 : 260)].Replace('\n', ' ')} {(e is Wrong ? "" : string.Join(" < ", (e.StackTrace ?? "").Split('\n').Take(mutant == 0 ? 6 : 1)))}\n");
                    if (mutant != 0) { done++; break; }
                }
            }
            File.AppendAllText(outFile, $"{mutant} {(bad == 0 ? "SAME" : "DIFFERS")} after {done} histories, {bad} bad, {time.Elapsed.TotalSeconds:0} s; {string.Join(' ', stats)}\n");
        }
    }

    private static async Task<T> With<T>(int mutant, Func<Task<T>> action) { M.Current = mutant; try { return await action(); } finally { M.Current = 0; } }
    private static Task With(int mutant, Func<Task> action) => With(mutant, async () => { await action(); return 0; });

    private static async Task Round(int seed, int mutant, int[] stats)
    {
        var random = new Random(seed);
        var rules = new Rules { Max = random.Next(4) switch { 0 => 1, 1 => 3, 2 => 8, _ => 30 }, Listing = random.Next(3), Major = random.Next(6) == 0 };
        await using var pristine = new DataModelTestBase(configure: App(2, rules, 1));
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clients = Enumerable.Range(0, 3).Select(_ => NewId(random)).ToArray();
        var authored = random.Next(3) == 0; //devices write and sync; otherwise one history arrives in random order
        List<Commit> history = [];
        if (!authored) history = History(random, clients, start, 70);
        List<Device> devices = [];
        try
        {
            for (var i = 0; i < (authored ? 3 : 1); i++)
            {
                var version = authored ? i == 0 ? 2 : random.Next(3) : random.Next(3);
                var mirror = random.Next(3) > 0 ? new Mirror() : null;
                var device = new Device { Mirror = mirror, App = new DataModelTestBase(configure: App(version, rules, null, mirror)), Version = version, Client = clients[i] };
                devices.Add(device);
                await With(mutant, () => device.App.DataModel.ReconcileModelVersions());
            }

            var arrivals = authored ? [] : Arrivals(random, history);
            var wire = Wire(pristine);
            for (var step = 0; authored ? step < 45 : arrivals.Count > 0; step++)
            {
                var d = devices[random.Next(devices.Count)];
                switch (random.Next(12))
                {
                    case < 7 when !authored:
                    {
                        var portion = arrivals.Take(random.Next(1, 15)).ToArray();
                        arrivals.RemoveRange(0, portion.Length);
                        var json = JsonSerializer.Serialize(portion, wire);
                        Commit[] Received() => JsonSerializer.Deserialize<Commit[]>(json, Wire(d.App))!;
                        d.Log = $"sync of {portion.Length}";
                        if (random.Next(5) == 0) await Kill(d, random, mutant, () => d.App.AddCommitsViaSync(Received()), stats);
                        //some arrive again
                        await With(mutant, () => d.App.AddCommitsViaSync(Received()));
                        if (random.Next(6) == 0) await With(mutant, () => d.App.AddCommitsViaSync(Received()));
                        break;
                    }
                    case < 6 when authored:
                    {
                        d.Log = "write";
                        var last = await d.App.DbContext.Commits.AsNoTracking().DefaultOrderDescending().FirstOrDefaultAsync();
                        var now = start.AddMinutes(step + random.Next(-6, 1)).AddTicks(random.Next(3) * 4000);
                        if (last is not null && last.DateTime.AddMilliseconds(1) >= now) now = last.DateTime.AddMilliseconds(1).AddTicks(random.Next(20000));
                        var ids = await Ids(d.App);
                        var changes = Enumerable.Range(0, random.Next(1, 4)).Select(n => NextChange(random, ids, $"{step}.{n}", d.Version, false)).ToArray();
                        //what the app would refuse isn't an error of the replay
                        d.App.DbContext.ChangeTracker.Clear();
                        await With(mutant, () => d.App.WriteChange(d.Client, now, changes).AsTask());
                        break;
                    }
                    case < 9 when authored:
                    {
                        var other = devices[(devices.IndexOf(d) + random.Next(1, devices.Count)) % devices.Count];
                        d.Log = "sync";
                        await With(mutant, () => d.App.DataModel.SyncWith(new OverHttp(other.App, d.App)));
                        var (a, b) = (await CommitIds(d.App), await CommitIds(other.App));
                        if (!a.SequenceEqual(b)) throw new Wrong($"after a sync {a.Length} and {b.Length} commits, missing {string.Join(" ", (await d.App.DbContext.Commits.AsNoTracking().DefaultOrder().ToArrayAsync()).Select(c => $"{devices.FindIndex(x => x.Client == c.ClientId)}@{c.DateTime:HH:mm:ss.fffffff}{(b.Contains(c.Id) ? "" : "!")}"))} in {devices.IndexOf(other)}, asked by {devices.IndexOf(d)}");
                        break;
                    }
                    case 9:
                    {
                        d.Log = "rebuild"; stats[0]++;
                        var batch = random.Next(1, 40);
                        if (random.Next(4) == 0) await Kill(d, random, mutant, () => Rebuild(d.App, batch), stats);
                        await With(mutant, () => Rebuild(d.App, batch));
                        break;
                    }
                    case 10 when random.Next(2) == 0:
                    {
                        var to = random.Next(3); d.Log = $"from version {d.Version} to {to}"; stats[1]++;
                        await Move(d, to, rules, random, mutant, stats);
                        break;
                    }
                    default: continue;
                }
                if (random.Next(3) == 0) await Check(d, random, mutant, stats, rules);
            }

            for (var round = 0; round < 2 && authored; round++)
                foreach (var d in devices)
                    foreach (var other in devices.Where(o => o != d))
                        await With(mutant, () => d.App.DataModel.SyncWith(new OverHttp(other.App, d.App)));
            foreach (var d in devices)
            {
                await Check(d, random, mutant, stats, rules);
                d.Log = $"last update from {d.Version}, listing {rules.Listing}, major {rules.Major}";
                if (d.Version != 2) await Move(d, 2, rules, random, mutant, stats);
                await Check(d, random, mutant, stats, rules);
            }
        }
        finally { foreach (var d in devices) await d.App.DisposeAsync(); }
    }

    private static async Task<Guid[]> CommitIds(DataModelTestBase app) => await app.DbContext.Commits.AsNoTracking().Select(c => c.Id).OrderBy(c => c).ToArrayAsync();

    private static async Task Rebuild(DataModelTestBase model, int batchChanges)
    {
        await using var repo = model.CreateRepository();
        repo.ClearChangeTracker();
        await using var transaction = await repo.BeginTransactionAsync();
        await model.SnapshotReplay.RegenerateAll(repo, batchChanges);
        await transaction.CommitAsync();
    }

    private static async Task Move(Device d, int to, Rules rules, Random random, int mutant, int[] stats)
    {
        var old = d.App;
        if (d.Mirror is not null) d.Mirror = new Mirror { Rows = d.Mirror.Rows };
        var next = old.ForkDatabase(App(to, rules, null, d.Mirror));
        await old.DisposeAsync();
        d.App = next; d.Version = to;
        if (random.Next(3) == 0) await Kill(d, random, mutant, () => next.DataModel.ReconcileModelVersions(), stats);
        await With(mutant, () => next.DataModel.ReconcileModelVersions());
    }

    /// <summary>the app is killed while it saves; nothing may have changed</summary>
    private static async Task Kill(Device d, Random random, int mutant, Func<Task> action, int[] stats)
    {
        var before = await Raw(d.App); var rows = d.Mirror?.Rows.ToDictionary();
        var left = random.Next(0, 40);
        d.App.CrdtConfig.BeforeSaveObject = (_, _) => left-- <= 0 ? throw new Killed() : default;
        try { await With(mutant, action); }
        catch (Killed)
        {
            stats[2]++; if (d.Mirror is not null) d.Mirror.Rows = rows!;
            d.App.DbContext.ChangeTracker.Clear();
            if (await Raw(d.App) != before) throw new Wrong($"a killed {d.Log} left something behind");
        }
        finally { d.App.CrdtConfig.BeforeSaveObject = (_, _) => default; }
    }

    private sealed class Known { public bool Cascades; public List<Guid> Words = [], Definitions = [], Examples = [], Tags = [], WordTags = []; }

    private static async Task<Known> Ids(DataModelTestBase app)
    {
        async Task<List<Guid>> Of(string type) => await app.DbContext.Snapshots.AsNoTracking().Where(s => s.IsRoot && s.TypeName == type).Select(s => s.EntityId).OrderBy(i => i).ToListAsync();
        return new Known { Cascades = app.CrdtConfig.MaxChangesBetweenSnapshotCheckpoints % 2 == 0, Words = await Of("Word"), Definitions = await Of("Definition"), Examples = await Of("Example"), Tags = await Of("Tag"), WordTags = await Of("WordTag") };
    }

    private static readonly int[] Cascading = [3, 5, 7, 9, 10, 10, 11, 13, 15, 16, 17, 23];

    private static IChange NextChange(Random random, Known ids, string n, int version, bool collect)
    {
        T Added<T>(List<Guid> list, Func<Guid, T> create) { var id = NewId(random); if (collect) list.Add(id); return create(id); }
        Guid Pick(List<Guid> list) => list[random.Next(list.Count)];
        string Value(string text) => version == 2 && random.Next(4) == 0 ? $"{NewValue} {n}" : $"{text} {n}";
        IChange Define(Guid id) => new NewDefinitionChange(id) { WordId = Pick(ids.Words), Text = Value("definition"), PartOfSpeech = "noun", Order = 1 };
        if (ids.Words.Count == 0) return Added(ids.Words, id => new NewWordChange(id, $"word {n}"));
        //half of the histories are mostly about what cascades and what stops a cascade
        IChange? change = (ids.Cascades && random.Next(4) > 0 ? Cascading[random.Next(Cascading.Length)] : random.Next(26)) switch
        {
            0 or 1 => Added(ids.Words, id => new NewWordChange(id, $"word {n}", Value("note"), random.Next(2) == 0 ? Pick(ids.Words) : null)),
            2 => new SetWordTextChange(random.Next(3) == 0 ? Added(ids.Words, i => i) : Pick(ids.Words), $"text {n}"),
            3 or 4 => new SetWordNoteChange(Pick(ids.Words), Value("note")),
            5 or 6 => new SetAntonymReferenceChange(Pick(ids.Words), Pick(ids.Words), setObject: false),
            7 or 8 => new DeleteChange<Word>(Pick(ids.Words)),
            9 => new NewWordChange(Pick(ids.Words), $"revived {n}", Value("note"), Pick(ids.Words)),
            10 => new RewoundProjectionTests.DeleteWordWithoutNoteChange(Pick(ids.Words)),
            11 or 12 => Added(ids.Definitions, Define),
            13 when ids.Definitions.Count > 0 => Define(Pick(ids.Definitions)),
            14 when ids.Definitions.Count > 0 => new DeleteChange<Definition>(Pick(ids.Definitions)),
            15 or 16 when ids.Definitions.Count > 0 => new RewoundProjectionTests.MoveDefinitionChange(Pick(ids.Definitions), Pick(ids.Words)),
            17 when ids.Definitions.Count > 0 => Added(ids.Examples, id => NewExampleChange.FromString(Pick(ids.Definitions), "example", id)),
            18 when version == 2 => Added(ids.Tags, id => new SetTagChange(id, $"tag {n}")),
            19 when version == 2 && ids.Tags.Count > 0 => new SetTagChange(Pick(ids.Tags), $"tag {n}"),
            20 when version == 2 && ids.Tags.Count > 0 => Added(ids.WordTags, id => new TagWordChange(new WordTag { Id = id, WordId = Pick(ids.Words), TagId = Pick(ids.Tags) })),
            21 when version == 2 && ids.Tags.Count > 0 => new DeleteChange<Tag>(Pick(ids.Tags)),
            22 when version == 2 || collect => new UpperNew(Pick(ids.Words), $"upper {n}"),
            22 => new Upper(Pick(ids.Words), $"upper {n}"),
            23 => new CountChange(Pick(ids.Words)),
            //an id of another type; the app that writes it is stopped, so only from others
            24 when collect && version == 2 => new SetTagChange(Pick(ids.Words), $"tag {n}"),
            _ => null
        };
        return change ?? new SetWordTextChange(Pick(ids.Words), $"text {n}");
    }

    /// <summary>few distinct times, down to parts of a millisecond, so ties and counters matter</summary>
    private static List<Commit> History(Random random, Guid[] clients, DateTimeOffset start, int count)
    {
        var cascades = random.Next(2) == 0; var ids = new Known(); var usable = new Known(); HashSet<Guid> unread = []; List<Commit> commits = []; var time = start;
        for (var i = 0; i < count; i++)
        {
            if (i == 1 || random.Next(3) > 0)
            {
                time = random.Next(3) == 0 ? time.AddTicks(random.Next(1, 9000)) : time.AddSeconds(random.Next(1, 100)).AddTicks(random.Next(3) * 5_000_000);
                usable = new Known { Words = [.. ids.Words], Definitions = [.. ids.Definitions], Examples = [.. ids.Examples], Tags = [.. ids.Tags], WordTags = [.. ids.WordTags] };
            }
            //what is new can only be used at a later time: commits at one time replay in the order of counter and id
            var version = random.Next(3) == 0 ? random.Next(2) : 2;
            //an old app can't edit what it can't see
            List<Guid> Seen(List<Guid> all) => version == 2 ? [.. all] : [.. all.Where(id => !unread.Contains(id))];
            var own = new Known { Cascades = cascades, Words = Seen(usable.Words), Definitions = Seen(usable.Definitions), Examples = Seen(usable.Examples), Tags = Seen(usable.Tags), WordTags = Seen(usable.WordTags) };
            var changes = i > 0 && random.Next(12) == 0 ? [] : Enumerable.Range(0, random.Next(1, 4)).Select(n => NextChange(random, own, $"{i}.{n}", version, true)).ToArray();
            var before = ids.Words.Concat(ids.Definitions).ToHashSet();
            unread.UnionWith(changes.Where(c => !before.Contains(c.EntityId) && c is NewWordChange { Note: { } note } && note.StartsWith(NewValue) || c is NewDefinitionChange { Text: { } text } && !before.Contains(c.EntityId) && text.StartsWith(NewValue)).Select(c => c.EntityId));
            void Take(List<Guid> all, List<Guid> now) => all.AddRange(now.Except(all));
            Take(ids.Words, own.Words); Take(ids.Definitions, own.Definitions); Take(ids.Examples, own.Examples); Take(ids.Tags, own.Tags); Take(ids.WordTags, own.WordTags);
            if (i == 0) usable = new Known { Words = [.. ids.Words] };
            var id = NewId(random);
            commits.Add(new Commit(id)
            {
                ClientId = clients[random.Next(clients.Length)], HybridDateTime = new HybridDateTime(time, i == 0 ? 0 : random.Next(12)),
                ChangeEntities = [.. changes.Select((c, n) => new ChangeEntity<IChange> { Change = c, Index = n, CommitId = id, EntityId = c.EntityId, AuthoredModelVersion = version })]
            });
        }
        return commits;
    }

    /// <summary>random order, but nothing before the first commit that has its entity, which no app could apply</summary>
    private static List<Commit> Arrivals(Random random, List<Commit> history)
    {
        var first = new Dictionary<Guid, Commit>();
        foreach (var c in history) foreach (var e in c.ChangeEntities) first.TryAdd(e.EntityId, c);
        var left = history.ToArray();
        if (random.Next(5) > 0) random.Shuffle(left);
        List<Commit> result = []; HashSet<Guid> there = [];
        void Add(Commit c)
        {
            if (!there.Add(c.Id)) return;
            foreach (var e in c.ChangeEntities) Add(first[e.EntityId]);
            result.Add(c);
        }
        foreach (var c in left) Add(c);
        return result;
    }

    private static readonly string[] Tables = ["Word", "Definition", "Example", "Tag", "WordTag"];

    private static async Task<List<object[]>> Query(DataModelTestBase app, string sql)
    {
        await using var command = app.DbContext.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        List<object[]> rows = [];
        while (await reader.ReadAsync()) { var row = new object[reader.FieldCount]; reader.GetValues(row); rows.Add(row); }
        return rows;
    }

    private static async Task<string> Raw(DataModelTestBase app)
    {
        var dump = new StringBuilder();
        foreach (var table in (string[])["Commits", "ChangeEntities", "Snapshots", "LocalState", .. Tables])
            foreach (var row in (await Query(app, $"SELECT * FROM \"{table}\"")).Select(r => string.Join('|', r)).Order()) dump.AppendLine(row);
        return dump.ToString();
    }

    private static string Text(ObjectSnapshot s) =>
        $"{s.EntityId} {s.CommitId} {s.IsRoot} {s.EntityIsDeleted} {s.TypeName} [{string.Join(',', s.References)}] {JsonSerializer.Serialize(s.Entity.DbObject, s.Entity.DbObject.GetType(), Plain)}";

    private static async Task Check(Device d, Random random, int mutant, int[] stats, Rules rules)
    {
        var app = d.App; stats[3]++;
        app.DbContext.ChangeTracker.Clear();
        //a fresh app of the same version, where every commit is a checkpoint, so it stores the state at every commit
        await using var oracle = new DataModelTestBase(configure: App(d.Version, rules, 1));
        var commits = await app.DbContext.Commits.AsNoTracking().Include(c => c.ChangeEntities).ToArrayAsync();
        if (commits.Length == 0) return;
        var stored = commits.ToDictionary(c => c.Id, c => c.IsSnapshotCheckpoint);
        var set = JsonSerializer.Deserialize<Commit[]>(JsonSerializer.Serialize(commits, app.CrdtConfig.JsonSerializerOptions), oracle.CrdtConfig.JsonSerializerOptions)!.ToSortedSet();
        var replay = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(EmptySnapshotView.Instance, set, oracle.CrdtConfig, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var order = set.Select((c, i) => (c.Id, i)).ToDictionary(c => c.Id, c => c.i);
        var expected = replay.Snapshots.GroupBy(s => s.EntityId).ToDictionary(g => g.Key, g => g.OrderBy(s => order[s.CommitId]).ToArray());
        ObjectSnapshot? At(ObjectSnapshot[] all, int commit) => all.LastOrDefault(s => order[s.CommitId] <= commit);

        var snapshots = await app.DbContext.Snapshots.AsNoTracking().ToArrayAsync();
        var actual = snapshots.GroupBy(s => s.EntityId).ToDictionary(g => g.Key, g => g.OrderBy(s => order[s.CommitId]).ToArray());
        if (!actual.Keys.ToHashSet().SetEquals(expected.Keys)) throw new Wrong($"after {d.Log}: {actual.Count} entities instead of {expected.Count}");
        foreach (var (id, all) in actual)
        {
            var should = expected[id].ToDictionary(s => s.CommitId, Text);
            foreach (var s in all) if (!should.TryGetValue(s.CommitId, out var text) || text != Text(s)) throw new Wrong($"after {d.Log}: snapshot {Text(s)} instead of {text}");
            if (all.DistinctBy(s => s.CommitId).Count() != all.Length) throw new Wrong($"after {d.Log}: two snapshots of an entity at a commit");
            if (all[0].CommitId != expected[id][0].CommitId) throw new Wrong($"after {d.Log}: the first snapshot is missing");
            if (all[^1].CommitId != expected[id][^1].CommitId) throw new Wrong($"after {d.Log}: the last snapshot is missing");
            //every checkpoint has the whole state
            foreach (var (commit, isCheckpoint) in stored)
                if (isCheckpoint && At(all, order[commit])?.CommitId != At(expected[id], order[commit])?.CommitId) throw new Wrong($"after {d.Log}: checkpoint {order[commit]} of {stored.Count} lacks a snapshot");
        }
        var since = 0;
        foreach (var c in set)
        {
            since += c.ChangeEntities.Count;
            if (stored[c.Id]) since = 0;
            else if (since > 2 * rules.Max + 6) throw new Wrong($"after {d.Log}: {since} changes without a checkpoint");
        }

        //the rows are what the last snapshots hold, and point at them
        await using (var filled = new DataModelTestBase(configure: App(d.Version, rules, 1)))
        {
            await using var repo = filled.CreateRepository();
            filled.DbContext.AddRange(set);
            await filled.DbContext.SaveChangesAsync();
            await using var transaction = await repo.BeginTransactionAsync();
            await repo.AddSnapshots(replay.Snapshots, replay.CheckpointFlags);
            await transaction.CommitAsync();
            foreach (var table in Tables)
            {
                string Sql(string t) => $"SELECT (SELECT \"CommitId\" || \"EntityId\" FROM \"Snapshots\" s WHERE s.\"Id\" = t.\"SnapshotId\"), {string.Join(",", app.DbContext.Model.GetEntityTypes().First(e => e.GetTableName() == t).GetProperties().Where(p => p.Name != ObjectSnapshot.ShadowRefName).Select(p => $"\"{p.GetColumnName()}\""))} FROM \"{t}\" t ORDER BY \"Id\"";
                var rows = string.Join('\n', (await Query(app, Sql(table))).Select(r => string.Join('|', r)));
                var should = string.Join('\n', (await Query(filled, Sql(table))).Select(r => string.Join('|', r)));
                if (rows != should) throw new Wrong($"after {d.Log}: table {table} has {rows} instead of {should}");
            }
        }

        if (d.Mirror is not null)
        {
            var now = await Mirror.Read(app.DbContext);
            if (now.Count != d.Mirror.Rows.Count || now.Any(e => d.Mirror.Rows.GetValueOrDefault(e.Key) != e.Value)) throw new Wrong($"after {d.Log}: the app was told {string.Join(' ', d.Mirror.Rows.Except(now))}, the rows are {string.Join(' ', now.Except(d.Mirror.Rows))}");
        }

        //reads at a commit
        for (var i = 0; i < 2; i++)
        {
            var commit = set.ElementAt(random.Next(set.Count));
            var there = await With(mutant, () => app.DataModel.GetSnapshotsAtCommit(commit));
            var should = expected.Values.Select(all => At(all, order[commit.Id])).OfType<ObjectSnapshot>().ToArray();
            if (there.Count != should.Length || should.Any(s => !there.TryGetValue(s.EntityId, out var t) || Content(t) != Content(s))) throw new Wrong($"after {d.Log}: other state at a commit");
            if (should.Length == 0) continue;
            var one = should[random.Next(should.Length)];
            var read = await With(mutant, () => app.DataModel.GetAtCommit<object>(commit.Id, one.EntityId));
            if (JsonSerializer.Serialize(read, read.GetType(), Plain) != JsonSerializer.Serialize(one.Entity.DbObject, one.Entity.DbObject.GetType(), Plain)) throw new Wrong($"after {d.Log}: GetAtCommit");
            var last = order[commit.Id] == 0 ? null : At(expected[one.EntityId], order[commit.Id] - 1);
            var before = await With(mutant, () => app.DataModel.GetBeforeCommit<object>(commit.Id, one.EntityId));
            if (before is null != last is null || (last is not null && JsonSerializer.Serialize(before, before!.GetType(), Plain) != JsonSerializer.Serialize(last.Entity.DbObject, last.Entity.DbObject.GetType(), Plain))) throw new Wrong($"after {d.Log}: GetBeforeCommit");
        }

        var skipped = await With(mutant, () => app.DataModel.FindSkippedChange());
        var skip = replay.FirstSkipped;
        if (skip is not null) stats[4]++;
        if (skipped is null != skip is null || (skipped is not null && skipped != skip! with { Reason = skipped.Reason })) throw new Wrong($"after {d.Log}: found {skipped}, skipped {skip}");
        if (d.Version == 2 && skipped is not null) throw new Wrong("the newest skips something");
        static string Content(ObjectSnapshot s) => $"{s.EntityId} {s.CommitId} {s.EntityIsDeleted} {JsonSerializer.Serialize(s.Entity.DbObject, s.Entity.DbObject.GetType(), Plain)}";
    }
}
