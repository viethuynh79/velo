using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Olaz.Core.Runtime;

/// <summary>
/// Native SQLite executor behind Zalo PC's DAL (<c>HostScripts/sqlite-host.js</c> -> <c>$znode.sqliteHost.*</c>).
/// Mirrors Olaz's <c>SQLiteHost.swift</c>: one file per <c>fullname</c> under <c>&lt;userData&gt;\sqlite\_production</c>,
/// WAL mode, per-database serialization, schema migration waiter coordination, and direct <c>SQLitePCL.raw</c>
/// prepared-statement binding so SQLite numbered (<c>?1</c>, <c>?2</c>, …) and anonymous (<c>?</c>) placeholders
/// behave identically to <c>node-sqlite3</c>.
/// </summary>
public sealed class SQLiteHost : IDisposable
{
    public sealed class HostSqliteException(int errno, string code, string detail)
        : Exception($"{code}:{errno}:{detail}")
    {
        public int Errno { get; } = errno;
        public string Code { get; } = code;
        public string Detail { get; } = detail;
        public bool IsUniqueConstraint => Errno == 19 && Detail.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase);
    }

    public readonly record struct Statement(string Query, IReadOnlyList<object?> Params);
    public readonly record struct SerializedItem(bool IsRuns, string Query, IReadOnlyList<object?> SingleParams, IReadOnlyList<IReadOnlyList<object?>> BatchRows);

    private sealed class DbEntry(SqliteConnection connection, bool sessional) : IDisposable
    {
        public SqliteConnection Connection { get; } = connection;
        public sqlite3 Handle => Connection.Handle ?? throw new HostSqliteException(21, "SQLITE_MISUSE", "database connection closed");
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Sessional { get; set; } = sessional;

        public void Dispose()
        {
            Connection.Dispose();
            Gate.Dispose();
        }
    }

    public string RootDir { get; }
    private readonly object _lock = new();
    private readonly Dictionary<string, DbEntry> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource> _migrations = new(StringComparer.OrdinalIgnoreCase);

    public SQLiteHost(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(RootDir);
    }

    public string GetDatabasePath(string fullname)
    {
        var parts = SanitizeParts(fullname);
        var path = RootDir;
        foreach (var p in parts) path = Path.Combine(path, p);
        return path + ".db";
    }

    private static string[] SanitizeParts(string fullname) =>
        fullname.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != "." && p != "..")
            .ToArray();

    private static string SanitizeName(string fullname) => string.Join("/", SanitizeParts(fullname));

    public async Task<(int UserVersion, bool Migrate)> OpenAsync(string fullname, int? requestedVersion, bool sessional)
    {
        var name = SanitizeName(fullname);
        var entry = Connect(name, sessional);

        while (true)
        {
            Task? pending;
            lock (_lock)
            {
                _migrations.TryGetValue(name, out var tcs);
                pending = tcs?.Task;
            }
            if (pending is null) break;
            await pending.ConfigureAwait(false);
        }

        int current = await OnDbAsync(entry, db => ReadUserVersion(db)).ConfigureAwait(false);

        var requested = Math.Max(requestedVersion ?? current, 1);
        if (current == requested) return (current, false);

        lock (_lock)
        {
            if (!_migrations.ContainsKey(name))
                _migrations[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return (current, true);
    }

    public void Migrated(string fullname)
    {
        var name = SanitizeName(fullname);
        TaskCompletionSource? tcs = null;
        lock (_lock)
        {
            if (_migrations.Remove(name, out var found)) tcs = found;
        }
        tcs?.TrySetResult();
    }

    public async Task CloseAsync(string fullname)
    {
        var name = SanitizeName(fullname);
        DbEntry? entry;
        lock (_lock) _connections.Remove(name, out entry);
        if (entry is null) return;
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            entry.Connection.Close();
            SqliteConnection.ClearPool(entry.Connection);
        }
        finally
        {
            entry.Gate.Release();
            entry.Dispose();
        }
    }

    public async Task CloseAllAsync()
    {
        List<string> names;
        lock (_lock) names = _connections.Keys.ToList();
        foreach (var n in names) await CloseAsync(n).ConfigureAwait(false);
    }

    public async Task CloseSessionalAsync()
    {
        List<string> names;
        lock (_lock) names = _connections.Where(kv => kv.Value.Sessional).Select(kv => kv.Key).ToList();
        foreach (var n in names) await CloseAsync(n).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string fullname)
    {
        await CloseAsync(fullname).ConfigureAwait(false);
        var file = GetDatabasePath(fullname);
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            var p = file + suffix;
            if (File.Exists(p)) try { File.Delete(p); } catch { }
        }
    }

    public List<string> PartitionKeys(string fullname)
    {
        var dbPath = GetDatabasePath(fullname);
        if (File.Exists(dbPath)) return [""];
        var baseDir = dbPath[..^3]; // strip .db
        if (!Directory.Exists(baseDir)) return [];

        var keys = new List<string>();
        foreach (var groupDir in Directory.EnumerateDirectories(baseDir))
        {
            foreach (var file in Directory.EnumerateFiles(groupDir, "*.db"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(name)) keys.Add(name);
            }
        }
        return keys;
    }

    private DbEntry Connect(string name, bool sessional)
    {
        lock (_lock)
        {
            if (_connections.TryGetValue(name, out var existing))
            {
                existing.Sessional = existing.Sessional || sessional;
                return existing;
            }
        }

        var path = GetDatabasePath(name);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        try
        {
            conn.Open();
            var db = conn.Handle!;
            ExecRaw(db, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA journal_size_limit=67108864; PRAGMA temp_store=MEMORY;");
        }
        catch (SqliteException ex)
        {
            conn.Dispose();
            throw WrapError(ex);
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        var created = new DbEntry(conn, sessional);
        lock (_lock)
        {
            if (_connections.TryGetValue(name, out var raced))
            {
                created.Dispose();
                return raced;
            }
            _connections[name] = created;
            return created;
        }
    }

    private DbEntry GetOrConnect(string fullname) => Connect(SanitizeName(fullname), sessional: false);

    // ---- Statements (matching official libMethods & SQLiteHost.swift) ----

    public async Task<Dictionary<string, object?>> RunAsync(string fullname, Statement stmt)
    {
        var entry = GetOrConnect(fullname);
        return await OnDbAsync(entry, db =>
        {
            try
            {
                ExecuteStatement(db, stmt);
            }
            catch (HostSqliteException ex) when (ex.IsUniqueConstraint)
            {
                // Official node-sqlite3 wrapper resolves on UNIQUE constraint failures.
            }
            var lastId = raw.sqlite3_last_insert_rowid(db);
            var changes = (long)raw.sqlite3_changes(db);
            return new Dictionary<string, object?> { ["lastID"] = lastId, ["changes"] = changes };
        }).ConfigureAwait(false);
    }

    public async Task RunsAsync(string fullname, string query, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var entry = GetOrConnect(fullname);
        await OnDbAsync(entry, db =>
        {
            RunInTransaction(db, () =>
            {
                using var prepared = Prepare(db, query);
                foreach (var row in rows)
                {
                    raw.sqlite3_reset(prepared);
                    raw.sqlite3_clear_bindings(prepared);
                    BindRaw(prepared, row, db);
                    StepToEnd(prepared, db);
                }
            });
            return 0;
        }).ConfigureAwait(false);
    }

    public async Task SerializeAsync(string fullname, IReadOnlyList<SerializedItem> items)
    {
        var entry = GetOrConnect(fullname);
        await OnDbAsync(entry, db =>
        {
            RunInTransaction(db, () =>
            {
                foreach (var item in items)
                {
                    if (item.IsRuns)
                    {
                        using var prepared = Prepare(db, item.Query);
                        foreach (var row in item.BatchRows)
                        {
                            raw.sqlite3_reset(prepared);
                            raw.sqlite3_clear_bindings(prepared);
                            BindRaw(prepared, row, db);
                            StepToEnd(prepared, db);
                        }
                    }
                    else
                    {
                        ExecuteStatement(db, new Statement(item.Query, item.SingleParams));
                    }
                }
            });
            return 0;
        }).ConfigureAwait(false);
    }

    public async Task<List<object?>> AllAsync(string fullname, Statement stmt)
    {
        var entry = GetOrConnect(fullname);
        return await OnDbAsync(entry, db => ReadRows(db, stmt, limit: null)).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, object?>?> GetAsync(string fullname, Statement stmt)
    {
        var entry = GetOrConnect(fullname);
        var rows = await OnDbAsync(entry, db => ReadRows(db, stmt, limit: 1)).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] as Dictionary<string, object?> : null;
    }

    public async Task<List<object?>> OptimizedAllAsync(
        string fullname,
        IReadOnlyList<string> queries,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<object?>>> paramsPerQuery)
    {
        var entry = GetOrConnect(fullname);
        return await OnDbAsync(entry, db =>
        {
            var output = new List<object?>();
            for (var i = 0; i < queries.Count; i++)
            {
                using var prepared = Prepare(db, queries[i]);
                var paramRows = i < paramsPerQuery.Count ? paramsPerQuery[i] : [];
                foreach (var row in paramRows)
                {
                    raw.sqlite3_reset(prepared);
                    raw.sqlite3_clear_bindings(prepared);
                    BindRaw(prepared, row, db);
                    output.AddRange(CollectRows(prepared, db, limit: null));
                }
            }
            return output;
        }).ConfigureAwait(false);
    }

    // ---- Bridge installation ($znode.sqliteHost.*) ----

    public void Install(ZaloBridge bridge)
    {
        bridge.Async("$znode.sqliteHost.open", async args =>
        {
            var name = args.GetString(0) ?? throw new BridgeException("open: missing fullname");
            var version = args.GetInt(1);
            var sessional = args.GetBool(2) ?? false;
            var (userVersion, migrate) = await OpenAsync(name, version, sessional).ConfigureAwait(false);
            return new Dictionary<string, object?> { ["userVersion"] = userVersion, ["migrate"] = migrate };
        });

        bridge.Async("$znode.sqliteHost.migrated", args =>
        {
            var name = args.GetString(0);
            if (!string.IsNullOrEmpty(name)) Migrated(name);
            return Task.FromResult<object?>(null);
        });

        bridge.Async("$znode.sqliteHost.exec", async args =>
        {
            var name = args.GetString(0) ?? throw new BridgeException("exec: missing fullname");
            var method = args.GetString(1) ?? throw new BridgeException("exec: missing method");
            var stmtObj = args.GetDict(2) ?? new Dictionary<string, object?>();
            return method switch
            {
                "run" => await RunAsync(name, ParseStatement(stmtObj)).ConfigureAwait(false),
                "runs" => await RunRuns(name, stmtObj).ConfigureAwait(false),
                "all" => await AllAsync(name, ParseStatement(stmtObj)).ConfigureAwait(false),
                "get" => await GetAsync(name, ParseStatement(stmtObj)).ConfigureAwait(false),
                "optimized-all" => await RunOptimizedAll(name, stmtObj).ConfigureAwait(false),
                "serialize" => await RunSerialize(name, stmtObj).ConfigureAwait(false),
                _ => throw new BridgeException($"exec: unknown method {method}")
            };
        });

        bridge.Async("$znode.sqliteHost.close", async args =>
        {
            var name = args.GetString(0);
            if (!string.IsNullOrEmpty(name)) await CloseAsync(name).ConfigureAwait(false);
            return null;
        });

        bridge.Async("$znode.sqliteHost.delete", async args =>
        {
            var name = args.GetString(0);
            if (!string.IsNullOrEmpty(name)) await DeleteAsync(name).ConfigureAwait(false);
            return null;
        });

        bridge.Async("$znode.sqliteHost.partitionKeys", args =>
        {
            var name = args.GetString(0);
            var keys = string.IsNullOrEmpty(name) ? [] : PartitionKeys(name);
            return Task.FromResult<object?>(keys.Cast<object?>().ToList());
        });

        bridge.Async("$znode.sqliteHost.closeSessional", async _ =>
        {
            await CloseSessionalAsync().ConfigureAwait(false);
            return null;
        });

        bridge.Async("$znode.sqliteHost.closeAll", async _ =>
        {
            await CloseAllAsync().ConfigureAwait(false);
            return null;
        });
    }

    private async Task<object?> RunRuns(string name, Dictionary<string, object?> stmtObj)
    {
        var query = ExtractQuery(stmtObj.GetValueOrDefault("query"));
        var rows = ExtractRows(stmtObj.GetValueOrDefault("params"));
        await RunsAsync(name, query, rows).ConfigureAwait(false);
        return null;
    }

    private async Task<object?> RunOptimizedAll(string name, Dictionary<string, object?> stmtObj)
    {
        var queries = (stmtObj.GetValueOrDefault("queries") as List<object?> ?? [])
            .Select(ExtractQuery).ToList();
        var paramsPerQuery = (stmtObj.GetValueOrDefault("params") as List<object?> ?? [])
            .Select(ExtractRows).ToList();
        return await OptimizedAllAsync(name, queries, paramsPerQuery).ConfigureAwait(false);
    }

    private async Task<object?> RunSerialize(string name, Dictionary<string, object?> stmtObj)
    {
        var data = stmtObj.GetValueOrDefault("data") as List<object?> ?? [];
        var items = new List<SerializedItem>(data.Count);
        foreach (var rawItem in data)
        {
            if (rawItem is not Dictionary<string, object?> d) continue;
            var isRuns = d.GetValueOrDefault("method") as string == "runs";
            var q = ExtractQuery(d.GetValueOrDefault("query"));
            if (isRuns) items.Add(new SerializedItem(true, q, [], ExtractRows(d.GetValueOrDefault("params"))));
            else items.Add(new SerializedItem(false, q, d.GetValueOrDefault("params") as List<object?> ?? [], []));
        }
        await SerializeAsync(name, items).ConfigureAwait(false);
        return null;
    }

    private static Statement ParseStatement(Dictionary<string, object?> obj) =>
        new(ExtractQuery(obj.GetValueOrDefault("query")), obj.GetValueOrDefault("params") as List<object?> ?? []);

    private static string ExtractQuery(object? value) => value switch
    {
        string s => s,
        Dictionary<string, object?> d when d.GetValueOrDefault("query") is string s => s,
        _ => ""
    };

    private static IReadOnlyList<IReadOnlyList<object?>> ExtractRows(object? value) =>
        (value as List<object?> ?? [])
        .Select(r => (IReadOnlyList<object?>)(r as List<object?> ?? []))
        .ToList();

    // ---- Low-level SQLitePCL.raw helpers (1-to-1 with SQLiteHost.swift) ----

    private static async Task<T> OnDbAsync<T>(DbEntry entry, Func<sqlite3, T> action)
    {
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => action(entry.Handle)).ConfigureAwait(false);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static int ReadUserVersion(sqlite3 db)
    {
        using var stmt = Prepare(db, "PRAGMA user_version;");
        var rc = raw.sqlite3_step(stmt);
        return rc == raw.SQLITE_ROW ? (int)raw.sqlite3_column_int64(stmt, 0) : 0;
    }

    private static void RunInTransaction(sqlite3 db, Action body)
    {
        ExecRaw(db, "BEGIN TRANSACTION");
        try
        {
            body();
            ExecRaw(db, "COMMIT");
        }
        catch
        {
            try { raw.sqlite3_exec(db, "ROLLBACK"); } catch { }
            throw;
        }
    }

    private static void ExecRaw(sqlite3 db, string sql)
    {
        var rc = raw.sqlite3_exec(db, sql);
        if (rc != raw.SQLITE_OK) throw CreateError(db, rc);
    }

    private static void ExecuteStatement(sqlite3 db, Statement stmt)
    {
        if (stmt.Params.Count == 0)
        {
            // Multi-statement DDL / pragma scripts without bound parameters
            var utf8 = Encoding.UTF8.GetBytes(stmt.Query);
            ReadOnlySpan<byte> remaining = utf8;
            while (!remaining.IsEmpty)
            {
                var rc = raw.sqlite3_prepare_v2(db, remaining, out var prepared, out var tail);
                if (rc != raw.SQLITE_OK) throw CreateError(db, rc);
                if (prepared is not null && !prepared.IsInvalid)
                {
                    using (prepared)
                    {
                        StepToEnd(prepared, db);
                    }
                }
                remaining = tail;
            }
            return;
        }

        using var single = Prepare(db, stmt.Query);
        BindRaw(single, stmt.Params, db);
        StepToEnd(single, db);
    }

    private static List<object?> ReadRows(sqlite3 db, Statement stmt, int? limit)
    {
        using var prepared = Prepare(db, stmt.Query);
        BindRaw(prepared, stmt.Params, db);
        return CollectRows(prepared, db, limit);
    }

    private static sqlite3_stmt Prepare(sqlite3 db, string sql)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
        if (rc != raw.SQLITE_OK || stmt is null || stmt.IsInvalid)
            throw CreateError(db, rc == raw.SQLITE_OK ? raw.SQLITE_ERROR : rc);
        return stmt;
    }

    private static void StepToEnd(sqlite3_stmt stmt, sqlite3 db)
    {
        while (true)
        {
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_DONE) return;
            if (rc == raw.SQLITE_ROW) continue;
            throw CreateError(db, rc);
        }
    }

    private static List<object?> CollectRows(sqlite3_stmt stmt, sqlite3 db, int? limit)
    {
        var rows = new List<object?>();
        var colCount = raw.sqlite3_column_count(stmt);
        var names = new string[colCount];
        for (var i = 0; i < colCount; i++)
            names[i] = raw.sqlite3_column_name(stmt, i).utf8_to_string() ?? "";

        while (true)
        {
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_DONE) break;
            if (rc != raw.SQLITE_ROW) throw CreateError(db, rc);

            var row = new Dictionary<string, object?>(colCount);
            for (var i = 0; i < colCount; i++)
            {
                row[names[i]] = raw.sqlite3_column_type(stmt, i) switch
                {
                    raw.SQLITE_INTEGER => raw.sqlite3_column_int64(stmt, i),
                    raw.SQLITE_FLOAT => raw.sqlite3_column_double(stmt, i),
                    raw.SQLITE_TEXT => raw.sqlite3_column_text(stmt, i).utf8_to_string(),
                    raw.SQLITE_BLOB => raw.sqlite3_column_blob(stmt, i).ToArray(),
                    _ => null
                };
            }
            rows.Add(row);
            if (limit.HasValue && rows.Count >= limit.Value) break;
        }
        return rows;
    }

    /// <summary>
    /// Binds positional parameters by 1-based SQLite slot (<c>1..sqlite3_bind_parameter_count</c>),
    /// matching <c>node-sqlite3</c> and <c>SQLiteHost.swift</c> identically for <c>?</c>, <c>?1</c>,
    /// repeated <c>?1</c>, and sparse <c>?1, ?5</c> placeholders.
    /// </summary>
    private static void BindRaw(sqlite3_stmt stmt, IReadOnlyList<object?> values, sqlite3 db)
    {
        var expected = raw.sqlite3_bind_parameter_count(stmt);
        for (var i = 0; i < expected; i++)
        {
            var pos = i + 1;
            var val = i < values.Count ? values[i] : null;
            int rc = val switch
            {
                null => raw.sqlite3_bind_null(stmt, pos),
                bool b => raw.sqlite3_bind_int64(stmt, pos, b ? 1L : 0L),
                int iv => raw.sqlite3_bind_int64(stmt, pos, iv),
                long lv => raw.sqlite3_bind_int64(stmt, pos, lv),
                short sv => raw.sqlite3_bind_int64(stmt, pos, sv),
                byte bv => raw.sqlite3_bind_int64(stmt, pos, bv),
                double d when Math.Truncate(d) == d && Math.Abs(d) < 9.0e15 => raw.sqlite3_bind_int64(stmt, pos, (long)d),
                double d => raw.sqlite3_bind_double(stmt, pos, d),
                float f => raw.sqlite3_bind_double(stmt, pos, f),
                decimal dec => raw.sqlite3_bind_double(stmt, pos, (double)dec),
                string s => raw.sqlite3_bind_text(stmt, pos, s),
                byte[] bytes => raw.sqlite3_bind_blob(stmt, pos, bytes),
                _ => raw.sqlite3_bind_null(stmt, pos)
            };
            if (rc != raw.SQLITE_OK) throw CreateError(db, rc);
        }
    }

    private static HostSqliteException CreateError(sqlite3? db, int fallback)
    {
        var extended = db is not null ? raw.sqlite3_extended_errcode(db) & 0xff : fallback;
        var primary = extended == 0 ? fallback : extended;
        var detail = db is not null
            ? raw.sqlite3_errmsg(db).utf8_to_string() ?? ""
            : raw.sqlite3_errstr(fallback).utf8_to_string() ?? "";
        return new HostSqliteException(primary, CodeName(primary), detail);
    }

    private static HostSqliteException WrapError(SqliteException ex) =>
        new(ex.SqliteErrorCode, CodeName(ex.SqliteErrorCode), ex.Message);

    private static string CodeName(int primary) => primary switch
    {
        1 => "SQLITE_ERROR",
        2 => "SQLITE_INTERNAL",
        3 => "SQLITE_PERM",
        4 => "SQLITE_ABORT",
        5 => "SQLITE_BUSY",
        6 => "SQLITE_LOCKED",
        7 => "SQLITE_NOMEM",
        8 => "SQLITE_READONLY",
        9 => "SQLITE_INTERRUPT",
        10 => "SQLITE_IOERR",
        11 => "SQLITE_CORRUPT",
        12 => "SQLITE_NOTFOUND",
        13 => "SQLITE_FULL",
        14 => "SQLITE_CANTOPEN",
        15 => "SQLITE_PROTOCOL",
        16 => "SQLITE_EMPTY",
        17 => "SQLITE_SCHEMA",
        18 => "SQLITE_TOOBIG",
        19 => "SQLITE_CONSTRAINT",
        20 => "SQLITE_MISMATCH",
        21 => "SQLITE_MISUSE",
        22 => "SQLITE_NOLFS",
        23 => "SQLITE_AUTH",
        24 => "SQLITE_FORMAT",
        25 => "SQLITE_RANGE",
        26 => "SQLITE_NOTADB",
        27 => "SQLITE_NOTICE",
        28 => "SQLITE_WARNING",
        _ => "SQLITE_ERROR"
    };

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var entry in _connections.Values) entry.Dispose();
            _connections.Clear();
            foreach (var tcs in _migrations.Values) tcs.TrySetCanceled();
            _migrations.Clear();
        }
    }
}
