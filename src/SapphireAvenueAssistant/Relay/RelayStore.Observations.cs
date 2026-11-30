using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace SapphireAvenueAssistant.Relay;

// Game-to-Discord observations. Any identified, paired relay watching the community's CWLS may
// report a line it saw, whatever its leader role or epoch; leadership only governs game-bound
// sends. The coordinator decides when two reports are the same line, so a line seen during a
// lease handover is never lost and never published twice.
public sealed partial class RelayStore
{
    // How long a live leader that reports it can't send keeps its lease and epoch. Built in,
    // not configuration: long enough to ride out a loading screen or a transient CWLS slot read.
    public static readonly TimeSpan LeaderIneligibilityGrace = TimeSpan.FromSeconds(8);

    // Two reports of the same sender and content are the same line when their game timestamps
    // are this close. The game stamps chat lines in whole seconds, and two clients can disagree
    // by a second or two (packet arrival straddling a second boundary, or clock skew between PCs).
    // Repeats are protected separately by per-reporter matching, so this can be generous.
    public static readonly TimeSpan ObservationDedupeTolerance = TimeSpan.FromSeconds(10);

    // Relays backfill this much chat history; anything older is never published.
    public static readonly TimeSpan ObservationBackfillWindow = TimeSpan.FromMinutes(15);

    // A line published this long after it was observed shows its original in-game time.
    private static readonly TimeSpan LateObservationThreshold = TimeSpan.FromSeconds(30);

    // Per-reporter idempotency rows are only needed while a report could still be accepted.
    private static readonly TimeSpan ObservationReportRetention = TimeSpan.FromHours(1);

    private const string BotEchoPrefix = "[Discord · ";

    // Relays from 0.5 prefix their report IDs with this; older relays send a bare hex hash of the
    // raw payload bytes, so the same line has a different ID before and after an upgrade.
    private const string CurrentReportIdPrefix = "v2-";

    // A relay that keeps disagreeing about the CWLS retries every few seconds; say so once per
    // node per this interval instead of on every attempt.
    private static readonly TimeSpan CwlsMismatchLogInterval = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, long> cwlsMismatchLoggedAtMs = new(StringComparer.Ordinal);

