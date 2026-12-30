using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Core;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// What every client has to agree on, with emitted changes and reactions in the history: the state may depend on the
/// commits, never on the order or the batches they arrived in, on the checkpoint a replay resumed from, or on when the
/// app got the reaction.
/// </summary>
public class DynamicReplayTests
{
    private const string Boom = "boom";

    /// <summary>for a long run, set HARMONY_HISTORY_SEEDS and HARMONY_HISTORY_EDITS</summary>
    private static readonly int Seeds = int.Parse(Environment.GetEnvironmentVariable("HARMONY_HISTORY_SEEDS") ?? "25");
    private static readonly int Edits = int.Parse(Environment.GetEnvironmentVariable("HARMONY_HISTORY_EDITS") ?? "25");

    /// <summary>
    /// Reactions that set each other off: a definition's text ends up in its word's note, and a word's note in the note
    /// of every word that has it as its antonym.
    /// </summary>
    private static void WithReactions(HarmonyConfig config)
    {
        config.Reactions
            .On<Definition>("word-note-from-definition", order: 10, (before, after, context) =>
            {
                if (after.DeletedAt is null && before?.Text != after.Text) context.Emit(new SetWordNoteChange(after.WordId, after.Text));
                return ValueTask.CompletedTask;
            })
            .On<Word>("antonym-note", order: 20, async (before, after, context) =>
            {
                if (after.DeletedAt is not null || before?.Note == after.Note) return;
                await foreach (var referrer in context.GetObjectsReferencing(after.Id).OfType<Word>())
                {
                    if (referrer.AntonymId == after.Id && referrer.Note != after.Note) context.Emit(new SetWordNoteChange(referrer.Id, after.Note!));
                }
            });
    }

    /// <summary>
    /// Asks after every change what references the object, by naming types and by going through every snapshot. It emits
    /// nothing, so the history stays the same.
    /// </summary>
    private sealed class LookupControl
    {
        private static readonly string[][] TypeNames =
            [[nameof(Word)], [nameof(Definition)], [nameof(Word), nameof(Example)], [nameof(Example), nameof(Definition), nameof(Word)], []];
        public int Found, FoundDeleted, LeftOut;

        public void Register(HarmonyConfig config) => config.Reactions
            .On<Word>("control-word", order: 900, (_, after, context) => Compare(after.Id, context))
            .On<Definition>("control-definition", order: 900, async (_, after, context) =>
            {
                await Compare(after.Id, context);
                await Compare(after.WordId, context);
            });

        private async ValueTask Compare(Guid id, IChangeContext context)
        {
            foreach (var includeDeleted in new[] { false, true })
            {
                foreach (var typeNames in TypeNames)
                {
                    //named types first, so that they can't live on what the other lookup has loaded
                    var named = await context.GetObjectsReferencing(id, typeNames, includeDeleted).Cast<IObjectBase>().ToArrayAsync();
                    var all = await context.GetObjectsReferencing(id, includeDeleted).Cast<IObjectBase>().ToArrayAsync();
                    named.Should().Equal(all.Where(o => typeNames.Contains(o.GetObjectTypeName())), (a, b) => ReferenceEquals(a, b));
                    Found += named.Length;
                    FoundDeleted += named.Count(o => o.DeletedAt is not null);
                    LeftOut += all.Length - named.Length;
                }
            }
        }
    }

