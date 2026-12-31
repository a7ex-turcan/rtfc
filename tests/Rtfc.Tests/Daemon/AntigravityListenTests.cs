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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Listener_registers_antigravity_session_opens_gate_before_delivering_push_and_auto_command_targets_it()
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

            var delivered = new TaskCompletionSource<(string ConversationId, string Content, SessionGate? GateAtDelivery)>(TaskCreationOptions.RunContinuationsAsynchronously);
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
                    // Gate MUST already be Pending on disk before agentapi is invoked.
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

            // Sasha sends a message -> pushed live to Alex's Antigravity listener!
            var sent = await sashaClient.SendAsync("alex", "Please check RetryPolicy.cs", leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sent.Status);

            var push = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(ConvA, push.ConversationId);
            Assert.NotNull(push.GateAtDelivery);
            Assert.Equal((sent.MessageId, "sasha", GateState.Pending), (push.GateAtDelivery!.Id, push.GateAtDelivery.From, push.GateAtDelivery.State));
            Assert.Contains("<rtfc_push ", push.Content);
            Assert.Contains("ask_question", push.Content);
            Assert.Contains("Please check RetryPolicy.cs", push.Content);

            await WaitUntilAsync(async () =>
            {
                var msg = await alexClient.OpenAsync(sent.MessageId!, Ct);
                return msg?.Note?.Contains("Antigravity session", StringComparison.Ordinal) == true;
            }, "Antigravity sent note recorded");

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
    public async Task Replacing_listener_exits_cleanly_multiple_listeners_require_session_flag_and_failed_delivery_clears_gate()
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

            // Start a listener for ConvB whose agentapi delivery will fail when pushed to.
            var convBErr = new StringWriter();
            var second = new AntigravityListener(
                alexHome.Home, new StringWriter(), convBErr, projectDir,
                environment: name => name == "ANTIGRAVITY_CONVERSATION_ID" ? ConvB : null,
                deliver: (_, _, _) => Task.FromResult<(bool, string?)>((false, "server closed")));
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

                // Explicit --session targets ConvB cleanly.
                Assert.Equal(0, await Commands.AutoAsync(new CommandContext(alexHome.Home, new StringWriter(), new StringWriter(), Ct), ["sasha", "session", "--session", ConvB]));
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", prevClaudeSession);
            }

            // Sending to ConvB triggers failed delivery -> unshown gate is cleared and ConvB listener exits 1, leaving message parked.
            var sent = await sashaClient.SendAsync("alex", "hello ConvB", leave: false, Ct);
            Assert.Equal(SendStatus.Delivered, sent.Status);
            Assert.Equal(1, await secondTask.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Null(SessionGates.Read(alexHome.Home, ConvB));
            Assert.False(SessionActivity.IsBusy(alexHome.Home, ConvB, DateTimeOffset.UtcNow));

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
