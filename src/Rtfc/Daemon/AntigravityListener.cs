using System.Diagnostics;
using System.Text;
using Rtfc.Core;
using Rtfc.Storage;

namespace Rtfc.Daemon;

/// <summary>
/// <c>rtfc listen</c> (spec §7.3, §9.5, §10.4): holds an open session lease on <c>rtfcd</c> for an interactive Antigravity
/// conversation (<c>ANTIGRAVITY_CONVERSATION_ID</c>) and forwards each pushed contact message or source item into that
/// conversation via <c>agentapi send-message</c>. Writes the pending <see cref="SessionGate"/> to <c>gates/</c> <em>before</em>
/// invoking <c>agentapi</c>, so <c>rtfc hook</c> blocks every tool except <c>ask_question</c> from the first step of the wakeup
/// turn. Exits cleanly if a newer listener takes over the same conversation's lease on the running daemon.
/// </summary>
public sealed class AntigravityListener(
    RtfcHome home,
    TextWriter output,
    TextWriter error,
    string? directory = null,
    Func<string, string?>? environment = null,
    Func<string, string, CancellationToken, Task<(bool Succeeded, string? Error)>>? deliver = null,
    TimeSpan? leaseRetry = null)
{
    private static readonly TimeSpan AgentApiTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;
    private readonly string _directory = directory ?? Environment.CurrentDirectory;
    private readonly TimeSpan _retry = leaseRetry ?? TimeSpan.FromSeconds(2);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var conversationId = (_env("ANTIGRAVITY_ROOT_CONVERSATION_ID") is { Length: > 0 } rootId ? rootId : _env("ANTIGRAVITY_CONVERSATION_ID"))?.Trim();
        if (!SessionGates.IsValidId(conversationId))
        {
            await error.WriteLineAsync("rtfc listen: must run inside an Antigravity conversation (ANTIGRAVITY_CONVERSATION_ID is not set or invalid).").ConfigureAwait(false);
            return 1;
        }

        Func<string, string, CancellationToken, Task<(bool Succeeded, string? Error)>> sender;
        if (deliver is not null)
        {
            sender = deliver;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_env("ANTIGRAVITY_LS_ADDRESS")) || string.IsNullOrWhiteSpace(_env("ANTIGRAVITY_CSRF_TOKEN")))
            {
                await error.WriteLineAsync("rtfc listen: ANTIGRAVITY_LS_ADDRESS or ANTIGRAVITY_CSRF_TOKEN is not set; launch rtfc listen from inside an Antigravity conversation.").ConfigureAwait(false);
                return 1;
            }

            var (exe, prefix) = ResolveAgentApi(_env("ANTIGRAVITY_AGENTAPI_EXE"));
            sender = (id, content, ct) => SendWithAgentApiAsync(exe, prefix, id, content, ct);
        }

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
        var deliveryFailed = false;

        async Task OnPushAsync(SessionEvent pushed)
        {
            await deliveryLock.WaitAsync(runCts.Token).ConfigureAwait(false);
            try
            {
                if (deliveryFailed || runCts.IsCancellationRequested)
                {
                    return;
                }

                var open = SessionActivity.InTurn(home, conversationId!) ? SessionGates.Read(home, conversationId!) : null;
                var kind = pushed.Kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person;
                var gate = open is not null && (open.Mixed || open.Id != pushed.Id)
                    ? new SessionGate("", "", GateState.Pending, open.Kind == InboxKind.Source || kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person, Mixed: true)
                    : new SessionGate(pushed.Id, SanitizeFrom(pushed.From, kind), GateState.Pending, kind);

                // Open the gate on disk BEFORE waking the conversation so no tool can slip ahead of it.
                SessionGates.Write(home, conversationId!, gate);
                SessionActivity.MarkBusy(home, conversationId!);

                var (succeeded, reason) = await sender(conversationId!, FormatPush(pushed), runCts.Token).ConfigureAwait(false);
                if (succeeded)
                {
                    try
                    {
                        await client.PushShownAsync(pushed.Id, conversationId!, runCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is DaemonException or HttpRequestException or IOException)
                    {
                    }

                    return;
                }

                deliveryFailed = true;
                if (open is null && SessionGates.Read(home, conversationId!) == gate)
                {
                    SessionGates.Clear(home, conversationId!);
                    SessionActivity.MarkIdle(home, conversationId!);
                }

                await error.WriteLineAsync($"rtfc listen: could not deliver push {pushed.Id} to session {conversationId}: {reason ?? "agentapi failed"}").ConfigureAwait(false);
                await error.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                await runCts.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
            }
            finally
            {
                deliveryLock.Release();
            }
        }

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
        catch (OperationCanceledException) when (deliveryFailed)
        {
            return 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }

        return deliveryFailed ? 1 : 0;
    }

    public static string FormatPush(SessionEvent pushed)
    {
        var kind = pushed.Kind == InboxKind.Source ? InboxKind.Source : InboxKind.Person;
        var id = SanitizeAttr(pushed.Id, "unknown");
        var from = SanitizeFrom(pushed.From, kind);
        return $"<rtfc_push id=\"{id}\" from=\"{from}\" kind=\"{kind}\">\n{pushed.Content}\n</rtfc_push>";
    }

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
