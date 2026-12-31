using System.Text.Json;

namespace Rtfc.Core;

public static class GateState
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
}

public static class SessionClient
{
    public const string Claude = "claude";
    public const string Antigravity = "agy";
}

/// <summary>An open interactive session holding a push lease on this daemon.</summary>
public sealed record OpenSessionView(string Session, string Project, string Client);

/// <summary>
/// What the hook tells the daemon about a pushed item: the user's answer, or that the turn ended with nothing to ask. For a source
/// item, <c>NoAction</c> is the user choosing "Nothing to do", <c>Later</c> is "Later", and <c>Dismissed</c> and <c>Kept</c> are
/// the answer to "Dismiss or Keep?" once an accepted action is done (spec §10.4).
/// </summary>
public static class GateOutcome
{
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string NothingToDo = "nothing_to_do";
    public const string NoAction = "no_action";
    public const string Later = "later";
    public const string Dismissed = "dismissed";
    public const string Kept = "kept";
}

/// <summary>
/// A contact's message or a source item pushed into one Claude Code or Antigravity session, and what the user has said about it so
/// far (spec §7.3, §9.5, §10.4). <c>Asked</c> is set once the agent asked a source item's action question, so a turn that ends
/// without asking is known to have found nothing to do. <c>Mixed</c> means a second item arrived while the turn was still going: an
/// answer can no longer be told apart by item, so none is reported for either (the id is empty), and the gate shuts again until an
/// Accept. <c>Claimed</c> is false while an Antigravity push was queued by <c>rtfc listen</c> before its wakeup turn's
/// <c>PreInvocation</c> has started, preventing an earlier turn's <c>Stop</c> or a wakeup <c>SessionStart</c> from clearing it early.
/// </summary>
public sealed record SessionGate(
    string Id,
    string From,
    string State,
    string Kind = "person",
    bool Asked = false,
    bool Mixed = false,
    bool Claimed = true,
    long WrittenAtTicks = 0);

/// <summary>
/// The accept gate's state, one small file per session under <c>gates/</c>. The plugin's hook reads it on every tool call of
/// every session, so it is a file and not a daemon call: no socket, no daemon needed, nothing lost when the daemon restarts.
/// The turn ending clears it, and so does the session starting again.
/// </summary>
public static class SessionGates
{
    // A gate file that exists but cannot be read still gates: fail closed.
    private static readonly SessionGate Unreadable = new("", "a contact", GateState.Pending);

    public static SessionGate? Read(RtfcHome home, string sessionId)
    {
        var path = PathFor(home, sessionId);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), CoreJson.Default.SessionGate) ?? Unreadable;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Unreadable;
        }
    }

    public static void Write(RtfcHome home, string sessionId, SessionGate gate)
    {
        if (PathFor(home, sessionId) is not { } path)
        {
            return;
        }

        Directory.CreateDirectory(home.GatesDirectory);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(gate, CoreJson.Default.SessionGate));
        File.Move(temp, path, overwrite: true);
    }

    public static void Clear(RtfcHome home, string sessionId)
    {
        if (PathFor(home, sessionId) is not { } path)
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

    public static readonly TimeSpan UnclaimedTtl = TimeSpan.FromMinutes(10);

    public static bool IsFreshUnclaimed(SessionGate gate, DateTimeOffset now) =>
        !gate.Claimed && gate.WrittenAtTicks > 0 && (now.UtcTicks - gate.WrittenAtTicks) < UnclaimedTtl.Ticks;

    /// <summary>Session ids come from Claude Code or Antigravity and look like GUIDs; anything else is refused rather than used as a file name.</summary>
    public static bool IsValidId(string? sessionId) =>
        sessionId is { Length: > 0 and <= 128 } && sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string? PathFor(RtfcHome home, string sessionId) =>
        IsValidId(sessionId) ? Path.Combine(home.GatesDirectory, sessionId + ".json") : null;
}
