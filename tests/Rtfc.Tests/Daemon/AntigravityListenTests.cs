using System.Text.Json.Nodes;
using Rtfc.Cli;
using Rtfc.Core;
using Rtfc.Daemon;
using Rtfc.Identity;

namespace Rtfc.Tests.Daemon;

public class AntigravityListenTests
{
    private const string ConvA = "85221dc1-6966-44b4-99fd-f4556a7e62fa";
    private const string ConvB = "11111111-2222-3333-4444-555555555555";
    private const string ConvC = "22222222-3333-4444-5555-666666666666";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Listener_delivers_large_push_off_argv_via_pre_invocation_claims_gate_and_auto_command_targets_it()
    {
        using var alexHome = new TempHome();
        using var sashaHome = new TempHome();
        IdentityStore.Create(alexHome.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        IdentityStore.Create(sashaHome.Home, "sasha", "laptop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(alexHome.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        ConfigFile.Save(sashaHome.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));

        using var stopDaemons = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var alexDaemon = Task.Run(() => DaemonHost.RunAsync(alexHome.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), stopDaemons.Token), Ct);
        var sashaDaemon = Task.Run(() => DaemonHost.RunAsync(sashaHome.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), stopDaemons.Token), Ct);

        using var alexClient = new DaemonClient(alexHome.Home);
        using var sashaClient = new DaemonClient(sashaHome.Home);
        await WaitForStatusAsync(alexClient, alexDaemon);
        await WaitForStatusAsync(sashaClient, sashaDaemon);

        try
        {
            var invite = await alexClient.InviteAsync(Ct);
            Assert.Equal(AcceptStatus.Accepted, (await sashaClient.AcceptAsync(invite.Token, Ct)).Status);

            var projectDir = Directory.CreateDirectory(Path.Combine(alexHome.Home.Root, "payments-api")).FullName;
            Directory.CreateDirectory(Path.Combine(projectDir, ".git"));

            var delivered = new TaskCompletionSource<(string ConversationId, string WakeupArg, SessionGate? GateAtDelivery)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stopListener = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var listenOut = new StringWriter();
            var listenErr = new StringWriter();
            var listener = new AntigravityListener(
                alexHome.Home,
                listenOut,
                listenErr,
                directory: projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvA : null,
                deliver: (convId, content, _) =>
                {
                    // Gate MUST already be Pending (and unclaimed) on disk before agentapi is invoked.
                    var gateOnDisk = SessionGates.Read(alexHome.Home, convId);
                    delivered.TrySetResult((convId, content, gateOnDisk));
                    return Task.FromResult<(bool, string?)>((true, null));
                },
                leaseRetry: TimeSpan.FromMilliseconds(100));

            var listenTask = Task.Run(() => listener.RunAsync(stopListener.Token), Ct);
            await WaitUntilAsync(async () => (await alexClient.OpenSessionsAsync(Ct)).Any(s => s.Session == ConvA), "listener session registered");

            var sessions = await alexClient.OpenSessionsAsync(Ct);
            Assert.Single(sessions);
            Assert.Equal(new OpenSessionView(ConvA, "payments-api", SessionClient.Antigravity), sessions[0]);

            // Run `rtfc auto sasha session` with NO CLAUDE_CODE_SESSION_ID and NO --session: auto-targets the single Antigravity listener.
            var prevClaudeSession = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");
            Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", null);
            try
            {
                var autoOut = new StringWriter();
                var autoErr = new StringWriter();
                var code = await Commands.AutoAsync(new CommandContext(alexHome.Home, autoOut, autoErr, Ct), ["sasha", "session"]);
                Assert.Equal(0, code);
                Assert.Contains($"Antigravity session {ConvA} (payments-api)", autoOut.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", prevClaudeSession);
            }

            // Sasha sends a 45 KB message (> Windows's 32,767-char argv limit) -> off-argv delivery keeps wakeup short & content-free!
            var largeBody = "Please check RetryPolicy.cs: " + new string('x', 45_000);
            var sent = await sashaClient.SendAsync("alex", largeBody, leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sent.Status);

            var push = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(ConvA, push.ConversationId);
            Assert.NotNull(push.GateAtDelivery);
            Assert.Equal((sent.MessageId, "sasha", GateState.Pending, false), (push.GateAtDelivery!.Id, push.GateAtDelivery.From, push.GateAtDelivery.State, push.GateAtDelivery.Claimed));
            Assert.True(push.WakeupArg.Length < 120, $"Expected short content-free wakeup notice, got {push.WakeupArg.Length} chars.");
            Assert.Contains(sent.MessageId!, push.WakeupArg);
            Assert.DoesNotContain("RetryPolicy.cs", push.WakeupArg);
            Assert.DoesNotContain("sasha", push.WakeupArg);

            // Antigravity wakes up and runs PreInvocation(0) -> claims gate, notifies daemon PushShown, and injects full 45 KB <rtfc_push> on stdout.
            var preWake = new JsonObject
            {
                ["conversationId"] = ConvA,
                ["hookEventName"] = "PreInvocation",
                ["invocationNum"] = 0,
            };
            var preOut = new StringWriter();
            Assert.Equal(0, EntryPoint.Run(["hook"], preOut, new StringWriter(), alexHome.Home, new StringReader(preWake.ToJsonString())));
            var injected = JsonNode.Parse(preOut.ToString())!["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>();
            Assert.Contains("<rtfc_push ", injected);
            Assert.Contains("ask_question", injected);
            Assert.Contains(largeBody, injected);
            Assert.True(SessionGates.Read(alexHome.Home, ConvA)!.Claimed);

            var openedAfterShown = await alexClient.OpenAsync(sent.MessageId!, Ct);
            Assert.Contains("Antigravity session", openedAfterShown!.Note);

            // User clicks Accept in Antigravity -> PostToolUse hook updates gate and tells daemon.
            var postAccept = new JsonObject
            {
                ["conversationId"] = ConvA,
                ["hookEventName"] = "PostToolUse",
                ["error"] = "",
                ["result"] = "Duration: 1s\nA1: Accept",
                ["toolCall"] = new JsonObject { ["id"] = "tc1", ["name"] = "ask_question", ["args"] = new JsonObject() },
            };
            var hookOut = new StringWriter();
            Assert.Equal(0, EntryPoint.Run(["hook"], hookOut, new StringWriter(), alexHome.Home, new StringReader(postAccept.ToJsonString())));
            Assert.Equal(GateState.Accepted, SessionGates.Read(alexHome.Home, ConvA)!.State);

            var openedAfterAccept = await alexClient.OpenAsync(sent.MessageId!, Ct);
            Assert.Contains("Accepted in your Antigravity session", openedAfterAccept!.Note);

            await stopListener.CancelAsync();
            Assert.Equal(0, await listenTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }
        finally
        {
            await stopDaemons.CancelAsync();
            await Task.WhenAll(alexDaemon, sashaDaemon);
        }
    }

    [Fact]
    public async Task Replacing_listener_exits_cleanly_transient_failure_recovers_and_closed_conversation_stops_listener()
    {
        using var alexHome = new TempHome();
        using var sashaHome = new TempHome();
        IdentityStore.Create(alexHome.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        IdentityStore.Create(sashaHome.Home, "sasha", "laptop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(alexHome.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        ConfigFile.Save(sashaHome.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));

        using var stopDaemons = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var alexDaemon = Task.Run(() => DaemonHost.RunAsync(alexHome.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), stopDaemons.Token), Ct);
        var sashaDaemon = Task.Run(() => DaemonHost.RunAsync(sashaHome.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), stopDaemons.Token), Ct);

        using var alexClient = new DaemonClient(alexHome.Home);
        using var sashaClient = new DaemonClient(sashaHome.Home);
        await WaitForStatusAsync(alexClient, alexDaemon);
        await WaitForStatusAsync(sashaClient, sashaDaemon);

        try
        {
            var invite = await alexClient.InviteAsync(Ct);
            Assert.Equal(AcceptStatus.Accepted, (await sashaClient.AcceptAsync(invite.Token, Ct)).Status);

            var projectDir = Directory.CreateDirectory(Path.Combine(alexHome.Home.Root, "api")).FullName;
            using var stopAll = CancellationTokenSource.CreateLinkedTokenSource(Ct);

            // Start first listener for ConvA, then replace it with a second listener for ConvA -> first exits 0 without ping-ponging.
            var firstErr = new StringWriter();
            var first = new AntigravityListener(
                alexHome.Home, new StringWriter(), firstErr, projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvA : null,
                deliver: (_, _, _) => Task.FromResult<(bool, string?)>((true, null)));
            var firstTask = Task.Run(() => first.RunAsync(stopAll.Token), Ct);
            await WaitUntilAsync(async () => (await alexClient.OpenSessionsAsync(Ct)).Any(s => s.Session == ConvA), "first ConvA registered");

            var replacement = new AntigravityListener(
                alexHome.Home, new StringWriter(), new StringWriter(), projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvA : null,
                deliver: (_, _, _) => Task.FromResult<(bool, string?)>((true, null)));
            var replacementTask = Task.Run(() => replacement.RunAsync(stopAll.Token), Ct);

            Assert.Equal(0, await firstTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.Contains("replaced by a newer listener", firstErr.ToString());

            // Start ConvB listener: first message fails both initial + 1 retry (transient), second message succeeds, then conversation closes.
            var convBAttempts = 0;
            var convBGone = 0;
            var secondDelivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var convBErr = new StringWriter();
            var second = new AntigravityListener(
                alexHome.Home, new StringWriter(), convBErr, projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvB : null,
                deliver: (_, wakeup, _) =>
                {
                    var attempt = Interlocked.Increment(ref convBAttempts);
                    if (attempt <= 2)
                    {
                        return Task.FromResult<(bool, string?)>((false, "temporary rpc timeout"));
                    }

                    secondDelivered.TrySetResult(wakeup);
                    return Task.FromResult<(bool, string?)>((true, null));
                },
                checkConversation: (_, _) => Task.FromResult(Volatile.Read(ref convBGone) == 1 ? ConversationHealth.Gone : ConversationHealth.Alive),
                deliveryRetryDelay: TimeSpan.FromMilliseconds(20),
                livenessInterval: TimeSpan.FromMilliseconds(50));
            var secondTask = Task.Run(() => second.RunAsync(stopAll.Token), Ct);
            await WaitUntilAsync(async () => (await alexClient.OpenSessionsAsync(Ct)).Length == 2, "two sessions registered");

            var prevClaudeSession = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");
            Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", null);
            try
            {
                // Ambiguous without --session when 2 Antigravity sessions are open.
                var errOut = new StringWriter();
                Assert.Equal(1, await Commands.AutoAsync(new CommandContext(alexHome.Home, new StringWriter(), errOut, Ct), ["sasha", "session"]));
                Assert.Contains("2 Antigravity sessions", errOut.ToString());

                // Explicit --session with an unopened id warns clearly that no session is currently listening under that id.
                var unopenedOut = new StringWriter();
                Assert.Equal(0, await Commands.AutoAsync(new CommandContext(alexHome.Home, unopenedOut, new StringWriter(), Ct), ["sasha", "session", "--session", "unopened-session-999"]));
                Assert.Contains("no session with id unopened-session-999 is currently listening", unopenedOut.ToString());

                // Explicit --session matching an open Antigravity session reports the Antigravity host and project.
                var openOut = new StringWriter();
                Assert.Equal(0, await Commands.AutoAsync(new CommandContext(alexHome.Home, openOut, new StringWriter(), Ct), ["sasha", "session", "--session", ConvB]));
                Assert.Contains($"Antigravity session {ConvB} (api)", openOut.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", prevClaudeSession);
            }

            // Message 1 fails twice (initial + retry): gate and queued push file are cleaned up, note records failure, and listener STAYS ALIVE.
            var sent1 = await sashaClient.SendAsync("alex", "hello ConvB 1", leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sent1.Status);
            await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref convBAttempts) == 2), "initial + 1 retry attempted");
            await WaitUntilAsync(async () =>
            {
                var msg = await alexClient.OpenAsync(sent1.MessageId!, Ct);
                return msg?.Note?.Contains("temporary rpc timeout", StringComparison.Ordinal) == true;
            }, "transient failure note recorded");
            Assert.False(secondTask.IsCompleted);
            Assert.Null(SessionGates.Read(alexHome.Home, ConvB));
            Assert.False(Directory.Exists(Path.Combine(alexHome.Home.PushesDirectory, ConvB)));

            // Message 2 arrives right afterwards and succeeds immediately on the surviving ConvB listener.
            var sentAfterRetry = await sashaClient.SendAsync("alex", "hello ConvB 2", leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sentAfterRetry.Status);
            var recoveredWakeup = await secondDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Contains(sentAfterRetry.MessageId!, recoveredWakeup);

            // Verify ConversationHealth.Gone stops the listener cleanly (exit 0).
            Interlocked.Exchange(ref convBGone, 1);
            Assert.Equal(0, await secondTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.Contains("no longer active (Gone)", convBErr.ToString());

            // A listener whose conversation is gone at delivery time ("trajectory not found") exits 1 immediately without retrying.
            var convCAttempts = 0;
            var third = new AntigravityListener(
                alexHome.Home, new StringWriter(), new StringWriter(), projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvC : null,
                deliver: (_, _, _) =>
                {
                    Interlocked.Increment(ref convCAttempts);
                    return Task.FromResult<(bool, string?)>((false, "rpc error: code = NotFound desc = trajectory not found"));
                });
            var thirdTask = Task.Run(() => third.RunAsync(stopAll.Token), Ct);
            await WaitUntilAsync(async () => (await alexClient.OpenSessionsAsync(Ct)).Any(s => s.Session == ConvC), "ConvC registered");
            await Commands.AutoAsync(new CommandContext(alexHome.Home, new StringWriter(), new StringWriter(), Ct), ["sasha", "session", "--session", ConvC]);

            var sent2 = await sashaClient.SendAsync("alex", "hello ConvC", leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sent2.Status);
            Assert.Equal(1, await thirdTask.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(1, Volatile.Read(ref convCAttempts));
            Assert.Null(SessionGates.Read(alexHome.Home, ConvC));

            await stopAll.CancelAsync();
            await replacementTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
        finally
        {
            await stopDaemons.CancelAsync();
            await Task.WhenAll(alexDaemon, sashaDaemon);
        }
    }

    private static async Task<DaemonStatus> WaitForStatusAsync(DaemonClient client, Task<int> daemon)
    {
        for (var i = 0; i < 100; i++)
        {
            if (daemon.IsCompleted)
            {
                Assert.Fail($"The daemon exited early with {await daemon}.");
            }

            if (await client.TryStatusAsync(Ct) is { } status)
            {
                return status;
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException("The daemon never answered on its socket.");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, string description)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException($"Timed out waiting for: {description}");
    }
}
