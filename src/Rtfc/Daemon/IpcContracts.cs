using System.Text.Json.Serialization;
using Rtfc.Core;

namespace Rtfc.Daemon;

/// <summary>
/// The local API on the Unix socket (spec §3.1). JSON over HTTP so it can be poked with
/// <c>curl --unix-socket ~/.claude/rtfc/rtfcd.sock http://rtfcd/v1/status</c>.
/// </summary>
public static class IpcRoutes
{
    public const string Status = "/v1/status";
    public const string Lease = "/v1/lease";
    public const string Contacts = "/v1/contacts";
    public const string Send = "/v1/send";
    public const string Inbox = "/v1/inbox";
    public const string Invite = "/v1/invite";
    public const string Accept = "/v1/accept";
    public const string Outbox = "/v1/outbox";
    public const string Away = "/v1/away";
    public const string Projects = "/v1/projects";
    public const string Sessions = "/v1/sessions";
    public const string Hints = "/v1/hints";
    public const string Sources = "/v1/sources";
    public const string SourcesApprove = "/v1/sources/approve";
    public const string ProjectsForget = "/v1/projects/forget";
    public const string Accounts = "/v1/accounts";
    public const string Shutdown = "/v1/shutdown";

    public static string InboxOpen(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/open";
    public static string InboxReply(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/reply";
    public static string InboxDismiss(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/dismiss";
    public static string InboxGate(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/gate";
    public static string InboxShown(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/shown";
    public static string InboxUnshown(string id) => $"{Inbox}/{Uri.EscapeDataString(id)}/unshown";

    // Management (spec §9.3). On the user-only socket, reached by the CLI; never an MCP tool.
    public static string ContactAuto(string handle) => $"{Contacts}/{Uri.EscapeDataString(handle)}/auto";
    public static string ContactRemove(string handle) => $"{Contacts}/{Uri.EscapeDataString(handle)}/remove";
    public static string ContactBlock(string handle) => $"{Contacts}/{Uri.EscapeDataString(handle)}/block";
    public static string ContactRename(string handle) => $"{Contacts}/{Uri.EscapeDataString(handle)}/rename";
    public static string ContactReceipts(string handle) => $"{Contacts}/{Uri.EscapeDataString(handle)}/receipts";
    public static string AccountRemove(string name) => $"{Accounts}/{Uri.EscapeDataString(name)}/remove";
}

public sealed record DaemonStatus(
    string Version,
    int Pid,
    string PersonId,
    string Handle,
    string DeviceId,
    string DeviceName,
    int Port,
    string[] Hints,
    int Leases,
    bool IdleExit,
    bool Away = false);

/// <summary><c>From</c> is the sending session's directory (spec §7.6); <c>Project</c> names one of the recipient's projects.</summary>
public sealed record SendRequest(string To, string Text, bool Leave = false, string? Project = null, string? From = null);

/// <summary><c>Session</c> is the interactive session registering (spec §10.4), and <c>Client</c> names the host (<c>claude</c> or <c>agy</c>).</summary>
public sealed record ProjectRequest(string Directory, string? Session = null, string? Client = null);

public sealed record ToggleRequest(bool On);

public sealed record RenameRequest(string Handle);

public sealed record ReplyRequest(string Text);

public sealed record AcceptRequest(string Token);

/// <summary><c>Session</c> is the Claude Code session that answers in <c>session</c> mode (spec §7.3).</summary>
public sealed record AutoRequest(string Mode, string? Scope, string? Session = null);

/// <summary>From the plugin's hook: what became of a pushed item in the session (spec §7.3, §10.4). <c>Outcome</c> is a <see cref="GateOutcome"/>; <c>Accepted</c> is kept for older hooks.</summary>
public sealed record GateRequest(bool Accepted, string? Outcome = null);

/// <summary>From the plugin's hook: a pushed item became a prompt in this session, so the session shows rtfc's pushes (spec §7.3).</summary>
public sealed record ShownRequest(string Session);

/// <summary>From <c>rtfc listen</c>: waking the Antigravity conversation failed, so the push was not delivered and stays in the inbox.</summary>
public sealed record UnshownRequest(string Session, string? Reason = null);

/// <summary>A third-party account's public half (spec §10.5). The token never travels here: the CLI wrote it to a file.</summary>
public sealed record AccountRequest(string Name, string Type, string BaseUrl, string Login, string? AccountId, bool Stream = false);

public sealed record IpcError(string Error);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(DaemonStatus))]
[JsonSerializable(typeof(SendRequest))]
[JsonSerializable(typeof(ReplyRequest))]
[JsonSerializable(typeof(AcceptRequest))]
[JsonSerializable(typeof(AutoRequest))]
[JsonSerializable(typeof(GateRequest))]
[JsonSerializable(typeof(ShownRequest))]
[JsonSerializable(typeof(UnshownRequest))]
[JsonSerializable(typeof(AccountRequest))]
[JsonSerializable(typeof(AccountView[]))]
[JsonSerializable(typeof(SourceView[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(SessionEvent))]
[JsonSerializable(typeof(ToggleRequest))]
[JsonSerializable(typeof(RenameRequest))]
[JsonSerializable(typeof(ManagementResult))]
[JsonSerializable(typeof(DismissResult))]
[JsonSerializable(typeof(OutboxView[]))]
[JsonSerializable(typeof(IpcError))]
[JsonSerializable(typeof(SendResult))]
[JsonSerializable(typeof(ContactView[]))]
[JsonSerializable(typeof(InboxSummary[]))]
[JsonSerializable(typeof(InboxListing))]
[JsonSerializable(typeof(ProjectRequest))]
[JsonSerializable(typeof(ProjectView))]
[JsonSerializable(typeof(OpenSessionView[]))]
[JsonSerializable(typeof(InboxOpened))]
[JsonSerializable(typeof(InviteResult))]
[JsonSerializable(typeof(AcceptResult))]
public sealed partial class IpcJson : JsonSerializerContext;
