using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Db;
using SIL.Harmony.Entities;
using SIL.Harmony.Resource;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.DynamicChanges;

namespace SIL.Harmony.Tests;

/// <summary>
/// The database is written by a "new app" with an entity type, and so a projected table, that the "old app" it is
/// then opened with doesn't have. EF creates the table, so these also fail when its shape no longer matches the query.
/// </summary>
public class UnknownProjectedTableTests() : DataModelTestBase(configure: NewApp)
{
    public class WordLink : IObjectBase<WordLink>
    {
        public Guid Id { get; init; }
        public DateTimeOffset? DeletedAt { get; set; }
        public required Guid WordId { get; init; }
        public Guid[] GetReferences() => [WordId];
        public void RemoveReference(Guid id, CommitBase commit) => DeletedAt = commit.DateTime;
        public IObjectBase Copy() => new WordLink { Id = Id, DeletedAt = DeletedAt, WordId = WordId };
    }

    public class NewWordLinkChange(Guid entityId, Guid wordId) : CreateChange<WordLink>(entityId), ISelfNamedType<NewWordLinkChange>
    {
        public Guid WordId { get; } = wordId;

        public override ValueTask<WordLink> NewEntity(Commit commit, IChangeContext context) =>
            ValueTask.FromResult(new WordLink { Id = EntityId, WordId = WordId });
    }

    private static void OldApp(IServiceCollection services)
    {
        services.Configure<HarmonyConfig>(config =>
        {
            config.UnknownChangeHandling = UnknownChangeHandling.Fallback;
            config.SampleAtVersionZero();
        });
    }

    private static void NewApp(IServiceCollection services)
    {
        OldApp(services);
        services.Configure<HarmonyConfig>(config =>
        {
            config.ObjectTypeListBuilder.DefaultAdapter().Add<WordLink>(builder =>
                builder.HasOne<Word>().WithMany().HasForeignKey(l => l.WordId).OnDelete(DeleteBehavior.NoAction));
            config.SampleAtVersionZero().Add(1, "Word links", v => v.Change<NewWordLinkChange>());
        });
    }

    private readonly Guid _word1 = Guid.NewGuid();
    private readonly Guid _word2 = Guid.NewGuid();
    private readonly Guid _link1 = Guid.NewGuid();
    private readonly Guid _link2 = Guid.NewGuid();

    private async Task WriteLinkedWords()
    {
        await ModelVersionService.ReconcileModelVersions();
        await WriteNextChange([new NewWordChange(_word1, "one"), new NewWordChange(_word2, "two")]);
        await WriteNextChange([new NewWordLinkChange(_link1, _word1), new NewWordLinkChange(_link2, _word2)]);
        (await Count(this, "WordLink")).Should().Be(2);
    }

