using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Core;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// Finding objects by key, through a reaction that keeps in each word's note how many words have its text. One word more
/// or less changes the notes of all the others, so a lookup that misses one, or finds one that no longer matches, shows.
/// </summary>
public class LookupKeyTests : DataModelTestBase
{
    private static readonly int Seeds = int.Parse(Environment.GetEnvironmentVariable("HARMONY_HISTORY_SEEDS") ?? "25");
    private static readonly int Edits = int.Parse(Environment.GetEnvironmentVariable("HARMONY_HISTORY_EDITS") ?? "25");

    private readonly Guid[] _words = [.. Enumerable.Range(1, 4).Select(Id)];

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    public LookupKeyTests() : base(configure: services =>
    {
        Configure(services);
        services.Configure<HarmonyConfig>(config => config.ModelVersionBuilder.AddNext("Lookup key tests", v => v.Change<FindChange>()));
    })
    {
    }

    private static void Configure(IServiceCollection services, int changesBetweenCheckpoints = 100) => services.Configure<HarmonyConfig>(config =>
    {
        config.MaxChangesBetweenSnapshotCheckpoints = changesBetweenCheckpoints;
        config.Reactions.On<Word>("count-same-text", order: 200, CountWordsWithSameText);
    });

    private static async ValueTask CountWordsWithSameText(Word? before, Word after, IChangeContext context)
    {
        var (textBefore, textAfter) = (LiveText(before), LiveText(after));
        if (textBefore == textAfter) return;
        foreach (var text in new[] { textBefore, textAfter }.OfType<string>())
        {
            var words = await context.GetObjectsWithKey(Word.TextKey(text)).Cast<Word>().ToArrayAsync();
            foreach (var word in words) context.Emit(new SetWordNoteChange(word.Id, words.Length.ToString()));
        }
    }

    private static string? LiveText(Word? word) => word is { DeletedAt: null } ? word.Text : null;

    private async Task<string?[]> Notes()
    {
        List<string?> notes = [];
        foreach (var id in _words)
        {
            var word = await DataModel.GetLatest<Word>(id);
            notes.Add(LiveText(word) is null ? null : word!.Note);
        }
        await this.AssertMatchesRegeneration();
        return [.. notes];
    }

    [Fact]
    public async Task FindsWhatHasTheKeyNow()
    {
        foreach (var id in _words) await WriteNextChange(SetWord(id, "a"));
        (await Notes()).Should().Equal("4", "4", "4", "4");

        await WriteNextChange(SetWord(_words[1], "b"));
        (await Notes()).Should().Equal("3", "1", "3", "3");

        await WriteNextChange(DeleteWord(_words[0]));
        (await Notes()).Should().Equal(null, "1", "2", "2");

        await WriteNextChange(SetWord(_words[1], "a"));
        (await Notes()).Should().Equal(null, "3", "3", "3");
    }

    [Fact]
    public async Task FindsWhatEarlierChangesOfTheCommitDid()
    {
        await WriteNextChange(SetWord(_words[0], "a"));

        await WriteNextChange([SetWord(_words[1], "a"), SetWord(_words[0], "b"), SetWord(_words[2], "b"), SetWord(_words[3], "a"), DeleteWord(_words[1])]);

        (await Notes()).Should().Equal("2", null, "2", "1");
    }

    [Fact]
    public async Task ACommitThatArrivesLateFindsWhatThereWasThen()
    {
        await WriteNextChange(SetWord(_words[0], "a"));
        var second = await WriteNextChange(SetWord(_words[1], "a"));
        await WriteNextChange(SetWord(_words[0], "b"));

        await WriteChangeAfter(second, SetWord(_words[2], "a"));

        (await Notes()).Should().Equal("1", "2", "2", null);
    }

    [Fact]
    public async Task DeletedObjectsAreFoundOnlyWhenAskedFor()
    {
        await WriteNextChange([SetWord(_words[0], "a"), SetWord(_words[1], "a")]);
        await WriteNextChange(DeleteWord(_words[0]));
        var find = new FindChange(_words[1]);

        await WriteNextChange(find);

        find.Live.Should().Equal(_words[1]);
        find.All.Should().Equal(_words[0], _words[1]);
    }

