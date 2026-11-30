using Microsoft.Data.Sqlite;

namespace SapphireAvenueAssistant.Relay;

// Passive relay-health diagnostics. Nothing here changes what is relayed or who leads; it only
// notices lines that were nearly lost (recovered late), lines a capturing relay never reported,
// and one node heartbeating from two live plugin instances, and records just enough to count
// them in /bridge status. Every tolerance is built in, not configuration.
public sealed partial class RelayStore
{
    // A capture miss can only be judged once backfill can no longer deliver the line: relays
    // backfill 15 minutes of chat, so a line is checked this long after it was observed.
    private static readonly TimeSpan CaptureMissSettleDelay = TimeSpan.FromMinutes(20);

    // Report rows are pruned an hour after they arrive, and a report can arrive up to the
    // backfill window after the line. Lines older than this can't be checked reliably, so a
    // sweep that falls this far behind (coordinator down) skips them instead of crying wolf.
    // A property: static initializers across partial files run in no defined order.
    private static TimeSpan CaptureMissSweepHorizon => ObservationReportRetention - ObservationBackfillWindow;

    // Relays heartbeat every few seconds. A gap longer than this ends a coverage interval: the
    // relay wasn't demonstrably capturing in between.
    private static readonly TimeSpan CaptureCoverageContinuityGap = TimeSpan.FromSeconds(30);

    // A relay only counts as capturing a line when its coverage extends this far on both sides
    // of the line's game timestamp, so a relay that was just starting or stopping isn't blamed.
    private static readonly TimeSpan CaptureCoverageEdgeMargin = TimeSpan.FromSeconds(10);

    // Coverage history and health events are kept this long; /bridge status counts the last day.
    private static readonly TimeSpan RelayHealthRetention = TimeSpan.FromHours(48);
    private static readonly TimeSpan RelayHealthStatusWindow = TimeSpan.FromHours(24);

    // How often one node's duplicate-instance warning (and its status event) may repeat.
    private static readonly TimeSpan DuplicateInstanceLogInterval = TimeSpan.FromMinutes(5);

    private const string HealthEventLateRecovery = "late-recovery";
    private const string HealthEventCaptureMiss = "capture-miss";
    private const string HealthEventDuplicateInstance = "duplicate-instance";

    // Per node: the instance of its latest heartbeat, and when each recent instance was last
    // seen. In memory only; a coordinator restart just starts observing afresh. Callers hold the gate.
    private readonly Dictionary<string, NodeInstanceTrack> nodeInstanceTracks = new(StringComparer.Ordinal);

    private static async Task EnsureRelayHealthSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS relay_capture_coverage (
                node_id TEXT NOT NULL,
                started_at_ms INTEGER NOT NULL,
                ended_at_ms INTEGER NOT NULL,
                PRIMARY KEY (node_id, started_at_ms)
            );
            CREATE INDEX IF NOT EXISTS ix_relay_capture_coverage_ended
            ON relay_capture_coverage(ended_at_ms);

