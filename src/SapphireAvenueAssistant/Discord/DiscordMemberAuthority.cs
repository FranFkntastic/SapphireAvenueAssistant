using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SapphireAvenueAssistant.Configuration;
using SapphireAvenueAssistant.Relay;

namespace SapphireAvenueAssistant.Discord;

public interface IDiscordMemberAuthority
{
    Task<ManageGuildAuthority> CheckManageGuildAsync(string discordUserId, CancellationToken cancellationToken = default);
}

// Computes a guild member's current Manage Guild authority over Discord REST: server owner,
// Administrator, or Manage Guild through @everyone or any of the member's roles. Anything short
// of a conclusive answer is Unverifiable, and callers fail closed on it.
public sealed class DiscordMemberAuthority(
    HttpClient httpClient,
    SapphireAvenueOptions options,
    ILogger<DiscordMemberAuthority> logger) : IDiscordMemberAuthority
{
    private const ulong Administrator = 1UL << 3;
    private const ulong ManageGuild = 1UL << 5;
    private const int UnknownMemberCode = 10007;

    public async Task<ManageGuildAuthority> CheckManageGuildAsync(
        string discordUserId,
        CancellationToken cancellationToken = default)
    {
        var guildId = options.Discord.GuildId;
        if (string.IsNullOrWhiteSpace(options.Discord.BotToken) ||
            !DiscordOptions.IsSnowflake(guildId) ||
            !DiscordOptions.IsSnowflake(discordUserId))
        {
            return ManageGuildAuthority.Unverifiable;
        }

        try
        {
            string[] memberRoles;
            var timedOut = false;
            using (var member = await GetAsync(
                $"guilds/{Uri.EscapeDataString(guildId)}/members/{Uri.EscapeDataString(discordUserId)}",
                cancellationToken))
            {
                if (member.StatusCode == HttpStatusCode.NotFound &&
                    await ReadErrorCodeAsync(member, cancellationToken) == UnknownMemberCode)
                {
                    // Conclusively not a member of this server any more.
                    return ManageGuildAuthority.Denied;
                }

                if (!member.IsSuccessStatusCode)
                {
                    logger.LogWarning(
                        "Discord member lookup for an in-game command returned HTTP {Status}.",
                        (int)member.StatusCode);
                    return ManageGuildAuthority.Unverifiable;
                }

                using var payload = await JsonDocument.ParseAsync(
                    await member.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                if (!payload.RootElement.TryGetProperty("roles", out var roles) ||
                    roles.ValueKind != JsonValueKind.Array)
                {
                    return ManageGuildAuthority.Unverifiable;
                }

                // A timed-out member keeps only view permissions unless they own the server or
                // hold Administrator, matching what Discord would send in a signed interaction.
                if (payload.RootElement.TryGetProperty("communication_disabled_until", out var timeout) &&
                    timeout.ValueKind == JsonValueKind.String)
                {
                    if (!DateTimeOffset.TryParse(timeout.GetString(), out var until))
                    {
                        return ManageGuildAuthority.Unverifiable;
                    }

                    timedOut = until > DateTimeOffset.UtcNow;
                }

                memberRoles = roles.EnumerateArray()
                    .Where(role => role.ValueKind == JsonValueKind.String)
                    .Select(role => role.GetString()!)
                    .ToArray();
            }

            using var guild = await GetAsync($"guilds/{Uri.EscapeDataString(guildId)}", cancellationToken);
            if (!guild.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Discord guild lookup for an in-game command returned HTTP {Status}.",
                    (int)guild.StatusCode);
                return ManageGuildAuthority.Unverifiable;
            }

            using var guildPayload = await JsonDocument.ParseAsync(
                await guild.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            var root = guildPayload.RootElement;
            if (root.TryGetProperty("owner_id", out var owner) &&
                owner.ValueKind == JsonValueKind.String &&
                string.Equals(owner.GetString(), discordUserId, StringComparison.Ordinal))
            {
                return ManageGuildAuthority.Permitted;
            }

            if (!root.TryGetProperty("roles", out var guildRoles) || guildRoles.ValueKind != JsonValueKind.Array)
            {
                return ManageGuildAuthority.Unverifiable;
            }

            // The @everyone role shares the guild's ID and applies to every member.
            var held = new HashSet<string>(memberRoles, StringComparer.Ordinal) { guildId };
            ulong permissions = 0;
            foreach (var role in guildRoles.EnumerateArray())
            {
                if (!role.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !held.Contains(id.GetString()!))
                {
                    continue;
                }

                if (!role.TryGetProperty("permissions", out var raw) || raw.ValueKind != JsonValueKind.String ||
                    !ulong.TryParse(raw.GetString(), out var rolePermissions))
                {
                    return ManageGuildAuthority.Unverifiable;
                }

                permissions |= rolePermissions;
            }

            if ((permissions & Administrator) != 0)
            {
                return ManageGuildAuthority.Permitted;
            }

            return !timedOut && (permissions & ManageGuild) != 0
                ? ManageGuildAuthority.Permitted
                : ManageGuildAuthority.Denied;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(exception, "Discord permission check for an in-game command failed.");
            return ManageGuildAuthority.Unverifiable;
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string relativePath, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", options.Discord.BotToken);
        request.Headers.UserAgent.ParseAdd("Sapphire-Avenue-Discord-Bridge/1.0");
        return await httpClient.SendAsync(request, cancellationToken);
    }

    private static async Task<int?> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var payload = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            return payload.RootElement.TryGetProperty("code", out var code) && code.TryGetInt32(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