    private static async Task EnsureObservationReportSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // Additive only: existing observation_id primary keys stay valid. Recent pre-migration
        // rows get their dedupe key filled in below, so a relay reporting the same line again
        // right after the coordinator upgrade matches them instead of publishing it twice.
        await EnsureColumnAsync(connection, "leader_state", "cwls_name", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "relay_nodes", "cwls_name", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "inbound_observations", "dedupe_key", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "inbound_observations", "sender_world_key", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(
            connection, "community_relay_configuration", "channel_configured_at_ms", "INTEGER NULL", cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS ix_inbound_dedupe
            ON inbound_observations(dedupe_key, observed_at_ms)
            WHERE dedupe_key IS NOT NULL;

            CREATE TABLE IF NOT EXISTS observation_reports (
                reporting_node_id TEXT NOT NULL,
                report_id TEXT NOT NULL,
                observation_id TEXT NOT NULL,
                received_at_ms INTEGER NOT NULL,
                PRIMARY KEY (reporting_node_id, report_id)
            );
            CREATE INDEX IF NOT EXISTS ix_observation_reports_observation
            ON observation_reports(observation_id, reporting_node_id);
            CREATE INDEX IF NOT EXISTS ix_observation_reports_received
            ON observation_reports(received_at_ms);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await BackfillLegacyDedupeKeysAsync(connection, cancellationToken);
    }

    // Rows written before dedupe keys existed. Only rows near the newest one can still be matched
    // (reports older than the backfill window are refused), so older history is left alone.
    private static async Task BackfillLegacyDedupeKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string SenderName, string? SenderWorld, string Content)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = """
                SELECT observation_id, sender_name, sender_world, content
                FROM inbound_observations
                WHERE dedupe_key IS NULL
                  AND observed_at_ms >= (SELECT MAX(observed_at_ms) FROM inbound_observations) - $horizon;
                """;
            select.Parameters.AddWithValue("$horizon", (long)ObservationReportRetention.TotalMilliseconds);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3)));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var row in rows)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE inbound_observations
                SET dedupe_key = $dedupeKey,
                    sender_world_key = $worldKey
                WHERE observation_id = $id AND dedupe_key IS NULL;
                """;
            update.Parameters.AddWithValue(
                "$dedupeKey", ComputeDedupeKey(RelayText.NormalizeIdentityKey(row.SenderName), row.Content));
            update.Parameters.AddWithValue(
                "$worldKey",
                row.SenderWorld is null ? DBNull.Value : RelayText.NormalizeIdentityKey(row.SenderWorld));
            update.Parameters.AddWithValue("$id", row.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
    }

    // The community CWLS name is set by the first leader that reports one, then stays put. A later
    // relay reporting a different name can't redefine it, and can't lead either (HeartbeatAsync).
    // Only a manager re-running /bridge configure clears it; the next leader then sets it again.
    // A relay watching the wrong linkshell is far likelier than the community's linkshell
    // changing, and a silent redefinition would hand the Discord channel to that relay.
    private static async Task RecordCommunityCwlsNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? cwlsName,
        CancellationToken cancellationToken)
    {
        if (cwlsName is null)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE leader_state SET cwls_name = $name WHERE singleton = 1 AND cwls_name IS NULL;";
        command.Parameters.AddWithValue("$name", cwlsName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ClearCommunityCwlsNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE leader_state SET cwls_name = NULL WHERE singleton = 1;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Callers hold the store gate.
    private bool ShouldLogCwlsMismatch(string key, long nowMs)
    {
        if (cwlsMismatchLoggedAtMs.TryGetValue(key, out var loggedAtMs) &&
            nowMs - loggedAtMs < (long)CwlsMismatchLogInterval.TotalMilliseconds)
        {
            return false;
        }

        if (cwlsMismatchLoggedAtMs.Count > 256)
        {
            cwlsMismatchLoggedAtMs.Clear();
        }

        cwlsMismatchLoggedAtMs[key] = nowMs;
        return true;
    }

    public async Task<ObservationResult> EnqueueObservationAsync(
        string nodeId,
        string instanceId,
        long epoch,
        InboundObservation observation,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            if (!await IsActiveNodeAsync(connection, transaction, nodeId, cancellationToken))
            {
                transaction.Commit();
                return new ObservationResult(false, false, false);
            }

            var receivedAtMs = receivedAt.ToUnixTimeMilliseconds();
            var observedAtMs = observation.ObservedAtUtc.ToUnixTimeMilliseconds();
            if (receivedAtMs - observedAtMs > (long)ObservationBackfillWindow.TotalMilliseconds)
            {
                // Older than the backfill window: never published. Acknowledged so the relay
                // drops it instead of retrying forever.
                transaction.Commit();
                return new ObservationResult(true, false, false, Refusal: ObservationRefusal.TooOld);
            }

            var reporter = await ReadReporterAsync(connection, transaction, nodeId, cancellationToken);
            var leader = await ReadLeaderAsync(connection, transaction, cancellationToken);
            var refusal = await AuthorizeReporterAsync(
                connection, transaction, nodeId, instanceId, epoch, observation, reporter, leader,
                receivedAtMs, cancellationToken);
            if (refusal != ObservationRefusal.None)
            {
                transaction.Commit();
                return new ObservationResult(true, false, false, Refusal: refusal);
            }

            await PruneObservationReportsAsync(connection, transaction, receivedAtMs, cancellationToken);

            // Idempotent replay of this reporter's own report.
            if (await ReadReportedObservationAsync(
                    connection, transaction, nodeId, observation.ObservationId, cancellationToken) is not null)
            {
                transaction.Commit();
                return new ObservationResult(true, true, false);
            }

            // FFXIV omits the player payload on the local player's own lines, so a line from the
            // reporting relay's own character arrives without a world. Fill in the home world the
            // relay reported in its heartbeat; any other null-world sender stays unknown.
            var senderKey = RelayText.NormalizeIdentityKey(observation.SenderName);
            var senderWorld = observation.SenderWorld ??
                (reporter.CharacterKey is not null &&
                 string.Equals(reporter.CharacterKey, senderKey, StringComparison.Ordinal)
                    ? reporter.HomeWorldName
                    : null);
            var worldKey = senderWorld is null ? null : RelayText.NormalizeIdentityKey(senderWorld);

            // A "!sadb link" line is stored redacted and never published, whatever its outcome.
            var gameCommand = InGameCommands.TryParse(observation.Content);
            var isLinkLine = gameCommand?.Kind == GameCommandKind.Link;
            var storedContent = isLinkLine ? InGameCommands.RedactedLinkContent : observation.Content;
            var dedupeKey = ComputeDedupeKey(senderKey, storedContent);

            // A report whose own ID already names an accepted line (a pre-upgrade row, or two
            // relays that happened to derive the same ID) is that line, unless this reporter has
            // already matched it with a different report.
            var canonicalId = observation.ObservationId;
            if (await ObservationExistsAsync(connection, transaction, canonicalId, cancellationToken))
            {
                if (!await HasReporterMatchedAsync(connection, transaction, nodeId, canonicalId, cancellationToken))
                {
                    await InsertObservationReportAsync(
                        connection, transaction, nodeId, observation.ObservationId, canonicalId,
                        receivedAtMs, cancellationToken);
                    transaction.Commit();
                    return new ObservationResult(true, true, false);
                }

                canonicalId = $"{nodeId}:{observation.ObservationId}";
            }

            var match = await FindDuplicateObservationAsync(
                connection, transaction, nodeId, observation.ObservationId, dedupeKey, worldKey, observedAtMs,
                cancellationToken);
            if (match is not null)
            {
                await InsertObservationReportAsync(
                    connection, transaction, nodeId, observation.ObservationId, match,
                    receivedAtMs, cancellationToken);
                transaction.Commit();
                logger.LogDebug(
                    "CWLS observation {ReportId} from node {NodeId} is a duplicate of {ObservationId}.",
                    observation.ObservationId,
                    nodeId,
                    match);
                return new ObservationResult(true, true, false);
            }

            // A relayed Discord line said in game by any paired relay character is something an
            // observer saw, never new chat. The leader's own echo is withheld by the plugin.
            var isBotEcho = storedContent.StartsWith(BotEchoPrefix, StringComparison.Ordinal) &&
                await IsPairedRelayCharacterAsync(connection, transaction, senderKey, worldKey, cancellationToken);

            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO inbound_observations(
                        observation_id,
                        reporting_node_id,
                        cwls_slot,
                        sender_name,
                        sender_world,
                        content,
                        observed_at_ms,
                        received_at_ms,
                        publication_state,
                        dedupe_key,
                        sender_world_key)
                    VALUES (
                        $observationId,
                        $nodeId,
                        $cwlsSlot,
                        $senderName,
                        $senderWorld,
                        $content,
                        $observedAt,
                        $receivedAt,
                        $state,
                        $dedupeKey,
                        $worldKey);
                    """;
                insert.Parameters.AddWithValue("$observationId", canonicalId);
                insert.Parameters.AddWithValue("$nodeId", nodeId);
                insert.Parameters.AddWithValue("$cwlsSlot", observation.CwlsSlot);
                insert.Parameters.AddWithValue("$senderName", observation.SenderName);
                insert.Parameters.AddWithValue("$senderWorld", (object?)senderWorld ?? DBNull.Value);
                insert.Parameters.AddWithValue("$content", storedContent);
                insert.Parameters.AddWithValue("$observedAt", observedAtMs);
                insert.Parameters.AddWithValue("$receivedAt", receivedAtMs);
                insert.Parameters.AddWithValue(
                    "$state",
                    (int)(isLinkLine || isBotEcho ? PublicationState.Withheld : PublicationState.Pending));
                insert.Parameters.AddWithValue("$dedupeKey", dedupeKey);
                insert.Parameters.AddWithValue("$worldKey", (object?)worldKey ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertObservationReportAsync(
                connection, transaction, nodeId, observation.ObservationId, canonicalId,
                receivedAtMs, cancellationToken);
            if (!isLinkLine && !isBotEcho)
            {
                await RecordLateRecoveryAsync(
                    connection, transaction, nodeId, canonicalId, observedAtMs, receivedAtMs, cancellationToken);
            }

            // Commands run once per deduplicated line: only the report that creates the line
            // reaches here, in the same transaction that records the command outcome.
            var commandPending = gameCommand is not null && !isBotEcho &&
                await AcceptGameCommandAsync(
                    connection,
                    transaction,
                    nodeId,
                    observation with { ObservationId = canonicalId, SenderWorld = senderWorld },
                    gameCommand,
                    receivedAtMs,
                    cancellationToken);
            transaction.Commit();
            return new ObservationResult(true, true, true, commandPending);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ObservationRefusal> AuthorizeReporterAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string instanceId,
        long epoch,
        InboundObservation observation,
        ReporterContext reporter,
        (long Epoch, string? NodeId, string? InstanceId, long ExpiresAtMs, long? IneligibleSinceMs) leader,
        long receivedAtMs,
        CancellationToken cancellationToken)
    {
        var isCurrentLeader = leader.Epoch == epoch && leader.ExpiresAtMs > receivedAtMs &&
            string.Equals(leader.NodeId, nodeId, StringComparison.Ordinal) &&
            string.Equals(leader.InstanceId, instanceId, StringComparison.Ordinal);
        var communityName = await ReadCommunityCwlsNameAsync(connection, transaction, cancellationToken);

        if (reporter.CwlsName is null)
        {
            // A line that names its CWLS comes from 0.5 or later and must still be the
            // community's, even when the relay isn't watching anything right now.
            if (observation.CwlsName is not null)
            {
                if (communityName is null)
                {
                    return ObservationRefusal.CommunityCwlsUnknown;
                }

                if (!string.Equals(observation.CwlsName, communityName, StringComparison.Ordinal))
                {
                    LogCwlsMismatch(nodeId, observation.CwlsName, null, communityName, retryable: true, receivedAtMs);
                    return ObservationRefusal.CommunityCwlsMismatch;
                }

                // Captured on the community CWLS, then the relay stopped watching (loading screen,
                // logout) before the line reached the coordinator. It was seen; accept it rather
                // than holding it until this relay captures again or leads.
                return reporter.IsIdentified ? ObservationRefusal.None : ObservationRefusal.Unidentified;
            }

            // Relays before 0.5 send no CWLS name and only report while they lead. Keep accepting
            // exactly that, as before; their non-leader input is refused.
            if (isCurrentLeader)
            {
                return ObservationRefusal.None;
            }

            logger.LogWarning(
                "Refused CWLS observation from node {NodeId} instance {InstanceId} epoch {SubmittedEpoch}: it reports no CWLS name and does not hold the lease (leader {LeaderNodeId} epoch {CurrentEpoch}, lease {LeaseState}).",
                nodeId,
                instanceId,
                epoch,
                leader.NodeId ?? "(none)",
                leader.Epoch,
                leader.ExpiresAtMs > receivedAtMs ? "live" : "expired");
            return ObservationRefusal.NotLeader;
        }

        if (!reporter.IsIdentified)
        {
            return ObservationRefusal.Unidentified;
        }

        if (communityName is null)
        {
            logger.LogWarning(
                "Refused CWLS observation from node {NodeId}: no leader has reported the community CWLS name yet.",
                nodeId);
            return ObservationRefusal.CommunityCwlsUnknown;
        }

        if (string.Equals(reporter.CwlsName, communityName, StringComparison.Ordinal))
        {
            if (observation.CwlsName is null ||
                string.Equals(observation.CwlsName, communityName, StringComparison.Ordinal))
            {
                return ObservationRefusal.None;
            }

            // The relay watches the community's CWLS now but captured this line on another one
            // (its selection changed since). Nothing will ever make it the community's line.
            LogCwlsMismatch(nodeId, observation.CwlsName, reporter.CwlsName, communityName, retryable: false, receivedAtMs);
            return ObservationRefusal.WrongCwls;
        }

        // The relay watches a different CWLS than the community's. From here that can't be told
        // apart from a community name a manager is about to correct, so the line is kept for
        // retry; if nothing changes, it ages out as too old after the backfill window.
        LogCwlsMismatch(nodeId, observation.CwlsName, reporter.CwlsName, communityName, retryable: true, receivedAtMs);
        return ObservationRefusal.CommunityCwlsMismatch;
    }

    private void LogCwlsMismatch(
        string nodeId,
        string? lineCwlsName,
        string? relayCwlsName,
        string communityName,
        bool retryable,
        long nowMs)
    {
        if (!ShouldLogCwlsMismatch($"observation:{nodeId}", nowMs))
        {
            return;
        }

        logger.LogWarning(
            "Refused CWLS observation from node {NodeId}: line captured on {LineCwls}, relay watching {RelayCwls}, community CWLS {CommunityCwls}; {Disposition}. Further refusals for this node are logged at most every {IntervalMinutes} minutes.",
            nodeId,
            lineCwlsName ?? "(unnamed)",
            relayCwlsName ?? "(nothing)",
            communityName,
            retryable
                ? "the relay keeps the line and retries until it is too old (a manager can reset the community CWLS with /bridge configure)"
                : "the line is dropped",
            CwlsMismatchLogInterval.TotalMinutes);
    }

    private static async Task<ReporterContext> ReadReporterAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT character_name_normalized, home_world_name, cwls_name,
                   character_name IS NOT NULL AND home_world_id IS NOT NULL AND home_world_name IS NOT NULL
            FROM relay_nodes
            WHERE node_id = $nodeId;
            """;
        command.Parameters.AddWithValue("$nodeId", nodeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new ReporterContext(null, null, null, false);
        }

        return new ReporterContext(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(3) == 1);
    }

    private static async Task<string?> ReadCommunityCwlsNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT cwls_name FROM leader_state WHERE singleton = 1;";
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<string?> ReadReportedObservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string reportId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT observation_id
            FROM observation_reports
            WHERE reporting_node_id = $nodeId AND report_id = $reportId;
            """;
        command.Parameters.AddWithValue("$nodeId", nodeId);
        command.Parameters.AddWithValue("$reportId", reportId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<bool> ObservationExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string observationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM inbound_observations WHERE observation_id = $id;";
        command.Parameters.AddWithValue("$id", observationId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> HasReporterMatchedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string observationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*)
            FROM observation_reports
            WHERE observation_id = $observationId AND reporting_node_id = $nodeId;
            """;
        command.Parameters.AddWithValue("$observationId", observationId);
        command.Parameters.AddWithValue("$nodeId", nodeId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    // The same line seen by another relay: same sender and content, a nearby game timestamp, a
    // compatible world (a null world matches any), and not already reported by this relay under
    // the same ID scheme. That last rule keeps one person's quick identical repeats ("lol", "lol")
    // apart: a relay's second "lol" can never match the line its own first "lol" created or
    // matched. It is per scheme because an upgraded relay re-reports lines it already reported
    // under its old IDs (outbox replay, backfill). Within one scheme a relay's IDs are
    // deterministic, so its re-report of a line is caught earlier as an exact replay and a genuine
    // repeat always carries a new ID of the same scheme; a re-report under the other scheme must
    // match the row its old report created, and can match it only once per scheme.
    private static async Task<string?> FindDuplicateObservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string reportId,
        string dedupeKey,
        string? worldKey,
        long observedAtMs,
        CancellationToken cancellationToken)
    {
        var toleranceMs = (long)ObservationDedupeTolerance.TotalMilliseconds;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT o.observation_id
            FROM inbound_observations o
            WHERE o.dedupe_key = $dedupeKey
              AND o.observed_at_ms BETWEEN $from AND $to
              AND ($worldKey IS NULL OR o.sender_world_key IS NULL OR o.sender_world_key = $worldKey)
              AND NOT EXISTS (
                  SELECT 1
                  FROM observation_reports r
                  WHERE r.observation_id = o.observation_id
                    AND r.reporting_node_id = $nodeId
                    AND (instr(r.report_id, $currentPrefix) = 1) = $isCurrent)
              -- Rows from before report tracking have no report rows: the relay that inserted
              -- one reported it under the ID scheme of the row's own ID.
              AND NOT (o.reporting_node_id = $nodeId
                       AND (instr(o.observation_id, $currentPrefix) > 0) = $isCurrent)
            ORDER BY ABS(o.observed_at_ms - $observedAt), o.observed_at_ms, o.received_at_ms
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$dedupeKey", dedupeKey);
        command.Parameters.AddWithValue("$from", observedAtMs - toleranceMs);
        command.Parameters.AddWithValue("$to", observedAtMs + toleranceMs);
        command.Parameters.AddWithValue("$worldKey", (object?)worldKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$nodeId", nodeId);
        command.Parameters.AddWithValue("$observedAt", observedAtMs);
        command.Parameters.AddWithValue("$currentPrefix", CurrentReportIdPrefix);
        command.Parameters.AddWithValue(
            "$isCurrent",
            reportId.StartsWith(CurrentReportIdPrefix, StringComparison.Ordinal) ? 1 : 0);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task InsertObservationReportAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        string reportId,
        string observationId,
        long receivedAtMs,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO observation_reports(reporting_node_id, report_id, observation_id, received_at_ms)
            VALUES ($nodeId, $reportId, $observationId, $receivedAt);
            """;
        command.Parameters.AddWithValue("$nodeId", nodeId);
        command.Parameters.AddWithValue("$reportId", reportId);
        command.Parameters.AddWithValue("$observationId", observationId);
        command.Parameters.AddWithValue("$receivedAt", receivedAtMs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PruneObservationReportsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM observation_reports WHERE received_at_ms < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", nowMs - (long)ObservationReportRetention.TotalMilliseconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> IsPairedRelayCharacterAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string senderKey,
        string? worldKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT home_world_name
            FROM relay_nodes
            WHERE revoked_at_ms IS NULL
              AND character_name_normalized = $senderKey;
            """;
        command.Parameters.AddWithValue("$senderKey", senderKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (worldKey is null || reader.IsDBNull(0) ||
                string.Equals(RelayText.NormalizeIdentityKey(reader.GetString(0)), worldKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Lines observed before the current relay channel was set belong to no channel the
    // community chose; they are withheld instead of being dumped into the new channel.
    private static async Task WithholdPreChannelObservationsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE inbound_observations
            SET publication_state = $withheld,
                publication_error = 'Observed before the relay channel was configured.'
            WHERE publication_state = $pending
              AND observed_at_ms < COALESCE(
                  (SELECT channel_configured_at_ms FROM community_relay_configuration WHERE singleton = 1),
                  0);
            """;
        command.Parameters.AddWithValue("$withheld", (int)PublicationState.Withheld);
        command.Parameters.AddWithValue("$pending", (int)PublicationState.Pending);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ComputeDedupeKey(string senderKey, string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{senderKey}\u001f{content}")));

    private sealed record ReporterContext(
        string? CharacterKey,
        string? HomeWorldName,
        string? CwlsName,
        bool IsIdentified);
}