    private class FindChange(Guid entityId) : EditChange<Word>(entityId), ISelfNamedType<FindChange>
    {
        [JsonIgnore] public Guid[] Live { get; private set; } = [];
        [JsonIgnore] public Guid[] All { get; private set; } = [];

        public override async ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            var key = Word.TextKey(entity.Text);
            Live = await context.GetObjectsWithKey(key).Cast<Word>().Select(w => w.Id).ToArrayAsync();
            All = await context.GetObjectsWithKey(key, includeDeleted: true).Cast<Word>().Select(w => w.Id).ToArrayAsync();
        }
    }

    /// <summary>every client stores the hash, so another one would find nothing in the snapshots there are</summary>
    [Fact]
    public async Task TheStoredFormOfAKeyStaysTheSame()
    {
        await WriteNextChange(SetWord(_words[0], "é"));

        (await DbContext.Snapshots.SingleAsync(TestContext.Current.CancellationToken)).References.Should().Equal(Guid.Parse("64fa4275-6db6-43d8-b97b-7aee750d7d40"));
    }

    [Fact]
    public async Task ClientsAgreeWhateverOrderCommitsArriveIn()
    {
        for (var seed = 1; seed <= Seeds; seed++)
        {
            var random = new Random(seed);
            Guid[] words = [.. Enumerable.Range(1, 6).Select(Id)];
            var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            Commit[] creates = [.. words.Select((id, i) => CommitAt(start.AddSeconds(i), new NewWordChange(id, Text())))];
            //few distinct times, so ties are common
            Commit[] edits = [.. Enumerable.Range(0, Edits).Select(_ => CommitAt(start.AddDays(1).AddSeconds(random.Next(8)),
                [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Edit())]))];

            await using var inOrder = Client();
            await Sync(inOrder, [.. creates, .. edits]);
            var expected = await State(inOrder);

            await using var shuffled = Client(changesBetweenCheckpoints: 1 + seed % 7);
            await Sync(shuffled, creates);
            random.Shuffle(edits);
            foreach (var batch in edits.Chunk(random.Next(1, 6))) await Sync(shuffled, batch);
            (await State(shuffled)).Should().Be(expected, "seed {0}", seed);

            await using (var repo = shuffled.CreateRepository())
            {
                await using var transaction = await repo.BeginTransactionAsync();
                await shuffled.SnapshotReplay.RegenerateAll(repo, batchChanges: 1 + seed % 11);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
            (await State(shuffled)).Should().Be(expected, "seed {0}, rebuilt in batches", seed);

            foreach (var same in (await ReplayState.Capture(inOrder)).Words.GroupBy(w => w.Text))
                same.Should().OnlyContain(w => w.Note == same.Count().ToString(), "seed {0}, text {1}", seed, same.Key);

            string Text() => random.Next(3).ToString();
            IChange Edit() => random.Next(5) switch
            {
                0 => new NewWordChange(words[random.Next(words.Length)], Text()),
                1 => DeleteWord(words[random.Next(words.Length)]),
                _ => new SetWordTextChange(words[random.Next(words.Length)], Text())
            };
        }

        static DataModelTestBase Client(int changesBetweenCheckpoints = 100) => new(configure: services => Configure(services, changesBetweenCheckpoints));
        static async Task<string> State(DataModelTestBase client) => (await ReplayState.Capture(client)).ToJson(client);
        //copies, as a server sends: a commit object holds the snapshots of the client it was saved by
        static Task Sync(DataModelTestBase client, params IEnumerable<Commit> commits) => client.AddCommitsViaSync(
            JsonSerializer.Deserialize<Commit[]>(JsonSerializer.Serialize(commits, client.CrdtConfig.JsonSerializerOptions), client.CrdtConfig.JsonSerializerOptions)!);
    }
}
