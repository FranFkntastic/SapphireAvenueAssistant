using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace SapphireAvenueAssistant.Relay;

// In-game "!sadb" commands and say-a-code character linking. Commands are recognized only on
// a newly accepted, deduplicated observation, inside the same transaction that inserts it, and
// every observation records exactly one durable command outcome, so a retried, replayed, or
// second-relay report of the same line never executes twice.
public sealed partial class RelayStore
{
    private const string LinkCodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int LinkCodeLength = 8;
    private const int GlobalCommandReplyLimit = 6;
    private static readonly TimeSpan LinkCodeLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PerCharacterCommandInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GlobalCommandReplyWindow = TimeSpan.FromMinutes(1);

    private static async Task EnsureInGameCommandSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS character_link_codes (
                code_hash BLOB PRIMARY KEY,
                discord_user_id TEXT NOT NULL,
                character_key TEXT NOT NULL,
                world_key TEXT NOT NULL,
                created_at_ms INTEGER NOT NULL,
                expires_at_ms INTEGER NOT NULL,
                consumed_at_ms INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS ix_character_link_codes_user
            ON character_link_codes(discord_user_id, character_key, world_key);

            CREATE TABLE IF NOT EXISTS character_links (
                character_key TEXT NOT NULL,
                world_key TEXT NOT NULL,
                character_name TEXT NOT NULL,
                world_name TEXT NOT NULL,
                discord_user_id TEXT NOT NULL,
                linked_at_ms INTEGER NOT NULL,
                linked_by_observation_id TEXT NOT NULL,
                PRIMARY KEY (character_key, world_key)
            );
            CREATE INDEX IF NOT EXISTS ix_character_links_user
            ON character_links(discord_user_id);

            CREATE TABLE IF NOT EXISTS game_commands (
                observation_id TEXT PRIMARY KEY,
                command TEXT NOT NULL,
                character_key TEXT NOT NULL,
                world_key TEXT NULL,
                observed_at_ms INTEGER NOT NULL,
                accepted_at_ms INTEGER NOT NULL,
                state TEXT NOT NULL,
                discord_user_id TEXT NULL,
                reply_reserved INTEGER NOT NULL DEFAULT 0,
                completed_at_ms INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS ix_game_commands_state
            ON game_commands(state, accepted_at_ms);
            CREATE INDEX IF NOT EXISTS ix_game_commands_sender
            ON game_commands(character_key, world_key, accepted_at_ms);
            CREATE INDEX IF NOT EXISTS ix_game_commands_replies
            ON game_commands(reply_reserved, accepted_at_ms);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Issues a single-use code bound to the invoking Discord user and the exact normalized
    // character and home world. Only the hash is stored. Returns null for unusable input.
    public async Task<CharacterLinkCode?> IssueCharacterLinkCodeAsync(
        string discordUserId,
        string characterName,
        string homeWorldName,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var character = RelayText.Normalize(characterName, 64);
        var world = RelayText.Normalize(homeWorldName, 64);
        if (character is null || world is null)
        {
            return null;
        }

        var code = GenerateLinkCode();
        var nowMs = now.ToUnixTimeMilliseconds();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                DELETE FROM character_link_codes
                WHERE expires_at_ms <= $now
                   OR (discord_user_id = $userId
                       AND character_key = $characterKey
                       AND world_key = $worldKey
                       AND consumed_at_ms IS NULL);
                INSERT INTO character_link_codes(
                    code_hash, discord_user_id, character_key, world_key, created_at_ms, expires_at_ms)
                VALUES ($codeHash, $userId, $characterKey, $worldKey, $now, $expiresAt);
                """;
            insert.Parameters.AddWithValue("$now", nowMs);
            insert.Parameters.AddWithValue("$userId", discordUserId);
            insert.Parameters.AddWithValue("$characterKey", RelayText.NormalizeIdentityKey(character));
            insert.Parameters.AddWithValue("$worldKey", RelayText.NormalizeIdentityKey(world));
            insert.Parameters.AddWithValue("$codeHash", HashSecret(code));
            insert.Parameters.AddWithValue("$expiresAt", (now + LinkCodeLifetime).ToUnixTimeMilliseconds());
            await insert.ExecuteNonQueryAsync(cancellationToken);
            transaction.Commit();
            return new CharacterLinkCode(code, RelayText.DisplayNode(character, world));
        }
        finally
        {
            gate.Release();
        }
    }

    // Removes every character the caller linked, plus any of their unused codes.
    public async Task<int> UnlinkCharactersAsync(
        string discordUserId,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            await using (var codes = connection.CreateCommand())
            {
                codes.Transaction = transaction;
                codes.CommandText = """
                    DELETE FROM character_link_codes
                    WHERE discord_user_id = $userId AND consumed_at_ms IS NULL;
                    """;
                codes.Parameters.AddWithValue("$userId", discordUserId);
                await codes.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var links = connection.CreateCommand();
            links.Transaction = transaction;
            links.CommandText = "DELETE FROM character_links WHERE discord_user_id = $userId;";
            links.Parameters.AddWithValue("$userId", discordUserId);
            var removed = await links.ExecuteNonQueryAsync(cancellationToken);
            transaction.Commit();
            return removed;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<PendingGameMutation>> ListPendingGameMutationsAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var select = connection.CreateCommand();
            select.CommandText = """
                SELECT observation_id, command, discord_user_id
                FROM game_commands
                WHERE state = $pending AND discord_user_id IS NOT NULL
                ORDER BY accepted_at_ms, observation_id
                LIMIT $limit;
                """;
            select.Parameters.AddWithValue("$pending", GameCommandState.Pending);
            select.Parameters.AddWithValue("$limit", limit);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            var results = new List<PendingGameMutation>();
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new PendingGameMutation(
                    reader.GetString(0),
                    InGameCommands.ParseCommandName(reader.GetString(1)),
                    reader.GetString(2)));
            }

            return results;
        }
        finally
        {
            gate.Release();
        }
    }

    // Finishes a pending in-game pause/resume once the linked Discord user's current Manage
    // Guild authority is known. The mutation goes through the same management path as
    // /bridge pause (revision bump + audit row keyed "game:<observation id>"), and the command
    // outcome plus its reply commit in that same transaction, so a crash can never apply the
    // mutation without recording it, or record it twice.
    public async Task<bool> CompleteGameMutationAsync(
        string observationId,
        ManageGuildAuthority authority,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            GameCommandKind kind;
            string characterKey;
            string? worldKey;
            long acceptedAtMs;
            string discordUserId;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT command, character_key, world_key, accepted_at_ms, discord_user_id
                    FROM game_commands
                    WHERE observation_id = $observationId
                      AND state = $pending
                      AND discord_user_id IS NOT NULL;
                    """;
                read.Parameters.AddWithValue("$observationId", observationId);
                read.Parameters.AddWithValue("$pending", GameCommandState.Pending);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    transaction.Commit();
                    return false;
                }

                kind = InGameCommands.ParseCommandName(reader.GetString(0));
                characterKey = reader.GetString(1);
                worldKey = reader.IsDBNull(2) ? null : reader.GetString(2);
                acceptedAtMs = reader.GetInt64(3);
                discordUserId = reader.GetString(4);
            }

            string state;
            string? reply;
            if (nowMs - acceptedAtMs > (long)options.InGameCommandMaxAge.TotalMilliseconds)
            {
                // Picked up again long after it was said (e.g. after a coordinator restart):
                // never apply a mutation that late.
                (state, reply) = (GameCommandState.Stale, null);
            }
            else if (worldKey is null ||
                !string.Equals(
                    await ReadLinkedDiscordUserAsync(connection, transaction, characterKey, worldKey, cancellationToken),
                    discordUserId,
                    StringComparison.Ordinal))
            {
                (state, reply) = (GameCommandState.Refused, InGameCommands.NotLinkedReply);
            }
            else if (authority == ManageGuildAuthority.Denied)
            {
                (state, reply) = (GameCommandState.Refused, InGameCommands.NotPermittedReply);
            }
            else if (authority != ManageGuildAuthority.Permitted)
            {
                (state, reply) = (GameCommandState.Refused, InGameCommands.UnverifiableReply);
            }
            else
            {
                var result = await ApplyBridgeManagementInTransactionAsync(
                    connection,
                    transaction,
                    new BridgeManagementRequest(
                        $"game:{observationId}",
                        sapphireOptions.Discord.GuildId,
                        discordUserId,
                        kind == GameCommandKind.Pause ? BridgeManagementAction.Pause : BridgeManagementAction.Resume),
                    now,
                    cancellationToken);
                (state, reply) = result.Succeeded
                    ? (GameCommandState.Executed, InGameCommands.MutatedReply(kind))
                    : (GameCommandState.Refused, InGameCommands.NotConfiguredReply);
            }

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE game_commands
                    SET state = $state, completed_at_ms = $now
                    WHERE observation_id = $observationId AND state = $pending;
                    """;
                update.Parameters.AddWithValue("$state", state);
                update.Parameters.AddWithValue("$now", nowMs);
                update.Parameters.AddWithValue("$observationId", observationId);
                update.Parameters.AddWithValue("$pending", GameCommandState.Pending);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            if (reply is not null)
            {
                await EnqueueCommandReplyAsync(connection, transaction, observationId, reply, nowMs, cancellationToken);
            }

            transaction.Commit();
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    // Runs inside EnqueueObservationAsync's transaction, only for a newly inserted observation.
    // Returns true when a pause/resume is pending a Discord permission check.
    private async Task<bool> AcceptGameCommandAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        InboundObservation observation,
        ParsedGameCommand command,
        long receivedAtMs,
        CancellationToken cancellationToken)
    {
        var characterKey = RelayText.NormalizeIdentityKey(observation.SenderName);
        var homeWorld = await ResolveSenderHomeWorldAsync(
            connection, transaction, nodeId, observation, characterKey, cancellationToken);
        var worldKey = homeWorld is null ? null : RelayText.NormalizeIdentityKey(homeWorld);
        var observedAtMs = observation.ObservedAtUtc.ToUnixTimeMilliseconds();

        string state;
        string? reply = null;
        string? discordUserId = null;
        if (receivedAtMs - observedAtMs > (long)options.InGameCommandMaxAge.TotalMilliseconds)
        {
            state = GameCommandState.Stale;
        }
        else if (await IsGameCommandRateLimitedAsync(
            connection, transaction, characterKey, worldKey,
            command.Kind is GameCommandKind.Pause or GameCommandKind.Resume,
            receivedAtMs, cancellationToken))
        {
            state = GameCommandState.RateLimited;
        }
        else
        {
            (state, reply, discordUserId) = command.Kind switch
            {
                GameCommandKind.Help => (GameCommandState.Executed, InGameCommands.HelpReply, null),
                GameCommandKind.Status => (
                    GameCommandState.Executed,
                    await BuildStatusReplyAsync(connection, transaction, receivedAtMs, cancellationToken),
                    null),
                GameCommandKind.Link => await LinkSpokenCodeAsync(
                    connection, transaction, observation, command.Argument, characterKey, homeWorld, worldKey,
                    receivedAtMs, cancellationToken),
                GameCommandKind.Pause or GameCommandKind.Resume => await PrepareGameMutationAsync(
                    connection, transaction, characterKey, worldKey, cancellationToken),
                _ => (GameCommandState.Executed, InGameCommands.HelpReply, null)
            };
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO game_commands(
                    observation_id, command, character_key, world_key, observed_at_ms,
                    accepted_at_ms, state, discord_user_id, reply_reserved, completed_at_ms)
                VALUES ($observationId, $command, $characterKey, $worldKey, $observedAt,
                        $acceptedAt, $state, $userId, $replyReserved, $completedAt);
                """;
            insert.Parameters.AddWithValue("$observationId", observation.ObservationId);
            insert.Parameters.AddWithValue("$command", InGameCommands.CommandName(command.Kind));
            insert.Parameters.AddWithValue("$characterKey", characterKey);
            insert.Parameters.AddWithValue("$worldKey", (object?)worldKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("$observedAt", observedAtMs);
            insert.Parameters.AddWithValue("$acceptedAt", receivedAtMs);
            insert.Parameters.AddWithValue("$state", state);
            insert.Parameters.AddWithValue("$userId", (object?)discordUserId ?? DBNull.Value);
            // A pending mutation always ends in a reply, so it reserves its slot in the
            // global reply budget now.
            insert.Parameters.AddWithValue(
                "$replyReserved",
                reply is not null || state == GameCommandState.Pending ? 1 : 0);
            insert.Parameters.AddWithValue(
                "$completedAt",
                state == GameCommandState.Pending ? DBNull.Value : receivedAtMs);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (reply is not null)
        {
            await EnqueueCommandReplyAsync(
                connection, transaction, observation.ObservationId, reply, receivedAtMs, cancellationToken);
        }

        return state == GameCommandState.Pending;
    }

    // The plugin reports the sender's home world from the chat line's player payload. FFXIV
    // omits that payload on the local player's own lines, so a null world is trusted only when
    // the sender is exactly the reporting relay's own character, whose home world the relay
    // reported in its heartbeat. Any other null-world sender stays unknown (never guessed).
    private static async Task<string?> ResolveSenderHomeWorldAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nodeId,
        InboundObservation observation,
        string characterKey,
        CancellationToken cancellationToken)
    {
        if (observation.SenderWorld is not null)
        {
            return observation.SenderWorld;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT character_name_normalized, home_world_name
            FROM relay_nodes
            WHERE node_id = $nodeId
              AND revoked_at_ms IS NULL
              AND character_name_normalized IS NOT NULL
              AND home_world_name IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$nodeId", nodeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) &&
            string.Equals(reader.GetString(0), characterKey, StringComparison.Ordinal)
            ? reader.GetString(1)
            : null;
    }

    // At most one processed (executed, refused or pending) command per character per 5 s, and at
    // most 6 command replies per minute in total. Over-limit commands get no reply. Pause and
    // resume still use a reply slot but are never refused by the global budget, so chatter can't
    // keep a manager from resuming the bridge.
    private static async Task<bool> IsGameCommandRateLimitedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string characterKey,
        string? worldKey,
        bool exemptFromGlobalBudget,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM game_commands
                 WHERE character_key = $characterKey
                   AND world_key IS $worldKey
                   AND state IN ($pending, $executed, $refused)
                   AND accepted_at_ms > $characterCutoff),
                (SELECT COUNT(*) FROM game_commands
                 WHERE reply_reserved = 1
                   AND accepted_at_ms > $replyCutoff);
            """;
        command.Parameters.AddWithValue("$characterKey", characterKey);
        command.Parameters.AddWithValue("$worldKey", (object?)worldKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$pending", GameCommandState.Pending);
        command.Parameters.AddWithValue("$executed", GameCommandState.Executed);
        command.Parameters.AddWithValue("$refused", GameCommandState.Refused);
        command.Parameters.AddWithValue("$characterCutoff", nowMs - (long)PerCharacterCommandInterval.TotalMilliseconds);
        command.Parameters.AddWithValue("$replyCutoff", nowMs - (long)GlobalCommandReplyWindow.TotalMilliseconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetInt64(0) > 0 ||
            (!exemptFromGlobalBudget && reader.GetInt64(1) >= GlobalCommandReplyLimit);
    }

    private async Task<string> BuildStatusReplyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var configuration = await ReadCommunityConfigurationAsync(
            connection, transaction, sapphireOptions.Discord.GuildId, cancellationToken);
        var leader = await ReadLeaderAsync(connection, transaction, cancellationToken);
        var leaderDisplay = leader.NodeId is not null && leader.ExpiresAtMs > nowMs
            ? await ReadNodeDisplayAsync(connection, transaction, leader.NodeId, cancellationToken)
            : null;
        await using var count = connection.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = "SELECT COUNT(*) FROM outbound_messages WHERE state IN ($pending, $claimed);";
        count.Parameters.AddWithValue("$pending", (int)OutboundState.Pending);
        count.Parameters.AddWithValue("$claimed", (int)OutboundState.Claimed);
        var queued = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        return InGameCommands.StatusReply(configuration?.IsPaused, leaderDisplay, queued);
    }

    // Saying the code is the proof of control: the game authenticates who spoke, and the code
    // only works for the character and home world it was issued for. A mismatch leaves the code
    // unconsumed and gets the same generic refusal as an unknown code.
    private async Task<(string State, string? Reply, string? DiscordUserId)> LinkSpokenCodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        InboundObservation observation,
        string? spokenCode,
        string characterKey,
        string? homeWorld,
        string? worldKey,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (spokenCode is null)
        {
            return (GameCommandState.Refused, InGameCommands.LinkUsageReply, null);
        }

        if (homeWorld is null || worldKey is null)
        {
            return (GameCommandState.Refused, InGameCommands.LinkWorldUnknownReply, null);
        }

        var code = NormalizeLinkCode(spokenCode);
        if (code is null)
        {
            return (GameCommandState.Refused, InGameCommands.LinkRefusedReply, null);
        }

        var codeHash = HashSecret(code);
        string? discordUserId = null;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT discord_user_id
                FROM character_link_codes
                WHERE code_hash = $codeHash
                  AND consumed_at_ms IS NULL
                  AND expires_at_ms > $now
                  AND character_key = $characterKey
                  AND world_key = $worldKey;
                """;
            select.Parameters.AddWithValue("$codeHash", codeHash);
            select.Parameters.AddWithValue("$now", nowMs);
            select.Parameters.AddWithValue("$characterKey", characterKey);
            select.Parameters.AddWithValue("$worldKey", worldKey);
            discordUserId = await select.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (discordUserId is null)
        {
            return (GameCommandState.Refused, InGameCommands.LinkRefusedReply, null);
        }

