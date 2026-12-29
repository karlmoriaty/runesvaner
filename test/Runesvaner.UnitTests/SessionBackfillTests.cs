using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// The session column was added after the payload existed, so opening an old database has to backfill it
/// from the stored JSON. That lookup once used a camelCase path while the storage context writes PascalCase,
/// which silently backfilled nothing.
/// </summary>
public sealed class SessionBackfillTests
{
    [Fact]
    public async Task OldRowsGainTheirSessionIdFromTheStoredPayload()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-backfill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "backfill.db");

        try
        {
            // Write a database shaped like the one produced before the session column existed.
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var create = connection.CreateCommand();
                create.CommandText =
                    """
                    CREATE TABLE requests (
                        id TEXT PRIMARY KEY,
                        started_at TEXT NOT NULL,
                        operation TEXT NOT NULL,
                        provider TEXT NULL,
                        model TEXT NULL,
                        status TEXT NOT NULL,
                        duration_us INTEGER NOT NULL,
                        ttft_us INTEGER NULL,
                        payload TEXT NOT NULL
                    );
                    """;
                create.ExecuteNonQuery();

                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO requests VALUES ('r-1', $started, 'Chat', 'openai', 'gpt-5', 'Ok', 1000, NULL, $payload);";
                insert.Parameters.AddWithValue("$started", "2026-11-28T00:00:00.0000000+00:00");
                insert.Parameters.AddWithValue("$payload", Payload("legacy-session"));
                insert.ExecuteNonQuery();
            }

            using (var store = new SqliteRunesvanerStore(path))
            {
                var records = await store.ReadRequestsAsync("legacy-session", 10, TestContext.Current.CancellationToken);
                var record = Assert.Single(records);
                Assert.Equal("r-1", record.RequestId);

                // The query goes through the indexed column, so a null column means no backfill happened.
                using var verify = new SqliteConnection($"Data Source={path}");
                verify.Open();
                using var select = verify.CreateCommand();
                select.CommandText = "SELECT session_id FROM requests WHERE id = 'r-1';";
                Assert.Equal("legacy-session", select.ExecuteScalar());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Payload(string sessionId)
        => System.Text.Json.JsonSerializer.Serialize(
            new RunesvanerRequestRecord(
                "runesvaner.request.v1",
                "r-1",
                "Chat",
                "openai",
                "gpt-5",
                "gpt-5",
                new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero),
                1_000,
                null,
                "Ok",
                null,
                [],
                null,
                null,
                null,
                sessionId),
            RunesvanerJsonContext.Default.RunesvanerRequestRecord);
}
