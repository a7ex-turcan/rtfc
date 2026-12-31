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
        Assert.Contains($"read_file({normScope}/*.pem)", deny);
        Assert.Contains($"read_file({normScope}/**/*.pem)", deny);
        Assert.Contains($"read_file({normScope}/**/.ssh/**)", deny);
        Assert.Contains($"read_file({normScope}/**/*secret*/**)", deny);
        Assert.Contains($"read_file({normScope}/**/*credentials*/**)", deny);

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
    [InlineData("k8s/secrets/prod.yaml", true)]
    [InlineData("deploy/credentials/db.json", true)]
    [InlineData("infra/prod.tfstate", true)]
    [InlineData("src/retry.cs", false)]
    [InlineData("docs/README.md", false)]
    [InlineData(".editorconfig", false)]
    public void Secret_paths_are_recognized_at_any_depth_including_secret_folders(string relativePath, bool secret) =>
        Assert.Equal(secret, AgyProcessRunner.IsSecretPath(relativePath));

    [Fact]
    public void Path_guard_enforces_canonical_absolute_paths_allowlist_and_fenced_file_listing()
    {
        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "scope");
        var outside = Path.Combine(temp.Home.Root, "outside.txt");
        Directory.CreateDirectory(Path.Combine(scope, "src"));
        Directory.CreateDirectory(Path.Combine(scope, ".git"));
        Directory.CreateDirectory(Path.Combine(scope, ".ssh"));
        Directory.CreateDirectory(Path.Combine(scope, "k8s", "secrets"));
        File.WriteAllText(outside, "OUTSIDE_SECRET");
        var readme = Path.Combine(scope, "README.md");
        var retry = Path.Combine(scope, "src", "Retry.cs");
        var unindexed = Path.Combine(scope, "src", "Extra.cs");
        File.WriteAllText(readme, "docs");
        File.WriteAllText(retry, "code");
        File.WriteAllText(unindexed, "extra");
        File.WriteAllText(Path.Combine(scope, ".env"), "DB_PASSWORD=123");
        File.WriteAllText(Path.Combine(scope, ".git", "config"), "git");
        File.WriteAllText(Path.Combine(scope, ".ssh", "id_rsa"), "key");
        File.WriteAllText(Path.Combine(scope, "k8s", "secrets", "prod.yaml"), "token: abc");
        File.WriteAllText(Path.Combine(scope, "Foo$Bar.txt"), "dollar");
        File.WriteAllText(Path.Combine(scope, "100%.txt"), "percent");

        Assert.True(AgyProcessRunner.IsAllowedPath(scope, readme, out _));
        Assert.True(AgyProcessRunner.IsAllowedPath(scope, retry, out _));

        // Relative, expandable, traversal, directory, non-existent, outside, and secret/secret-folder paths are denied.
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "src/Retry.cs", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "~/.ssh/config", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "file:///etc/passwd", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "$HOME/.netrc", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "%USERPROFILE%\\file.txt", out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, "src", "..", "README.md"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, outside, out var outsideReason));
        Assert.Contains("outside the allowed scope", outsideReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, scope, out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, "src"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, "missing.txt"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, ".env"), out var secretReason));
        Assert.Contains("secrets", secretReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, "k8s", "secrets", "prod.yaml"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, ".ssh", "id_rsa"), out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, "", out _));

        if (OperatingSystem.IsWindows())
        {
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, Path.Combine(scope, ".env::$DATA"), out _));
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, readme + "::$DATA", out _));
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, @"\\?\" + readme, out _));

            // UNC paths (including non-routable hosts) must be denied immediately before any CreateFileW/SMB call.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, @"\\192.0.2.1\share\notes.txt", out var uncReason));
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, @"\\localhost\c$\Windows\win.ini", out _));
            sw.Stop();
            Assert.Contains("UNC", uncReason);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"UNC check took {sw.Elapsed}, suggesting a filesystem open occurred");
        }
        else
        {
            // Automounter-style out-of-scope paths must be rejected lexically without calling realpath.
            Assert.False(AgyProcessRunner.IsAllowedPath(scope, "/net/192.0.2.1/share/notes.txt", out var netReason));
            Assert.Contains("outside the allowed scope", netReason);
        }

        // CollectSafeFiles stops at maxFiles and marks Truncated without scanning further.
        var capped = AgyProcessRunner.CollectSafeFiles(scope, maxFiles: 2, Ct);
        Assert.True(capped.Truncated);
        Assert.Equal(2, capped.Files.Count);

        var fullIndex = AgyProcessRunner.CollectSafeFiles(scope, maxFiles: 50, Ct);
        Assert.False(fullIndex.Truncated);
        // Names containing '$' or '%' are omitted from the listing because the hook rejects expansion characters.
        Assert.Equal(["README.md", "src/Extra.cs", "src/Retry.cs"], fullIndex.Files.Select(f => f.RelativePath).ToArray());

        // Exact allowlist enforces membership and fails closed when unreadable.
        var allowlistPath = Path.Combine(temp.Home.Root, "allow.txt");
        File.WriteAllLines(allowlistPath, [ProjectPaths.Key(fullIndex.Files[0].CanonicalPath)]);
        Assert.True(AgyProcessRunner.IsAllowedPath(scope, readme, allowlistPath, out _));
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, retry, allowlistPath, out var notListed));
        Assert.Contains("allow", notListed, StringComparison.OrdinalIgnoreCase);
        Assert.False(AgyProcessRunner.IsAllowedPath(scope, readme, Path.Combine(temp.Home.Root, "missing-allow.txt"), out _));

        // Prompt fences the file list as untrusted data.
        var userEvent = JsonNode.Parse(AgyProcessRunner.BuildUserEvent(MakeRequest(scope), fullIndex))!.AsObject();
        Assert.Equal("user", userEvent["event"]!.GetValue<string>());
        var content = userEvent["message"]!["content"]!.GetValue<string>();
        Assert.Contains("<workspace_files untrusted_names=\"true\">", content);
        Assert.Contains("</workspace_files>", content);
        Assert.Contains(fullIndex.Files[0].CanonicalPath, content);
        Assert.DoesNotContain(".env", content);
        Assert.DoesNotContain("id_rsa", content);
        Assert.DoesNotContain("prod.yaml", content);
        Assert.Contains("<contact_message", content);
    }

    [Fact]
    public void Path_guard_handles_symlinked_scope_rejects_chained_symlink_escapes_and_avoids_cycles()
    {
        using var temp = new TempHome();
        var realScope = Path.Combine(temp.Home.Root, "real-scope");
        var scopeLink = Path.Combine(temp.Home.Root, "linked-scope");
        var outsideDir = Path.Combine(temp.Home.Root, "outside");
        Directory.CreateDirectory(realScope);
        Directory.CreateDirectory(outsideDir);
        var okFile = Path.Combine(realScope, "ok.txt");
        File.WriteAllText(okFile, "ok");
        var outsideFile = Path.Combine(outsideDir, "outside-note.txt");
        File.WriteAllText(outsideFile, "OUTSIDE");

        var fileLink = Path.Combine(realScope, "escape-file.txt");
        var dirLink = Path.Combine(realScope, "escape-dir");
        var chainedLink = Path.Combine(realScope, "chained-note.txt");
        var loopLink = Path.Combine(realScope, "loop-dir");
        try
        {
            Directory.CreateSymbolicLink(scopeLink, realScope);
            File.CreateSymbolicLink(fileLink, outsideFile);
            Directory.CreateSymbolicLink(dirLink, outsideDir);
            // Symlink whose target runs through another symlink inside scope (escape-dir -> outsideDir).
            File.CreateSymbolicLink(chainedLink, Path.Combine("escape-dir", "outside-note.txt"));
            Directory.CreateSymbolicLink(loopLink, realScope);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege
        }

        // Scope reached through a symlink allows reading both through the link and through the canonical path.
        Assert.True(CanonicalPath.TryResolve(okFile, out var canonicalOkFile));
        Assert.True(AgyProcessRunner.IsAllowedPath(scopeLink, canonicalOkFile, out _));
        Assert.True(AgyProcessRunner.IsAllowedPath(scopeLink, Path.Combine(scopeLink, "ok.txt"), out _));

        // Direct escape, intermediate directory escape, chained symlink escape, and '..' after symlink are all denied.
        Assert.False(AgyProcessRunner.IsAllowedPath(realScope, fileLink, out var fileReason));
        Assert.Contains("outside the allowed scope", fileReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(realScope, Path.Combine(dirLink, "outside-note.txt"), out var dirReason));
        Assert.Contains("outside the allowed scope", dirReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(realScope, chainedLink, out var chainedReason));
        Assert.Contains("outside the allowed scope", chainedReason);
        Assert.False(AgyProcessRunner.IsAllowedPath(realScope, Path.Combine(dirLink, "..", "real-scope", "ok.txt"), out var dotDotReason));
        Assert.Contains("..", dotDotReason);

        // Safe file index terminates cleanly despite the intra-scope directory symlink cycle and omits every escape link.
        var index = AgyProcessRunner.CollectSafeFiles(scopeLink, maxFiles: 50, Ct);
        Assert.Equal(["ok.txt"], index.Files.Select(f => f.RelativePath).ToArray());
    }

    [Fact]
    public async Task Scopes_with_glob_or_expansion_characters_are_refused_and_walk_honours_cancellation()
    {
        using var temp = new TempHome();
        foreach (var badName in new[] { "app [old]", "proj$1", "sale%50" })
        {
            var badScope = Path.Combine(temp.Home.Root, badName);
            Directory.CreateDirectory(badScope);

            var result = await new AgyProcessRunner("agy").RunAsync(MakeRequest(badScope), Ct);
            Assert.False(result.Succeeded);
            Assert.Contains("unsupported", result.Error);
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => AgyProcessRunner.CollectSafeFiles(temp.Home.Root, maxFiles: 50, cancelled.Token));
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
    public async Task The_process_runs_in_the_scope_sets_headless_scope_and_allowlist_strips_session_vars_and_handles_early_exit()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the fake agy scripts use bash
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
            printf '%s|%s|%s|%s\n' "${ANTIGRAVITY_CONVERSATION_ID:-unset}" "${CLAUDECODE:-unset}" "${RTFC_HEADLESS_SCOPE:-unset}" "${RTFC_HEADLESS_ALLOWLIST:-unset}" > "{{{temp.Home.Root}}}/env"
            cp "$RTFC_HEADLESS_ALLOWLIST" "{{{temp.Home.Root}}}/allowlist-copy"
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
            Assert.True(CanonicalPath.TryResolve(scope, out var canonicalScope));
            Assert.Equal(ProjectPaths.Key(canonicalScope), ProjectPaths.Key(envParts[2]));
            Assert.False(File.Exists(envParts[3])); // temp allowlist deleted after run
            Assert.Contains("retry.txt", await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "allowlist-copy"), Ct));
            Assert.Contains("retry.txt", await File.ReadAllTextAsync(Path.Combine(temp.Home.Root, "stdin"), Ct));

            // Early exit before reading stdin (broken pipe) still parses stdout and keeps the install hint.
            var earlyExit = Path.Combine(temp.Home.Root, "agy-early");
            await File.WriteAllTextAsync(earlyExit, """
                #!/bin/bash
                exec <&-
                printf '%s\n' '{"event":"result","result":{"conversation_id":"","status":"ERROR","response":"","error":"unknown agent \"rtfc-headless\""}}'
                exit 1
                """, Ct);
            File.SetUnixFileMode(earlyExit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var earlyResult = await new AgyProcessRunner(earlyExit).RunAsync(MakeRequest(scope), Ct);
            Assert.False(earlyResult.Succeeded);
            Assert.Contains("agy plugin install", earlyResult.Error);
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
