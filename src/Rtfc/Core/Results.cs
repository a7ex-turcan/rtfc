using System.Text.Json.Serialization;

namespace Rtfc.Core;

/// <summary>
/// What the daemon reports back over IPC and what the MCP tools hand to Claude. Shapes
/// follow spec §7.2 and §9.2; nulls are omitted, so each status carries only its own fields.
/// </summary>
public static class SendStatus
{
    public const string Delivered = "delivered";
    public const string Partial = "partial";
    public const string NobodyHome = "nobody_home";
    public const string DeviceOffline = "device_offline";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    public const string Queued = "queued";
}

public sealed record SendResult(
    string Status,
    string? MessageId = null,
    string[]? To = null,
    string[]? Unreachable = null,
    string? Person = null,
    string? Requested = null,
    string[]? Online = null,
    string? Reason = null,
    DateTimeOffset? ExpiresAt = null,
    string? Project = null)
{
    public static SendResult Rejected(string reason) => new(SendStatus.Rejected, Reason: reason);
}

/// <summary>
/// How to send (spec §7.2, §7.6). <see cref="Project"/> names one of the recipient's projects; <see cref="FromDirectory"/> is
/// the sending session's directory, which decides where an answer lands on this side.
/// </summary>
public sealed record SendOptions(bool Leave = false, string? Project = null, string? FromDirectory = null);

public sealed record DeviceView(string Name, string DeviceId, string Status, bool? Online, string[] Hints);

public sealed record ContactView(
    string Handle,
    string PersonId,
    string Fingerprint,
    string Status,
    string InboundMode,
    string? AutoScope,
    bool ReadReceipts,
    int Pending,
    DateTimeOffset? AcceptedAt,
    DeviceView[] Devices);

/// <summary>Something you sent, as far as this device knows: queued, delivered, read, or expired.</summary>
public sealed record SentSummary(
    string Id,
    string State,
    string Origin,
    DateTimeOffset SentAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? ReadAt,
    DateTimeOffset? ExpiresAt);

public sealed record OutboxView(
    string Id,
    string Kind,
    string To,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    int Attempts,
    string Preview);

public sealed record InboxSummary(
    string Id,
    string From,
    string FromDevice,
    string State,
    string Preview,
    DateTimeOffset ReceivedAt,
    string? ReplyTo,
    string Origin,
    string? Note = null,
    string? ReplyState = null,
    string Kind = "person",
    string? Project = null,
    string? Title = null,
    string? Entity = null,
    string? Url = null,
    int Events = 0);

/// <summary>What <c>inbox_list</c> shows a session (spec §7.6): its messages, and a count of what is parked in other projects.</summary>
public sealed record InboxListing(InboxSummary[] Messages, ProjectCount[] Elsewhere);

public sealed record ProjectCount(string Project, int Parked, string[] From);

/// <summary>A registered project, as the session that registered it sees it.</summary>
public sealed record ProjectView(string Name, string Root);

public sealed record InboxOpened(
    string Id,
    string From,
    string FromDevice,
    string FromPerson,
    string State,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? SentAt,
    string? Thread,
    string? ReplyTo,
    string Origin,
    int Hop,
    string Body,
    string? Note = null,
    string? Draft = null,
    SentSummary[]? YourReplies = null,
    string Kind = "person",
    string? Project = null,
    string? Title = null,
    string? Entity = null,
    string? Url = null,
    string? Source = null,
    SourceEventView[]? Events = null);

/// <summary>One line of a source item's history (spec §10.3), as <c>inbox_open</c> shows it. Everything but the time and type came from the source.</summary>
public sealed record SourceEventView(DateTimeOffset At, string Type, string Actor, string Summary);

/// <summary>
/// One subscription with its health (the <c>sources</c> tool, spec §9.2). It never carries a token. <c>FailingSince</c> is when
/// the errors that are still going on began (spec §10.6).
/// </summary>
public sealed record SourceView(
    string Project,
    string Account,
    string Type,
    string Selector,
    string[] Events,
    string Mode,
    string Status,
    int Parked,
    DateTimeOffset? SeenUpTo,
    DateTimeOffset? NextPollAt,
    string? LastError,
    string? FileError,
    bool Stream = false,
    DateTimeOffset? FailingSince = null);

/// <summary>
/// What dismissing a message did (spec §9.2). A source item with <c>Unseen</c> events, ones that came in after the newest it
/// was shown with, is not dismissed: a dismissal covers what was seen, never what came after it (spec §10.3).
/// </summary>
public sealed record DismissResult(string Status, int Unseen = 0);

public static class DismissStatus
{
    public const string Dismissed = "dismissed";
    public const string NotFound = "not_found";
    public const string Unseen = "unseen";
}

/// <summary>
/// A third-party account as <c>rtfc account list</c> shows it: whose token, where, and whether the token file is there.
/// <c>Stream</c> marks a feed whose command keeps running.
/// </summary>
public sealed record AccountView(string Name, string Type, string BaseUrl, string Login, string? AccountId, DateTimeOffset CreatedAt, int Subscriptions, bool HasToken, bool Stream = false);

public sealed record InviteResult(string Token, DateTimeOffset ExpiresAt, string[] Hints);

public static class AcceptStatus
{
    public const string Accepted = "accepted";
    public const string NobodyHome = "nobody_home";
    public const string Invalid = "invalid";
    public const string Rejected = "rejected";
    public const string AlreadyContact = "already_contact";
    public const string Blocked = "blocked";
    public const string Failed = "failed";
}

