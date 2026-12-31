namespace Rtfc.Core;

/// <summary>
/// The set of inbox attention tokens already nudged into one Antigravity conversation by <c>rtfc hook</c> on
/// <c>PreInvocation</c> (spec §9.5). One small file per conversation under <c>nudges/</c>, like <see cref="SessionActivity"/>,
/// so the hook needs no daemon call, nudges whenever any new item/event/warning arrives, and never re-announces remaining
/// items when another item is dismissed.
/// </summary>
public static class SessionNudges
{
    /// <summary>How old a nudge mark gets before the daemon removes it.</summary>
    public static readonly TimeSpan Forgotten = TimeSpan.FromDays(7);

    public static HashSet<string> ReadKeys(RtfcHome home, string conversationId)
    {
        if (PathFor(home, conversationId) is not { } path)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            if (!File.Exists(path))
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            return [.. File.ReadAllLines(path).Where(l => l.Length > 0)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public static void WriteKeys(RtfcHome home, string conversationId, IEnumerable<string> keys)
    {
        if (PathFor(home, conversationId) is not { } path)
        {
            return;
        }

        var list = keys.Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (list.Length == 0)
        {
            Clear(home, conversationId);
            return;
        }

        try
        {
            Directory.CreateDirectory(home.NudgesDirectory);
            var temp = path + ".tmp";
            File.WriteAllLines(temp, list);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Clear(RtfcHome home, string conversationId)
    {
        if (PathFor(home, conversationId) is not { } path)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Removes nudge marks left by old conversations. Returns how many went.</summary>
    public static int Prune(RtfcHome home, DateTimeOffset now)
    {
        if (!Directory.Exists(home.NudgesDirectory))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(home.NudgesDirectory))
        {
            try
            {
                if (now - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) >= Forgotten)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    private static string? PathFor(RtfcHome home, string conversationId) =>
        conversationId.Length is > 0 and <= 128 && conversationId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? Path.Combine(home.NudgesDirectory, conversationId)
            : null;
}
