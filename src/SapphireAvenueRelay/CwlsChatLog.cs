using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace SapphireAvenueRelay;

internal sealed record ChatLogLine(int Timestamp, byte[] Sender, byte[] Message);

// Reads recent lines of one chat type back out of the game's in-memory chat log
// (RaptureLogModule), the same history the chat window scrolls through. Framework thread only.
internal static unsafe class CwlsChatLog
{
    // Upper bound on log entries inspected per read, newest first. The game keeps far fewer
    // lines than this in a quarter hour of normal chat; it only bounds a pathological log.
    public const int MaximumEntriesScanned = 4000;

    // The log is appended in time order, but a stray entry stamped slightly early must not end
    // the scan, so it stops only once entries are this far before the window.
    private const int OutOfOrderSlackSeconds = 60;

    /// <returns>Matching lines oldest first, or null when the chat log isn't available.</returns>
    public static List<ChatLogLine>? ReadRecent(ushort logKind, int fromUnixSeconds, int toUnixSeconds)
    {
        var module = RaptureLogModule.Instance();
        if (module is null)
            return null;

        // GetLogMessageDetail takes the logical message number, 0..LogMessageCount-1, newest last
        // (verified in ffxiv_dx11.exe 2026.06: LogModule.GetCurrentLogIndex returns
        // LogMessageCount - 1 and GetLogMessageRaw refuses index >= LogMessageCount, then serves
        // age = current - index from the in-memory LogMessageIndex or the game's older chunks).
        // It is not a position in LogMessageIndex, whose size stops tracking the count once the
        // game spills older lines out of memory.
        var newest = module->LogMessageCount - 1;
        var lines = new List<ChatLogLine>();
        var oldest = Math.Max(0, newest - MaximumEntriesScanned + 1);
        for (var index = newest; index >= oldest; index--)
        {
            if (!module->GetLogMessageDetail(
                    index,
                    out var sender,
                    out var message,
                    out var entryKind,
                    out _,
                    out _,
                    out var timestamp))
            {
                continue;
            }

            if (timestamp <= 0)
                continue;
            if (timestamp < fromUnixSeconds - OutOfOrderSlackSeconds)
                break;
            if (entryKind != logKind || timestamp < fromUnixSeconds || timestamp >= toUnixSeconds)
                continue;

            lines.Add(new ChatLogLine(timestamp, sender, message));
        }

        lines.Reverse();
        return lines;
    }
}
