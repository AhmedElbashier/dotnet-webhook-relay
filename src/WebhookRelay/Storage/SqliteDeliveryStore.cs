using Microsoft.Data.Sqlite;
using WebhookRelay.Providers;

namespace WebhookRelay.Storage;

/// <summary>
/// Durable outbox on SQLite. Events are unique per (provider, event_key), which is what makes provider retries
/// harmless. Deliveries are claimed with a lease (locked_until) so a crash mid-send just means the delivery is
/// picked up again after the lease expires (at-least-once delivery).
/// </summary>
public sealed class SqliteDeliveryStore : IDeliveryStore
{
    private readonly string _cs;
    private readonly TimeProvider _time;
    // SQLite allows one writer at a time; serialising writes in-process avoids SQLITE_BUSY under load.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteDeliveryStore(string connectionString, TimeProvider time)
    {
        _cs = connectionString;
        _time = time;
        Initialize();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private void Initialize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS events (
                id          TEXT PRIMARY KEY,
                provider    TEXT NOT NULL,
                event_key   TEXT NOT NULL,
                event_type  TEXT NOT NULL,
                payload     TEXT NOT NULL,
                received_at INTEGER NOT NULL,
                UNIQUE (provider, event_key)
            );
            CREATE TABLE IF NOT EXISTS deliveries (
                id               TEXT PRIMARY KEY,
                event_id         TEXT NOT NULL REFERENCES events(id),
                target           TEXT NOT NULL,
                status           INTEGER NOT NULL,
                attempts         INTEGER NOT NULL DEFAULT 0,
                next_attempt_at  INTEGER NOT NULL,
                locked_until     INTEGER NOT NULL DEFAULT 0,
                last_status_code INTEGER NULL,
                last_error       TEXT NULL,
                created_at       INTEGER NOT NULL,
                updated_at       INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_deliveries_due ON deliveries (status, next_attempt_at);
            """;
        cmd.ExecuteNonQuery();
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public async Task<EnqueueResult> EnqueueAsync(IReadOnlyList<InboundEvent> events, Func<InboundEvent, IReadOnlyList<string>> targetsFor, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            int accepted = 0, duplicates = 0;
            var ids = new List<string>();
            var now = Now();

            foreach (var ev in events)
            {
                var eventId = Guid.NewGuid().ToString("N");
                using (var ins = c.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO events (id, provider, event_key, event_type, payload, received_at)
                        VALUES ($id, $p, $k, $t, $payload, $now)
                        ON CONFLICT (provider, event_key) DO NOTHING;
                        """;
                    ins.Parameters.AddWithValue("$id", eventId);
                    ins.Parameters.AddWithValue("$p", ev.Provider);
                    ins.Parameters.AddWithValue("$k", ev.EventKey);
                    ins.Parameters.AddWithValue("$t", ev.EventType);
                    ins.Parameters.AddWithValue("$payload", ev.Payload);
                    ins.Parameters.AddWithValue("$now", now);
                    if (await ins.ExecuteNonQueryAsync(ct) == 0) { duplicates++; continue; }
                }

                accepted++;
                foreach (var target in targetsFor(ev))
                {
                    var deliveryId = Guid.NewGuid().ToString("N");
                    using var d = c.CreateCommand();
                    d.Transaction = tx;
                    d.CommandText = """
                        INSERT INTO deliveries (id, event_id, target, status, attempts, next_attempt_at, created_at, updated_at)
                        VALUES ($id, $e, $target, 0, 0, $now, $now, $now);
                        """;
                    d.Parameters.AddWithValue("$id", deliveryId);
                    d.Parameters.AddWithValue("$e", eventId);
                    d.Parameters.AddWithValue("$target", target);
                    d.Parameters.AddWithValue("$now", now);
                    await d.ExecuteNonQueryAsync(ct);
                    ids.Add(deliveryId);
                }
            }

