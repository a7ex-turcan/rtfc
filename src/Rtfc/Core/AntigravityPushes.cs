using System.Globalization;
using System.Text;

namespace Rtfc.Core;

/// <summary>
/// Private per-conversation queue holding pushed Antigravity <c>&lt;rtfc_push&gt;</c> payloads on disk (<c>0700</c>/<c>0600</c>)
/// so <c>agentapi send-message</c> carries only a short, content-free wakeup notice on its command line and <c>PreInvocation</c>
/// delivers the full message or source item over <c>stdout</c> (spec §9.5). Eliminates both Windows's 32,767-character
/// command-line cap (body cap is 64 KB) and exposure of message/source text in <c>ps</c> or process-creation logs.
/// </summary>
public sealed record QueuedPush(string Id, string Content);

public static class AntigravityPushes
{
    private static long _sequence;

    public static string? Enqueue(RtfcHome home, string conversationId, string itemId, string formattedPush)
    {
        if (!SessionGates.IsValidId(conversationId))
        {
            return null;
        }

        var dir = Path.Combine(home.PushesDirectory, conversationId);
        RtfcHome.CreatePrivateDirectory(home.PushesDirectory);
        RtfcHome.CreatePrivateDirectory(dir);

        var safeId = new string([.. itemId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(40)]);
        if (safeId.Length == 0)
        {
            safeId = "item";
        }

        var seq = Interlocked.Increment(ref _sequence);
        var ticks = DateTimeOffset.UtcNow.UtcTicks.ToString("D20", CultureInfo.InvariantCulture);
        var name = $"{ticks}-{seq.ToString("D8", CultureInfo.InvariantCulture)}-{safeId}.txt";
        var path = Path.Combine(dir, name);
        var temp = path + ".tmp";
        var sanitizedId = itemId.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        RtfcHome.WritePrivateFile(temp, Encoding.UTF8.GetBytes($"{sanitizedId}\n{formattedPush}"));
        File.Move(temp, path, overwrite: true);
        return path;
    }

    public static IReadOnlyList<QueuedPush> DequeueAll(RtfcHome home, string conversationId)
    {
        if (!SessionGates.IsValidId(conversationId))
        {
            return [];
        }

        var dir = Path.Combine(home.PushesDirectory, conversationId);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        string[] files;
        try
        {
            files = [.. Directory.GetFiles(dir, "*.txt").Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var results = new List<QueuedPush>(files.Length);
        foreach (var file in files)
        {
            try
            {
                var raw = File.ReadAllText(file, Encoding.UTF8);
                File.Delete(file);
                var nl = raw.IndexOf('\n');
                var queued = nl >= 0
                    ? new QueuedPush(raw[..nl], raw[(nl + 1)..])
                    : new QueuedPush("", raw);
                if (queued.Content.Length > 0)
                {
                    results.Add(queued);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        TryDeleteEmptyDirectory(dir);
        return results;
    }

    public static void RemoveFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
            if (Path.GetDirectoryName(path) is { } dir)
            {
                TryDeleteEmptyDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Clear(RtfcHome home, string conversationId)
    {
        if (!SessionGates.IsValidId(conversationId))
        {
            return;
        }

        var dir = Path.Combine(home.PushesDirectory, conversationId);
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
