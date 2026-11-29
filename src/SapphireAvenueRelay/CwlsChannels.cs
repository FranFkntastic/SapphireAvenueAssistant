using System.Security.Cryptography;
using System.Text;
using Dalamud.Game.Text;

namespace SapphireAvenueRelay;

internal static class CwlsChannels
{
    public static XivChatType ForSlot(int slot) => slot switch
    {
        1 => XivChatType.CrossLinkShell1,
        2 => XivChatType.CrossLinkShell2,
        3 => XivChatType.CrossLinkShell3,
        4 => XivChatType.CrossLinkShell4,
        5 => XivChatType.CrossLinkShell5,
        6 => XivChatType.CrossLinkShell6,
        7 => XivChatType.CrossLinkShell7,
        8 => XivChatType.CrossLinkShell8,
        _ => throw new ArgumentOutOfRangeException(nameof(slot), "CWLS slot must be from 1 through 8."),
    };

    public static int? ToSlot(XivChatType type) => type switch
    {
        XivChatType.CrossLinkShell1 => 1,
        XivChatType.CrossLinkShell2 => 2,
        XivChatType.CrossLinkShell3 => 3,
        XivChatType.CrossLinkShell4 => 4,
        XivChatType.CrossLinkShell5 => 5,
        XivChatType.CrossLinkShell6 => 6,
        XivChatType.CrossLinkShell7 => 7,
        XivChatType.CrossLinkShell8 => 8,
        _ => null,
    };

    public static string FormatDiscordLine(string displayName, string content)
    {
        var name = Normalize(displayName, 80) ?? "Discord";
        var prefix = $"[Discord · {name}] ";
        var availableContentBytes = 494 - Encoding.UTF8.GetByteCount(prefix);
        var text = Normalize(content, availableContentBytes) ?? throw new ArgumentException("Message is empty.", nameof(content));
        return prefix + text;
    }

    // Identifies one line as this installation saw it. Live capture and chat-log backfill derive
    // the same value from the game timestamp, sender and text, so a line reported live and read
    // again from the log is one report to the coordinator. The ordinal separates identical lines
    // said within the same second. Other relays may derive different values (or the same one);
    // the coordinator, not this ID, decides when reports from different relays are one line.
    // The "v2-" prefix tells the coordinator which scheme an ID uses: relays before 0.5 hashed the
    // raw payload bytes into a bare hex ID, so the same line gets a different ID after an upgrade.
    public const string ObservationIdPrefix = "v2-";

    public static string ObservationId(long timestamp, string senderName, string content, int ordinal) =>
        ObservationIdPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"sadb-observation-v2\u001f{timestamp}\u001f{senderName}\u001f{content}\u001f{ordinal}"))).ToLowerInvariant();

    // Lines the relay itself put into the CWLS on Discord's behalf.
    public static bool IsRelayedDiscordLine(string content) =>
        content.StartsWith("[Discord · ", StringComparison.Ordinal);

    public static string? Normalize(string? value, int maximumUtf8Bytes)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var builder = new StringBuilder(collapsed.Length);
        var bytes = 0;
        foreach (var rune in collapsed.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            if (bytes + rune.Utf8SequenceLength > maximumUtf8Bytes)
                break;
            builder.Append(rune);
            bytes += rune.Utf8SequenceLength;
        }

        return builder.ToString().Trim() is { Length: > 0 } normalized ? normalized : null;
    }
}
