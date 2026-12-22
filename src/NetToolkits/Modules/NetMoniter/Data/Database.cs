using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.Sqlite;

namespace NetToolkits.Modules.NetMoniter.Data;

/// <summary>
/// Minimal SQLite helper (Microsoft.Data.Sqlite is shipped with the .NET shared framework).
/// </summary>
public sealed class Database : IDisposable
{
    private readonly string _connectionString;
    private readonly object _lock = new();
    private SqliteConnection? _connection;

    public Database(string path, bool skipProbe = false)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!skipProbe && !string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
        // Probe: prove we can create the file before handing the path to the native SQLite library,
        // and surface a clear message when the folder is not writable.
        if (!skipProbe)
        {
            using var probe = new System.IO.FileStream(path, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.ReadWrite);
        }
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = skipProbe ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWriteCreate,
            Cache = skipProbe ? SqliteCacheMode.Shared : SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
        _connection = new SqliteConnection(_connectionString);
        _connection.Open();
        Execute("PRAGMA busy_timeout=8000;");
        try
        {
            Execute("PRAGMA journal_mode=WAL;");
        }
        catch (SqliteException)
        {
            // Another instance may hold the database; DELETE mode keeps things usable in that case.
        }
        Execute("PRAGMA synchronous=NORMAL;");
        Migrate();
    }

    public string FilePath { get; private set; } = string.Empty;

    private void Migrate()
    {
        Execute(@"
CREATE TABLE IF NOT EXISTS proc (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    exe_name    TEXT NOT NULL,
    exe_path    TEXT NOT NULL DEFAULT '',
    UNIQUE(exe_name, exe_path)
);
CREATE TABLE IF NOT EXISTS monthly (
    key         TEXT PRIMARY KEY,
    rx          INTEGER NOT NULL DEFAULT 0,
    tx          INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS sessions (
    key         TEXT PRIMARY KEY,
    pid         INTEGER NOT NULL,
    exe_name    TEXT NOT NULL,
    exe_path    TEXT NOT NULL DEFAULT '',
    start_time  TEXT NOT NULL,
    last_seen   TEXT NOT NULL,
    rx          INTEGER NOT NULL DEFAULT 0,
    tx          INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_sessions_last ON sessions(last_seen);
");
    }

    private SqliteConnection Connection
    {
        get
        {
            if (_connection is { State: ConnectionState.Open }) return _connection;
            _connection?.Dispose();
            _connection = new SqliteConnection(_connectionString);
            _connection.Open();
            return _connection;
        }
    }

    public void Execute(string sql, params (string name, object? value)[] args)
    {
        lock (_lock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public void ExecuteBatch(Action<SqliteCommand> build, string sql, params (string name, object? value)[] args)
    {
        lock (_lock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            build(cmd);
            cmd.ExecuteNonQuery();
        }
    }

    public long ScalarLong(string sql, params (string name, object? value)[] args)
    {
        lock (_lock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            object? result = cmd.ExecuteScalar();
            return result is null or DBNull ? 0 : Convert.ToInt64(result);
        }
    }

    public string? ScalarString(string sql, params (string name, object? value)[] args)
    {
        lock (_lock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            object? result = cmd.ExecuteScalar();
            return result is null or DBNull ? null : Convert.ToString(result);
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string name, object? value)[] args)
    {
        var list = new List<T>();
        lock (_lock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(map(reader));
        }
        return list;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _connection?.Dispose();
            _connection = null;
        }
        SqliteConnection.ClearAllPools();
    }
}