            CREATE TABLE IF NOT EXISTS relay_health_events (
                event_id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL,
                node_id TEXT NULL,
                observation_id TEXT NULL,
                occurred_at_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_relay_health_events_kind
            ON relay_health_events(kind, occurred_at_ms);

            CREATE TABLE IF NOT EXISTS relay_health_state (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                capture_sweep_watermark_ms INTEGER NULL
            );
            INSERT OR IGNORE INTO relay_health_state(singleton, capture_sweep_watermark_ms)
            VALUES (1, NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertHealthEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string kind,
        string? nodeId,
        string? observationId,
        long occurredAtMs,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO relay_health_events(kind, node_id, observation_id, occurred_at_ms)
            VALUES ($kind, $nodeId, $observationId, $occurredAt);
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$nodeId", (object?)nodeId ?? DBNull.Value);
        command.Parameters.AddWithValue("$observationId", (object?)observationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$occurredAt", occurredAtMs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string> DescribeNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        CancellationToken cancellationToken)
    {
        var display = await ReadNodeDisplayAsync(connection, transaction, nodeId, cancellationToken);
        return display is null ? $"node {nodeId}" : $"{display} (node {nodeId})";
    }

    // A newly accepted line that reached the coordinator past the late threshold only made it
    // because a relay backfilled it from chat history or held it in its outbox. Callers hold
    // the gate and the observation's transaction.
    private async Task RecordLateRecoveryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string observationId,
        long observedAtMs,
        long receivedAtMs,
        CancellationToken cancellationToken)
    {
        var lagMs = receivedAtMs - observedAtMs;
        if (lagMs <= (long)LateObservationThreshold.TotalMilliseconds)
        {
            return;
        }

        await InsertHealthEventAsync(
            connection, transaction, HealthEventLateRecovery, nodeId, observationId, receivedAtMs, cancellationToken);
        logger.LogWarning(
            "Relay health: CWLS line recovered late. Observed at {ObservedAtUtc:u}, first reported {LagSeconds:F0}s later by {Reporter}, past the {ThresholdSeconds}s late threshold. No relay reported it in time; without chat-log backfill or a relay's retry it would have been lost. It is published with its original in-game time.",
            DateTimeOffset.FromUnixTimeMilliseconds(observedAtMs),
            lagMs / 1000.0,
            await DescribeNodeAsync(connection, transaction, nodeId, cancellationToken),
            LateObservationThreshold.TotalSeconds);
    }

    // Extends the node's coverage interval when this heartbeat shows it capturing the community
    // CWLS, or starts a new one after a gap. Callers hold the gate and the heartbeat transaction.
    private static async Task RecordCaptureCoverageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using (var extend = connection.CreateCommand())
        {
            extend.Transaction = transaction;
            extend.CommandText = """
                UPDATE relay_capture_coverage
                SET ended_at_ms = $now
                WHERE node_id = $nodeId
                  AND started_at_ms = (
                      SELECT MAX(started_at_ms) FROM relay_capture_coverage WHERE node_id = $nodeId)
                  AND ended_at_ms >= $continuousSince
                  AND ended_at_ms <= $now;
                """;
            extend.Parameters.AddWithValue("$nodeId", nodeId);
            extend.Parameters.AddWithValue("$now", nowMs);
            extend.Parameters.AddWithValue(
                "$continuousSince", nowMs - (long)CaptureCoverageContinuityGap.TotalMilliseconds);
            if (await extend.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                return;
            }
        }

        await using var start = connection.CreateCommand();
        start.Transaction = transaction;
        start.CommandText = """
            INSERT OR IGNORE INTO relay_capture_coverage(node_id, started_at_ms, ended_at_ms)
            VALUES ($nodeId, $now, $now);
            """;
        start.Parameters.AddWithValue("$nodeId", nodeId);
        start.Parameters.AddWithValue("$now", nowMs);
        await start.ExecuteNonQueryAsync(cancellationToken);
    }

    // One node ID heartbeating from two plugin instances that are both alive (two plugin copies
    // sharing one config) makes them trade the lease. A restart switches instance once and never
    // returns, so only a switch back to an instance seen within one lease duration counts.
    // Lease behavior is untouched. Callers hold the gate and the heartbeat transaction.
    private async Task DetectDuplicateInstanceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string instanceId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var leaseMs = (long)options.LeaderLeaseDuration.TotalMilliseconds;
        if (!nodeInstanceTracks.TryGetValue(nodeId, out var track))
        {
            if (nodeInstanceTracks.Count > 256)
            {
                nodeInstanceTracks.Clear();
            }

            track = new NodeInstanceTrack();
            nodeInstanceTracks[nodeId] = track;
        }

        var previousInstanceId = track.LatestInstanceId;
        var flippedBack = previousInstanceId is not null &&
            !string.Equals(previousInstanceId, instanceId, StringComparison.Ordinal) &&
            track.LastSeenAtMs.TryGetValue(instanceId, out var currentSeenAtMs) &&
            nowMs - currentSeenAtMs <= leaseMs &&
            track.LastSeenAtMs.TryGetValue(previousInstanceId, out var previousSeenAtMs) &&
            nowMs - previousSeenAtMs <= leaseMs;

        track.LatestInstanceId = instanceId;
        track.LastSeenAtMs[instanceId] = nowMs;
        foreach (var stale in track.LastSeenAtMs.Where(entry => nowMs - entry.Value > leaseMs).Select(entry => entry.Key).ToArray())
        {
            track.LastSeenAtMs.Remove(stale);
        }

        if (!flippedBack ||
            (track.LoggedAtMs is { } loggedAtMs && nowMs - loggedAtMs < (long)DuplicateInstanceLogInterval.TotalMilliseconds))
        {
            return;
        }

        track.LoggedAtMs = nowMs;
        await InsertHealthEventAsync(
            connection, transaction, HealthEventDuplicateInstance, nodeId, null, nowMs, cancellationToken);
        logger.LogWarning(
            "Relay health: duplicate relay instances on one node. {Node} heartbeated from instance {InstanceId} and switched back from instance {OtherInstanceId}, which also heartbeated within the last {LeaseSeconds}s (one lease duration). Two plugin copies are probably running with one shared config; they trade the lease and each captures and reports on its own. Unload the extra copy. Repeats for this node are logged at most every {IntervalMinutes} minutes.",
            await DescribeNodeAsync(connection, transaction, nodeId, cancellationToken),
            instanceId,
            previousInstanceId,
            options.LeaderLeaseDuration.TotalSeconds,
            DuplicateInstanceLogInterval.TotalMinutes);
    }

