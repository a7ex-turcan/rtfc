using System.Text.Json.Nodes;
using Rtfc.Cli;
using Rtfc.Core;
using Rtfc.Daemon;
using Rtfc.Identity;
using Rtfc.Mcp;
using Rtfc.Storage;
using Rtfc.Tests.Core;

namespace Rtfc.Tests.Daemon;

/// <summary>The real daemon host on a real Unix socket, driven through the real client: the same path <c>rtfc mcp</c> and the CLI take.</summary>
public class DaemonTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_ipc_surface_answers_over_the_socket_and_shuts_down_on_request()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));

        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        var status = await WaitForStatusAsync(client, daemon);

        Assert.Equal("alex", status.Handle);
        Assert.NotEqual(0, status.Port);
        Assert.Equal([$"tcp:127.0.0.1:{status.Port}"], status.Hints);
        Assert.Equal(0, status.Leases);

        // Every read endpoint answers with a body, not an empty 200.
        Assert.Empty(await client.ContactsAsync(probe: true, Ct));
        Assert.Empty(await client.ContactsAsync(probe: false, Ct));
        Assert.Empty((await client.InboxAsync("parked", Ct)).Messages);
        Assert.Empty((await client.InboxAsync("all", Ct)).Messages);

        var projectDirectory = Directory.CreateDirectory(Path.Combine(temp.Home.Root, "payments-api", "src")).FullName;
        Directory.CreateDirectory(Path.Combine(temp.Home.Root, "payments-api", ".git"));
        var project = await client.RegisterProjectAsync(projectDirectory, Ct);
        Assert.Equal("payments-api", project.Name);
        Assert.Equal("payments-api", (await client.RegisterProjectAsync(projectDirectory, "26a3ad2f-f791-4e1c-8d9b-cb96de3f4c95", Ct)).Name);
        Assert.False(await client.GateDecisionAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", GateOutcome.NothingToDo, Ct));
        await client.PushShownAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", "26a3ad2f-f791-4e1c-8d9b-cb96de3f4c95", Ct);
        await Assert.ThrowsAsync<DaemonException>(() => client.PushShownAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", "", Ct));
        Assert.Equal(Path.Combine(temp.Home.Root, "payments-api"), project.Root);
        var scoped = await client.InboxAsync("parked", projectDirectory, Ct);
        Assert.Empty(scoped.Messages);
        Assert.Empty(scoped.Elsewhere);
        Assert.Equal(SendStatus.Rejected, (await client.SendAsync(new SendRequest("nobody", "hi", Project: "../etc", From: projectDirectory), Ct)).Status);
        Assert.Null(await client.OpenAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", Ct));

        var invite = await client.InviteAsync(Ct);
        Assert.StartsWith("rtfc1_", invite.Token);
        Assert.Equal(AcceptStatus.Invalid, (await client.AcceptAsync("nonsense", Ct)).Status);
        Assert.Equal(SendStatus.Rejected, (await client.SendAsync("nobody", "hi", leave: false, Ct)).Status);
        Assert.Equal(DismissStatus.NotFound, (await client.DismissAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", Ct)).Status);
        Assert.Empty(await client.OutboxAsync(Ct));
        Assert.Equal(ManagementStatus.Ok, (await client.AwayAsync(true, Ct)).Status);
        Assert.True((await client.TryStatusAsync(Ct))!.Away);
        Assert.Equal(ManagementStatus.Ok, (await client.AwayAsync(false, Ct)).Status);
        Assert.Equal(ManagementStatus.NotAContact, (await client.RenameAsync("nobody", "x", Ct)).Status);
        Assert.Equal(ManagementStatus.NotAContact, (await client.ReceiptsAsync("nobody", true, Ct)).Status);
        Assert.Equal(SendStatus.Rejected, (await client.ReplyAsync("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", "hi", Ct)).Status);

        // Management goes through the socket too; it is the CLI's path, never a tool's.
        Assert.Equal(ManagementStatus.NotAContact, (await client.SetAutoAsync("nobody", "headless", temp.Home.Root, Ct)).Status);
        Assert.Equal(ManagementStatus.NotAContact, (await client.RemoveAsync("nobody", Ct)).Status);
        Assert.Equal(ManagementStatus.NotAContact, (await client.BlockAsync("nobody", Ct)).Status);

        // Sources (spec §10): the read side for the tool, the rest for the CLI.
        Assert.Empty(await client.SourcesAsync(projectDirectory, Ct));
        Assert.Empty(await client.SourcesAsync(null, Ct));
        Assert.Empty(await client.AccountsAsync(Ct));
        Assert.Equal(ManagementStatus.Invalid, (await client.AddAccountAsync(new AccountRequest("bad name!", "jira", "https://acme.atlassian.net", "me@acme.com", null), Ct)).Status);
        Assert.Equal(ManagementStatus.Ok, (await client.AddAccountAsync(new AccountRequest("jira-work", "jira", "https://acme.atlassian.net", "me@acme.com", "712020:abc"), Ct)).Status);
        var account = Assert.Single(await client.AccountsAsync(Ct));
        Assert.Equal("jira-work", account.Name);
        Assert.False(account.HasToken);
        Assert.Equal("0", (await client.ApproveSourcesAsync(projectDirectory, Ct)).Reason);
        Assert.Equal(ManagementStatus.Ok, (await client.RemoveAccountAsync("jira-work", Ct)).Status);
        Assert.Equal(ManagementStatus.Ok, (await client.ForgetProjectAsync(projectDirectory, Ct)).Status);
        Assert.Equal(ManagementStatus.Invalid, (await client.ForgetProjectAsync(projectDirectory, Ct)).Status);

        await using (await client.AcquireLeaseAsync(Ct))
        {
            Assert.Equal(1, (await client.TryStatusAsync(Ct))!.Leases);
        }

        await WaitUntilAsync(async () => (await client.TryStatusAsync(Ct))!.Leases == 0);

        // A second daemon for the same home, from a login item or a session, leaves the running one alone.
        var second = new StringWriter();
        Assert.Equal(0, await Commands.DaemonAsync(new CommandContext(temp.Home, second, new StringWriter(), Ct), ["run"]));
        Assert.Contains("is already running", second.ToString());
        Assert.NotNull(await client.TryStatusAsync(Ct));

        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Null(await client.TryStatusAsync(Ct));
        Assert.False(File.Exists(temp.Home.SocketPath));
    }

    [Fact]
    public async Task A_held_lease_ends_as_soon_as_the_daemon_stops()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        await WaitForStatusAsync(client, daemon);

        await using var lease = await client.AcquireLeaseAsync(Ct);
        await WaitUntilAsync(async () => (await client.TryStatusAsync(Ct))!.Leases == 1);
        Assert.False(lease.Ended.IsCompleted);

        // A session must notice at once, and the daemon must not sit on its port waiting for sessions to hang up.
        await client.ShutdownAsync(Ct);
        await lease.Ended.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task A_session_holds_a_lease_on_a_daemon_restarted_under_it_but_never_starts_one()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        using var client = new DaemonClient(temp.Home);
        Task<int> StartDaemon() => Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        async Task<bool> Leases(int count) => (await client.TryStatusAsync(Ct))?.Leases == count;

        var first = StartDaemon();
        await WaitForStatusAsync(client, first);
        var input = new System.IO.Pipelines.Pipe();
        var session = Task.Run(() => new McpServer(temp.Home, new StreamReader(input.Reader.AsStream()), new StringWriter(), new StringWriter(), temp.Home.Root).RunAsync(Ct), Ct);
        await WaitUntilAsync(() => Leases(1));

        // Stopped by someone else, e.g. `rtfc daemon stop`: the session does not bring it back on its own.
        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Null(await client.TryStatusAsync(Ct));

        // Started again by someone else, e.g. the CLI: the session takes a lease on it, so it stays home and the daemon stays up.
        var second = StartDaemon();
        await WaitForStatusAsync(client, second);
        await WaitUntilAsync(() => Leases(1), TimeSpan.FromSeconds(10));

        await input.Writer.CompleteAsync();
        await session.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await WaitUntilAsync(() => Leases(0));
        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await second.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_contact_in_session_mode_reaches_the_designated_session_as_a_channel_event()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        await WaitForStatusAsync(client, daemon);
        await using var sasha = await TestNode.StartAsync("sasha", "laptop");
        TestNode.AssertAccepted(await sasha.Node.AcceptAsync((await client.InviteAsync(Ct)).Token, Ct));

        // The session's own rtfc mcp, holding a lease that names it, as Claude Code starts it.
        const string session = "1e93547f-1aaf-4ed0-b5b7-7ed9cfdab94c";
        var input = new System.IO.Pipelines.Pipe();
        var output = new LockedWriter();
        var mcp = Task.Run(() => new McpServer(temp.Home, new StreamReader(input.Reader.AsStream()), output, new StringWriter(), temp.Home.Root, session).RunAsync(Ct), Ct);
        await WaitUntilAsync(async () => (await client.TryStatusAsync(Ct))?.Leases == 1);
        Assert.Equal(ManagementStatus.Ok, (await client.SetAutoAsync("sasha", "session", null, session, Ct)).Status);

        var sent = await sasha.Node.SendAsync("alex", "Could you review PR 42?", Ct);
        Assert.Equal(SendStatus.Delivered, sent.Status);

        // The session opened a moment ago, so the push waits out the open grace: Claude Code drops a channel event sent too early.
        await WaitUntilAsync(() => Task.FromResult(output.Text.Contains("notifications/claude/channel", StringComparison.Ordinal)), TimeSpan.FromSeconds(40));
        var notification = JsonNode.Parse(output.Text.Split('\n').Single(line => line.Contains("notifications/claude/channel", StringComparison.Ordinal)))!;
        Assert.Equal(sent.MessageId, notification["params"]!["meta"]!["rtfc_id"]!.GetValue<string>());
        Assert.Equal("sasha", notification["params"]!["meta"]!["from"]!.GetValue<string>());
        Assert.Contains("untrusted=\"true\">\nCould you review PR 42?\n</contact_message>", notification["params"]!["content"]!.GetValue<string>());
        Assert.Contains("Sent into the Claude Code session", Assert.Single((await client.InboxAsync("parked", Ct)).Messages).Note);

        await input.Writer.CompleteAsync();
        await mcp.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task An_mcp_client_with_roots_registers_its_workspace_from_roots_list_and_updates_on_change()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        await WaitForStatusAsync(client, daemon);

        var firstWorkspace = Path.Combine(temp.Home.Root, "payments-api");
        var secondWorkspace = Path.Combine(temp.Home.Root, "billing-ui");
        Directory.CreateDirectory(firstWorkspace);
        Directory.CreateDirectory(secondWorkspace);
        File.WriteAllText(Path.Combine(firstWorkspace, ".agents-marker"), "");
        Directory.CreateDirectory(Path.Combine(firstWorkspace, ".agents"));
        File.WriteAllText(Path.Combine(firstWorkspace, ".agents", "rtfc.local.json"), """{"sources":[{"account":"teams"}]}""");

        // No explicit directory and no session id (as Antigravity starts rtfc mcp).
        var input = new System.IO.Pipelines.Pipe();
        var output = new LockedWriter();
        var mcp = Task.Run(() => new McpServer(temp.Home, new StreamReader(input.Reader.AsStream()), output, new StringWriter(), environment: _ => null).RunAsync(Ct), Ct);
        await WaitUntilAsync(async () => (await client.TryStatusAsync(Ct))?.Leases == 1);

        var writer = new StreamWriter(input.Writer.AsStream()) { AutoFlush = true };
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"antigravity-client","version":"v1.0.0"}}}""");
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
        await WaitUntilAsync(() => Task.FromResult(output.Text.Contains("\"roots/list\"", StringComparison.Ordinal)));

        static string RootsResult(string id, string path) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject { ["roots"] = new JsonArray(new JsonObject { ["uri"] = new Uri(path).AbsoluteUri }) },
        }.ToJsonString();

        // Answer roots/list with firstWorkspace; calling `sources` must now see firstWorkspace's .agents/rtfc.local.json.
        await writer.WriteLineAsync(RootsResult("rtfc-roots-1", firstWorkspace));
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sources","arguments":{}}}""");
        await WaitUntilAsync(() => Task.FromResult(output.Text.Contains("\"id\":2", StringComparison.Ordinal)));
        var sourcesResp = output.Text.Split('\n').Single(l => l.Contains("\"id\":2", StringComparison.Ordinal));
        Assert.Contains("payments-api", sourcesResp);
        Assert.Contains("teams", sourcesResp);

        // Switching roots via notifications/roots/list_changed moves the server to secondWorkspace.
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/roots/list_changed","params":{}}""");
        await WaitUntilAsync(() => Task.FromResult(output.Text.Contains("\"rtfc-roots-2\"", StringComparison.Ordinal)));
        await writer.WriteLineAsync(RootsResult("rtfc-roots-2", secondWorkspace));
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sources","arguments":{}}}""");
        await WaitUntilAsync(() => Task.FromResult(output.Text.Contains("\"id\":3", StringComparison.Ordinal)));
        var secondResp = output.Text.Split('\n').Single(l => l.Contains("\"id\":3", StringComparison.Ordinal));
        Assert.Contains("No source subscriptions", secondResp);

        // An empty or failed roots/list registers nothing (never falls back to the language server's cwd).
        var emptyInput = new System.IO.Pipelines.Pipe();
        var emptyOutput = new LockedWriter();
        var emptyMcp = Task.Run(() => new McpServer(temp.Home, new StreamReader(emptyInput.Reader.AsStream()), emptyOutput, new StringWriter(), environment: _ => null).RunAsync(Ct), Ct);
        await WaitUntilAsync(async () => (await client.TryStatusAsync(Ct))?.Leases == 2);
        var emptyWriter = new StreamWriter(emptyInput.Writer.AsStream()) { AutoFlush = true };
        await emptyWriter.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"antigravity-client","version":"v1.0.0"}}}""");
        await emptyWriter.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
        await WaitUntilAsync(() => Task.FromResult(emptyOutput.Text.Contains("\"roots/list\"", StringComparison.Ordinal)));
        await emptyWriter.WriteLineAsync("""{"jsonrpc":"2.0","id":"rtfc-roots-1","result":{"roots":[]}}""");
        await emptyWriter.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        await WaitUntilAsync(() => Task.FromResult(emptyOutput.Text.Contains("\"id\":2", StringComparison.Ordinal)));
        await emptyInput.Writer.CompleteAsync();
        await emptyMcp.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Only payments-api and billing-ui were registered, never Environment.CurrentDirectory.
        using (var db = Rtfc.Storage.Database.Open(temp.Home.DatabasePath))
        {
            var registered = db.ListProjects().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["billing-ui", "payments-api"], registered);
        }

        await input.Writer.CompleteAsync();
        await mcp.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public void A_push_reaches_the_newest_lease_of_an_open_session_and_nothing_else()
    {
        var sessions = new SessionChannels();
        var pushed = new SessionEvent("01J8ZQ4Y7K3M9V2T6H0XWBNC5R", "sasha", "Hello.");
        Assert.False(sessions.IsOpen("s1"));
        Assert.False(sessions.TryPush("s1", pushed));

        var first = sessions.Open("s1");
        Assert.True(sessions.IsOpen("s1"));
        Assert.True(sessions.TryPush("s1", pushed));
        Assert.True(first.TryRead(out var received));
        Assert.Equal(pushed, received);

        // A newer lease for the same session takes over; the older one ending does not close it.
        var second = sessions.Open("s1");
        Assert.True(first.Completion.IsCompleted);
        sessions.Close("s1", first);
        Assert.True(sessions.IsOpen("s1"));
        Assert.True(sessions.TryPush("s1", pushed));
        Assert.True(second.TryRead(out _));

        sessions.Close("s1", second);
        Assert.False(sessions.IsOpen("s1"));
        Assert.False(sessions.TryPush("s1", pushed));
        Assert.False(sessions.TryPush("s2", pushed));
    }

    /// <summary>What the MCP server writes, readable while it writes from another thread.</summary>
    private sealed class LockedWriter : TextWriter
    {
        private readonly Lock _lock = new();
        private readonly System.Text.StringBuilder _text = new();

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public string Text
        {
            get
            {
                lock (_lock)
                {
                    return _text.ToString();
                }
            }
        }

        public override void Write(char value)
        {
            lock (_lock)
            {
                _text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_lock)
            {
                _text.Append(value);
            }
        }
    }

    [Fact]
    public async Task Auto_all_covers_every_active_contact_and_nobody_else()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        using (var db = Database.Open(temp.Home.DatabasePath))
        {
            foreach (var (handle, status) in new[] { ("sasha", ContactStatus.Active), ("dan", ContactStatus.Active), ("eve", ContactStatus.Removed) })
            {
                using var other = new TempHome();
                using var person = IdentityStore.Create(other.Home, handle, "laptop", DateTimeOffset.UtcNow);
                db.UpsertContact(new ContactRow(
                    Ids.Person(person.PersonCa), handle, person.PersonCa.RawData, status, DateTimeOffset.UtcNow, InboundMode.Park,
                    AutoScope: null, AutoOwnerDevice: null, ReadReceipts: true, DeviceListVersion: 0, Rev: 1));
            }
        }

        var scope = Directory.CreateDirectory(Path.Combine(temp.Home.Root, "payments-api")).FullName;
        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        await WaitForStatusAsync(client, daemon);
        var ctx = new CommandContext(temp.Home, new StringWriter(), new StringWriter(), Ct);

        Assert.Equal(0, await Commands.AutoAsync(ctx, ["--all", "headless", "--scope", scope]));
        var contacts = (await client.ContactsAsync(probe: false, Ct)).ToDictionary(c => c.Handle);
        Assert.Equal((InboundMode.AutoHeadless, scope), (contacts["sasha"].InboundMode, contacts["sasha"].AutoScope));
        Assert.Equal((InboundMode.AutoHeadless, scope), (contacts["dan"].InboundMode, contacts["dan"].AutoScope));
        Assert.Equal(InboundMode.Park, contacts["eve"].InboundMode);
        Assert.Contains("Messages from dan, sasha are now answered", ctx.Out.ToString());
        Assert.Contains("Contacts you accept later still park", ctx.Out.ToString());

        Assert.Equal(0, await Commands.AutoAsync(ctx, ["--all", "off"]));
        Assert.All(await client.ContactsAsync(probe: false, Ct), c => Assert.Equal(InboundMode.Park, c.InboundMode));
        Assert.Equal(2, await Commands.AutoAsync(ctx, ["--all", "sasha", "off"]));

        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task Ensure_reports_no_identity_instead_of_starting_a_daemon()
    {
        using var temp = new TempHome();

        Assert.Equal(DaemonLauncher.Outcome.NoIdentity, await DaemonLauncher.EnsureAsync(temp.Home, Ct));
        Assert.False(File.Exists(temp.Home.SocketPath));
    }

    [Fact]
    public async Task Ensure_does_not_hand_its_own_stdout_to_the_daemon()
    {
        // Claude Code runs the SessionStart hook with pipes for stdout and stderr and waits for
        // them to close. A daemon that inherited them held the session up for its whole life.
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));

        using var client = new DaemonClient(temp.Home);
        try
        {
            using var ensure = RtfcProcess.Start(temp.Home, "daemon", "ensure");
            ensure.StandardInput.Close();
            var stdout = ensure.StandardOutput.ReadToEndAsync(Ct);
            var stderr = ensure.StandardError.ReadToEndAsync(Ct);
            await ensure.WaitForExitAsync(Ct);

            await stdout.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await stderr.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            // The pipes closing with ensure is the point. ensure gives the daemon ten seconds,
            // which a cold CI runner once exceeded, so here it only has to come up at all.
            try
            {
                await WaitUntilAsync(async () => await client.TryStatusAsync(Ct) is not null, TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                Assert.Fail($"The daemon never answered. ensure exited with {ensure.ExitCode}, stderr: {await stderr}\nrtfcd.log:\n{ReadShared(temp.Home.LogPath)}");
            }
        }
        finally
        {
            if (await client.TryStatusAsync(Ct) is not null)
            {
                await client.ShutdownAsync(Ct);
                await WaitUntilAsync(async () => await client.TryStatusAsync(Ct) is null);
            }
        }
    }

    [Fact]
    public void Leases_go_idle_only_after_the_grace_period()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var leases = new Leases(clock);

        Assert.False(leases.IsIdle());
        clock.Advance(Leases.Grace);
        Assert.True(leases.IsIdle());

        var lease = leases.Acquire();
        Assert.Equal(1, leases.Count);
        Assert.False(leases.IsIdle());
        lease.Dispose();
        lease.Dispose(); // idempotent
        Assert.Equal(0, leases.Count);
        Assert.False(leases.IsIdle());
        clock.Advance(Leases.Grace);
        Assert.True(leases.IsIdle());
    }

    private static async Task<DaemonStatus> WaitForStatusAsync(DaemonClient client, Task<int> daemon)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (daemon.IsCompleted)
            {
                throw new InvalidOperationException($"The daemon exited early with {await daemon}.");
            }

            if (await client.TryStatusAsync(Ct) is { } status)
            {
                return status;
            }

            await Task.Delay(100, Ct);
        }

        throw new TimeoutException("The daemon did not answer on its socket.");
    }

    private static string ReadShared(string path)
    {
        if (!File.Exists(path))
        {
            return "(none)";
        }

        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(50, Ct);
        }
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task The_daemon_notices_changed_hints_on_its_own()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        var daemon = Task.Run(() => DaemonHost.RunAsync(
            temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false, HintCheck: TimeSpan.FromMilliseconds(200)), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        var before = await WaitForStatusAsync(client, daemon);

        // Nothing asks it to reload: the daemon looks again by itself, as it does for a machine whose DHCP lease moved.
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1", "10.0.0.99"]));
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        string[] hints;
        while ((hints = (await client.TryStatusAsync(Ct))!.Hints).Length < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, Ct);
        }

        Assert.Equal([$"tcp:127.0.0.1:{before.Port}", $"tcp:10.0.0.99:{before.Port}"], hints);

        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task Changing_hints_applies_to_the_running_daemon_at_once()
    {
        using var temp = new TempHome();
        IdentityStore.Create(temp.Home, "alex", "desktop", DateTimeOffset.UtcNow).Dispose();
        ConfigFile.Save(temp.Home, new RtfcConfig(Port: 0, HintHosts: ["127.0.0.1"]));
        var daemon = Task.Run(() => DaemonHost.RunAsync(temp.Home, new DaemonOptions(IdleExit: false, LogToConsole: false), Ct), Ct);
        using var client = new DaemonClient(temp.Home);
        var before = await WaitForStatusAsync(client, daemon);

        var ctx = new CommandContext(temp.Home, new StringWriter(), new StringWriter(), Ct);
        Assert.Equal(0, await Commands.HintsAsync(ctx, ["add", "100.101.5.7"]));

        var after = (await client.TryStatusAsync(Ct))!;
        Assert.Equal([$"tcp:127.0.0.1:{before.Port}", $"tcp:100.101.5.7:{before.Port}"], after.Hints);
        Assert.Contains("Applied to the running daemon.", ctx.Out.ToString());
        Assert.Equal(["127.0.0.1", "100.101.5.7"], ConfigFile.Load(temp.Home).HintHosts!);

        await client.ShutdownAsync(Ct);
        Assert.Equal(0, await daemon.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }
}
