using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Syncable;

/// <summary>
/// The folder can hold client files Harmony didn't name, e.g. the copies that file managers and cloud folders make.
/// </summary>
public sealed class JsonSyncableStrayFileTests : IAsyncDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("harmony-stray-sync-files-");
    private readonly ServiceProvider _services = new ServiceCollection().AddCrdtDataSample(":memory:").BuildServiceProvider();
    private readonly ISyncable _folder;
    private readonly Guid _clientId = Guid.NewGuid();

    private JsonSerializerOptions Options => _services.GetRequiredService<JsonSerializerOptions>();
    private static SyncState NoCommits => new([], []);

    public JsonSyncableStrayFileTests()
    {
        _folder = _services.GetRequiredService<IJsonSyncableFactory>().Create(_dir);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _dir.Delete(recursive: true);
    }

    private Commit MakeCommit(int seconds, Guid? clientId = null, IChange? change = null)
    {
        var id = Guid.NewGuid();
        change ??= new SetWordTextChange(Guid.NewGuid(), $"word {seconds}");
        return new Commit(id)
        {
            ClientId = clientId ?? _clientId,
            HybridDateTime = new HybridDateTime(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds), 0),
            ChangeEntities = [new ChangeEntity<IChange> { Change = change, Index = 0, CommitId = id, EntityId = change.EntityId }]
        };
    }

    private string PathOf(string name) => Path.Join(_dir.FullName, name);
    private string OriginalPath(Guid? clientId = null) => PathOf($"client_{clientId ?? _clientId}.jsonl");
    private string CopyPath(string suffix = " (1)") => PathOf($"client_{_clientId}{suffix}.jsonl");
    private string Line(Commit commit) => JsonSerializer.Serialize(commit, Options);
    private string Lines(params Commit[] commits) => string.Concat(commits.Select(c => Line(c) + "\n"));

    private async Task FolderShouldHold(params Commit[] commits)
    {
        var state = await _folder.GetSyncState();
        state.ClientStates.Should().BeEquivalentTo(commits.GroupBy(c => c.ClientId).Select(client =>
        {
            var builder = new ClientStateBuilder { ClientId = client.Key };
            foreach (var commit in client) builder.Add(commit.Id, commit.DateTime);
            return builder.Build();
        }));
        var (missing, stateWithChanges) = await _folder.GetChanges(NoCommits);
        missing.Select(Line).Should().BeEquivalentTo(commits.Select(Line));
        stateWithChanges.ClientStates.Should().BeEquivalentTo(state.ClientStates);
    }

    [Theory]
    [InlineData(" (1)")]
    [InlineData(" - Copy")]
    [InlineData(" copy")]
    [InlineData(" (conflicted copy 2026-12-24)")]
    [InlineData(".sync-conflict-20261224-101500-ABCDEFG")]
    public async Task CommitsOnlyInACopyAreRead(string suffix)
    {
        var shared = MakeCommit(0);
        var onlyInOriginal = MakeCommit(1);
        var onlyInCopy = MakeCommit(2);
        File.WriteAllText(OriginalPath(), Lines(shared, onlyInOriginal));
        File.WriteAllText(CopyPath(suffix), Lines(shared, onlyInCopy));

        await FolderShouldHold(shared, onlyInOriginal, onlyInCopy);
    }

    [Fact]
    public async Task AnIdenticalCopyChangesNothing()
    {
        Commit[] commits = [MakeCommit(0), MakeCommit(1)];
        await _folder.AddRangeFromSync(commits);
        var before = await _folder.GetSyncState();
        File.Copy(OriginalPath(), CopyPath());

        (await _folder.GetSyncState()).ClientStates.Should().BeEquivalentTo(before.ClientStates);
        await FolderShouldHold(commits);
    }

    [Fact]
    public async Task TwoCopiesThatDifferAreBothReadWithoutAnOriginal()
    {
        var shared = MakeCommit(0);
        var first = MakeCommit(1);
        var second = MakeCommit(2);
        File.WriteAllText(CopyPath(" (1)"), Lines(shared, first));
        File.WriteAllText(CopyPath(" (2)"), Lines(shared, second));

        await FolderShouldHold(shared, first, second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryDeviceReadsTheSameVersionOfACommitThatDiffersBetweenFiles(bool hasOriginal)
    {
        var inOriginal = MakeCommit(0);
        var inFirstCopy = Line(inOriginal).Replace("word 0", "first copy");
        var inSecondCopy = Line(inOriginal).Replace("word 0", "second copy");
        //written in the opposite order of their names, because a folder can list its files in any order
        File.WriteAllText(CopyPath(" (2)"), inSecondCopy + "\n");
        File.WriteAllText(CopyPath(" (1)"), inFirstCopy + "\n");
        if (hasOriginal) File.WriteAllText(OriginalPath(), Lines(inOriginal));
        var expected = hasOriginal ? Line(inOriginal) : inFirstCopy;

        (await _folder.GetChanges(NoCommits)).MissingFromClient.Select(Line).Should().Equal(expected);

        var next = MakeCommit(1);
        await _folder.AddRangeFromSync([next]);
        File.ReadAllLines(OriginalPath()).Should().Equal(expected, Line(next));
        (await _folder.GetChanges(NoCommits)).MissingFromClient.Select(Line).Should().BeEquivalentTo([expected, Line(next)]);
    }

    [Theory]
    [InlineData("client_.jsonl")]
    [InlineData("client_backup.jsonl")]
    [InlineData("client_00000000-0000-0000-0000-000000000001.jsonl")]
    public async Task CommitsCountForTheClientThatWroteThemWhateverTheFileName(string name)
    {
        var other = Guid.NewGuid();
        Commit[] commits = [MakeCommit(0), MakeCommit(1, other), MakeCommit(2)];
        File.WriteAllText(PathOf(name), Lines(commits));

        await FolderShouldHold(commits);
    }

    [Fact]
    public async Task ACopyIsReadUpToWhereItWasCutOff()
    {
        var original = MakeCommit(0);
        var onlyInCopy = MakeCommit(1);
        File.WriteAllText(OriginalPath(), Lines(original));
        File.WriteAllText(CopyPath(), Lines(original, onlyInCopy) + Line(MakeCommit(2))[..40]);

        await FolderShouldHold(original, onlyInCopy);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("not json\n")]
    [InlineData("{}\n[1]\nnull\n")]
    [InlineData("\0\0\0\0")]
    public async Task AStrayFileWithoutCommitsDoesNotStopTheSync(string content)
    {
        var commit = MakeCommit(0);
        File.WriteAllText(OriginalPath(), Lines(commit));
        File.WriteAllText(CopyPath(), content);
        File.WriteAllText(PathOf("client_notes.jsonl"), content);

        await FolderShouldHold(commit);
        var next = MakeCommit(1);
        (await _folder.AddRangeFromSync([next])).Should().Equal(next);
        await FolderShouldHold(commit, next);
        File.ReadAllText(CopyPath()).Should().Be(content);
    }

    [Fact]
    public async Task AnUnreadableLineInACopyDoesNotHideTheCommitsAfterIt()
    {
        var before = MakeCommit(0);
        var after = MakeCommit(1);
        File.WriteAllText(CopyPath(), Lines(before) + "not json\n" + Lines(after));

        await FolderShouldHold(before, after);
    }

    [Fact]
    public async Task ACommitWithAnUnknownChangeInACopyStillStopsTheSync()
    {
        //skipping it would hide a newer app's edit, the same line in the original throws too
        var fromNewerApp = Line(MakeCommit(1)).Replace("SetWordTextChange", "ChangeFromTheFuture");
        File.WriteAllText(CopyPath(), Lines(MakeCommit(0)) + fromNewerApp + "\n");

        await _folder.Invoking(f => f.GetSyncState()).Should().ThrowAsync<JsonException>().WithMessage("*ChangeFromTheFuture*");
        await _folder.Invoking(f => f.AddRangeFromSync([MakeCommit(2)])).Should().ThrowAsync<JsonException>();
        File.Exists(OriginalPath()).Should().BeFalse();
    }

    [Fact]
    public async Task ACommitStoredTwiceInOneFileCountsOnce()
    {
        var commit = MakeCommit(0);
        File.WriteAllText(OriginalPath(), Lines(commit, commit));

        await FolderShouldHold(commit);
    }

    [Fact]
    public async Task WritingSavesACopysCommitsInTheClientFilesAndLeavesTheCopyAlone()
    {
        var otherClient = Guid.NewGuid();
        var shared = MakeCommit(0);
        var onlyInCopy = MakeCommit(1);
        var otherClientsInCopy = MakeCommit(2, otherClient);
        File.WriteAllText(OriginalPath(), Lines(shared));
        var copy = Lines(shared, onlyInCopy, otherClientsInCopy);
        File.WriteAllText(CopyPath(), copy);

        var next = MakeCommit(3);
        var added = await _folder.AddRangeFromSync([next, onlyInCopy]);

        added.Should().Equal([next], "the folder already had the copy's commits");
        File.ReadAllText(CopyPath()).Should().Be(copy);
        File.ReadAllLines(OriginalPath()).Should().Equal(Line(shared), Line(onlyInCopy), Line(next));
        File.ReadAllLines(OriginalPath(otherClient)).Should().Equal(Line(otherClientsInCopy));

        //nothing is left to save the second time
        (await _folder.AddRangeFromSync([next])).Should().BeEmpty();
        File.ReadAllLines(OriginalPath()).Should().HaveCount(3);

        //whoever tidies up the copy loses nothing, and versions that can't read a copy have everything again
        File.Delete(CopyPath());
        await FolderShouldHold(shared, onlyInCopy, next, otherClientsInCopy);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    [InlineData("B")]
    public async Task WritingSavesTheCommitsOfAClientFileWithAnOddlyWrittenId(string format)
    {
        var onlyInOddFile = MakeCommit(0);
        var oddPath = PathOf($"client_{_clientId.ToString(format).ToUpperInvariant()}.jsonl");
        File.WriteAllText(oddPath, Lines(onlyInOddFile));

        var next = MakeCommit(1);
        (await _folder.AddRangeFromSync([next])).Should().Equal(next);
        await FolderShouldHold(onlyInOddFile, next);

        //where file names ignore case, the upper-case name can be the client's own file
        if (!File.ReadAllText(oddPath).Contains(Line(next))) File.Delete(oddPath);
        await FolderShouldHold(onlyInOddFile, next);
    }

    [Fact]
    public async Task AnEditOnlyInACopyReachesEveryDevice()
    {
        await using var first = await new DataModelSyncBackend().CreateAsync();
        await using var second = await new DataModelSyncBackend().CreateAsync();
        var wordId = Guid.NewGuid();
        var create = MakeCommit(0, change: new SetWordTextChange(wordId, "word"));
        var edit = MakeCommit(1, change: new SetWordNoteChange(wordId, "only in the copy"));
        File.WriteAllText(OriginalPath(), Lines(create));
        File.WriteAllText(CopyPath(), Lines(create, edit));
        var own = MakeCommit(2, first.ClientId);
        await first.Syncable.AddRangeFromSync([own]);

        var results = await first.Syncable.SyncWith(_folder);
        results.MissingFromLocal.Select(c => c.Id).Should().BeEquivalentTo([create.Id, edit.Id]);
        results.MissingFromRemote.Select(c => c.Id).Should().BeEquivalentTo([own.Id]);
        File.Delete(CopyPath());
        await second.Syncable.SyncWith(_folder);

        (await first.ReadModel.GetLatest<Word>(wordId))!.Note.Should().Be("only in the copy");
        (await second.ReadModel.GetLatest<Word>(wordId))!.Note.Should().Be("only in the copy");
        (await second.Syncable.GetSyncState()).ClientStates.Should()
            .BeEquivalentTo((await _folder.GetSyncState()).ClientStates);
        var again = await second.Syncable.SyncWith(_folder);
        again.MissingFromLocal.Concat(again.MissingFromRemote).Should().BeEmpty();
    }

    [Fact]
    public async Task EachClientGetsItsOwnFileAndItsOwnState()
    {
        var other = Guid.NewGuid();
        Commit[] commits = [MakeCommit(0), MakeCommit(1, other), MakeCommit(2), MakeCommit(3, other), MakeCommit(4)];

        (await _folder.AddRangeFromSync(commits)).Should().Equal(commits);

        _dir.GetFiles().Select(f => f.FullName).Should().BeEquivalentTo([OriginalPath(), OriginalPath(other)]);
        File.ReadAllLines(OriginalPath()).Should().Equal(Line(commits[0]), Line(commits[2]), Line(commits[4]));
        File.ReadAllLines(OriginalPath(other)).Should().Equal(Line(commits[1]), Line(commits[3]));
        await FolderShouldHold(commits);
    }

    [Fact]
    public async Task ACommitComesBackFromTheFolderWithAllItsContent()
    {
        var id = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var written = new Commit(id)
        {
            ClientId = _clientId,
            HybridDateTime = new HybridDateTime(new DateTimeOffset(2024, 2, 3, 4, 5, 6, 789, TimeSpan.Zero).AddMicroseconds(12), 34),
            Metadata = new CommitMetadata { AuthorName = "Writer", AuthorId = "id-1", ClientVersion = "1.2.3", ExtraMetadata = { ["key"] = "value" } },
            ChangeEntities =
            [
                new ChangeEntity<IChange> { Change = new SetWordTextChange(entityId, "wörd\nline 2"), Index = 0, CommitId = id, EntityId = entityId, AuthoredModelVersion = 3 },
                new ChangeEntity<IChange> { Change = new SetWordNoteChange(entityId, "note"), Index = 1, CommitId = id, EntityId = entityId, AuthoredModelVersion = 3 }
            ]
        };

        await _folder.AddRangeFromSync([written]);

        var read = (await _folder.GetChanges(NoCommits)).MissingFromClient.Should().ContainSingle().Subject;
        read.Id.Should().Be(written.Id);
        read.ClientId.Should().Be(written.ClientId);
        read.HybridDateTime.Should().Be(written.HybridDateTime);
        read.Metadata.Should().BeEquivalentTo(written.Metadata);
        read.ChangeEntities.Should().BeEquivalentTo(written.ChangeEntities,
            options => options.PreferringRuntimeMemberTypes().WithStrictOrdering());
    }
}
