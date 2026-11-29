namespace SapphireAvenueAssistant.Relay;

public enum GameCommandKind
{
    Help,
    Status,
    Link,
    Pause,
    Resume
}

// Argument is the spoken code for a well-formed "!sadb link <code>"; null otherwise.
public sealed record ParsedGameCommand(GameCommandKind Kind, string? Argument = null);

public static class GameCommandState
{
    public const string Pending = "pending";
    public const string Executed = "executed";
    public const string Refused = "refused";
    public const string Stale = "stale";
    public const string RateLimited = "rate_limited";
}

public enum ManageGuildAuthority
{
    Permitted,
    Denied,
    Unverifiable
}

public sealed record PendingGameMutation(
    string ObservationId,
    GameCommandKind Kind,
    string DiscordUserId);

public sealed record CharacterLinkCode(string Code, string CharacterDisplay);

// "!sadb" commands typed in the relayed CWLS. Replies are authored as SADB, so they show in
// game as "[Discord · SADB] ..." and are never parsed again (they start with "[Discord · ").
public static class InGameCommands
{
    public const string Author = "SADB";
    public const string ReplyUserId = "sadb";
    public const string RedactedLinkContent = "!sadb link [code withheld]";

    private const string Prefix = "!sadb";

    public static ParsedGameCommand? TryParse(string content)
    {
        if (content.StartsWith("[Discord · ", StringComparison.Ordinal))
        {
            return null;
        }

        var tokens = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || !string.Equals(tokens[0], Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (tokens.Length == 1)
        {
            return new ParsedGameCommand(GameCommandKind.Help);
        }

        var verb = tokens[1].ToLowerInvariant();
        if (verb == "link")
        {
            // Any "!sadb link ..." line is a link line (and is withheld from Discord), even a
            // malformed one, because it may still carry a code.
            return new ParsedGameCommand(GameCommandKind.Link, tokens.Length == 3 ? tokens[2] : null);
        }

        return (verb, tokens.Length) switch
        {
            ("status", 2) => new ParsedGameCommand(GameCommandKind.Status),
            ("pause", 2) => new ParsedGameCommand(GameCommandKind.Pause),
            ("resume", 2) => new ParsedGameCommand(GameCommandKind.Resume),
            _ => new ParsedGameCommand(GameCommandKind.Help)
        };
    }

    public static string CommandName(GameCommandKind kind) => kind switch
    {
        GameCommandKind.Help => "help",
        GameCommandKind.Status => "status",
        GameCommandKind.Link => "link",
        GameCommandKind.Pause => "pause",
        GameCommandKind.Resume => "resume",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static GameCommandKind ParseCommandName(string name) => name switch
    {
        "help" => GameCommandKind.Help,
        "status" => GameCommandKind.Status,
        "link" => GameCommandKind.Link,
        "pause" => GameCommandKind.Pause,
        "resume" => GameCommandKind.Resume,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    // Replies never carry Discord user names, Discord IDs, node IDs or role names.
    public const string HelpReply =
        "Commands: !sadb status · !sadb link CODE (get a code with /bridge link in Discord) · !sadb pause · !sadb resume";

    public static string StatusReply(bool? paused, string? leaderDisplay, int queued) =>
        paused is null
            ? "The relay is not configured yet."
            : $"Relay {(paused.Value ? "paused" : "live")} · leading relay: {leaderDisplay ?? "none"} · " +
                $"{queued} {(queued == 1 ? "line" : "lines")} queued for the game.";

    public const string LinkUsageReply = "Usage: !sadb link CODE. Get a code with /bridge link in Discord.";
    public const string LinkRefusedReply = "That link code isn't valid for this character.";
    public const string LinkWorldUnknownReply = "Can't confirm this character's home world, so it can't be linked.";

    public static string LinkedReply(string characterDisplay) =>
        $"Linked {characterDisplay} to a Discord account.";

    public const string NotConfiguredReply = "The relay is not configured yet.";
    public const string NotLinkedReply = "Link this character first: use /bridge link in Discord.";
    public const string NotPermittedReply = "Pausing or resuming needs Manage Server on the linked Discord account.";
    public const string UnverifiableReply = "Couldn't verify Discord permissions right now, so nothing changed.";
    public const string MutationFailedReply = "The relay could not be changed right now.";

    public static string MutatedReply(GameCommandKind kind) => kind == GameCommandKind.Pause
        ? "Relay paused until !sadb resume."
        : "Relay resumed.";
}
