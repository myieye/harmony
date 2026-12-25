using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace SIL.Harmony.Tests;

/// <summary>When the database refuses synced commits, they are written to a file for whoever looks into it</summary>
public class FailedSyncDumpTests : IAsyncLifetime
{
    private const string Refusal = "refused by the test";
    private const string Commits = $"CREATE TRIGGER Refuse BEFORE INSERT ON Commits BEGIN SELECT RAISE(ABORT, '{Refusal}'); END";
    private const string Words = $"CREATE TRIGGER Refuse BEFORE INSERT ON Word BEGIN SELECT RAISE(ABORT, '{Refusal}'); END";
    private readonly DataModelTestBase _client = new();
    private readonly string _outputPath = Path.Combine(Path.GetTempPath(), $"harmony-failed-sync-{Guid.NewGuid():N}");
    private string DumpFile => Path.Combine(_outputPath, "last-failed-import.json");

    public ValueTask InitializeAsync()
    {
        _client.CrdtConfig.FailedSyncOutputPath = _outputPath;
        return _client.InitializeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        if (Directory.Exists(_outputPath)) Directory.Delete(_outputPath, true);
        File.Delete(_outputPath);
    }

    [Fact]
    public async Task ARefusedCommit_IsDumpedAndRethrown()
    {
        await Refuse(Commits);
        // not in order, to see that the file is
        var second = _client.NextCommit(_client.SetWord(Guid.NewGuid(), "second"));
        var first = _client.CommitBefore(second, _client.SetWord(Guid.NewGuid(), "first"));

        var act = () => _client.AddCommitsViaSync([second, first]);

        await act.Should().ThrowExactlyAsync<DbUpdateException>();
        await AssertDumped(Refusal, first, second);
        await AssertNothingPersisted();
    }

    [Fact]
    public async Task ARefusedProjectedRow_IsDumpedAndRethrown()
    {
        await Refuse(Words);
        Commit[] commits = [_client.NextCommit(_client.SetWord(Guid.NewGuid(), "word"))];

        var act = () => _client.AddCommitsViaSync(commits);

        await act.Should().ThrowExactlyAsync<SqliteException>();
        await AssertDumped(Refusal, commits);
        await AssertNothingPersisted();
    }

    [Fact]
    public async Task AFileThatCantBeWritten_DoesNotHideTheFailure()
    {
        await Refuse(Commits);
        await File.WriteAllTextAsync(_outputPath, "in the way of the folder", TestContext.Current.CancellationToken);

        var act = () => _client.AddCommitsViaSync([_client.NextCommit(_client.SetWord(Guid.NewGuid(), "word"))]);

        await act.Should().ThrowExactlyAsync<DbUpdateException>();
    }

    [Fact]
    public async Task ASuccessfulSync_WritesNoFile()
    {
        await _client.AddCommitsViaSync([_client.NextCommit(_client.SetWord(Guid.NewGuid(), "word"))]);

        Directory.Exists(_outputPath).Should().BeFalse();
    }

    private Task Refuse(string trigger) => _client.DbContext.Database.ExecuteSqlRawAsync(trigger, TestContext.Current.CancellationToken);

    private async Task AssertDumped(string error, params Commit[] commits)
    {
        File.Exists(DumpFile).Should().BeTrue();
        using var dump = JsonDocument.Parse(await File.ReadAllTextAsync(DumpFile, TestContext.Current.CancellationToken));
        dump.RootElement.GetProperty("ExceptionMessage").GetString().Should().Contain(error);
        var dumped = dump.RootElement.GetProperty("Commits").Deserialize<Commit[]>(_client.CrdtConfig.JsonSerializerOptions);
        dumped!.Select(c => c.Id).Should().Equal(commits.Select(c => c.Id));
        dumped!.SelectMany(c => c.ChangeEntities).Select(c => c.Change).Should()
            .BeEquivalentTo(commits.SelectMany(c => c.ChangeEntities).Select(c => c.Change), o => o.PreferringRuntimeMemberTypes());
    }

    private async Task AssertNothingPersisted()
    {
        (await _client.DbContext.Commits.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
        (await _client.DbContext.Snapshots.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }
}
