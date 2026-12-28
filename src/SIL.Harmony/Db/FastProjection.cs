using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Options;
using SIL.Harmony.Config;

namespace SIL.Harmony.Db;

/// <summary>A projected row to write or remove.</summary>
/// <param name="Snapshot">where the row's values come from</param>
/// <param name="IsDelete">
/// Remove the entity's row instead of writing it. Usually the snapshot's <see cref="ObjectSnapshot.EntityIsDeleted"/>;
/// it differs for an entity a replay no longer creates, whose row goes although its last known snapshot is a live one.
/// </param>
internal readonly record struct ProjectedWrite(ObjectSnapshot Snapshot, bool IsDelete);

/// <summary>
/// Projects snapshots into the projected tables. Snapshots are still inserted through EF (unchanged),
/// but the projected tables are populated with hand-written raw SQL
/// `INSERT ... ON CONFLICT(pk) DO UPDATE` (one upsert command per entity row) instead of going
/// through EF's change tracker. Everything the SQL needs (table/column names, primary key, the
/// SnapshotId shadow FK, value converters) is derived from the EF model, so no per-entity code is
/// required.
/// </summary>
internal class FastProjection
{
    private readonly HarmonyConfig _crdtConfig;

    public FastProjection(IOptions<HarmonyConfig> crdtConfig)
    {
        _crdtConfig = crdtConfig.Value;
    }

    /// <param name="staleRows">
    /// rows to write besides those of <paramref name="snapshots"/>, from snapshots that are already saved or gone
    /// </param>
    public async Task AddSnapshotsRawAsync(
        ICrdtDbContext dbContext,
        IReadOnlyCollection<ObjectSnapshot> snapshots,
        IReadOnlyCollection<ProjectedWrite>? staleRows = null,
        Func<IReadOnlyCollection<ProjectedWrite>, ValueTask>? afterProjectedWrite = null)
    {
        // AddSnapshots is normally called inside a caller-managed transaction; reuse it so the raw
        // SQL runs on the same connection/transaction as the snapshot insert. When called outside a
        // transaction (e.g. direct repository tests) we open and commit our own.
        var ownTransaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync()
            : null;
        try
        {
            // 1. persist the snapshot rows exactly as before
            dbContext.AddRange(snapshots);
            await dbContext.SaveChangesAsync();

            if (_crdtConfig.EnableProjectedTables)
            {
                List<ProjectedWrite> writes =
                [
                    .. LatestPerEntity(snapshots).Values.Select(s => new ProjectedWrite(s, IsDelete: s.EntityIsDeleted)),
                    .. staleRows ?? [],
                ];
                await ProjectAsync(dbContext, writes);
                if (writes.Count > 0 && afterProjectedWrite is not null)
                {
                    await afterProjectedWrite(writes);
                }
            }

            if (ownTransaction is not null) await ownTransaction.CommitAsync();
        }
        finally
        {
            if (ownTransaction is not null) await ownTransaction.DisposeAsync();
        }
    }

    /// <summary>
    /// Inserts the snapshot rows without EF's change tracker, which is several times faster for the many snapshots of a
    /// rebuild.
    /// </summary>
    public async Task InsertSnapshotRowsAsync(ICrdtDbContext dbContext, IReadOnlyCollection<ObjectSnapshot> snapshots)
    {
        var connection = dbContext.Database.GetDbConnection();
        var transaction = dbContext.Database.CurrentTransaction!.GetDbTransaction();
        var info = GetTableInfo(dbContext, typeof(ObjectSnapshot), dbContext.Database.GetService<ISqlGenerationHelper>());
        await ExecutePerRowAsync(connection, transaction, info.InsertSql, info.Columns, snapshots, snapshot => snapshot);
    }

    /// <summary>
    /// Writes every live snapshot into projected tables the caller just emptied, a chunk at a time. Expects one snapshot
    /// per entity and doesn't order rows, so the caller's transaction must defer foreign key checks.
    /// </summary>
    public async Task RefillAsync(ICrdtDbContext dbContext, IAsyncEnumerable<ObjectSnapshot> snapshots, int chunkSize = 1000)
    {
        EnsureSupportedProvider(dbContext.Database.ProviderName);
        var connection = dbContext.Database.GetDbConnection();
        var transaction = dbContext.Database.CurrentTransaction!.GetDbTransaction();
        var sqlHelper = dbContext.Database.GetService<ISqlGenerationHelper>();
        await foreach (var chunk in snapshots.Where(s => !s.EntityIsDeleted).Chunk(chunkSize))
        {
            foreach (var byType in chunk.GroupBy(s => s.Entity.DbObject.GetType()))
            {
                var info = GetTableInfo(dbContext, byType.Key, sqlHelper);
                await UpsertPerQueryAsync(connection, transaction, info, byType.ToList());
            }
        }
    }

