using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rtfc.Core;
using Rtfc.Storage;

namespace Rtfc.Daemon;

public enum ConversationHealth { Alive, Gone, Unreachable }

/// <summary>
/// <c>rtfc listen</c> (spec §7.3, §9.5, §10.4): holds an open session lease on <c>rtfcd</c> for an interactive Antigravity
/// conversation (<c>ANTIGRAVITY_CONVERSATION_ID</c>). Queues each pushed message or source item privately under
/// <c>pushes/&lt;conversationId&gt;/</c> (<c>0700</c>/<c>0600</c>), writes an unclaimed pending <see cref="SessionGate"/> to
/// <c>gates/</c>, and sends only a short content-free wakeup notice via <c>agentapi send-message</c>; <c>rtfc hook</c>'s
/// <c>PreInvocation</c> then claims the gate for the wakeup turn and injects the full payload over <c>stdout</c>, keeping
/// message and source text off process command lines and immune to Windows's 32,767-character command-line limit.
/// </summary>
public sealed class AntigravityListener(
    RtfcHome home,
    TextWriter output,
    TextWriter error,
    string? directory = null,
    Func<string, string?>? environment = null,
    Func<string, string, CancellationToken, Task<(bool Succeeded, string? Error)>>? deliver = null,
    Func<string, CancellationToken, Task<ConversationHealth>>? checkConversation = null,
    TimeSpan? leaseRetry = null,
    TimeSpan? deliveryRetryDelay = null,
    TimeSpan? livenessInterval = null)
{
    private const int MaxConsecutiveFailures = 3;
    private static readonly TimeSpan AgentApiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;
    private readonly string _directory = directory ?? Environment.CurrentDirectory;
    private readonly TimeSpan _retry = leaseRetry ?? TimeSpan.FromSeconds(2);
    private readonly TimeSpan _deliveryRetry = deliveryRetryDelay ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan _liveness = livenessInterval ?? TimeSpan.FromSeconds(60);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var conversationId = (_env("ANTIGRAVITY_ROOT_CONVERSATION_ID") is { Length: > 0 } rootId ? rootId : _env("ANTIGRAVITY_CONVERSATION_ID"))?.Trim();
        if (!SessionGates.IsValidId(conversationId))
        {
            await error.WriteLineAsync("rtfc listen: must run inside an Antigravity conversation (ANTIGRAVITY_CONVERSATION_ID is not set or invalid).").ConfigureAwait(false);
            return 1;
        }

        Func<string, string, CancellationToken, Task<(bool Succeeded, string? Error)>> sender;
        Func<string, CancellationToken, Task<ConversationHealth>>? healthChecker = checkConversation;
        HttpClient? lsHttp = null;
        if (deliver is not null)
        {
            sender = deliver;
        }
        else
        {
            var lsAddress = _env("ANTIGRAVITY_LS_ADDRESS");
            var csrfToken = _env("ANTIGRAVITY_CSRF_TOKEN");
            if (string.IsNullOrWhiteSpace(lsAddress) || string.IsNullOrWhiteSpace(csrfToken))
            {
                await error.WriteLineAsync("rtfc listen: ANTIGRAVITY_LS_ADDRESS or ANTIGRAVITY_CSRF_TOKEN is not set; launch rtfc listen from inside an Antigravity conversation.").ConfigureAwait(false);
                return 1;
            }

            var (exe, prefix) = ResolveAgentApi(_env("ANTIGRAVITY_AGENTAPI_EXE"));
            sender = (id, content, ct) => SendWithAgentApiAsync(exe, prefix, id, content, ct);
            if (healthChecker is null)
            {
                lsHttp = new HttpClient { Timeout = MetadataTimeout };
                healthChecker = (id, ct) => CheckConversationServiceAsync(lsHttp, lsAddress, csrfToken, id, ct);
            }
        }

        try
        {
            var outcome = await DaemonLauncher.EnsureAsync(home, cancellationToken).ConfigureAwait(false);
            if (outcome is not (DaemonLauncher.Outcome.AlreadyRunning or DaemonLauncher.Outcome.Started))
            {
                await error.WriteLineAsync($"rtfc listen: rtfcd is not running and could not be started ({outcome}). {DaemonLauncher.Diagnose(home)}").ConfigureAwait(false);
                return 1;
            }

            using var client = new DaemonClient(home);
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var deliveryLock = new SemaphoreSlim(1, 1);
            var announced = false;
            var fatalDelivery = false;
            var conversationClosed = false;
            var consecutiveFailures = 0;

            async Task OnPushAsync(SessionEvent pushed)
            {
                await deliveryLock.WaitAsync(runCts.Token).ConfigureAwait(false);
                try
                {
                    if (fatalDelivery || conversationClosed || runCts.IsCancellationRequested)
                    {
                        return;
                    }

                    var now = DateTimeOffset.UtcNow;
                    var existing = SessionGates.Read(home, conversationId!);
                    var activeExisting = existing is not null
                        && (SessionActivity.InTurn(home, conversationId!) || SessionGates.IsFreshUnclaimed(existing, now))
                            ? existing
                            : null;
                    var kind = pushed.Kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person;
                    var gate = activeExisting is not null && (activeExisting.Mixed || activeExisting.Id != pushed.Id)
                        ? new SessionGate("", "", GateState.Pending, activeExisting.Kind == InboxKind.Source || kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person, Mixed: true, Claimed: false, WrittenAtTicks: now.UtcTicks)
                        : new SessionGate(pushed.Id, SanitizeFrom(pushed.From, kind), GateState.Pending, kind, Claimed: false, WrittenAtTicks: now.UtcTicks);

                    // Write full content to private 0600 file and open unclaimed gate BEFORE invoking agentapi with a short content-free notice.
                    var queuedPath = AntigravityPushes.Enqueue(home, conversationId!, pushed.Id, FormatPush(pushed));
                    SessionGates.Write(home, conversationId!, gate);
                    var wakeup = WakeupNotice(pushed);

                    var (succeeded, reason) = await sender(conversationId!, wakeup, runCts.Token).ConfigureAwait(false);
                    if (!succeeded && !IsConversationGone(reason))
                    {
                        await Task.Delay(_deliveryRetry, runCts.Token).ConfigureAwait(false);
                        (succeeded, reason) = await sender(conversationId!, wakeup, runCts.Token).ConfigureAwait(false);
                    }

                    if (succeeded)
                    {
                        consecutiveFailures = 0;
                        return;
                    }

                    // Delivery failed: remove queued payload, restore gate if untouched, and give the item's attempt back in rtfcd.
                    AntigravityPushes.RemoveFile(queuedPath);
                    if (activeExisting is null && SessionGates.Read(home, conversationId!) == gate)
                    {
                        SessionGates.Clear(home, conversationId!);
                    }
                    else if (activeExisting is not null && SessionGates.Read(home, conversationId!) == gate)
                    {
                        SessionGates.Write(home, conversationId!, activeExisting);
                    }

                    try
                    {
                        await client.PushUnshownAsync(pushed.Id, conversationId!, reason ?? "agentapi failed", runCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is DaemonException or HttpRequestException or IOException)
                    {
                    }

                    consecutiveFailures++;
                    await error.WriteLineAsync($"rtfc listen: could not deliver push {pushed.Id} to session {conversationId}: {reason ?? "agentapi failed"}").ConfigureAwait(false);
                    await error.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                    if (IsConversationGone(reason) || consecutiveFailures >= MaxConsecutiveFailures)
                    {
                        fatalDelivery = true;
                        await runCts.CancelAsync().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                {
                }
                finally
                {
                    deliveryLock.Release();
                }
            }

            Task? watchdog = healthChecker is null
                ? null
                : Task.Run(async () =>
                {
                    var unreachable = 0;
                    try
                    {
                        while (!runCts.Token.IsCancellationRequested)
                        {
                            await Task.Delay(_liveness, runCts.Token).ConfigureAwait(false);
                            var health = await healthChecker(conversationId!, runCts.Token).ConfigureAwait(false);
                            if (health == ConversationHealth.Alive)
                            {
                                unreachable = 0;
                                continue;
                            }

                            if (health == ConversationHealth.Gone || ++unreachable >= 2)
                            {
                                conversationClosed = true;
                                await error.WriteLineAsync($"rtfc listen: conversation {conversationId} is no longer active ({health}); exiting.").ConfigureAwait(false);
                                await error.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                                await runCts.CancelAsync().ConfigureAwait(false);
                                return;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                    {
                    }
                }, CancellationToken.None);

            DaemonLease? lease = null;
            try
            {
                while (!runCts.Token.IsCancellationRequested)
                {
                    var status = await client.TryStatusAsync(runCts.Token).ConfigureAwait(false);
                    if (status is null)
                    {
                        await Task.Delay(_retry, runCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    var daemonPid = status.Pid;
                    try
                    {
                        lease = await client.AcquireLeaseAsync(conversationId!, OnPushAsync, runCts.Token).ConfigureAwait(false);
                        var project = await client.RegisterProjectAsync(_directory, conversationId, SessionClient.Antigravity, runCts.Token).ConfigureAwait(false);
                        if (!announced)
                        {
                            announced = true;
                            await output.WriteLineAsync($"Listening for rtfc pushes in Antigravity session {conversationId} ({project.Name}).").ConfigureAwait(false);
                            await output.FlushAsync(runCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is DaemonException or HttpRequestException or IOException)
                    {
                        if (lease is not null)
                        {
                            await lease.DisposeAsync().ConfigureAwait(false);
                            lease = null;
                        }

                        await Task.Delay(_retry, runCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    await lease.Ended.WaitAsync(runCts.Token).ConfigureAwait(false);
                    await lease.DisposeAsync().ConfigureAwait(false);
                    lease = null;

                    // If the same daemon PID is still up, a newer listener in this conversation replaced our lease: bow out cleanly.
                    var after = await client.TryStatusAsync(runCts.Token).ConfigureAwait(false);
                    if (after is not null && after.Pid == daemonPid)
                    {
                        await error.WriteLineAsync("rtfc listen: replaced by a newer listener in this session; exiting.").ConfigureAwait(false);
                        return 0;
                    }

                    await Task.Delay(_retry, runCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (fatalDelivery)
            {
                return 1;
            }
            catch (OperationCanceledException) when (conversationClosed || cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            finally
            {
                await runCts.CancelAsync().ConfigureAwait(false);
                if (watchdog is not null)
                {
                    try
                    {
                        await watchdog.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                if (lease is not null)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }

            return fatalDelivery ? 1 : 0;
        }
        finally
        {
            lsHttp?.Dispose();
        }
    }

    /// <summary>Short, content-free wakeup notice passed on <c>agentapi</c>'s command line; carries no message body, handle, or source text.</summary>
    public static string WakeupNotice(SessionEvent pushed) =>
        $"rtfc: an incoming item ({SanitizeAttr(pushed.Id, "item")}) is waiting for your review.";

    public static string FormatPush(SessionEvent pushed)
    {
        var kind = pushed.Kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person;
        var id = SanitizeAttr(pushed.Id, "unknown");
        var from = SanitizeFrom(pushed.From, kind);
        return $"<rtfc_push id=\"{id}\" from=\"{from}\" kind=\"{kind}\">\n{pushed.Content}\n</rtfc_push>";
    }

    public static bool IsConversationGone(string? errorText) =>
        !string.IsNullOrEmpty(errorText)
        && (errorText.Contains("trajectory not found", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("code = NotFound", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("conversation not found", StringComparison.OrdinalIgnoreCase));

    internal static (string Executable, string[] PrefixArgs) ResolveAgentApi(string? agentApiExe)
    {
        if (!string.IsNullOrWhiteSpace(agentApiExe) && File.Exists(agentApiExe))
        {
            var stem = Path.GetFileNameWithoutExtension(agentApiExe);
            return string.Equals(stem, "agy", StringComparison.OrdinalIgnoreCase)
                ? (agentApiExe, ["agentapi", "send-message"])
                : (agentApiExe, ["send-message"]);
        }

        return ("agentapi", ["send-message"]);
    }

    /// <summary>
    /// Checks conversation liveness over Antigravity's documented Connect HTTP+JSON <c>ConversationService/GetConversation</c>
    /// endpoint so a listener exits once its conversation is deleted or archived, or its language server shuts down.
    /// </summary>
    internal static async Task<ConversationHealth> CheckConversationServiceAsync(
        HttpClient http, string lsAddress, string csrfToken, string conversationId, CancellationToken cancellationToken)
    {
        try
        {
            var body = new JsonObject { ["conversationId"] = conversationId }.ToJsonString();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{lsAddress}/product.v1.ConversationService/GetConversation")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("x-antigravity-csrf-token", csrfToken);

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return ConversationHealth.Gone;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return json.Contains("not_found", StringComparison.OrdinalIgnoreCase)
                    ? ConversationHealth.Gone
                    : ConversationHealth.Unreachable;
            }

            if (JsonNode.Parse(json) is JsonObject obj
                && obj["annotations"]?["archived"] is JsonValue archived
                && archived.TryGetValue<bool>(out var isArchived)
                && isArchived)
            {
                return ConversationHealth.Gone;
            }

            return ConversationHealth.Alive;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return cancellationToken.IsCancellationRequested ? ConversationHealth.Alive : ConversationHealth.Unreachable;
        }
    }

    private static async Task<(bool Succeeded, string? Error)> SendWithAgentApiAsync(
        string executable, string[] prefixArgs, string conversationId, string content, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in prefixArgs)
        {
            start.ArgumentList.Add(arg);
        }

        start.ArgumentList.Add(conversationId);
        start.ArgumentList.Add(content);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, $"could not start '{executable}': {ex.Message}");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AgentApiTimeout);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode == 0)
                {
                    return (true, null);
                }

                var err = (await stderr.ConfigureAwait(false)).Trim();
                var outText = (await stdout.ConfigureAwait(false)).Trim();
                var detail = err.Length > 0 ? err : outText.Length > 0 ? outText : $"exit code {process.ExitCode}";
                return (false, detail.Length <= 240 ? detail : detail[..240] + "...");
            }
            catch (OperationCanceledException)
            {
                return (false, cancellationToken.IsCancellationRequested ? "cancelled" : "agentapi timed out");
            }
            finally
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private static string SanitizeFrom(string? raw, string kind)
    {
        var cleaned = SanitizeAttr(raw, "");
        return cleaned.Length > 0 ? cleaned : kind == InboxKind.Source ? "a source" : "a contact";
    }

    private static string SanitizeAttr(string? raw, string fallback)
    {
        var cleaned = new string([.. (raw ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(64)]);
        return cleaned.Length > 0 ? cleaned : fallback;
    }
}
