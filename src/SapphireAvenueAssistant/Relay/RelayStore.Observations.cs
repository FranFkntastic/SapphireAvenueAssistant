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

    private static async Task EnsureObservationReportSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // Additive only: existing observation_id primary keys stay valid, and pre-migration rows
        // simply have no dedupe key (they are older than any acceptable report anyway).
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
    }

    // The community CWLS name is the one the current leader reports, or the last one a leader
    // reported. A leader heartbeat without a name (an older plugin) leaves it unchanged.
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
        command.CommandText = "UPDATE leader_state SET cwls_name = $name WHERE singleton = 1;";
        command.Parameters.AddWithValue("$name", cwlsName);
        await command.ExecuteNonQueryAsync(cancellationToken);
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
                connection, transaction, nodeId, dedupeKey, worldKey, observedAtMs, cancellationToken);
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

        if (reporter.CwlsName is null)
        {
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

        var communityName = await ReadCommunityCwlsNameAsync(connection, transaction, cancellationToken);
        if (communityName is null)
        {
            logger.LogWarning(
                "Refused CWLS observation from node {NodeId}: no leader has reported the community CWLS name yet.",
                nodeId);
            return ObservationRefusal.CommunityCwlsUnknown;
        }

        if (!string.Equals(reporter.CwlsName, communityName, StringComparison.Ordinal) ||
            (observation.CwlsName is not null &&
             !string.Equals(observation.CwlsName, communityName, StringComparison.Ordinal)))
        {
            logger.LogWarning(
                "Refused CWLS observation from node {NodeId}: it is watching a different CWLS than the community's.",
                nodeId);
            return ObservationRefusal.WrongCwls;
        }

        return ObservationRefusal.None;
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
    // compatible world (a null world matches any), and not already matched by this reporter.
    // That last rule is what keeps one person's quick identical repeats ("lol", "lol") apart:
    // a relay's second "lol" can never match the line its own first "lol" created or matched.
    private static async Task<string?> FindDuplicateObservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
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
                    AND r.reporting_node_id = $nodeId)
            ORDER BY ABS(o.observed_at_ms - $observedAt), o.observed_at_ms, o.received_at_ms
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$dedupeKey", dedupeKey);
        command.Parameters.AddWithValue("$from", observedAtMs - toleranceMs);
        command.Parameters.AddWithValue("$to", observedAtMs + toleranceMs);
        command.Parameters.AddWithValue("$worldKey", (object?)worldKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$nodeId", nodeId);
        command.Parameters.AddWithValue("$observedAt", observedAtMs);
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