    private static Dictionary<Guid, ObjectSnapshot> LatestPerEntity(
        IReadOnlyCollection<ObjectSnapshot> snapshots)
    {
        var latest = new Dictionary<Guid, ObjectSnapshot>();
        foreach (var snapshot in snapshots)
        {
            if (latest.TryGetValue(snapshot.EntityId, out var existing) &&
                existing.Commit.CompareKey.CompareTo(snapshot.Commit.CompareKey) >= 0)
            {
                continue;
            }
            latest[snapshot.EntityId] = snapshot;
        }
        return latest;
    }

    // The projected-table upserts use SQLite's `INSERT ... ON CONFLICT(pk) DO UPDATE SET col=excluded.col`
    // dialect, so fast projection is only supported on the SQLite provider.
    internal const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    internal static void EnsureSupportedProvider(string? providerName)
    {
        if (providerName == SqliteProviderName) return;
        throw new NotSupportedException(
            $"Fast projection into projected tables is only supported on the SQLite provider " +
            $"('{SqliteProviderName}'), but the configured provider is '{providerName ?? "(none)"}'. " +
            $"Set {nameof(HarmonyConfig)}.{nameof(HarmonyConfig.EnableProjectedTables)} to false to disable projected tables.");
    }

    private async Task ProjectAsync(
        ICrdtDbContext dbContext,
        List<ProjectedWrite> writes)
    {
        if (writes.Count == 0) return;
        EnsureSupportedProvider(dbContext.Database.ProviderName);
        var connection = dbContext.Database.GetDbConnection();
        var transaction = dbContext.Database.CurrentTransaction!.GetDbTransaction();
        var sqlHelper = dbContext.Database.GetService<ISqlGenerationHelper>();

        var byType = writes
            .GroupBy(w => w.Snapshot.Entity.DbObject.GetType())
            .ToDictionary(g => g.Key, g => g.ToList());

        await DeferForeignKeyChecks(dbContext);

        // deletes first (like the slow path) so a unique value can be freed and re-inserted within the same batch
        foreach (var (type, typeWrites) in byType)
        {
            var deleted = typeWrites.Where(w => w.IsDelete).Select(w => w.Snapshot).ToList();
            if (deleted.Count == 0) continue;
            await DeletePerQueryAsync(connection, transaction, GetTableInfo(dbContext, type, sqlHelper), deleted);
        }

        foreach (var (type, typeWrites) in byType)
        {
            var live = typeWrites.Where(w => !w.IsDelete).Select(w => w.Snapshot).ToList();
            if (live.Count == 0) continue;
            await UpsertPerQueryAsync(connection, transaction, GetTableInfo(dbContext, type, sqlHelper), live);
        }
    }

    /// <summary>
    /// Rows are written in no particular order, and a row the batch moves off a parent the batch deletes still points
    /// at it until its own upsert, so foreign keys are only checked at the commit. SQLite turns this off again at the
    /// commit or rollback; turning it off by hand would drop the violations counted while it was on.
    /// </summary>
    internal static async Task DeferForeignKeyChecks(ICrdtDbContext dbContext)
    {
        await dbContext.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;");
    }

    private static Task UpsertPerQueryAsync(
        DbConnection connection, DbTransaction transaction, ProjectedTableInfo info, List<ObjectSnapshot> rows)
    {
        return ExecutePerRowAsync(connection, transaction, info.InsertSql, info.Columns, rows, snapshot => snapshot.Entity.DbObject);
    }

    /// <summary>runs <paramref name="sql"/> once per row, with parameter @p0, @p1... for each of <paramref name="columns"/></summary>
    private static async Task ExecutePerRowAsync(DbConnection connection, DbTransaction transaction, string sql,
        IReadOnlyList<ColumnInfo> columns, IReadOnlyCollection<ObjectSnapshot> rows, Func<ObjectSnapshot, object> rowObject)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var parameters = new DbParameter[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var p = command.CreateParameter();
            p.ParameterName = "@p" + i;
            command.Parameters.Add(p);
            parameters[i] = p;
        }
        command.Prepare();