            tx.Commit();
            return new EnqueueResult(accepted, duplicates, ids);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<IReadOnlyList<DeliveryWork>> ClaimDueAsync(int max, DateTimeOffset leaseUntil, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                UPDATE deliveries SET locked_until = $lease
                WHERE id IN (
                    SELECT id FROM deliveries
                    WHERE status = 0 AND next_attempt_at <= $now AND locked_until <= $now
                    ORDER BY next_attempt_at LIMIT $max)
                RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$lease", leaseUntil.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$max", max);
            var claimed = new List<string>();
            using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) claimed.Add(r.GetString(0));

            var work = new List<DeliveryWork>();
            foreach (var id in claimed)
            {
                var (delivery, payload) = await ReadAsync(c, id, ct);
                if (delivery is not null) work.Add(new DeliveryWork(delivery, payload!));
            }
            return work.OrderBy(w => w.Delivery.NextAttemptAt).ToList();
        }
        finally { _writeLock.Release(); }
    }

    public Task MarkSucceededAsync(string id, int statusCode, CancellationToken ct = default) =>
        UpdateAsync("""
            UPDATE deliveries SET status = 1, attempts = attempts + 1, last_status_code = $code,
                last_error = NULL, locked_until = 0, updated_at = $now WHERE id = $id;
            """, id, ct, ("$code", statusCode));

    public Task MarkRetryAsync(string id, DateTimeOffset nextAttemptAt, int? statusCode, string error, CancellationToken ct = default) =>
        UpdateAsync("""
            UPDATE deliveries SET attempts = attempts + 1, next_attempt_at = $next, last_status_code = $code,
                last_error = $err, locked_until = 0, updated_at = $now WHERE id = $id;
            """, id, ct, ("$next", nextAttemptAt.ToUnixTimeMilliseconds()), ("$code", (object?)statusCode ?? DBNull.Value), ("$err", error));

    public Task MarkDeadLetteredAsync(string id, int? statusCode, string error, CancellationToken ct = default) =>
        UpdateAsync("""
            UPDATE deliveries SET status = 2, attempts = attempts + 1, last_status_code = $code,
                last_error = $err, locked_until = 0, updated_at = $now WHERE id = $id;
            """, id, ct, ("$code", (object?)statusCode ?? DBNull.Value), ("$err", error));

    public async Task<bool> ReplayAsync(string id, CancellationToken ct = default) =>
        await UpdateAsync("""
            UPDATE deliveries SET status = 0, attempts = 0, next_attempt_at = $now, locked_until = 0,
                updated_at = $now WHERE id = $id AND status = 2;
            """, id, ct) == 1;

    private async Task<int> UpdateAsync(string sql, string id, CancellationToken ct, params (string Name, object Value)[] ps)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$now", Now());
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<Delivery?> GetAsync(string id, CancellationToken ct = default)
    {
        using var c = Open();
        return (await ReadAsync(c, id, ct)).Delivery;
    }

    public async Task<IReadOnlyList<Delivery>> ListAsync(DeliveryStatus? status, int limit, CancellationToken ct = default)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectSql + (status is null ? "" : " WHERE d.status = $s") + " ORDER BY d.created_at DESC LIMIT $limit;";
        if (status is not null) cmd.Parameters.AddWithValue("$s", (int)status);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var list = new List<Delivery>();
        using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(Map(r));
        return list;
    }

    public async Task<IReadOnlyDictionary<DeliveryStatus, int>> CountsAsync(CancellationToken ct = default)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT status, COUNT(*) FROM deliveries GROUP BY status;";
        var counts = Enum.GetValues<DeliveryStatus>().ToDictionary(s => s, _ => 0);
        using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) counts[(DeliveryStatus)r.GetInt32(0)] = r.GetInt32(1);
        return counts;
    }

    private const string SelectSql = """
        SELECT d.id, d.event_id, e.provider, e.event_type, d.target, d.status, d.attempts, d.next_attempt_at,
               d.last_status_code, d.last_error, d.created_at, d.updated_at, e.payload
        FROM deliveries d JOIN events e ON e.id = d.event_id
        """;

    private static async Task<(Delivery? Delivery, string? Payload)> ReadAsync(SqliteConnection c, string id, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE d.id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (Map(r), r.GetString(12)) : (null, null);
    }

    private static Delivery Map(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        (DeliveryStatus)r.GetInt32(5), r.GetInt32(6),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)),
        r.IsDBNull(8) ? null : r.GetInt32(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(10)),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(11)));
}