    // Checks each line once, after backfill can no longer deliver it, for relays that were
    // capturing the community CWLS at that moment but never reported it. Returns the number of
    // missed (line, relay) pairs found.
    public async Task<int> SweepCaptureMissesAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            var nowMs = now.ToUnixTimeMilliseconds();
            var upperMs = nowMs - (long)CaptureMissSettleDelay.TotalMilliseconds;
            var horizonMs = nowMs - (long)CaptureMissSweepHorizon.TotalMilliseconds;

            long? watermarkMs;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT capture_sweep_watermark_ms FROM relay_health_state WHERE singleton = 1;";
                var value = await read.ExecuteScalarAsync(cancellationToken);
                watermarkMs = value is null or DBNull ? null : Convert.ToInt64(value);
            }

            // First run starts from now: history before coverage was recorded can't be judged.
            var lowerMs = watermarkMs ?? upperMs;
            if (lowerMs < horizonMs)
            {
                logger.LogInformation(
                    "Relay health: capture-miss sweep was {BehindMinutes:F0} minutes behind; lines observed before {HorizonUtc:u} are skipped because their report records ({RetentionMinutes} min retention) may already be pruned.",
                    (horizonMs - lowerMs) / 60000.0,
                    DateTimeOffset.FromUnixTimeMilliseconds(horizonMs),
                    ObservationReportRetention.TotalMinutes);
                lowerMs = horizonMs;
            }

            var misses = new List<(string NodeId, string ObservationId, long ObservedAtMs)>();
            if (upperMs > lowerMs)
            {
                var marginMs = (long)CaptureCoverageEdgeMargin.TotalMilliseconds;
                await using var select = connection.CreateCommand();
                select.Transaction = transaction;
                // Bot echoes are excluded (the leader withholds its own) and so are redacted
                // link lines, which relays may not report alike.
                select.CommandText = """
                    SELECT DISTINCT c.node_id, o.observation_id, o.observed_at_ms
                    FROM inbound_observations o
                    JOIN relay_capture_coverage c
                      ON c.started_at_ms <= o.observed_at_ms - $margin
                     AND c.ended_at_ms >= o.observed_at_ms + $margin
                    JOIN relay_nodes n
                      ON n.node_id = c.node_id AND n.revoked_at_ms IS NULL
                    WHERE o.observed_at_ms > $lower
                      AND o.observed_at_ms <= $upper
                      AND instr(o.content, $botEchoPrefix) <> 1
                      AND o.content <> $redactedLink
                      AND o.reporting_node_id <> c.node_id
                      AND NOT EXISTS (
                          SELECT 1 FROM observation_reports r
                          WHERE r.observation_id = o.observation_id
                            AND r.reporting_node_id = c.node_id)
                    ORDER BY c.node_id, o.observed_at_ms;
                    """;
                select.Parameters.AddWithValue("$margin", marginMs);
                select.Parameters.AddWithValue("$lower", lowerMs);
                select.Parameters.AddWithValue("$upper", upperMs);
                select.Parameters.AddWithValue("$botEchoPrefix", BotEchoPrefix);
                select.Parameters.AddWithValue("$redactedLink", InGameCommands.RedactedLinkContent);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    misses.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
                }
            }

            foreach (var miss in misses)
            {
                await InsertHealthEventAsync(
                    connection, transaction, HealthEventCaptureMiss, miss.NodeId, miss.ObservationId,
                    miss.ObservedAtMs, cancellationToken);
            }

            foreach (var group in misses.GroupBy(miss => miss.NodeId, StringComparer.Ordinal))
            {
                var times = group.Select(miss => DateTimeOffset.FromUnixTimeMilliseconds(miss.ObservedAtMs).ToString("HH:mm:ss")).ToArray();
                logger.LogWarning(
                    "Relay health: capture miss. {Node} was capturing the community CWLS (heartbeats naming it, continuous within {GapSeconds}s, from at least {MarginSeconds}s before to {MarginSeconds}s after each line) but never reported {MissCount} line(s) another relay saw, observed at {ObservedTimesUtc} UTC. Checked {SettleMinutes} minutes after each line, past the {BackfillMinutes}-minute backfill window, so this relay will not report them now. Another relay saw them; with this relay alone they would have been lost.",
                    await DescribeNodeAsync(connection, transaction, group.Key, cancellationToken),
                    CaptureCoverageContinuityGap.TotalSeconds,
                    CaptureCoverageEdgeMargin.TotalSeconds,
                    CaptureCoverageEdgeMargin.TotalSeconds,
                    group.Count(),
                    times.Length > 20 ? string.Join(", ", times.Take(20)) + $", … ({times.Length - 20} more)" : string.Join(", ", times),
                    CaptureMissSettleDelay.TotalMinutes,
                    ObservationBackfillWindow.TotalMinutes);
            }

            await using (var advance = connection.CreateCommand())
            {
                advance.Transaction = transaction;
                advance.CommandText = """
                    UPDATE relay_health_state SET capture_sweep_watermark_ms = $watermark WHERE singleton = 1;
                    DELETE FROM relay_capture_coverage WHERE ended_at_ms < $cutoff;
                    DELETE FROM relay_health_events WHERE occurred_at_ms < $cutoff;
                    """;
                advance.Parameters.AddWithValue("$watermark", Math.Max(lowerMs, upperMs));
                advance.Parameters.AddWithValue("$cutoff", nowMs - (long)RelayHealthRetention.TotalMilliseconds);
                await advance.ExecuteNonQueryAsync(cancellationToken);
            }

            transaction.Commit();
            return misses.Count;
        }
        finally
        {
            gate.Release();
        }
    }

    // "Relay health (24h): …" for /bridge status. Callers hold the gate.
    private static async Task<string> ReadRelayHealthSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM relay_health_events
                 WHERE kind = $late AND occurred_at_ms >= $since),
                (SELECT COUNT(DISTINCT observation_id) FROM relay_health_events
                 WHERE kind = $miss AND occurred_at_ms >= $since),
                (SELECT COUNT(DISTINCT node_id) FROM relay_health_events
                 WHERE kind = $duplicate AND occurred_at_ms >= $since);
            """;
        command.Parameters.AddWithValue("$late", HealthEventLateRecovery);
        command.Parameters.AddWithValue("$miss", HealthEventCaptureMiss);
        command.Parameters.AddWithValue("$duplicate", HealthEventDuplicateInstance);
        command.Parameters.AddWithValue("$since", nowMs - (long)RelayHealthStatusWindow.TotalMilliseconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var late = reader.GetInt64(0);
        var missed = reader.GetInt64(1);
        var duplicates = reader.GetInt64(2);
        if (late == 0 && missed == 0 && duplicates == 0)
        {
            return "Relay health (24h): clean.";
        }

        var parts = new List<string>();
        if (late > 0)
        {
            parts.Add($"{late} line{(late == 1 ? "" : "s")} recovered late");
        }

        if (missed > 0)
        {
            parts.Add($"{missed} line{(missed == 1 ? "" : "s")} missed by a capturing relay");
        }

        if (duplicates > 0)
        {
            parts.Add($"{duplicates} node{(duplicates == 1 ? "" : "s")} running duplicate instances");
        }

        return $"Relay health (24h): {string.Join(", ", parts)}.";
    }

    private sealed class NodeInstanceTrack
    {
        public string? LatestInstanceId { get; set; }
        public Dictionary<string, long> LastSeenAtMs { get; } = new(StringComparer.Ordinal);
        public long? LoggedAtMs { get; set; }
    }
}
