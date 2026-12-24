using System.Text.Json.Nodes;
using Rtfc.Core.Sources;

namespace Rtfc.Tests.Core;

/// <summary>
/// Opt-in: the GitHub adapter against a real repository, read-only. Skipped unless <c>RTFC_LIVE_GITHUB</c> names
/// <c>owner/name</c> and <c>RTFC_LIVE_GITHUB_TOKEN_FILE</c> points at a file holding a token, such as the one
/// <c>rtfc account add &lt;name&gt; --type github</c> wrote into a throwaway <c>RTFC_HOME</c>. The token is never printed, and
/// neither is anything the repository holds: only counts and event types.
/// </summary>
public class GitHubLiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_real_repository_answers_identify_and_a_week_long_poll_with_well_formed_events()
    {
        var repo = Environment.GetEnvironmentVariable("RTFC_LIVE_GITHUB");
        var tokenFile = Environment.GetEnvironmentVariable("RTFC_LIVE_GITHUB_TOKEN_FILE");
        Assert.SkipWhen(string.IsNullOrEmpty(repo) || !repo.Contains('/') || string.IsNullOrEmpty(tokenFile) || !File.Exists(tokenFile),
            "Set RTFC_LIVE_GITHUB=owner/name and RTFC_LIVE_GITHUB_TOKEN_FILE=<a file holding the token> to run this against a real repository.");

        var account = new SourceAccount("live", GitHubAdapter.TypeName, GitHubAdapter.DefaultUrl, "", null, File.ReadAllText(tokenFile!).Trim());
        var adapter = new GitHubAdapter(new HttpClient { Timeout = TimeSpan.FromSeconds(60) });

        var identity = await adapter.IdentifyAsync(account, Ct);
        Assert.NotEmpty(identity.AccountId);

        var now = DateTimeOffset.UtcNow;
        var result = await adapter.PollAsync(account with { AccountId = identity.AccountId, Login = identity.AccountId }, new JsonObject { ["repo"] = repo }, new SourceCursor(now - TimeSpan.FromDays(7), []), now, Ct);

        Assert.NotNull(result.Next.Watermark);
        Assert.All(result.Events, e =>
        {
            Assert.StartsWith($"github:{repo}#", e.EntityKey);
            Assert.True(SourceEventType.IsKnown(e.EventType), e.EventType);
            Assert.StartsWith("https://github.com/", e.Url);
            Assert.NotEmpty(e.Title);
            Assert.NotEmpty(e.Summary);
            Assert.False(string.Equals(identity.AccountId, e.Actor, StringComparison.OrdinalIgnoreCase), "the user's own action came back as news");
        });
        Assert.Equal(result.Events.Count, result.Events.Select(e => e.ExternalId).Distinct().Count());
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{result.Events.Count} event(s) in a week across {result.Events.Select(e => e.EntityKey).Distinct().Count()} pull request(s); "
            + $"types: {string.Join(", ", result.Events.GroupBy(e => e.EventType).Select(g => $"{g.Key}={g.Count()}"))}; next poll wait: {result.RetryAfter?.ToString() ?? "none"}");
    }
}
