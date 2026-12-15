using System.Data;
using System.Data.Common;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MiniExcelLibs;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace ToolsDA;

public record SavedQuery(long Id, string Name, string DbType, string ConnectionString, string SqlText, string UpdatedAt);
public record SavedResult(long Id, string TableName, string DbType, string SqlText, int RowCount, string CreatedAt);

public static partial class DbHelper
{
    public static readonly string LocalDbPath = Path.Combine(AppContext.BaseDirectory, "local.db");
    public static string LocalConnStr => $"Data Source={LocalDbPath}";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    [GeneratedRegex(@"[^a-zA-Z0-9_]")]
    private static partial Regex InvalidIdentRegex();

    public static void EnsureLocalDb()
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();

        MigrateLegacyTableIfNeeded(conn, "saved_queries", ["id", "name", "db_type", "connection_string", "sql_text", "updated_at"]);
        MigrateLegacyTableIfNeeded(conn, "saved_results", ["id", "table_name", "db_type", "sql_text", "row_count", "created_at"]);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS saved_queries (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                db_type TEXT NOT NULL,
                connection_string TEXT NOT NULL,
                sql_text TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(name, db_type, connection_string)
            );
            CREATE TABLE IF NOT EXISTS saved_results (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                table_name TEXT NOT NULL UNIQUE,
                db_type TEXT NOT NULL,
                sql_text TEXT NOT NULL,
                row_count INTEGER NOT NULL,
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static void MigrateLegacyTableIfNeeded(SqliteConnection conn, string tableName, string[] requiredColumns)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            using var reader = pragmaCmd.ExecuteReader();
            while (reader.Read())
                existingCols.Add(reader.GetString(1));
        }

        if (existingCols.Count == 0 || requiredColumns.All(existingCols.Contains))
            return;

