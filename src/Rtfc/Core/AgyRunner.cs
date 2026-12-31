using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rtfc.Core;

/// <summary>
/// <c>agy</c> headless auto-answer runner (spec §7.3, §9.5): runs <c>agy --no-server --agent rtfc-headless</c> over
/// <c>stream-json</c> stdin/stdout in a fresh, read-only session confined to one directory. Defense in depth:
/// (1) the bundled <c>rtfc-headless</c> custom agent sets <c>excludeDefaultComponents: true</c> and exposes only
/// <c>read_file</c>; (2) <c>--settings</c> denies writes, shell commands, MCP tools, web/browser access, and secret
/// files; (3) the agent's <c>PreToolUse</c> hook (<c>rtfc hook</c> reading <c>RTFC_HEADLESS_SCOPE</c>) rejects any
/// non-<c>read_file</c> call, any path or symlink escaping the scope, and any secret path; (4) the runner lists only
/// safe non-secret relative paths under the scope so the agent can find files without shell access.
/// </summary>
public sealed class AgyProcessRunner(string executable, string? model = null) : IClaudeRunner
{
    public const string AgentName = "rtfc-headless";
    public const string ScopeEnvironmentVariable = "RTFC_HEADLESS_SCOPE";
    private const int MaxListedFiles = 400;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", "bin", "obj", "target", ".venv", "venv",
        "__pycache__", ".vs", ".idea", ".claude", ".agents", "TestResults", "dist", "build",
    };

    private static readonly HashSet<string> SecretDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aws", ".ssh", ".gnupg",
    };

    private static readonly HashSet<string> SecretExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".netrc", ".npmrc", ".pypirc", ".git-credentials",
    };

    private static readonly string[] SecretFileExtensions =
    [
        ".pem", ".key", ".p12", ".pfx", ".jks", ".keystore", ".tfstate", ".tfvars",
    ];

    private static readonly string[] SecretFilePrefixes =
    [
        ".env.", "id_rsa", "id_ed25519", "id_ecdsa",
    ];

    private static readonly string[] SecretFileSubstrings =
    [
        "credentials", "secret",
    ];

    /// <summary>Permission deny rules relative to <paramref name="scope"/>, in Antigravity's <c>action(target)</c> syntax.</summary>
    public static IReadOnlyList<string> DenyRules(string scope)
    {
        var root = NormalizePermissionPath(scope);
        return
        [
            "write_file(*)",
            "command(*)",
            "mcp(*)",
            "read_url(*)",
            "execute_url(*)",
            "download_url(*)",
            $"read_file({root}/.env)", $"read_file({root}/.env.*)",
            $"read_file({root}/**/.env)", $"read_file({root}/**/.env.*)",
            $"read_file({root}/**/*.pem)", $"read_file({root}/**/*.key)",
            $"read_file({root}/**/*.p12)", $"read_file({root}/**/*.pfx)",
            $"read_file({root}/**/*.jks)", $"read_file({root}/**/*.keystore)",
            $"read_file({root}/**/id_rsa*)", $"read_file({root}/**/id_ed25519*)", $"read_file({root}/**/id_ecdsa*)",
            $"read_file({root}/**/*credentials*)", $"read_file({root}/**/*secret*)",
            $"read_file({root}/**/*.tfstate)", $"read_file({root}/**/*.tfvars)",
            $"read_file({root}/**/.netrc)", $"read_file({root}/**/.npmrc)",
            $"read_file({root}/**/.pypirc)", $"read_file({root}/**/.git-credentials)",
            $"read_file({root}/**/.aws/**)", $"read_file({root}/**/.ssh/**)", $"read_file({root}/**/.gnupg/**)",
        ];
    }

    /// <summary>The argument list, separate from the process so it can be tested on every OS.</summary>
    public static IReadOnlyList<string> Arguments(ClaudeRunRequest request, string? model = null)
    {
        var root = NormalizePermissionPath(request.WorkingDirectory);
        var allow = new JsonArray((JsonNode)$"read_file({root})");
        var deny = new JsonArray([.. DenyRules(request.WorkingDirectory).Select(r => (JsonNode)r)]);

        var settings = new JsonObject
        {
            ["agentMode"] = "",
            ["toolPermission"] = "request-review",
            ["enableTerminalSandbox"] = true,
            ["permissions"] = new JsonObject
            {
                ["allow"] = allow,
                ["deny"] = deny,
            },
        };

        var timeoutSeconds = Math.Max(1, (int)Math.Ceiling(request.Timeout.TotalSeconds));
        var args = new List<string>
        {
            "--no-server",
            "--agent", AgentName,
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--disable-slash-commands",
            "--sandbox",
            "--print-timeout", $"{timeoutSeconds.ToString(CultureInfo.InvariantCulture)}s",
            "--settings", settings.ToJsonString(),
        };
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        return args;
    }

    /// <summary>Variables set by interactive Claude Code or Antigravity sessions, stripped from headless children.</summary>
    public static bool IsSessionVariable(string name) =>
        ClaudeProcessRunner.IsSessionVariable(name)
        || name.StartsWith("ANTIGRAVITY", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="relativePath"/> (using <c>/</c> or <c>\</c> separators) names a secret file or sits
    /// inside a secret directory such as <c>.ssh</c>, <c>.aws</c> or <c>.gnupg</c>.
    /// </summary>
    public static bool IsSecretPath(string relativePath)
    {
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (SecretDirectoryNames.Contains(segments[i]))
            {
                return true;
            }
        }

        var file = segments[^1];
        if (SecretDirectoryNames.Contains(file) || SecretExactFileNames.Contains(file))
        {
            return true;
        }

        foreach (var ext in SecretFileExtensions)
        {
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var prefix in SecretFilePrefixes)
        {
            if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var sub in SecretFileSubstrings)
        {
            if (file.Contains(sub, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="candidatePath"/> is safe for a headless run confined to <paramref name="scope"/>:
    /// lexically inside the scope, its resolved symlink target (if any) also inside the scope, and neither matching
    /// <see cref="IsSecretPath"/>. Used both by the <c>PreToolUse</c> hook and when building the safe file index.
    /// </summary>
    public static bool IsAllowedPath(string scope, string? candidatePath, out string? denialReason)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            denialReason = "rtfc headless: read_file requires a path inside the allowed scope.";
            return false;
        }

        string fullScope, fullCandidate;
        try
        {
            fullScope = ProjectPaths.Full(scope);
            fullCandidate = Path.IsPathRooted(candidatePath)
                ? Path.GetFullPath(candidatePath)
                : Path.GetFullPath(Path.Combine(fullScope, candidatePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            denialReason = "rtfc headless: invalid path.";
            return false;
        }

        var scopeKey = ProjectPaths.Key(fullScope);
        var candidateKey = ProjectPaths.Key(fullCandidate);
        if (!ProjectPaths.Contains(scopeKey, candidateKey))
        {
            denialReason = "rtfc headless: path is outside the allowed scope.";
            return false;
        }

        var relative = Path.GetRelativePath(fullScope, fullCandidate);
        if (relative != "." && IsSecretPath(relative))
        {
            denialReason = "rtfc headless: reading files that may hold secrets is denied.";
            return false;
        }

        // Resolve symlinks on the target and every existing ancestor so a symlink inside scope cannot escape it.
        var resolvedScope = ResolveExistingPath(fullScope);
        var resolvedCandidate = ResolveExistingPath(fullCandidate);
        if (resolvedScope is null || resolvedCandidate is null)
        {
            denialReason = "rtfc headless: could not verify path target.";
            return false;
        }

        var resolvedScopeKey = ProjectPaths.Key(resolvedScope);
        var resolvedCandidateKey = ProjectPaths.Key(resolvedCandidate);
        if (!ProjectPaths.Contains(resolvedScopeKey, resolvedCandidateKey))
        {
            denialReason = "rtfc headless: symlink target is outside the allowed scope.";
            return false;
        }

        var resolvedRelative = Path.GetRelativePath(resolvedScope, resolvedCandidate);
        if (resolvedRelative != "." && IsSecretPath(resolvedRelative))
        {
            denialReason = "rtfc headless: symlink target points to a secret file.";
            return false;
        }

        denialReason = null;
        return true;
    }

    /// <summary>
    /// Walks <paramref name="scope"/> breadth-first, skipping build/VCS folders, secret paths, and symlinks that escape
    /// the scope, so the <c>read_file</c>-only agent knows which files exist without shell access.
    /// </summary>
    public static (IReadOnlyList<string> Files, int Omitted) CollectSafeFiles(string scope, int maxFiles = MaxListedFiles)
    {
        if (!Directory.Exists(scope))
        {
            return ([], 0);
        }

        var fullScope = ProjectPaths.Full(scope);
        var files = new List<string>();
        var omitted = 0;
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal) { ProjectPaths.Key(fullScope) };
        var queue = new Queue<string>();
        queue.Enqueue(fullScope);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current).Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(fullScope, entry).Replace('\\', '/');
                if (IsSecretPath(relative))
                {
                    continue;
                }

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                if (isReparse && !IsAllowedPath(fullScope, entry, out _))
                {
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    // Skip directory symlinks/junctions to prevent intra-scope cycles, and track visited dirs.
                    if (!isReparse && !SkippedDirectories.Contains(name) && !SecretDirectoryNames.Contains(name))
                    {
                        var resolved = ResolveExistingPath(entry);
                        if (resolved is not null && visitedDirs.Add(ProjectPaths.Key(resolved)))
                        {
                            queue.Enqueue(entry);
                        }
                    }

                    continue;
                }

                if (files.Count < maxFiles)
                {
                    files.Add(relative);
                }
                else
                {
                    omitted++;
                }
            }
        }

        return (files, omitted);
    }

    /// <summary>Builds the single <c>stream-json</c> user input event sent on stdin.</summary>
    public static string BuildUserEvent(ClaudeRunRequest request)
    {
        var (files, omitted) = CollectSafeFiles(request.WorkingDirectory);
        var content = new StringBuilder();
        content.AppendLine(request.SystemPrompt);
        content.AppendLine();
        if (files.Count > 0)
        {
            content.AppendLine("Files you may read with read_file (paths relative to the workspace):");
            foreach (var file in files)
            {
                content.Append("- ").AppendLine(file);
            }

            if (omitted > 0)
            {
                content.Append("... and ").Append(omitted.ToString(CultureInfo.InvariantCulture)).AppendLine(" more file(s).");
            }

            content.AppendLine();
        }

        content.Append(request.Prompt);

        return new JsonObject
        {
            ["event"] = "user",
            ["message"] = new JsonObject { ["content"] = content.ToString() },
        }.ToJsonString();
    }

    public async Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken cancellationToken)
    {
        var fullScope = ProjectPaths.Full(request.WorkingDirectory);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = fullScope,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in Arguments(request with { WorkingDirectory = fullScope }, model))
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var name in start.Environment.Keys.Where(IsSessionVariable).ToList())
        {
            start.Environment.Remove(name);
        }

        start.Environment[ScopeEnvironmentVariable] = fullScope;

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ClaudeRunResult.Failure($"could not start '{executable}': {ex.Message}");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Give agy's own --print-timeout a short grace window to emit its result before hard-killing the tree.
            timeout.CancelAfter(request.Timeout + TimeSpan.FromSeconds(10));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteLineAsync(BuildUserEvent(request with { WorkingDirectory = fullScope }).AsMemory(), timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return Parse(await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), process.ExitCode);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return cancellationToken.IsCancellationRequested
                    ? ClaudeRunResult.Failure("cancelled")
                    : ClaudeRunResult.Failure($"timed out after {request.Timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s");
            }
        }
    }

    /// <summary>
    /// Parses <c>agy --output-format stream-json</c> NDJSON (and single-object <c>--output-format json</c> envelopes).
    /// Treats non-SUCCESS status, non-zero exit, <c>finished_reason == "print_timeout"</c> (which agy reports alongside
    /// <c>status: "SUCCESS"</c>), and empty responses as failures.
    /// </summary>
    public static ClaudeRunResult Parse(string stdout, string stderr, int exitCode)
    {
        JsonObject? result = null;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{')
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(line) is not JsonObject obj)
                {
                    continue;
                }

                if (obj["event"]?.GetValue<string>() == "result" && obj["result"] is JsonObject inner)
                {
                    result = inner;
                }
                else if (obj["status"] is JsonValue && obj["response"] is not null)
                {
                    result = obj;
                }
            }
            catch (JsonException)
            {
            }
        }

        if (result is not null)
        {
            var status = result["status"]?.GetValue<string>() ?? "";
            var response = result["response"]?.GetValue<string>() ?? "";
            var error = result["error"]?.GetValue<string>() ?? "";
            var reason = result["finished_reason"]?.GetValue<string>() ?? "";

            if (string.Equals(reason, "print_timeout", StringComparison.OrdinalIgnoreCase))
            {
                return ClaudeRunResult.Failure("agy timed out before finishing the answer");
            }

            if (exitCode != 0 || !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                var detail = error.Length > 0 ? error : stderr.Length > 0 ? stderr : $"agy reported status '{status}'";
                if (detail.Contains($"unknown agent \"{AgentName}\"", StringComparison.OrdinalIgnoreCase))
                {
                    detail += " (install the Antigravity plugin with `agy plugin install <path>/plugin-agy`)";
                }

                return ClaudeRunResult.Failure(Trim(detail, "agy reported an error"));
            }

            var trimmed = response.Trim();
            return trimmed.Length > 0
                ? new ClaudeRunResult(true, trimmed, null)
                : ClaudeRunResult.Failure(Trim(stderr, "agy returned an empty answer"));
        }

        return ClaudeRunResult.Failure(Trim(stderr.Length > 0 ? stderr : stdout, $"agy exited with {exitCode.ToString(CultureInfo.InvariantCulture)} and no result"));
    }

    private static string NormalizePermissionPath(string path) =>
        ProjectPaths.Full(path).Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// Resolves symlinks along every existing segment of <paramref name="fullPath"/> (leaf symlinks, broken symlinks,
    /// and intermediate directory symlinks such as <c>scope/linkdir/file</c>). Returns <c>null</c> if resolution fails
    /// (for example a symlink loop or unreadable reparse point) so callers fail closed.
    /// </summary>
    private static string? ResolveExistingPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            return normalized;
        }

        var segments = normalized[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            try
            {
                FileSystemInfo? info = Directory.Exists(current)
                    ? new DirectoryInfo(current)
                    : File.Exists(current)
                        ? new FileInfo(current)
                        : new FileInfo(current) is { LinkTarget: not null } brokenLink
                            ? brokenLink
                            : null;
                if (info is null)
                {
                    for (var j = i + 1; j < segments.Length; j++)
                    {
                        current = Path.Combine(current, segments[j]);
                    }

                    return Path.GetFullPath(current);
                }

                if (info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    current = Path.GetFullPath(target.FullName);
                }
                else if (info.LinkTarget is { } rawTarget)
                {
                    current = Path.IsPathRooted(rawTarget)
                        ? Path.GetFullPath(rawTarget)
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current) ?? root, rawTarget));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        return Path.GetFullPath(current);
    }

    private static string Trim(string text, string fallback)
    {
        var line = text.Trim();
        if (line.Length == 0)
        {
            return fallback;
        }

        return line.Length <= 300 ? line : line[..300] + "...";
    }
}

/// <summary>Used when <c>config.json</c> names an unknown <c>headlessRunner</c>, failing closed instead of silently switching runners.</summary>
public sealed class InvalidHeadlessRunner(string name) : IClaudeRunner
{
    public Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(ClaudeRunResult.Failure($"unknown headlessRunner '{name}' in config.json; supported: claude, agy"));
}