    private static async Task<int> Count(DataModelTestBase app, string table)
    {
        await using var command = app.DbContext.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""SELECT count(*) FROM "{table}" """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private static async Task Execute(DataModelTestBase app, string sql)
    {
        await using var command = app.DbContext.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterADowngradeWhatAnUnknownRowPointedAtCanBeDeleted(bool viaSync)
    {
        await WriteLinkedWords();
        await using var oldApp = ForkDatabase(OldApp);
        (await oldApp.ModelVersionService.ReconcileModelVersions()).FullRegeneration.Should().BeTrue();

        (await Count(oldApp, "WordLink")).Should().Be(0);
        var delete = new DeleteChange<Word>(_word1);
        if (viaSync) await oldApp.AddCommitsViaSync([BuildCommit(Guid.NewGuid(), oldApp.NextDate(), [delete])]);
        else await oldApp.WriteNextChange(delete);
        (await oldApp.DbContext.Set<Word>().AsNoTracking().Select(w => w.Id).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(_word2);
    }

    [Fact]
    public async Task UpgradingAgainFillsTheTable()
    {
        await WriteLinkedWords();
        await using var oldApp = ForkDatabase(OldApp);
        await oldApp.ModelVersionService.ReconcileModelVersions();
        await oldApp.WriteNextChange(new DeleteChange<Word>(_word1));

        await using var newApp = oldApp.ForkDatabase(NewApp);
        await newApp.ModelVersionService.ReconcileModelVersions();

        (await newApp.DbContext.Set<WordLink>().AsNoTracking().Select(l => l.Id).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(_link2);
    }

    [Fact]
    public async Task RebuildingLeavesTablesThatHarmonyDoesNotFillAlone()
    {
        await WriteLinkedWords();
        DbContext.Add(new LocalResource { Id = Guid.NewGuid(), LocalPath = "local" });
        await DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        await DataModel.SetLocalState("app:key", "value");
        //what an app may add beside Harmony's tables, each short of the projected tables' key in one way
        Dictionary<string, string> lookalikes = new()
        {
            ["Plain"] = "\"SnapshotId\" TEXT UNIQUE",
            ["PointsAtWord"] = "\"SnapshotId\" TEXT UNIQUE REFERENCES \"Word\" (\"Id\") ON DELETE SET NULL",
            ["ManyToOne"] = "\"SnapshotId\" TEXT REFERENCES \"Snapshots\" (\"Id\") ON DELETE SET NULL",
            ["OtherColumn"] = "\"SnapshotId\" TEXT UNIQUE, \"LastSeenId\" TEXT UNIQUE REFERENCES \"Snapshots\" (\"Id\") ON DELETE SET NULL",
            ["NoAction"] = "\"Note\" TEXT, \"SnapshotId\" TEXT UNIQUE REFERENCES \"Snapshots\" (\"Id\")",
            ["UniquePerKind"] = "\"Kind\" TEXT, \"SnapshotId\" TEXT REFERENCES \"Snapshots\" (\"Id\") ON DELETE SET NULL, UNIQUE (\"Kind\", \"SnapshotId\")",
            ["UniqueForSome"] = "\"Kind\" TEXT, \"SnapshotId\" TEXT REFERENCES \"Snapshots\" (\"Id\") ON DELETE SET NULL",
            ["UniquePerExpression"] = "\"Kind\" TEXT, \"SnapshotId\" TEXT REFERENCES \"Snapshots\" (\"Id\") ON DELETE SET NULL",
        };
        foreach (var (table, columns) in lookalikes)
        {
            await Execute(this, $"""CREATE TABLE "{table}" ("Id" INTEGER PRIMARY KEY, {columns})""");
            var value = table == "NoAction" ? "NULL" : columns.Contains("Snapshots") ? "(SELECT \"Id\" FROM \"Snapshots\" LIMIT 1)" : "(SELECT \"Id\" FROM \"Word\" LIMIT 1)";
            var column = columns.Contains("LastSeenId") ? "LastSeenId" : "SnapshotId";
            await Execute(this, $"""INSERT INTO "{table}" ("{column}") VALUES ({value})""");
        }
        //EF makes an ordinary index for a many to one key
        await Execute(this, "CREATE INDEX \"IX_ManyToOne_SnapshotId\" ON \"ManyToOne\" (\"SnapshotId\")");
        await Execute(this, "CREATE UNIQUE INDEX \"IX_UniqueForSome\" ON \"UniqueForSome\" (\"SnapshotId\") WHERE \"Kind\" = 'word'");
        await Execute(this, "CREATE UNIQUE INDEX \"IX_UniquePerExpression\" ON \"UniquePerExpression\" (\"SnapshotId\", lower(\"Kind\"))");

        await using var oldApp = ForkDatabase(OldApp);
        await oldApp.ModelVersionService.ReconcileModelVersions();

        (await Count(oldApp, "WordLink")).Should().Be(0);
        foreach (var table in lookalikes.Keys) (await Count(oldApp, table)).Should().Be(1, "{0} isn't a projected table", table);
        (await Count(oldApp, "LocalResource")).Should().Be(1);
        (await oldApp.DataModel.GetLocalState<string>("app:key")).Should().Be("value");
        (await Count(oldApp, "Commits")).Should().Be(2);
        (await Count(oldApp, "Word")).Should().Be(2);
    }

    [Fact]
    public async Task ATableNameThatNeedsQuotingIsEmptied()
    {
        await WriteLinkedWords();
        await Execute(this, "ALTER TABLE \"WordLink\" RENAME TO \"Word \"\"links\"\" { [x]\"");

        await using var oldApp = ForkDatabase(OldApp);
        await oldApp.ModelVersionService.ReconcileModelVersions();

        (await Count(oldApp, "Word \"\"links\"\" { [x]")).Should().Be(0);
    }

    /// <summary>The tables are emptied one after the other, so a row points at one that is already gone.</summary>
    [Fact]
    public async Task UnknownTablesThatPointAtEachOtherAreEmptied()
    {
        await WriteLinkedWords();
        await Execute(this, """CREATE TABLE "LinkNote" ("Id" TEXT PRIMARY KEY, "LinkId" TEXT NOT NULL REFERENCES "WordLink" ("Id"), "SnapshotId" TEXT UNIQUE REFERENCES "Snapshots" ("Id") ON DELETE SET NULL)""");
        await Execute(this, """INSERT INTO "LinkNote" SELECT 'note', "Id", NULL FROM "WordLink" LIMIT 1""");
        await Execute(this, """ALTER TABLE "WordLink" ADD COLUMN "NoteId" TEXT REFERENCES "LinkNote" ("Id")""");
        await Execute(this, """UPDATE "WordLink" SET "NoteId" = 'note'""");
        await Execute(this, """ALTER TABLE "Word" ADD COLUMN "MainLinkId" TEXT REFERENCES "WordLink" ("Id")""");
        await Execute(this, """UPDATE "Word" SET "MainLinkId" = (SELECT "Id" FROM "WordLink" WHERE "WordId" = "Word"."Id")""");

        await using var oldApp = ForkDatabase(OldApp);
        await oldApp.ModelVersionService.ReconcileModelVersions();

        (await Count(oldApp, "WordLink")).Should().Be(0);
        (await Count(oldApp, "LinkNote")).Should().Be(0);
        (await Count(oldApp, "Word")).Should().Be(2);
    }

    private class OwnRow
    {
        public int Id { get; init; }
    }

    [Fact]
    public async Task RebuildingLeavesATableOfTheAppsOwnModelAlone()
    {
        //with the key of a projected table, which an app shouldn't do
        await using var app = ForkDatabase(services =>
        {
            NewApp(services);
            services.Configure<HarmonyConfig>(config => config.ObjectTypeListBuilder.ModelConfigurations.Add((builder, _) =>
                builder.Entity<OwnRow>().HasOne(typeof(ObjectSnapshot)).WithOne()
                    .HasForeignKey(typeof(OwnRow), ObjectSnapshot.ShadowRefName).OnDelete(DeleteBehavior.SetNull)));
        });
        await Execute(app, """CREATE TABLE "OwnRow" ("Id" INTEGER PRIMARY KEY, "SnapshotId" TEXT UNIQUE REFERENCES "Snapshots" ("Id") ON DELETE SET NULL)""");
        app.DbContext.Add(new OwnRow { Id = 1 });
        await app.DbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await app.DataModel.RegenerateSnapshots();

        (await Count(app, "OwnRow")).Should().Be(1);
    }
}
