namespace Rtfc.Core;

/// <summary>
/// The last inbox summary nudged into one Antigravity conversation by <c>rtfc hook</c> on <c>PreInvocation</c>
/// (spec §9.5). One small file per conversation under <c>nudges/</c>, like <see cref="SessionActivity"/>, so the
/// hook needs no daemon call and never repeats the same notice across turns until the waiting items change.
/// </summary>
public static class SessionNudges
{
    /// <summary>How old a nudge mark gets before the daemon removes it.</summary>
    public static readonly TimeSpan Forgotten = TimeSpan.FromDays(7);

    public static string? Read(RtfcHome home, string conversationId)
    {
        if (PathFor(home, conversationId) is not { } path)
        {
            return null;
        }

        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Write(RtfcHome home, string conversationId, string summary)
    {
        if (PathFor(home, conversationId) is not { } path)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(home.NudgesDirectory);
            var temp = path + ".tmp";
            File.WriteAllText(temp, summary);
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