        await using var link = connection.CreateCommand();
        link.Transaction = transaction;
        link.CommandText = """
            UPDATE character_link_codes
            SET consumed_at_ms = $now
            WHERE code_hash = $codeHash AND consumed_at_ms IS NULL;

            INSERT INTO character_links(
                character_key, world_key, character_name, world_name,
                discord_user_id, linked_at_ms, linked_by_observation_id)
            VALUES ($characterKey, $worldKey, $characterName, $worldName,
                    $userId, $now, $observationId)
            ON CONFLICT(character_key, world_key) DO UPDATE SET
                character_name = excluded.character_name,
                world_name = excluded.world_name,
                discord_user_id = excluded.discord_user_id,
                linked_at_ms = excluded.linked_at_ms,
                linked_by_observation_id = excluded.linked_by_observation_id;
            """;
        link.Parameters.AddWithValue("$now", nowMs);
        link.Parameters.AddWithValue("$codeHash", codeHash);
        link.Parameters.AddWithValue("$characterKey", characterKey);
        link.Parameters.AddWithValue("$worldKey", worldKey);
        link.Parameters.AddWithValue("$characterName", observation.SenderName);
        link.Parameters.AddWithValue("$worldName", homeWorld);
        link.Parameters.AddWithValue("$userId", discordUserId);
        link.Parameters.AddWithValue("$observationId", observation.ObservationId);
        await link.ExecuteNonQueryAsync(cancellationToken);
        return (
            GameCommandState.Executed,
            InGameCommands.LinkedReply(RelayText.DisplayNode(observation.SenderName, homeWorld)),
            null);
    }

    private async Task<(string State, string? Reply, string? DiscordUserId)> PrepareGameMutationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string characterKey,
        string? worldKey,
        CancellationToken cancellationToken)
    {
        var configuration = await ReadCommunityConfigurationAsync(
            connection, transaction, sapphireOptions.Discord.GuildId, cancellationToken);
        if (configuration is null)
        {
            return (GameCommandState.Refused, InGameCommands.NotConfiguredReply, null);
        }

        var discordUserId = worldKey is null
            ? null
            : await ReadLinkedDiscordUserAsync(connection, transaction, characterKey, worldKey, cancellationToken);
        return discordUserId is null
            ? (GameCommandState.Refused, InGameCommands.NotLinkedReply, null)
            : (GameCommandState.Pending, null, discordUserId);
    }

    private static async Task<string?> ReadLinkedDiscordUserAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string characterKey,
        string worldKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT discord_user_id
            FROM character_links
            WHERE character_key = $characterKey AND world_key = $worldKey;
            """;
        command.Parameters.AddWithValue("$characterKey", characterKey);
        command.Parameters.AddWithValue("$worldKey", worldKey);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // Replies are ordinary game-bound lines authored as SADB, keyed "cmd:<observation id>".
    // They are enqueued here directly, so pause never blocks them; the claim path does not
    // consult pause for any line.
    private async Task EnqueueCommandReplyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string observationId,
        string reply,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var content = RelayText.Normalize(
            reply,
            RelayText.GameContentByteLimit(InGameCommands.Author, options.BoundedMaximumMessageBytes)) ?? reply;
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO outbound_messages(
                message_id, discord_interaction_id, discord_user_id,
                discord_display_name, content, created_at_ms, state, origin)
            VALUES ($messageId, $interactionId, $userId,
                    $displayName, $content, $createdAt, $state, $origin);
            """;
        insert.Parameters.AddWithValue("$messageId", Guid.NewGuid().ToString("N"));
        insert.Parameters.AddWithValue("$interactionId", $"cmd:{observationId}");
        insert.Parameters.AddWithValue("$userId", InGameCommands.ReplyUserId);
        insert.Parameters.AddWithValue("$displayName", InGameCommands.Author);
        insert.Parameters.AddWithValue("$content", content);
        insert.Parameters.AddWithValue("$createdAt", nowMs);
        insert.Parameters.AddWithValue("$state", (int)OutboundState.Pending);
        insert.Parameters.AddWithValue("$origin", OutboundOrigin.Command);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string GenerateLinkCode()
    {
        var builder = new StringBuilder(LinkCodeLength);
        for (var index = 0; index < LinkCodeLength; index++)
        {
            builder.Append(LinkCodeAlphabet[RandomNumberGenerator.GetInt32(LinkCodeAlphabet.Length)]);
        }

        return builder.ToString();
    }

    private static string? NormalizeLinkCode(string spoken)
    {
        var code = spoken.Trim().ToUpperInvariant();
        return code.Length == LinkCodeLength && code.All(character => LinkCodeAlphabet.Contains(character))
            ? code
            : null;
    }
}