        foreach (var snapshot in rows)
        {
            var dbObject = rowObject(snapshot);
            for (var i = 0; i < columns.Count; i++)
            {
                parameters[i].Value = ToParameterValue(GetProviderValue(columns[i], snapshot, dbObject));
            }
            await command.ExecuteNonQueryAsync();
        }
    }

    private static Task DeletePerQueryAsync(
        DbConnection connection, DbTransaction transaction, ProjectedTableInfo info, List<ObjectSnapshot> rows)
    {
        return ExecutePerRowAsync(connection, transaction, info.DeleteSql, [info.PrimaryKey], rows, snapshot => snapshot.Entity.DbObject);
    }

    private static object? GetProviderValue(ColumnInfo column, ObjectSnapshot snapshot, object dbObject)
    {
        if (column.IsShadowSnapshotId) return snapshot.Id;
        var raw = GetClrValue(column.Property, dbObject);
        return column.Converter is null ? raw : column.Converter.ConvertToProvider(raw);
    }

    private static object? GetClrValue(IProperty property, object dbObject)
        => property.PropertyInfo is { } pi ? pi.GetValue(dbObject) : property.FieldInfo?.GetValue(dbObject);

    private static object ToParameterValue(object? value) => value ?? DBNull.Value;

    // ---- model metadata ---------------------------------------------------------------------

    private ProjectedTableInfo GetTableInfo(ICrdtDbContext dbContext, Type clrType, ISqlGenerationHelper sqlHelper)
    {
        return _crdtConfig.ProjectedTableInfoCache.GetOrAdd(
            (dbContext.Model, clrType),
            key => BuildTableInfo(dbContext, key.Type, sqlHelper));
    }

    private static ProjectedTableInfo BuildTableInfo(ICrdtDbContext dbContext, Type clrType, ISqlGenerationHelper sqlHelper)
    {
        var entityType = dbContext.Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"No EF entity type found for projected type {clrType.Name}");
        // FastProjection sources every column value from the projected CLR instance, so it cannot
        // reproduce EF's write semantics for TPH inheritance / discriminator columns. Reject them
        // up front rather than silently writing wrong or null values.
        if (entityType.BaseType is not null
            || entityType.GetDerivedTypes().Any()
            || entityType.FindDiscriminatorProperty() is not null)
            throw new NotSupportedException(
                $"Fast projection does not support TPH inheritance or discriminator columns for projected type {clrType.Name}.");
        var tableName = entityType.GetTableName()
            ?? throw new InvalidOperationException($"No table name found for projected type {clrType.Name}");
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);
        var pkPropertyNames = (entityType.FindPrimaryKey()?.Properties
                ?? throw new InvalidOperationException($"No primary key found for projected type {clrType.Name}"))
            .Select(p => p.Name)
            .ToHashSet();

        var columns = new List<ColumnInfo>();
        foreach (var property in entityType.GetProperties())
        {
            var columnName = property.GetColumnName(storeObject);
            if (columnName is null) continue; // not mapped to this table
            var isShadowSnapshotId = property.Name == ObjectSnapshot.ShadowRefName;
            // Any shadow property other than the SnapshotId FK has no CLR value to source from the
            // projected instance, so it would silently project as null. Reject rather than corrupt.
            if (!isShadowSnapshotId && property.IsShadowProperty())
                throw new NotSupportedException(
                    $"Fast projection cannot source shadow property '{property.Name}' on projected type {clrType.Name}; " +
                    $"only the '{ObjectSnapshot.ShadowRefName}' shadow FK is supported.");
            columns.Add(new ColumnInfo(
                sqlHelper.DelimitIdentifier(columnName),
                property,
                // Reproduce EF's relational write semantics by using the converter from the property's
                // relational type mapping, which includes converters supplied by the type mapping and
                // not just those returned by IProperty.GetValueConverter() (e.g. HasConversion).
                isShadowSnapshotId ? null : property.GetRelationalTypeMapping().Converter,
                isShadowSnapshotId,
                pkPropertyNames.Contains(property.Name)));
        }

        var pkColumns = columns.Where(c => c.IsPrimaryKey).ToList();
        if (pkColumns.Count != 1)
            throw new NotSupportedException($"Fast projection requires a single-column primary key for {clrType.Name}");
        var pk = pkColumns[0];

        var delimitedTable = sqlHelper.DelimitIdentifier(tableName, schema);
        var columnList = string.Join(",", columns.Select(c => c.DelimitedName));
        var parameterList = string.Join(",", columns.Select((_, i) => "@p" + i));
        var setClause = string.Join(",", columns.Where(c => !c.IsPrimaryKey)
            .Select(c => $"{c.DelimitedName}=excluded.{c.DelimitedName}"));
        var onConflict = string.IsNullOrEmpty(setClause)
            ? $"ON CONFLICT ({pk.DelimitedName}) DO NOTHING"
            : $"ON CONFLICT ({pk.DelimitedName}) DO UPDATE SET {setClause}";

        return new ProjectedTableInfo(
            columns,
            pk,
            InsertSql: $"INSERT INTO {delimitedTable} ({columnList}) VALUES ({parameterList}) {onConflict};",
            DeleteSql: $"DELETE FROM {delimitedTable} WHERE {pk.DelimitedName}=@p0;");
    }

    internal sealed record ColumnInfo(
        string DelimitedName,
        IProperty Property,
        ValueConverter? Converter,
        bool IsShadowSnapshotId,
        bool IsPrimaryKey);

    internal sealed record ProjectedTableInfo(
        IReadOnlyList<ColumnInfo> Columns,
        ColumnInfo PrimaryKey,
        string InsertSql,
        string DeleteSql);
}