public sealed record AcceptResult(
    string Status,
    string? Handle = null,
    string? PersonId = null,
    string? Fingerprint = null,
    string? Reason = null);

public sealed record StatusGlobal(int Parked, string[] From, int Pending = 0, string[]? Attention = null);

/// <summary>
/// One project's line in <c>status.json</c>: messages addressed to it (spec §7.6) and, from Phase 8, its source items.
/// <c>PushesNotShown</c> is true while a session open there does not show rtfc's pushes (spec §7.3). <c>Feeds</c> counts
/// items from feed sources (spec §10.1). <c>Failing</c> names the accounts of its sources that have failed long enough for
/// the user to be told (spec §10.6), <c>HeldBack</c> those of its <c>session</c>-mode subscriptions with items waiting for the
/// hourly cap (spec §10.4). <c>Attention</c> holds opaque per-item/warning tokens so hooks can detect genuinely new arrivals
/// without re-announcing already-seen items when counts drop.
/// </summary>
public sealed record ProjectStatus(
    string Name, int Parked, string[] From, int Reviews = 0, int Tickets = 0, int PendingSubscriptions = 0, int Pages = 0, bool? PushesNotShown = null, int Feeds = 0,
    string[]? Failing = null, string[]? HeldBack = null, string[]? Attention = null);

/// <summary>The contents of <c>status.json</c> (spec §11). <c>Projects</c> is keyed by the project's normalized root (<see cref="ProjectPaths.Key"/>).</summary>
public sealed record StatusSnapshot(StatusGlobal Global, Dictionary<string, ProjectStatus> Projects, bool Away);

/// <summary>The payload behind <c>rtfc1_</c> (spec §5.1): a fingerprint and hints, never certificates, so it stays short enough to paste.</summary>
public sealed record InviteTokenPayload(int V, string Person, string Handle, string[] Hints, string Nonce, DateTimeOffset ExpiresAt);

public static class ManagementStatus
{
    public const string Ok = "ok";
    public const string NotAContact = "not_a_contact";
    public const string Invalid = "invalid";
}

/// <summary>The outcome of a CLI-only management action (spec §9.3).</summary>
public sealed record ManagementResult(string Status, string? Handle = null, string? Reason = null);

/// <summary>The caps of spec §7.4. Counted from the database, so they survive a daemon restart.</summary>
public sealed record AutoAnswerConfig(
    int PerContactPerHour = 10,
    int GlobalPerHour = 30,
    int InboundPerDevicePerHour = 120,
    int TimeoutSeconds = 180,
    double MaxBudgetUsd = 0.5);

/// <summary>The outbox (spec §7.2) and retention (spec §13), in units people write in config files.</summary>
public sealed record OutboxConfig(int ExpiryHours = 168, int PumpIntervalSeconds = 30, int RetentionDays = 30)
{
    public OutboxSettings ToSettings() => new(TimeSpan.FromHours(ExpiryHours), TimeSpan.FromSeconds(PumpIntervalSeconds), TimeSpan.FromDays(RetentionDays));
}

/// <summary>The same, as the node consumes it.</summary>
public sealed record OutboxSettings(TimeSpan Expiry, TimeSpan PumpInterval, TimeSpan Retention);

/// <summary>
/// Per-device settings in <c>config.json</c>. <c>HeadlessRunner</c> chooses <c>claude</c> (default) or <c>agy</c> for
/// headless auto-answer (spec §7.3, §9.5); <c>ClaudePath</c> and <c>AgyPath</c> default to <c>claude</c> and <c>agy</c> on PATH,
/// and <c>AgyModel</c> optionally pins the model for headless <c>agy</c> runs. <c>AlwaysOn</c> keeps the daemon
/// running with no session open (spec §3.1); <c>rtfc daemon always-on</c> sets it together with the login item. <c>HintHosts</c> is an
/// exact list that replaces auto-detection; <c>ExtraHintHosts</c> and <c>SkipHintHosts</c> are what <c>rtfc hints add</c> and
/// <c>remove</c> change on top of it (spec §8.4).
/// </summary>
public sealed record RtfcConfig(
    int Port, string[]? HintHosts, string? ClaudePath = null, AutoAnswerConfig? AutoAnswer = null, OutboxConfig? Outbox = null, bool? AlwaysOn = null,
    string[]? ExtraHintHosts = null, string[]? SkipHintHosts = null,
    string? HeadlessRunner = null, string? AgyPath = null, string? AgyModel = null)
{
    public static RtfcConfig Default => new(Net.TcpTransport.DefaultPort, null);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SendResult))]
[JsonSerializable(typeof(ContactView))]
[JsonSerializable(typeof(ContactView[]))]
[JsonSerializable(typeof(InboxSummary))]
[JsonSerializable(typeof(InboxSummary[]))]
[JsonSerializable(typeof(InboxListing))]
[JsonSerializable(typeof(InboxOpened))]
[JsonSerializable(typeof(OutboxView[]))]
[JsonSerializable(typeof(InviteResult))]
[JsonSerializable(typeof(AcceptResult))]
[JsonSerializable(typeof(ManagementResult))]
[JsonSerializable(typeof(StatusSnapshot))]
[JsonSerializable(typeof(SourceView[]))]
[JsonSerializable(typeof(AccountView[]))]
[JsonSerializable(typeof(SessionGate))]
[JsonSerializable(typeof(InviteTokenPayload))]
[JsonSerializable(typeof(RtfcConfig))]
public sealed partial class CoreJson : JsonSerializerContext;
