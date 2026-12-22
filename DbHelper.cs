using System.Data;
using System.Data.Common;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MiniExcelLibs;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace ToolsDA;

public record SavedQuery(long Id, string Name, string DbType, string ConnectionString, string SqlText, string UpdatedAt, string ConnectionName = "")
{
    public string ConnectionTag => string.IsNullOrWhiteSpace(ConnectionName) ? "Chưa gắn Connection" : ConnectionName;
}
public record SavedResult(long Id, string TableName, string DbType, string SqlText, int RowCount, string CreatedAt);
public record SavedConnection(long Id, string Name, string DbType, string ConnectionString, string UpdatedAt);
public record DbColumnInfo(string Name, string DataType)
{
    public string DisplayText => $"{Name} ({DataType})";
}
public record DbTableSchema(string FullName, string TableName, List<DbColumnInfo> Columns)
{
    public string DisplayTitle => $"{FullName} ({Columns.Count})";
}

public static partial class DbHelper
{
    public static readonly string LocalDbPath = Path.Combine(AppContext.BaseDirectory, "local.db");
    public static string LocalConnStr => $"Data Source={LocalDbPath}";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(60) };

    [GeneratedRegex(@"[^a-zA-Z0-9_]")]
    private static partial Regex InvalidIdentRegex();

    public static void EnsureLocalDb()
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();

        MigrateLegacyTableIfNeeded(conn, "saved_queries", ["id", "name", "db_type", "connection_string", "sql_text", "updated_at"]);
        MigrateLegacyTableIfNeeded(conn, "saved_results", ["id", "table_name", "db_type", "sql_text", "row_count", "created_at"]);
        MigrateLegacyTableIfNeeded(conn, "saved_connections", ["id", "name", "db_type", "connection_string", "updated_at"]);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS saved_queries (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                db_type TEXT NOT NULL,
                connection_string TEXT NOT NULL,
                sql_text TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                connection_name TEXT NOT NULL DEFAULT '',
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
            CREATE TABLE IF NOT EXISTS saved_connections (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE,
                db_type TEXT NOT NULL,
                connection_string TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS saved_schemas (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                db_type TEXT NOT NULL,
                connection_string TEXT NOT NULL,
                schema_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(db_type, connection_string)
            );
            """;
        cmd.ExecuteNonQuery();

        EnsureColumnExists(conn, "saved_queries", "connection_name", "TEXT NOT NULL DEFAULT ''");
    }

    public static string SaveCachedSchema(string dbType, string connectionString, List<DbTableSchema> schemas)
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var json = JsonSerializer.Serialize(schemas);
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();

        int updated;
        using (var updCmd = conn.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE saved_schemas
                SET schema_json = @json, updated_at = @now
                WHERE db_type = @db_type AND connection_string = @conn;
                """;
            updCmd.Parameters.AddWithValue("@db_type", dbType);
            updCmd.Parameters.AddWithValue("@conn", connectionString);
            updCmd.Parameters.AddWithValue("@json", json);
            updCmd.Parameters.AddWithValue("@now", now);
            updated = updCmd.ExecuteNonQuery();
        }

        if (updated == 0)
        {
            using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO saved_schemas (db_type, connection_string, schema_json, updated_at)
                VALUES (@db_type, @conn, @json, @now);
                """;
            insCmd.Parameters.AddWithValue("@db_type", dbType);
            insCmd.Parameters.AddWithValue("@conn", connectionString);
            insCmd.Parameters.AddWithValue("@json", json);
            insCmd.Parameters.AddWithValue("@now", now);
            insCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return now;
    }

    public static (List<DbTableSchema> Schemas, string UpdatedAt)? GetCachedSchema(string dbType, string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT schema_json, updated_at FROM saved_schemas WHERE db_type = @db_type AND connection_string = @conn LIMIT 1;";
        cmd.Parameters.AddWithValue("@db_type", dbType);
        cmd.Parameters.AddWithValue("@conn", connectionString);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return null;

        var json = r.GetString(0);
        var updatedAt = r.GetString(1);
        var schemas = JsonSerializer.Deserialize<List<DbTableSchema>>(json) ?? [];
        return (schemas, updatedAt);
    }

    private static void EnsureColumnExists(SqliteConnection conn, string tableName, string columnName, string columnDef)
    {
        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = pragmaCmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDef};";
        alterCmd.ExecuteNonQuery();
    }

    public static void SaveConnection(string name, string dbType, string connectionString)
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();

        int updated;
        using (var updCmd = conn.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE saved_connections
                SET db_type = @db_type, connection_string = @conn, updated_at = @now
                WHERE name = @name;
                """;
            updCmd.Parameters.AddWithValue("@name", name);
            updCmd.Parameters.AddWithValue("@db_type", dbType);
            updCmd.Parameters.AddWithValue("@conn", connectionString);
            updCmd.Parameters.AddWithValue("@now", now);
            updated = updCmd.ExecuteNonQuery();
        }

        if (updated == 0)
        {
            using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO saved_connections (name, db_type, connection_string, updated_at)
                VALUES (@name, @db_type, @conn, @now);
                """;
            insCmd.Parameters.AddWithValue("@name", name);
            insCmd.Parameters.AddWithValue("@db_type", dbType);
            insCmd.Parameters.AddWithValue("@conn", connectionString);
            insCmd.Parameters.AddWithValue("@now", now);
            insCmd.ExecuteNonQuery();
        }

        using (var mapCmd = conn.CreateCommand())
        {
            mapCmd.Transaction = tx;
            mapCmd.CommandText = """
                UPDATE saved_queries
                SET connection_name = @name
                WHERE (connection_name IS NULL OR connection_name = '')
                  AND db_type = @db_type
                  AND connection_string = @conn;
                """;
            mapCmd.Parameters.AddWithValue("@name", name);
            mapCmd.Parameters.AddWithValue("@db_type", dbType);
            mapCmd.Parameters.AddWithValue("@conn", connectionString);
            mapCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public static List<SavedConnection> GetSavedConnections()
    {
        var list = new List<SavedConnection>();
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, db_type, connection_string, updated_at FROM saved_connections ORDER BY name COLLATE NOCASE;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SavedConnection(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    public static void DeleteConnection(long id)
    {
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM saved_connections WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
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

    public static async Task<List<DbTableSchema>> LoadSchemaAsync(string dbType, string connectionString, CancellationToken ct = default)
    {
        await using DbConnection conn = CreateConnection(dbType, connectionString);
        await conn.OpenAsync(ct);

        var tables = new Dictionary<string, DbTableSchema>(StringComparer.OrdinalIgnoreCase);
        await using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = dbType switch
        {
            "Oracle" => """
                SELECT owner || '.' || table_name AS full_name,
                       table_name,
                       column_name,
                       data_type
                FROM all_tab_columns
                WHERE owner = USER
                   OR owner NOT IN ('SYS','OUTLN','DBSNMP','XDB','CTXSYS','MDSYS','WMSYS','ORDSYS','ORDDATA','OLAPSYS','APPQOSSYS','AUDSYS','GSMADMIN_INTERNAL','DVSYS','LBACSYS')
                ORDER BY CASE WHEN owner = USER THEN 0 ELSE 1 END, owner, table_name, column_id
                FETCH FIRST 15000 ROWS ONLY
                """,
            "PostgreSQL" => """
                SELECT table_schema || '.' || table_name AS full_name,
                       table_name,
                       column_name,
                       data_type
                FROM information_schema.columns
                WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
                ORDER BY CASE WHEN table_schema = 'public' THEN 0 ELSE 1 END, table_schema, table_name, ordinal_position
                """,
            "Local SQLite" => """
                SELECT m.name AS full_name,
                       m.name AS table_name,
                       p.name AS column_name,
                       CASE WHEN p.type IS NULL OR p.type = '' THEN 'TEXT' ELSE p.type END AS data_type
                FROM sqlite_master m
                JOIN pragma_table_info(m.name) p
                WHERE m.type IN ('table', 'view')
                  AND m.name NOT LIKE 'sqlite_%'
                ORDER BY m.name, p.cid
                """,
            _ => throw new ArgumentException($"Unsupported DB type: {dbType}")
        };

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var fullName = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var tableName = reader.IsDBNull(1) ? fullName : reader.GetString(1);
            var colName = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var dataType = reader.IsDBNull(3) ? "" : reader.GetString(3);

            if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(colName))
                continue;

            if (!tables.TryGetValue(fullName, out var schema))
            {
                schema = new DbTableSchema(fullName, tableName, []);
                tables[fullName] = schema;
            }
            schema.Columns.Add(new DbColumnInfo(colName, dataType));
        }

        return tables.Values.ToList();
    }

    public static async Task<DataTable> ExecuteQueryAsync(
        string dbType,
        string connectionString,
        string sql,
        bool allowMultiStatement = false,
        CancellationToken ct = default)
    {
        if (allowMultiStatement)
            return await ExecuteMultiStatementAsync(dbType, connectionString, sql, ct);

        var trimmed = sql.Trim();
        if (dbType == "Oracle")
            trimmed = NormalizeOracleCommandText(trimmed);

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

    private static async Task<DataTable> ExecuteMultiStatementAsync(
        string dbType,
        string connectionString,
        string sql,
        CancellationToken ct)
    {
        var statements = SplitSqlStatements(sql);
        if (statements.Count == 0)
            throw new InvalidOperationException("Không có câu lệnh SQL hợp lệ để thực thi.");

        await using DbConnection conn = CreateConnection(dbType, connectionString);
        await conn.OpenAsync(ct);

        var summary = new DataTable();
        summary.Columns.Add("Step", typeof(int));
        summary.Columns.Add("Status", typeof(string));
        summary.Columns.Add("RecordsAffected", typeof(int));
        summary.Columns.Add("Statement", typeof(string));

        DataTable? lastResultTable = null;

        for (int i = 0; i < statements.Count; i++)
        {
            var stmt = statements[i].Trim();
            if (dbType == "Oracle")
                stmt = NormalizeOracleCommandText(stmt);

            try
            {
                await using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = stmt;

                await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct);
                if (reader.FieldCount > 0)
                {
                    var dt = new DataTable();
                    LoadReaderSafely(reader, dt);
                    lastResultTable = dt;
                    summary.Rows.Add(i + 1, "OK", dt.Rows.Count, SummarizeSql(stmt));
                }
                else
                {
                    summary.Rows.Add(i + 1, "OK", reader.RecordsAffected, SummarizeSql(stmt));
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Lỗi tại lệnh #{i + 1} ({SummarizeSql(stmt)}): {ex.Message}",
                    ex);
            }
        }

        return lastResultTable ?? summary;
    }

    private static List<string> SplitSqlStatements(string sql)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(sql))
            return result;

        var start = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var inBlockComment = false;
        var plsqlDepth = 0;
        var lastToken = "";

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                    inLineComment = false;
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'' && next == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingleQuote = false;
                }
                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '"' && next == '"')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDoubleQuote = false;
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (char.IsLetterOrDigit(c) || c == '_' || c == '$')
            {
                int tokStart = i;
                while (i + 1 < sql.Length && (char.IsLetterOrDigit(sql[i + 1]) || sql[i + 1] == '_' || sql[i + 1] == '$'))
                    i++;

                var token = sql[tokStart..(i + 1)];
                if (string.Equals(token, "BEGIN", StringComparison.OrdinalIgnoreCase))
                    plsqlDepth++;
                lastToken = token;
                continue;
            }

            if (c == ';')
            {
                if (plsqlDepth > 0)
                {
                    if (string.Equals(lastToken, "END", StringComparison.OrdinalIgnoreCase))
                        plsqlDepth--;

                    if (plsqlDepth == 0)
                    {
                        var blockSegment = sql[start..(i + 1)].Trim();
                        if (HasExecutableSql(blockSegment))
                            result.Add(blockSegment);
                        start = i + 1;
                    }
                    lastToken = "";
                    continue;
                }

                var segment = sql[start..i].Trim();
                if (HasExecutableSql(segment))
                    result.Add(segment);
                start = i + 1;
                lastToken = "";
                continue;
            }

            if (!char.IsWhiteSpace(c))
                lastToken = "";
        }

        if (start < sql.Length)
        {
            var tail = sql[start..].Trim();
            if (HasExecutableSql(tail))
                result.Add(tail);
        }

        return result;
    }

    private static string NormalizeOracleCommandText(string sql)
    {
        var normalized = sql.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (IsPlSqlBlock(normalized))
            return normalized.EndsWith(';') ? normalized : normalized + ";";

        return normalized.TrimEnd(';').Trim();
    }

    private static bool IsPlSqlBlock(string sql)
    {
        int i = 0;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
                continue;
            }
            if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                int nl = sql.IndexOf('\n', i + 2);
                if (nl < 0) return false;
                i = nl + 1;
                continue;
            }
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 2;
                continue;
            }
            break;
        }

        int tokStart = i;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
            i++;
        if (i <= tokStart) return false;

        var firstWord = sql[tokStart..i];
        return string.Equals(firstWord, "BEGIN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(firstWord, "DECLARE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExecutableSql(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
            return false;

        int i = 0;
        while (i < segment.Length)
        {
            if (char.IsWhiteSpace(segment[i]))
            {
                i++;
                continue;
            }

            if (segment[i] == '-' && i + 1 < segment.Length && segment[i + 1] == '-')
            {
                int nl = segment.IndexOf('\n', i + 2);
                if (nl < 0)
                    return false;
                i = nl + 1;
                continue;
            }

            if (segment[i] == '/' && i + 1 < segment.Length && segment[i + 1] == '*')
            {
                int end = segment.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                    return false;
                i = end + 2;
                continue;
            }

            return true;
        }

        return false;
    }

    private static string SummarizeSql(string stmt)
    {
        var singleLine = string.Join(' ', stmt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length <= 120 ? singleLine : singleLine[..117] + "...";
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

    public static void SaveQuery(string name, string dbType, string connectionString, string sqlText, string connectionName = "")
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var tx = conn.BeginTransaction();

        int updated;
        using (var updCmd = conn.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE saved_queries
                SET sql_text = @sql, updated_at = @now, connection_name = @connName
                WHERE name = @name AND db_type = @db_type AND connection_string = @conn;
                """;
            updCmd.Parameters.AddWithValue("@name", name);
            updCmd.Parameters.AddWithValue("@db_type", dbType);
            updCmd.Parameters.AddWithValue("@conn", connectionString);
            updCmd.Parameters.AddWithValue("@sql", sqlText);
            updCmd.Parameters.AddWithValue("@now", now);
            updCmd.Parameters.AddWithValue("@connName", connectionName);
            updated = updCmd.ExecuteNonQuery();
        }

        if (updated == 0)
        {
            using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO saved_queries (name, db_type, connection_string, sql_text, updated_at, connection_name)
                VALUES (@name, @db_type, @conn, @sql, @now, @connName);
                """;
            insCmd.Parameters.AddWithValue("@name", name);
            insCmd.Parameters.AddWithValue("@db_type", dbType);
            insCmd.Parameters.AddWithValue("@conn", connectionString);
            insCmd.Parameters.AddWithValue("@sql", sqlText);
            insCmd.Parameters.AddWithValue("@now", now);
            insCmd.Parameters.AddWithValue("@connName", connectionName);
            insCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public static List<SavedQuery> GetSavedQueries()
    {
        var list = new List<SavedQuery>();
        using var conn = new SqliteConnection(LocalConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, db_type, connection_string, sql_text, updated_at, COALESCE(connection_name, '') FROM saved_queries ORDER BY updated_at DESC;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SavedQuery(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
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

        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        int metaUpdated;
        using (var updMetaCmd = conn.CreateCommand())
        {
            updMetaCmd.Transaction = tx;
            updMetaCmd.CommandText = """
                UPDATE saved_results
                SET db_type = @db_type,
                    sql_text = @sql,
                    row_count = @cnt,
                    created_at = @now
                WHERE table_name = @tbl;
                """;
            updMetaCmd.Parameters.AddWithValue("@tbl", tableName);
            updMetaCmd.Parameters.AddWithValue("@db_type", dbType);
            updMetaCmd.Parameters.AddWithValue("@sql", sqlText);
            updMetaCmd.Parameters.AddWithValue("@cnt", table.Rows.Count);
            updMetaCmd.Parameters.AddWithValue("@now", now);
            metaUpdated = updMetaCmd.ExecuteNonQuery();
        }

        if (metaUpdated == 0)
        {
            using var insMetaCmd = conn.CreateCommand();
            insMetaCmd.Transaction = tx;
            insMetaCmd.CommandText = """
                INSERT INTO saved_results (table_name, db_type, sql_text, row_count, created_at)
                VALUES (@tbl, @db_type, @sql, @cnt, @now);
                """;
            insMetaCmd.Parameters.AddWithValue("@tbl", tableName);
            insMetaCmd.Parameters.AddWithValue("@db_type", dbType);
            insMetaCmd.Parameters.AddWithValue("@sql", sqlText);
            insMetaCmd.Parameters.AddWithValue("@cnt", table.Rows.Count);
            insMetaCmd.Parameters.AddWithValue("@now", now);
            insMetaCmd.ExecuteNonQuery();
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

    public static DataTable LoadExcelAsDataTable(string filePath)
    {
        var rawRows = MiniExcel.Query(filePath, useHeaderRow: true)
            .OfType<IDictionary<string, object>>()
            .ToList();

        if (rawRows.Count == 0)
            throw new InvalidOperationException("File Excel không có dữ liệu để import.");

        var sourceKeys = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rawRows)
        {
            foreach (var key in row.Keys)
            {
                if (seenKeys.Add(key))
                    sourceKeys.Add(key);
            }
        }

        if (sourceKeys.Count == 0)
            throw new InvalidOperationException("Không tìm thấy cột dữ liệu nào trong file Excel.");

        var dt = new DataTable();
        var usedColNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyToColName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < sourceKeys.Count; i++)
        {
            var rawKey = sourceKeys[i];
            var baseName = string.IsNullOrWhiteSpace(rawKey) ? $"Column{i + 1}" : rawKey.Trim();
            var colName = baseName;
            int suffix = 2;
            while (!usedColNames.Add(colName))
                colName = $"{baseName}_{suffix++}";

            keyToColName[rawKey] = colName;
            var inferredType = InferExcelColumnType(rawRows, rawKey);
            dt.Columns.Add(colName, inferredType);
        }

        dt.BeginLoadData();
        try
        {
            foreach (var row in rawRows)
            {
                var dataRow = dt.NewRow();
                foreach (var key in sourceKeys)
                {
                    var colName = keyToColName[key];
                    if (!row.TryGetValue(key, out var val) || val == null || val == DBNull.Value)
                    {
                        dataRow[colName] = DBNull.Value;
                        continue;
                    }

                    var targetType = dt.Columns[colName]!.DataType;
                    dataRow[colName] = targetType == typeof(string)
                        ? Convert.ToString(val) ?? ""
                        : Convert.ChangeType(val, targetType);
                }
                dt.Rows.Add(dataRow);
            }
        }
        finally
        {
            dt.EndLoadData();
        }

        return dt;
    }

    private static Type InferExcelColumnType(List<IDictionary<string, object>> rows, string key)
    {
        bool hasValue = false;
        bool allBool = true;
        bool allInt = true;
        bool allDouble = true;
        bool allDate = true;

        foreach (var row in rows)
        {
            if (!row.TryGetValue(key, out var val) || val == null || val == DBNull.Value)
                continue;

            var s = val.ToString();
            if (string.IsNullOrWhiteSpace(s))
                continue;

            hasValue = true;
            if (val is not bool) allBool = false;
            if (val is not DateTime) allDate = false;

            if (val is int or long or short or byte)
            {
                // still valid int & double
            }
            else if (val is double d)
            {
                if (Math.Abs(d % 1) > 1e-9) allInt = false;
            }
            else if (val is float f)
            {
                if (Math.Abs(f % 1) > 1e-6) allInt = false;
            }
            else if (val is decimal dec)
            {
                if (dec % 1 != 0) allInt = false;
            }
            else
            {
                allInt = false;
                allDouble = false;
            }
        }

        if (!hasValue) return typeof(string);
        if (allBool) return typeof(bool);
        if (allDate) return typeof(DateTime);
        if (allInt) return typeof(long);
        if (allDouble) return typeof(double);
        return typeof(string);
    }

    public static async Task<DataTable> CallApiAsDataTableAsync(
        string method,
        string url,
        string headersText,
        string bodyText,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("URL không hợp lệ (cần bắt đầu bằng http:// hoặc https://).");
        }

        var httpMethod = method.ToUpperInvariant() switch
        {
            "GET" => HttpMethod.Get,
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            _ => throw new ArgumentException($"Method không được hỗ trợ: {method}")
        };

        using var req = new HttpRequestMessage(httpMethod, uri);
        string? contentType = null;

        if (!string.IsNullOrWhiteSpace(headersText))
        {
            foreach (var rawLine in headersText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var idx = line.IndexOf(':');
                if (idx <= 0) continue;

                var key = line[..idx].Trim();
                var val = line[(idx + 1)..].Trim();
                if (string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    contentType = val;
                else
                    req.Headers.TryAddWithoutValidation(key, val);
            }
        }

        if (httpMethod == HttpMethod.Post || httpMethod == HttpMethod.Put)
        {
            var mediaType = string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType;
            req.Content = new StringContent(bodyText ?? "", Encoding.UTF8, mediaType);
        }

        using var resp = await SharedHttpClient.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var snippet = respBody.Length > 400 ? respBody[..400] + "..." : respBody;
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {snippet}");
        }

        return JsonToDataTable(respBody);
    }

    private static DataTable JsonToDataTable(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            throw new InvalidOperationException("API trả về nội dung rỗng.");

        try
        {
            using var doc = JsonDocument.Parse(rawText);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
                return JsonElementsToDataTable(root.EnumerateArray().ToList());

            if (root.ValueKind == JsonValueKind.Object)
            {
                string[] wrapperKeys = ["data", "items", "results", "records", "rows", "list", "value"];
                foreach (var wk in wrapperKeys)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, wk, StringComparison.OrdinalIgnoreCase) &&
                            prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            return JsonElementsToDataTable(prop.Value.EnumerateArray().ToList());
                        }
                    }
                }

                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                        return JsonElementsToDataTable(prop.Value.EnumerateArray().ToList());
                }

                return JsonElementsToDataTable([root]);
            }
        }
        catch (JsonException)
        {
            // Fallback to single text column when API returns non-JSON text
        }

        var fallback = new DataTable();
        fallback.Columns.Add("Response", typeof(string));
        fallback.Rows.Add(rawText);
        return fallback;
    }

    private static DataTable JsonElementsToDataTable(List<JsonElement> elements)
    {
        var dt = new DataTable();
        if (elements.Count == 0)
        {
            dt.Columns.Add("Message", typeof(string));
            return dt;
        }

        if (elements.All(e => e.ValueKind != JsonValueKind.Object))
        {
            dt.Columns.Add("Value", typeof(string));
            foreach (var el in elements)
                dt.Rows.Add(el.ValueKind == JsonValueKind.Null ? DBNull.Value : el.ToString());
            return dt;
        }

        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in elements)
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            foreach (var prop in el.EnumerateObject())
            {
                if (seen.Add(prop.Name))
                    keys.Add(prop.Name);
            }
        }

        foreach (var key in keys)
            dt.Columns.Add(key, InferJsonColumnType(elements, key));

        dt.BeginLoadData();
        try
        {
            foreach (var el in elements)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var row = dt.NewRow();
                foreach (var key in keys)
                {
                    if (!el.TryGetProperty(key, out var val) ||
                        val.ValueKind == JsonValueKind.Null ||
                        val.ValueKind == JsonValueKind.Undefined)
                    {
                        row[key] = DBNull.Value;
                        continue;
                    }

                    var targetType = dt.Columns[key]!.DataType;
                    row[key] = ConvertJsonValue(val, targetType);
                }
                dt.Rows.Add(row);
            }
        }
        finally
        {
            dt.EndLoadData();
        }

        return dt;
    }

    private static Type InferJsonColumnType(List<JsonElement> elements, string key)
    {
        bool hasVal = false;
        bool allBool = true;
        bool allInt = true;
        bool allDouble = true;

        foreach (var el in elements)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var val))
                continue;
            if (val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;

            hasVal = true;
            if (val.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                allBool = false;

            if (val.ValueKind == JsonValueKind.Number)
            {
                if (!val.TryGetInt64(out _))
                    allInt = false;
                if (!val.TryGetDouble(out _))
                    allDouble = false;
            }
            else
            {
                allInt = false;
                allDouble = false;
            }
        }

        if (!hasVal) return typeof(string);
        if (allBool) return typeof(bool);
        if (allInt) return typeof(long);
        if (allDouble) return typeof(double);
        return typeof(string);
    }

    private static object ConvertJsonValue(JsonElement val, Type targetType)
    {
        if (targetType == typeof(bool) && val.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return val.GetBoolean();
        if (targetType == typeof(long) && val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var l))
            return l;
        if (targetType == typeof(double) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var d))
            return d;

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => val.ToString(),
            _ => val.GetRawText()
        };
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