    [Fact]
    public async Task NamingTypesFindsWhatGoingThroughEverySnapshotDoes()
    {
        var control = new LookupControl();
        for (var seed = 101; seed <= 105; seed++)
        {
            var random = new Random(seed);
            var (creates, edits) = RandomHistory(random);
            await using var inOrder = Client();
            await Sync(inOrder, [.. creates, .. edits]);

            await using var controlled = Client(changesBetweenCheckpoints: 1 + seed % 7, control: control);
            await Sync(controlled, creates);
            random.Shuffle(edits);
            foreach (var batch in edits.Chunk(random.Next(1, 6))) await Sync(controlled, batch);
            await using (var repo = controlled.CreateRepository())
            {
                await using var transaction = await repo.BeginTransactionAsync();
                await controlled.SnapshotReplay.RegenerateAll(repo, batchChanges: 1 + seed % 11);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
            (await State(controlled)).Should().Be(await State(inOrder), "seed {0}", seed);
        }
        control.Found.Should().BePositive();
        control.FoundDeleted.Should().BePositive();
        control.LeftOut.Should().BePositive();
    }

    private static DataModelTestBase Client(int changesBetweenCheckpoints = 100, bool withReactions = true, LookupControl? control = null) => new(configure: services =>
    {
        TestChanges.Register(services);
        services.Configure<HarmonyConfig>(config =>
        {
            config.MaxChangesBetweenSnapshotCheckpoints = changesBetweenCheckpoints;
            //a move of a note creates words, which a late commit can stop
            config.MissingEntityHandling = MissingEntityHandling.Skip;
            if (withReactions) WithReactions(config);
            control?.Register(config);
        });
    });

    /// <summary>sends copies, as a server does: a commit object holds the snapshots of the client it was saved by</summary>
    private static Task Sync(DataModelTestBase client, params IEnumerable<Commit> commits) => client.AddCommitsViaSync(
        JsonSerializer.Deserialize<Commit[]>(JsonSerializer.Serialize(commits, client.CrdtConfig.JsonSerializerOptions), client.CrdtConfig.JsonSerializerOptions)!);

    private static async Task<string> State(DataModelTestBase client) => (await ReplayState.Capture(client)).ToJson(client);

    [Fact]
    public async Task ClientsAgreeWhateverOrderCommitsArriveIn()
    {
        for (var seed = 1; seed <= Seeds; seed++)
        {
            var random = new Random(seed);
            var (creates, edits) = RandomHistory(random);
            await using var inOrder = Client();
            await Sync(inOrder, [.. creates, .. edits.OrderBy(c => c.CompareKey)]);
            var expected = await State(inOrder);

            await using var shuffled = Client(changesBetweenCheckpoints: 1 + seed % 7);
            await Sync(shuffled, creates);
            random.Shuffle(edits);
            for (var synced = 0; synced < edits.Length;)
            {
                var batch = edits.Skip(synced).Take(random.Next(1, 6)).ToArray();
                await Sync(shuffled, batch);
                synced += batch.Length;
                await shuffled.AssertProjectedRowsMatchSnapshots($"seed {seed} after {synced} edits");
            }

            (await State(shuffled)).Should().Be(expected, "seed {0}", seed);
            await using (var repo = shuffled.CreateRepository())
            {
                await using var transaction = await repo.BeginTransactionAsync();
                await shuffled.SnapshotReplay.RegenerateAll(repo, batchChanges: 1 + seed % 11);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
            (await State(shuffled)).Should().Be(expected, "seed {0}, rebuilt in batches", seed);
        }
    }

    [Fact]
    public async Task SyncingACommitTwiceChangesNothing()
    {
        await using var client = Client();
        var (creates, edits) = RandomHistory(new Random(1));
        await Sync(client, [.. creates, .. edits]);
        var once = await State(client);

        await Sync(client, [.. creates, .. edits]);
        await Sync(client, [edits[3]]);

        (await State(client)).Should().Be(once);
    }

    /// <summary>
    /// The old app applies what it was sent without the reactions, and people go on editing with it. Its data differs
    /// until its update, and then has to be what every other app has.
    /// </summary>
    [Fact]
    public async Task AnAppThatGetsTheReactionsWithAnUpdateCatchesUp()
    {
        for (var seed = 1; seed <= 5; seed++)
        {
            var (creates, edits) = RandomHistory(new Random(seed));
            await using var newApp = Client();
            await Sync(newApp, [.. creates, .. edits]);
            await using var oldApp = Client(withReactions: false);
            await oldApp.DataModel.ReconcileModelVersions();
            await Sync(oldApp, [.. creates, .. edits]);
            (await State(oldApp)).Should().NotBe(await State(newApp), "the old app has no reactions");

            await using var updated = oldApp.ForkDatabase(services =>
            {
                TestChanges.Register(services);
                services.Configure<HarmonyConfig>(config =>
                {
                    config.MissingEntityHandling = MissingEntityHandling.Skip;
                    WithReactions(config);
                    config.ModelVersionBuilder.AddNext("Reactions", _ => { });
                });
            });
            await updated.DataModel.ReconcileModelVersions();

            (await State(updated)).Should().Be(await State(newApp), "seed {0}", seed);
        }
    }

    /// <summary>what a dropped cascade touched must not be found, or trip over, by a later lookup of references</summary>
    [Fact]
    public async Task ACascadeOfANewerAppThatFailsHereLeavesNothingBehindAndIsRemembered()
    {
        await using var client = new DataModelTestBase(configure: services =>
        {
            TestChanges.Register(services);
            services.Configure<HarmonyConfig>(config => config.Reactions.On<Word>("boom", order: 99, (_, after, _) =>
                after.Note == Boom ? throw new InvalidOperationException(Boom) : ValueTask.CompletedTask));
        });
        await client.DataModel.ReconcileModelVersions();
        Guid word = Guid.NewGuid(), other = Guid.NewGuid(), created = Guid.NewGuid();
        var start = client.NextDate();
        await client.WriteNextChange([client.SetWord(word, "word"), client.SetWord(other, "other")]);
        var fromNewerApp = client.CommitAt(start.AddDays(10), new CascadeChange(word, Step.Create(created, "created"), Step.Append(other, Boom)));
        foreach (var change in fromNewerApp.ChangeEntities) change.AuthoredModelVersion = client.CrdtConfig.CurrentModelVersion + 1;

        //one batch, so that the lookups of the deletes go through what the replay itself remembers
        await Sync(client, [
            fromNewerApp,
            client.CommitAt(start.AddDays(11), new SetAntonymReferenceChange(word, other)),
            client.CommitAt(start.AddDays(12), client.DeleteWord(other)),
        ]);

        (await client.DataModel.GetLatest<Word>(created)).Should().BeNull();
        (await client.DataModel.GetLatest<Word>(word))!.AntonymId.Should().BeNull();
        (await client.DataModel.FindSkippedChange())!.CommitId.Should().Be(fromNewerApp.Id);
        await client.AssertMatchesRegeneration();
    }

    /// <summary>creates come first, so every edit has its entity</summary>
    private static (Commit[] Creates, Commit[] Edits) RandomHistory(Random random)
    {
        Guid[] words = Ids(4), definitions = Ids(4), examples = Ids(3), moved = Ids(2);
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        IChange[] creates =
        [
            .. words.Select((id, i) => new NewWordChange(id, $"word {i}")),
            .. definitions.Select(id => CreateDefinition(id, Pick(words))),
            .. examples.Select(id => NewExampleChange.FromString(Pick(definitions), "example", id)),
        ];
        return ([.. creates.Select((change, i) => RandomCommit(start.AddSeconds(i), [change]))],
            [.. Enumerable.Range(0, Edits).Select(_ => RandomCommit(
                //few distinct times, so ties are common
                start.AddDays(1).AddSeconds(random.Next(8)),
                [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => RandomEdit())]))]);

        IChange RandomEdit() => random.Next(16) switch
        {
            0 => new NewWordChange(Pick(words), "revived", antonymId: Pick(words)),
            1 or 2 => new SetWordTextChange(Pick(words), $"text {random.Next(5)}"),
            3 or 4 or 5 => new SetAntonymReferenceChange(Pick(words), Pick(words), setObject: false),
            6 or 7 => new SetWordNoteChange(Pick(words), $"note {random.Next(5)}"),
            8 or 9 => new MoveNoteChange(Pick(words), Pick(words)),
            10 or 11 => new MoveNoteChange(Pick(words), Pick(moved), createTarget: true),
            12 => new SetWordNoteChange(Pick(moved), "edited where it may not exist"),
            13 => CreateDefinition(Pick(definitions), Pick(words)),
            14 => new DeleteChange<Definition>(Pick(definitions)),
            _ => new DeleteChange<Word>(Pick(words)),
        };

        Guid[] Ids(int count) => [.. Enumerable.Range(0, count).Select(_ => RandomId())];
        Guid RandomId()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
        Guid Pick(Guid[] ids) => ids[random.Next(ids.Length)];
        IChange CreateDefinition(Guid id, Guid wordId) =>
            new NewDefinitionChange(id) { WordId = wordId, Text = $"definition {random.Next(5)}", PartOfSpeech = "noun", Order = 1 };
        Commit RandomCommit(DateTimeOffset dateTime, IChange[] changes)
        {
            var id = RandomId();
            return new Commit(id)
            {
                ClientId = RandomId(),
                HybridDateTime = new HybridDateTime(dateTime, random.Next(3)),
                ChangeEntities = [.. changes.Select((change, i) => new ChangeEntity<IChange>
                    { Change = change, Index = i, CommitId = id, EntityId = change.EntityId })],
            };
        }
    }
}
