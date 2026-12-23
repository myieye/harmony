using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace SIL.Harmony.Tests;

public class FailedSyncDumpTests : IAsyncDisposable
{
    private readonly DataModelTestBase _client = new();
    private readonly DirectoryInfo _outputPath = Directory.CreateTempSubdirectory(nameof(FailedSyncDumpTests));

    public FailedSyncDumpTests()
    {
        _client.CrdtConfig.FailedSyncOutputPath = _outputPath.FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _outputPath.Delete(true);
    }

    [Theory]
    [InlineData("CREATE TRIGGER fail BEFORE INSERT ON Snapshots BEGIN SELECT RAISE(ABORT, 'insert failed'); END", typeof(DbUpdateException))]
    //projection runs raw SQL, so EF doesn't wrap its errors
    [InlineData("CREATE TRIGGER fail BEFORE INSERT ON Word BEGIN SELECT RAISE(ABORT, 'insert failed'); END", typeof(SqliteException))]
    public async Task ADatabaseErrorIsDumped(string createFailingTrigger, Type errorType)
    {
        var commit = _client.NextCommit(_client.SetWord(Guid.NewGuid(), "word"));
        await _client.DbContext.Database.ExecuteSqlRawAsync(
            createFailingTrigger, TestContext.Current.CancellationToken);

        (await FluentActions.Awaiting(() => _client.AddCommitsViaSync([commit])).Should().ThrowAsync<Exception>())
            .Which.Should().BeOfType(errorType);

        await using var file = File.OpenRead(Path.Combine(_outputPath.FullName, "last-failed-import.json"));
        using var dump = await JsonDocument.ParseAsync(file, cancellationToken: TestContext.Current.CancellationToken);
        dump.RootElement.GetProperty("ExceptionMessage").GetString().Should().Contain("insert failed");
        dump.RootElement.GetProperty("Commits").EnumerateArray().Select(c => c.GetProperty("Id").GetGuid())
            .Should().Equal(commit.Id);
    }
}
