using Olaz.Core.Runtime;
using Xunit;

namespace Olaz.Tests;

public class SQLiteHostTests
{
    [Fact]
    public async Task SqliteHost_SupportsMigrationHandshake_Crud_UniqueSwallow_And_OptimizedAll()
    {
        var root = Path.Combine(Path.GetTempPath(), "olaz-sqlite-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var host = new SQLiteHost(root);

            // 1. First open triggers migration (user_version 0 != requested 2)
            var (ver, migrate) = await host.OpenAsync("user1/messages", requestedVersion: 2, sessional: true);
            Assert.Equal(0, ver);
            Assert.True(migrate);

            // Second opener must wait until Migrated() is called
            var waiterTask = host.OpenAsync("user1/messages", requestedVersion: 2, sessional: true);
            await Task.Delay(50);
            Assert.False(waiterTask.IsCompleted);

            await host.RunAsync("user1/messages", new SQLiteHost.Statement(
                "CREATE TABLE msgs (id TEXT PRIMARY KEY, body TEXT, ts INTEGER); PRAGMA user_version = 2;", []));
            host.Migrated("user1/messages");

            var (ver2, migrate2) = await waiterTask;
            Assert.Equal(2, ver2);
            Assert.False(migrate2);

            // 2. Run + UNIQUE constraint must resolve (official node-sqlite3 semantics)
            var r1 = await host.RunAsync("user1/messages", new SQLiteHost.Statement("INSERT INTO msgs (id, body, ts) VALUES (?, ?, ?)", ["m1", "Hello", 100L]));
            Assert.Equal(1L, r1["changes"]);
            var rDup = await host.RunAsync("user1/messages", new SQLiteHost.Statement("INSERT INTO msgs (id, body, ts) VALUES (?, ?, ?)", ["m1", "Duplicate", 101L]));
            Assert.NotNull(rDup);

            // 3. Runs (batch transaction)
            await host.RunsAsync("user1/messages", "INSERT INTO msgs (id, body, ts) VALUES (?, ?, ?)",
                [["m2", "World", 200L], ["m3", "Olaz", 300L]]);

            // 4. All & Get & OptimizedAll
            var all = await host.AllAsync("user1/messages", new SQLiteHost.Statement("SELECT id, body FROM msgs ORDER BY ts ASC", []));
            Assert.Equal(3, all.Count);

            var one = await host.GetAsync("user1/messages", new SQLiteHost.Statement("SELECT body FROM msgs WHERE id = ?", ["m2"]));
            Assert.Equal("World", one!["body"]);

            var missing = await host.GetAsync("user1/messages", new SQLiteHost.Statement("SELECT body FROM msgs WHERE id = ?", ["none"]));
            Assert.Null(missing);

            var opt = await host.OptimizedAllAsync("user1/messages",
                ["SELECT id FROM msgs WHERE id = ?"],
                [[["m1"], ["m3"]]]);
            Assert.Equal(2, opt.Count);

            // 5. PartitionKeys & Delete
            Assert.Equal([""], host.PartitionKeys("user1/messages"));
            await host.CloseSessionalAsync();
            await host.DeleteAsync("user1/messages");
            Assert.False(File.Exists(host.GetDatabasePath("user1/messages")));
        }
        finally
        {
            if (Directory.Exists(root)) try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task SqliteHost_SupportsNumberedRepeatedAndSparseParameters()
    {
        var root = Path.Combine(Path.GetTempPath(), "olaz-sqlite-num-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var host = new SQLiteHost(root);
            await host.RunAsync("Core/Message", new SQLiteHost.Statement(
                "CREATE TABLE Message (id TEXT PRIMARY KEY, conv TEXT, sender TEXT, body TEXT, ts INTEGER, payload BLOB);", []));

            // Insert using ?1..?6 (Zalo DAL style)
            var blob = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
            await host.RunAsync("Core/Message", new SQLiteHost.Statement(
                "INSERT INTO Message (id, conv, sender, body, ts, payload) VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
                ["msg1", "convA", "user1", "Xin chào? ?1", 1000L, blob]));

            // Repeated ?1 and sparse/reordered ?2, ?1
            var rows = await host.AllAsync("Core/Message", new SQLiteHost.Statement(
                "SELECT id, body, payload FROM Message WHERE (conv = ?1 OR sender = ?1) AND ts >= ?2 ORDER BY ts DESC",
                ["convA", 500L]));
            Assert.Single(rows);
            var row = (Dictionary<string, object?>)rows[0]!;
            Assert.Equal("msg1", row["id"]);
            Assert.Equal("Xin chào? ?1", row["body"]);
            Assert.Equal(blob, (byte[])row["payload"]!);

            // Sparse ?1, ?5, ?6 inside batch runs
            await host.RunsAsync("Core/Message",
                "INSERT INTO Message (id, conv, sender, body, ts) VALUES (?1, ?2, ?3, ?5, ?6)",
                [
                    ["msg2", "convA", "user2", "ignored-slot-4", "Batch 2", 2000L],
                    ["msg3", "convA", "user2", "ignored-slot-4", "Batch 3", 3000L]
                ]);

            var fetched = await host.GetAsync("Core/Message", new SQLiteHost.Statement(
                "SELECT COUNT(*) AS cnt FROM Message WHERE conv = ?1", ["convA"]));
            Assert.Equal(3L, fetched!["cnt"]);

            // Serialize combining run + runs with numbered params
            await host.SerializeAsync("Core/Message",
            [
                new SQLiteHost.SerializedItem(false, "UPDATE Message SET body = ?2 WHERE id = ?1", ["msg2", "Updated 2"], []),
                new SQLiteHost.SerializedItem(true, "UPDATE Message SET ts = ?2 WHERE id = ?1", [], [["msg3", 3500L]])
            ]);

            var updated = await host.GetAsync("Core/Message", new SQLiteHost.Statement(
                "SELECT body, ts FROM Message WHERE id = ?1", ["msg2"]));
            Assert.Equal("Updated 2", updated!["body"]);

            await host.CloseAllAsync();
        }
        finally
        {
            if (Directory.Exists(root)) try { Directory.Delete(root, true); } catch { }
        }
    }
}
