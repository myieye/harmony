using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

public class FailedSyncFileTests : DataModelTestBase, IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("harmony-failed-sync-");
    private string DumpDir => Path.Join(_dir.FullName, "not", "created", "yet");
    private string DumpFile => Path.Join(DumpDir, "last-failed-import.json");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        HarmonyConfig.FailedSyncOutputPath = DumpDir;
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER refuse_commits BEFORE INSERT ON Commits
            BEGIN SELECT RAISE(ABORT, 'refused by the test'); END
            """, TestContext.Current.CancellationToken);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await DisposeAsync();
        _dir.Delete(recursive: true);
    }

    [Fact]
    public async Task AFailedSyncWritesItsCommitsToAFileAndRethrows()
    {
        var wordId = Guid.NewGuid();
        var first = NextCommit(SetWord(wordId, "first"));
        var second = NextCommit(SetWord(wordId, "second"));

        var sync = () => AddCommitsViaSync([second, first]);

        var thrown = (await sync.Should().ThrowAsync<DbUpdateException>()).Which;
        thrown.InnerException!.Message.Should().Contain("refused by the test");
        using var dump = JsonDocument.Parse(await File.ReadAllTextAsync(DumpFile, TestContext.Current.CancellationToken));
        dump.RootElement.GetProperty("ExceptionMessage").GetString().Should().StartWith(typeof(DbUpdateException).FullName).And.Contain("refused by the test");
        var options = _services.GetRequiredService<JsonSerializerOptions>();
        dump.RootElement.GetProperty("Commits").EnumerateArray().Select(c => c.GetRawText()).Should()
            .Equal(JsonSerializer.Serialize(first, options), JsonSerializer.Serialize(second, options));
        dump.RootElement.GetProperty("Objects").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TheNextFailureReplacesTheFile()
    {
        //longer than the second dump, so anything left of it would break the json
        var failures = new[] { NextCommit(SetWord(Guid.NewGuid(), new string('a', 5000))), NextCommit(SetWord(Guid.NewGuid(), "b")) };
        foreach (var commit in failures)
        {
            await FluentActions.Awaiting(() => AddCommitsViaSync([commit])).Should().ThrowAsync<DbUpdateException>();
        }

        using var dump = JsonDocument.Parse(await File.ReadAllTextAsync(DumpFile, TestContext.Current.CancellationToken));
        dump.RootElement.GetProperty("Commits").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("Id").GetGuid().Should().Be(failures[1].Id);
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenDoesNotHideTheSyncError()
    {
        //a file where the folder should go
        var blocked = Path.Join(_dir.FullName, "blocked");
        await File.WriteAllTextAsync(blocked, "", TestContext.Current.CancellationToken);
        HarmonyConfig.FailedSyncOutputPath = blocked;

        var sync = () => AddCommitsViaSync([NextCommit(SetWord(Guid.NewGuid(), "word"))]);

        await sync.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task TheSameCommitsCanBeSyncedAfterTheFailure()
    {
        var wordId = Guid.NewGuid();
        var commit = NextCommit(SetWord(wordId, "word"));
        await FluentActions.Awaiting(() => AddCommitsViaSync([commit])).Should().ThrowAsync<DbUpdateException>();
        (await DbContext.Commits.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        await DbContext.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_commits", TestContext.Current.CancellationToken);
        await AddCommitsViaSync([commit]);

        (await DataModel.GetLatest<Word>(wordId))!.Text.Should().Be("word");
    }
}