        var backupName = $"{tableName}_legacy_{DateTime.Now:yyyyMMddHHmmss}";
        using var renameCmd = conn.CreateCommand();
        renameCmd.CommandText = $"ALTER TABLE \"{tableName}\" RENAME TO \"{backupName}\";";
        renameCmd.ExecuteNonQuery();
    }

    public static async Task TestConnectionAsync(string dbType, string connectionString, CancellationToken ct = default)
    {
        await using DbConnection conn = CreateConnection(dbType, connectionString);
        await conn.OpenAsync(ct);
    }

    public static async Task<DataTable> ExecuteQueryAsync(string dbType, string connectionString, string sql, CancellationToken ct = default)
    {
        var trimmed = sql.Trim();
        if (dbType == "Oracle" && !trimmed.EndsWith("END;", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.TrimEnd(';');

        await using DbConnection conn = CreateConnection(dbType, connectionString);
        await conn.OpenAsync(ct);

        await using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = trimmed;

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct);
        var dt = new DataTable();
        if (reader.FieldCount > 0)
        {
            LoadReaderSafely(reader, dt);
        }
        else
        {
            dt.Columns.Add("RecordsAffected", typeof(int));
            dt.Rows.Add(reader.RecordsAffected);
        }
        return dt;
    }

    private static void LoadReaderSafely(DbDataReader reader, DataTable dt)
    {
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            var baseName = string.IsNullOrWhiteSpace(reader.GetName(i)) ? $"Column{i + 1}" : reader.GetName(i);
            var colName = baseName;
            int suffix = 2;
            while (!existingNames.Add(colName))
                colName = $"{baseName}_{suffix++}";

            var fieldType = reader.GetFieldType(i) ?? typeof(object);
            dt.Columns.Add(colName, Nullable.GetUnderlyingType(fieldType) ?? fieldType);
        }

        var values = new object[reader.FieldCount];
        dt.BeginLoadData();
        try
        {
            while (reader.Read())
            {
                reader.GetValues(values);
                for (int i = 0; i < values.Length; i++)
                    values[i] ??= DBNull.Value;
                dt.Rows.Add(values);
            }
        }
        finally
        {
            dt.EndLoadData();
        }
    }

    private static DbConnection CreateConnection(string dbType, string connectionString) => dbType switch
    {
        "Oracle" => new OracleConnection(connectionString),
        "PostgreSQL" => new NpgsqlConnection(connectionString),
        "Local SQLite" => new SqliteConnection(connectionString),
        _ => throw new ArgumentException($"Unsupported DB type: {dbType}")
    };

    public static void SaveQuery(string name, string dbType, string connectionString, string sqlText)
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO saved_queries (name, db_type, connection_string, sql_text, updated_at)
            VALUES (@name, @db_type, @conn, @sql, @now)
            ON CONFLICT(name, db_type, connection_string) DO UPDATE SET
                sql_text = excluded.sql_text,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@db_type", dbType);
        cmd.Parameters.AddWithValue("@conn", connectionString);
        cmd.Parameters.AddWithValue("@sql", sqlText);
        cmd.Parameters.AddWithValue("@now", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        cmd.ExecuteNonQuery();
    }

    public static List<SavedQuery> GetSavedQueries()
    {
        var list = new List<SavedQuery>();
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, db_type, connection_string, sql_text, updated_at FROM saved_queries ORDER BY updated_at DESC;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SavedQuery(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        return list;
    }

    public static void DeleteQuery(long id) => DeleteQueries([id]);

    public static void DeleteQueries(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM saved_queries WHERE id = @id;";
        var param = cmd.Parameters.Add("@id", SqliteType.Integer);
        foreach (var id in ids)
        {
            param.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static string SanitizeTableName(string rawName)
    {
        var clean = InvalidIdentRegex().Replace(rawName.Trim(), "_");
        if (string.IsNullOrEmpty(clean) || char.IsDigit(clean[0]))
            clean = "tbl_" + clean;
        if (clean.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            clean = "u_" + clean;
        return clean;
    }

    public static string SaveResultAsTable(string rawTableName, string dbType, string sqlText, DataTable table)
    {
        var tableName = SanitizeTableName(rawTableName);
        if (table.Columns.Count == 0)
            throw new InvalidOperationException("Cannot save a table with no columns.");

        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();

        using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.Transaction = tx;
            dropCmd.CommandText = $"DROP TABLE IF EXISTS \"{tableName}\";";
            dropCmd.ExecuteNonQuery();
        }

        var colDefs = new List<string>(table.Columns.Count);
        var colNames = new List<string>(table.Columns.Count);
        var paramNames = new List<string>(table.Columns.Count);

        for (int i = 0; i < table.Columns.Count; i++)
        {
            var col = table.Columns[i];
            var colName = col.ColumnName.Replace("\"", "\"\"");
            colNames.Add($"\"{colName}\"");
            colDefs.Add($"\"{colName}\" {MapSqliteType(col.DataType)}");
            paramNames.Add($"@p{i}");
        }

        using (var createCmd = conn.CreateCommand())
        {
            createCmd.Transaction = tx;
            createCmd.CommandText = $"CREATE TABLE \"{tableName}\" ({string.Join(", ", colDefs)});";
            createCmd.ExecuteNonQuery();
        }

        using (var insCmd = conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = $"INSERT INTO \"{tableName}\" ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", paramNames)});";
            var parameters = new SqliteParameter[table.Columns.Count];
            for (int i = 0; i < table.Columns.Count; i++)
            {
                parameters[i] = insCmd.Parameters.Add($"@p{i}", SqliteType.Text);
            }

            foreach (DataRow row in table.Rows)
            {
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    var val = row[i];
                    parameters[i].Value = val == null || val == DBNull.Value
                        ? DBNull.Value
                        : val is DateTime dt ? dt.ToString("yyyy-MM-dd HH:mm:ss") : val;
                }
                insCmd.ExecuteNonQuery();
            }
        }

        using (var metaCmd = conn.CreateCommand())
        {
            metaCmd.Transaction = tx;
            metaCmd.CommandText = """
                INSERT INTO saved_results (table_name, db_type, sql_text, row_count, created_at)
                VALUES (@tbl, @db_type, @sql, @cnt, @now)
                ON CONFLICT(table_name) DO UPDATE SET
                    db_type = excluded.db_type,
                    sql_text = excluded.sql_text,
                    row_count = excluded.row_count,
                    created_at = excluded.created_at;
                """;
            metaCmd.Parameters.AddWithValue("@tbl", tableName);
            metaCmd.Parameters.AddWithValue("@db_type", dbType);
            metaCmd.Parameters.AddWithValue("@sql", sqlText);
            metaCmd.Parameters.AddWithValue("@cnt", table.Rows.Count);
            metaCmd.Parameters.AddWithValue("@now", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            metaCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return tableName;
    }

    private static string MapSqliteType(Type t)
    {
        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(bool))
            return "INTEGER";
        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal))
            return "REAL";
        return "TEXT";
    }

    public static List<SavedResult> GetSavedResults()
    {
        var list = new List<SavedResult>();
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, table_name, db_type, sql_text, row_count, created_at FROM saved_results ORDER BY id DESC;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SavedResult(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5)));
        return list;
    }

    public static DataTable LoadLocalTable(string tableName)
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM \"{SanitizeTableName(tableName)}\";";
        using var reader = cmd.ExecuteReader();
        var dt = new DataTable();
        if (reader.FieldCount > 0)
            LoadReaderSafely(reader, dt);
        return dt;
    }

    public static string FormatError(Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        Exception? cur = ex;
        int depth = 0;
        while (cur != null)
        {
            var prefix = depth == 0 ? "" : $"{Environment.NewLine}--> Inner ({depth}): ";
            var code = cur switch
            {
                SqliteException sq => $" [SQLite Error {sq.SqliteErrorCode}]",
                OracleException ora => $" [ORA-{ora.Number:D5}]",
                PostgresException pg => $" [SQLSTATE {pg.SqlState}]",
                _ => ""
            };
            sb.Append($"{prefix}[{cur.GetType().Name}]{code} {cur.Message}");
            cur = cur.InnerException;
            depth++;
        }
        return sb.ToString();
    }

    public static void DeleteResult(long id, string tableName)
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();

        using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.Transaction = tx;
            dropCmd.CommandText = $"DROP TABLE IF EXISTS \"{SanitizeTableName(tableName)}\";";
            dropCmd.ExecuteNonQuery();
        }
        using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM saved_results WHERE id = @id;";
            delCmd.Parameters.AddWithValue("@id", id);
            delCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static void ExportJson(string filePath, DataTable table) =>
        File.WriteAllText(filePath, JsonSerializer.Serialize(DataTableToRows(table), JsonOpts));

    public static void ExportExcel(string filePath, DataTable table) =>
        MiniExcel.SaveAs(filePath, table, overwriteFile: true);

    private static List<Dictionary<string, object?>> DataTableToRows(DataTable table)
    {
        var rows = new List<Dictionary<string, object?>>(table.Rows.Count);
        foreach (DataRow dr in table.Rows)
        {
            var dict = new Dictionary<string, object?>(table.Columns.Count);
            foreach (DataColumn col in table.Columns)
                dict[col.ColumnName] = dr[col] == DBNull.Value ? null : dr[col];
            rows.Add(dict);
        }
        return rows;
    }
}
