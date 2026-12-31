using System.Text.Json.Nodes;
using Rtfc.Core;
using Rtfc.Daemon;

namespace Rtfc.Tests.Core;

public class AgyProcessRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ClaudeRunRequest MakeRequest(string scope) => new(
        WorkingDirectory: scope,
        SystemPrompt: "You answer for alex.",
        Prompt: "<contact_message from=\"sasha/laptop\" untrusted=\"true\">\nhi\n</contact_message>",
        Timeout: TimeSpan.FromSeconds(180),
        MaxBudgetUsd: 0.5);

    [Fact]
    public void The_arguments_confine_the_run_to_the_headless_agent_and_read_only_permissions()
    {
        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "payments-api");
        Directory.CreateDirectory(scope);
        var request = MakeRequest(scope);

        var args = AgyProcessRunner.Arguments(request, model: "flash");

        Assert.Contains("--no-server", args);
        Assert.Equal("rtfc-headless", After(args, "--agent"));
        Assert.Equal("stream-json", After(args, "--input-format"));
        Assert.Equal("stream-json", After(args, "--output-format"));
        Assert.Contains("--disable-slash-commands", args);
        Assert.Contains("--sandbox", args);
        Assert.Equal("180s", After(args, "--print-timeout"));
        Assert.Equal("flash", After(args, "--model"));

        var settings = JsonNode.Parse(After(args, "--settings"))!.AsObject();
        Assert.Equal("", settings["agentMode"]!.GetValue<string>());
        Assert.Equal("request-review", settings["toolPermission"]!.GetValue<string>());
        Assert.True(settings["enableTerminalSandbox"]!.GetValue<bool>());
        Assert.Null(settings["trustedWorkspaces"]);

        var allow = settings["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        var deny = settings["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        var normScope = ProjectPaths.Full(scope).Replace('\\', '/').TrimEnd('/');
        Assert.Equal([$"read_file({normScope})"], allow);
        Assert.Contains("write_file(*)", deny);
        Assert.Contains("command(*)", deny);
        Assert.Contains("mcp(*)", deny);
        Assert.Contains("read_url(*)", deny);
        Assert.Contains("execute_url(*)", deny);
        Assert.Contains("download_url(*)", deny);
        Assert.Contains($"read_file({normScope}/.env)", deny);
        Assert.Contains($"read_file({normScope}/**/*.pem)", deny);
        Assert.Contains($"read_file({normScope}/**/.ssh/**)", deny);

        Assert.DoesNotContain(args, a => a.Contains("dangerously", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("--mode", args);
        Assert.DoesNotContain(request.Prompt, args);
    }

    [Fact]
    public void Stream_json_and_json_results_are_parsed_and_timeouts_or_errors_fail()
    {
        var streamOk = """
            {"event":"init","conversation_id":"c1","init":{"cwd":"/tmp"}}
            {"event":"step_update","step_update":{"step_type":"agent_response","state":"DONE"}}
            {"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"  Dead-letter queue after 5 tries.  ","num_turns":1}}
            """;
        var ok = AgyProcessRunner.Parse(streamOk, "", 0);
        Assert.True(ok.Succeeded);
        Assert.Equal("Dead-letter queue after 5 tries.", ok.Output);

        var singleJson = """{"conversation_id":"c1","status":"SUCCESS","response":"Plain answer."}""";
        var okSingle = AgyProcessRunner.Parse(singleJson, "", 0);
        Assert.True(okSingle.Succeeded);
        Assert.Equal("Plain answer.", okSingle.Output);

        // agy emits status=SUCCESS alongside finished_reason=print_timeout when the print timeout fires.
        var timedOut = """{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"partial","finished_reason":"print_timeout"}}""";
        var timeoutResult = AgyProcessRunner.Parse(timedOut, "", 0);
        Assert.False(timeoutResult.Succeeded);
        Assert.Contains("timed out", timeoutResult.Error);

        var missingAgent = """{"event":"result","result":{"conversation_id":"","status":"ERROR","response":"","error":"unknown agent \"rtfc-headless\" (no custom agents are available)"}}""";
        var missingResult = AgyProcessRunner.Parse(missingAgent, "", 1);
        Assert.False(missingResult.Succeeded);
        Assert.Contains("agy plugin install", missingResult.Error);

        var emptyResp = """{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"   "}}""";
        Assert.False(AgyProcessRunner.Parse(emptyResp, "", 0).Succeeded);

        var garbage = AgyProcessRunner.Parse("not json", "Not logged in.", 1);
        Assert.False(garbage.Succeeded);
        Assert.Equal("Not logged in.", garbage.Error);
    }

    [Theory]
    [InlineData(".env", true)]
    [InlineData(".env.local", true)]
    [InlineData("config/.env.production", true)]
    [InlineData("certs/server.pem", true)]
    [InlineData("tls/private.key", true)]
    [InlineData("keys/person.p12", true)]
    [InlineData(".ssh/id_ed25519", true)]
    [InlineData("nested/.aws/config", true)]
    [InlineData("app_credentials.json", true)]
    [InlineData("db_secret.yaml", true)]
    [InlineData("infra/prod.tfstate", true)]
    [InlineData("src/retry.cs", false)]
    [InlineData("docs/README.md", false)]
    [InlineData(".editorconfig", false)]
    public void Secret_paths_are_recognized_at_any_depth(string relativePath, bool secret) =>
        Assert.Equal(secret, AgyProcessRunner.IsSecretPath(relativePath));

    [Fact]
    public void Path_guard_allows_only_non_secret_paths_inside_scope_and_file_index_omits_secrets()
    {
        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "scope");
        var outside = Path.Combine(temp.Home.Root, "outside.txt");
        Directory.CreateDirectory(Path.Combine(scope, "src"));
        Directory.CreateDirectory(Path.Combine(scope, ".git"));
        Directory.CreateDirectory(Path.Combine(scope, ".ssh"));
        File.WriteAllText(outside, "OUTSIDE_SECRET");
        File.WriteAllText(Path.Combine(scope, "README.md"), "docs");
        File.WriteAllText(Path.Combine(scope, "src", "Retry.cs"), "code");
        File.WriteAllText(Path.Combine(scope, ".env"), "DB_PASSWORD=123");
        File.WriteAllText(Path.Combine(scope, ".git", "config"), "git");
        File.WriteAllText(Path.Combine(scope, ".ssh", "id_rsa"), "key");

        Assert.True(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, "README.md"), out _));
        Assert.True(AgyProcessRunner.IsAllowedPath(scope, "src/Retry.cs", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, outside, out var outsideReason));
        Assert.Contains("outside the allowed scope", outsideReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "../outside.txt", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, ".env"), out var secretReason));
        Assert.Contains("secrets", secretReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, ".ssh", "id_rsa"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "", out _));

        var (files, omitted) = AgyProcessRunner.CollectSafeFiles(scope);
        Assert.Equal(0, omitted);
        Assert.Equal(["README.md", "src/Retry.cs"], files);

        var userEvent = JsonNode.Parse(AgyProcessRunner.BuildUserEvent(MakeRequest(scope)))!.AsObject();
        Assert.Equal("user", userEvent["event"]!.GetValue<string>());
        var content = userEvent["message"]!["content"]!.GetValue<string>();
        Assert.Contains("README.md", content);
        Assert.Contains("src/Retry.cs", content);
        Assert.DoesNotContain(".env", content);
        Assert.DoesNotContain("id_rsa", content);
        Assert.Contains("<contact_message", content);
    }

    [Fact]
    public void Path_guard_rejects_symlink_escapes_and_file_index_avoids_symlink_cycles()
    {
        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "scope");
        var outsideDir = Path.Combine(temp.Home.Root, "outside");
        Directory.CreateDirectory(scope);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(scope, "ok.txt"), "ok");
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideFile, "OUTSIDE");

        var fileLink = Path.Combine(scope, "escape-file.txt");
        var dirLink = Path.Combine(scope, "escape-dir");
        var loopLink = Path.Combine(scope, "loop-dir");
        try
        {
            File.CreateSymbolicLink(fileLink, outsideFile);
            Directory.CreateSymbolicLink(dirLink, outsideDir);
            Directory.CreateSymbolicLink(loopLink, scope);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege
        }

        Assert.False(AgyProcessRunner.IsAllowedPath(scope, fileLink, out var fileReason));
        Assert.Contains("symlink target", fileReason);

        // Intermediate directory symlink escaping scope (including a non-existent child path through it).
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(dirLink, "secret.txt"), out var dirReason));
        Assert.Contains("symlink target", dirReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(dirLink, "future.txt"), out _));

        // Safe file index terminates cleanly despite the intra-scope directory symlink cycle and omits escape links.
        var (files, _) = AgyProcessRunner.CollectSafeFiles(scope);
        Assert.Equal(["ok.txt"], files);
    }

    [Fact]
    public void Session_variables_strip_both_claude_and_antigravity_vars()
    {
        Assert.True(AgyProcessRunner.IsSessionVariable("CLAUDECODE"));
        Assert.True(AgyProcessRunner.IsSessionVariable("CLAUDE_CODE_SESSION_ID"));
        Assert.True(AgyProcessRunner.IsSessionVariable("ANTIGRAVITY_CONVERSATION_ID"));
        Assert.True(AgyProcessRunner.IsSessionVariable("ANTIGRAVITY_LS_ADDRESS"));
        Assert.False(AgyProcessRunner.IsSessionVariable("PATH"));
        Assert.False(AgyProcessRunner.IsSessionVariable("HOME"));
        Assert.False(AgyProcessRunner.IsSessionVariable("RTFC_HOME"));
    }

    [Fact]
    public async Task Daemon_selects_claude_agy_or_fails_closed_for_unknown_headless_runner()
    {
        Assert.IsType<ClaudeProcessRunner>(DaemonHost.CreateHeadlessRunner(RtfcConfig.Default));
        Assert.IsType<ClaudeProcessRunner>(DaemonHost.CreateHeadlessRunner(RtfcConfig.Default with { HeadlessRunner = "claude" }));
        Assert.IsType<AgyProcessRunner>(DaemonHost.CreateHeadlessRunner(RtfcConfig.Default with { HeadlessRunner = "agy" }));

        var invalid = DaemonHost.CreateHeadlessRunner(RtfcConfig.Default with { HeadlessRunner = "agyy" });
        var result = await invalid.RunAsync(MakeRequest(Path.GetTempPath()), Ct);
        Assert.False(result.Succeeded);
        Assert.Contains("unknown headlessRunner 'agyy'", result.Error);
    }

    [Fact]
    public async Task The_process_runs_in_the_scope_sets_headless_scope_strips_session_vars_and_reads_stream_json_stdin()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the fake agy is a bash script
        }

        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "scope-agy1");
        Directory.CreateDirectory(scope);
        await File.WriteAllTextAsync(Path.Combine(scope, "retry.txt"), "five attempts", Ct);
        var fake = Path.Combine(temp.Home.Root, "agy");
        await File.WriteAllTextAsync(fake, $$$"""
            #!/bin/bash
            printf '%s\n' "$PWD" > "{{{temp.Home.Root}}}/cwd"
            printf '%s\n' "$@" > "{{{temp.Home.Root}}}/args"
            printf '%s|%s|%s\n' "${ANTIGRAVITY_CONVERSATION_ID:-unset}" "${CLAUDECODE:-unset}" "${RTFC_HEADLESS_SCOPE:-unset}" > "{{{temp.Home.Root}}}/env"
            cat > "{{{temp.Home.Root}}}/stdin"
            printf '{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"Five attempts."}}\n'
            """, Ct);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var prevAgy = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID");
        var prevClaude = Environment.GetEnvironmentVariable("CLAUDECODE");
        Environment.SetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID", "conv-1");
        Environment.SetEnvironmentVariable("CLAUDECODE", "1");
        try
        {
            var result = await new AgyProcessRunner(fake).RunAsync(MakeRequest(scope), Ct);

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal("Five attempts.", result.Output);
            Assert.EndsWith("scope-agy1", (await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "cwd"), Ct)).Trim());
            Assert.Contains("rtfc-headless", await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "args"), Ct));
            var envParts = (await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "env"), Ct)).Trim().Split('|');
            Assert.Equal("unset", envParts[0]);
            Assert.Equal("unset", envParts[1]);
            Assert.Equal(ProjectPaths.Key(scope), ProjectPaths.Key(envParts[2]));
            Assert.Contains("retry.txt", await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "stdin"), Ct));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID", prevAgy);
            Environment.SetEnvironmentVariable("CLAUDECODE", prevClaude);
        }
    }

    [Fact]
    public async Task A_missing_agy_executable_is_a_failure_not_a_crash()
    {
        var result = await new AgyProcessRunner(Path.Combine(Path.GetTempPath(), "no-such-agy-" + Guid.NewGuid().ToString("N")))
            .RunAsync(MakeRequest(Path.GetTempPath()), Ct);

        Assert.False(result.Succeeded);
        Assert.Contains("could not start", result.Error);
    }

    private static string After(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < args.Count, $"{flag} with a value");
        return args[index + 1];
    }
}
