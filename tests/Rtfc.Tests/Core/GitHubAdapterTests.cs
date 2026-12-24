using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rtfc.Core.Sources;

namespace Rtfc.Tests.Core;

/// <summary>The GitHub adapter against a scripted GraphQL endpoint whose answers follow GitHub's published schema.</summary>
public partial class GitHubAdapterTests
{
    private const string Me = "alex-t";
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Since = new(2026, 12, 24, 11, 30, 0, TimeSpan.Zero);
    private static readonly SourceAccount Account = new("gh-work", "github", "https://github.com", Me, Me, "github_pat_t0ken");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(int minute) => Since.AddMinutes(minute).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task On_my_pull_request_each_review_is_one_event_and_my_own_and_the_bots_comments_are_not_news()
    {
        var github = new FakeGitHub();
        github.PullRequests.Add(Pr(42, "Retry policy", Me, created: -600, updated: 25));
        github.Details[42] = Timeline(
            Comment(1, "eve", 5, "Looks fine overall"),
            Comment(2, Me, 6, "thanks"),
            Comment(3, "github-actions", 7, "Coverage 81%", bot: true),
            Comment(4, "ci-runner", 8, "Deployed to staging"),
            Comment(5, "eve", -40, "too old"),
            Review(10, "dan", "APPROVED", 10, "Ship it"),
            Review(11, "eve", "CHANGES_REQUESTED", 12, "", InlineComment(101, "eve", "Rename this"), InlineComment(102, "eve", "And this"), InlineComment(103, "eve", "Typo")),
            Review(12, "copilot-pull-request-reviewer", "COMMENTED", 13, "Summary of changes", bot: true),
            Review(13, Me, "COMMENTED", 14, "replying"),
            Event("MergedEvent", "M1", "dan", 25));
        var adapter = new GitHubAdapter(new HttpClient(github));

        var result = await adapter.PollAsync(Account, Selector(ignore: ["ci-runner"]), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal(["comment_on_mine", "approved", "changes_requested", "merged"], result.Events.Select(e => e.EventType));
        Assert.All(result.Events, e => Assert.Equal("github:acme/payments-api#42", e.EntityKey));
        Assert.All(result.Events, e => Assert.Equal("payments-api#42 Retry policy", e.Title));
        Assert.All(result.Events, e => Assert.Equal("https://github.com/acme/payments-api/pull/42", e.Url));
        Assert.Equal("eve commented: Looks fine overall", result.Events[0].Summary);
        Assert.Equal("dan approved it: Ship it", result.Events[1].Summary);
        Assert.Equal("eve requested changes: Rename this (3 comments)", result.Events[2].Summary);
        Assert.Equal("dan merged it", result.Events[3].Summary);
        Assert.Equal(Since.AddMinutes(25), result.Next.Watermark);
        Assert.Contains("Bearer github_pat_t0ken", github.Authorization);
        Assert.StartsWith("rtfc/", github.UserAgent);
        Assert.All(github.Urls, u => Assert.Equal("https://api.github.com/graphql", u));
    }

    [Fact]
    public async Task On_someone_elses_pull_request_review_requests_mentions_and_replies_to_me_count_and_nothing_else_does()
    {
        var github = new FakeGitHub();
        github.PullRequests.Add(Pr(43, "Timeouts", "dan", created: -300, updated: 20));
        github.Details[43] = Timeline(
            ReviewRequest("RR1", "dan", -200, user: Me),
            ReviewRequest("RR2", "dan", 2, user: Me),
            ReviewRequest("RR3", "dan", 3, team: "platform"),
            ReviewRequest("RR4", "dan", 4, team: "design"),
            ReviewRequest("RR5", "dan", 4, user: "eve"),
            Comment(1, "dan", 5, "@Alex-T could you look at the retry?"),
            Comment(2, "dan", 6, "mail me at dan@alex-t.dev"),
            Comment(3, "eve", 7, "LGTM"),
            Review(10, "eve", "APPROVED", 8, "Approved"),
            Review(11, "dan", "COMMENTED", 9, "", InlineComment(110, "dan", "Fixed it", replyTo: Me)),
            Review(12, "eve", "COMMENTED", 10, "", InlineComment(120, "eve", "Agreed with Alex", replyTo: "dan")),
            Review(13, "eve", "COMMENTED", 11, "", InlineComment(130, "eve", "Unrelated thread", replyTo: "dan")),
            Event("MergedEvent", "M1", "dan", 20));
        github.Threads[43] = Threads(
            [(1200, "dan"), (1201, Me), (120, "eve")],
            [(1300, "dan"), (130, "eve")]);
        var adapter = new GitHubAdapter(new HttpClient(github));

        var result = await adapter.PollAsync(Account, Selector(teams: ["platform"]), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal(["review_requested", "review_requested", "mentioned", "reply_to_me", "reply_to_me"], result.Events.Select(e => e.EventType));
        Assert.Equal("dan asked you to review it again", result.Events[0].Summary);
        Assert.Equal("dan asked the platform team to review it", result.Events[1].Summary);
        Assert.Equal("dan mentioned you: @Alex-T could you look at the retry?", result.Events[2].Summary);
        Assert.Equal("dan replied to your comment: Fixed it", result.Events[3].Summary);
        Assert.Equal("eve replied to your comment: Agreed with Alex", result.Events[4].Summary);
        Assert.Single(github.Queries, q => q.Contains("...Threads", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Someone_elses_new_pull_request_is_opened_a_draft_says_so_and_a_review_request_for_me_stands_in_for_it()
    {
        var github = new FakeGitHub();
        github.PullRequests.Add(Pr(48, "Drafted and readied since", "eve", created: 2, updated: 10));
        github.PullRequests.Add(Pr(47, "Ready now", "eve", created: -900, updated: 9));
        github.PullRequests.Add(Pr(46, "Bump lodash", "dependabot", created: 8, updated: 8, bot: true));
        github.PullRequests.Add(Pr(45, "Asks me", "dan", created: 7, updated: 7));
        github.PullRequests.Add(Pr(44, "Sketch", "dan", created: 6, updated: 6, draft: true));
        github.PullRequests.Add(Pr(41, "Mine, new", Me, created: 5, updated: 5));
        github.Details[45] = Timeline(ReviewRequest("RR1", "dan", 7, user: Me));
        github.Details[47] = Timeline(Event("ReadyForReviewEvent", "RFR1", "eve", 9));
        github.Details[48] = Timeline(Event("ReadyForReviewEvent", "RFR2", "eve", 3));
        var adapter = new GitHubAdapter(new HttpClient(github));

        var result = await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal(
            [("github:acme/payments-api#48", "opened", "eve opened it"), ("github:acme/payments-api#44", "opened", "dan opened it as a draft"), ("github:acme/payments-api#45", "review_requested", "dan asked you to review it"), ("github:acme/payments-api#47", "opened", "eve marked it ready for review")],
            result.Events.Select(e => (e.EntityKey, e.EventType, e.Summary)));
    }

    [Fact]
    public async Task A_failed_check_is_one_event_per_check_and_commit_and_a_new_push_that_fails_is_news()
    {
        var github = new FakeGitHub();
        github.Mine.Add(MinePr(42, "Retry policy", "aaa111",
            CheckRun("build", "CI", "FAILURE", 4),
            CheckRun("lint", "CI", "SUCCESS", 4),
            CheckRun("e2e", "CI", "TIMED_OUT", 5),
            CheckRun("unit", "CI", "FAILURE", -40),
            Status("jenkins", "ERROR", 6, "2 tests failed")));
        var adapter = new GitHubAdapter(new HttpClient(github));

        var first = await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal(["CI / build failed", "CI / e2e failed: timed out", "jenkins failed: 2 tests failed"], first.Events.Select(e => e.Summary));
        Assert.All(first.Events, e => Assert.Equal("build_failed_on_mine", e.EventType));
        Assert.Equal("github:acme/payments-api#42:check:aaa111:CI / build", first.Events[0].ExternalId);
        Assert.Contains("is:pr is:open author:@me", github.Variables[0]["mine"]!.GetValue<string>());
        Assert.Contains("repo:acme/payments-api", github.Variables[0]["mine"]!.GetValue<string>());

        // A re-run of the same commit keeps its id, which the inbox already holds; a new commit's failure is a new one.
        github.Mine.Clear();
        github.Mine.Add(MinePr(42, "Retry policy", "bbb222", CheckRun("build", "CI", "FAILURE", 20)));
        var second = await adapter.PollAsync(Account, Selector(), first.Next, Now.AddMinutes(10), Ct);
        Assert.Equal("github:acme/payments-api#42:check:bbb222:CI / build", Assert.Single(second.Events).ExternalId);
    }

    [Fact]
    public async Task Check_runs_a_fine_grained_token_cannot_read_still_say_the_checks_failed_once_per_commit()
    {
        var github = new FakeGitHub();
        github.Mine.Add(MinePr(42, "Retry policy", "aaa111", "FAILURE", null, null));
        github.Mine.Add(MinePr(43, "Green", "ccc333", "SUCCESS", (JsonObject?)null));
        github.Mine.Add(MinePr(44, "Named", "ddd444", "FAILURE", null, Status("jenkins", "FAILURE", 3, "lint")));
        var adapter = new GitHubAdapter(new HttpClient(github));

        var first = await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal(
            [("github:acme/payments-api#44", "jenkins failed: lint"), ("github:acme/payments-api#42", "Checks failed on the newest commit; the token cannot read which (fine-grained tokens are not shown check runs)")],
            first.Events.Select(e => (e.EntityKey, e.Summary)));
        Assert.Equal(Now, first.Events[1].OccurredAt);
        Assert.Equal(Since.AddMinutes(3), first.Next.Watermark);

        // It has no time of its own, so it stays in the boundary while it lasts instead of moving the watermark.
        var again = await adapter.PollAsync(Account, Selector(), first.Next, Now.AddHours(2), Ct);
        Assert.Empty(again.Events);

        github.Mine[0] = MinePr(42, "Retry policy", "bbb222", "FAILURE", null, null);
        var pushed = await adapter.PollAsync(Account, Selector(), again.Next, Now.AddHours(3), Ct);
        Assert.Equal("github:acme/payments-api#42:check:bbb222", Assert.Single(pushed.Events).ExternalId);
    }

    [Fact]
    public async Task What_the_last_poll_reported_near_its_watermark_is_not_reported_again()
    {
        var github = new FakeGitHub();
        github.PullRequests.Add(Pr(42, "Retry policy", Me, created: -600, updated: 10));
        github.Details[42] = Timeline(Comment(1, "eve", 10, "first"));
        var adapter = new GitHubAdapter(new HttpClient(github));
        var first = await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);
        Assert.Single(first.Events);

        github.PullRequests[0] = Pr(42, "Retry policy", Me, created: -600, updated: 12);
        github.Details[42] = Timeline(Comment(1, "eve", 10, "first"), Comment(2, "eve", 12, "second"));
        var second = await adapter.PollAsync(Account, Selector(), first.Next, Now.AddMinutes(1), Ct);

        Assert.Equal("eve commented: second", Assert.Single(second.Events).Summary);
    }

    [Fact]
    public async Task The_list_stops_at_the_first_pull_request_older_than_the_window_and_reads_ten_at_a_time()
    {
        var github = new FakeGitHub { PageSize = 20 };
        for (var n = 1; n <= 25; n++)
        {
            github.PullRequests.Add(Pr(100 - n, $"Change {n}", "dan", created: -600, updated: n <= 12 ? 20 - n : -30));
        }

        var adapter = new GitHubAdapter(new HttpClient(github));
        await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Single(github.Queries, q => q.Contains("pullRequests(first: 20", StringComparison.Ordinal));
        var details = github.Queries.Where(q => q.Contains("...Details", StringComparison.Ordinal)).ToList();
        Assert.Equal([10, 2], details.Select(q => PullRequestAlias().Matches(q).Count));
    }

    [Fact]
    public async Task A_full_page_of_changes_reads_the_next_page_and_only_the_first_asks_for_checks()
    {
        var github = new FakeGitHub { PageSize = 20 };
        for (var n = 1; n <= 25; n++)
        {
            github.PullRequests.Add(Pr(100 - n, $"Change {n}", "dan", created: -600, updated: 28 - n));
        }

        var adapter = new GitHubAdapter(new HttpClient(github));
        await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        var lists = github.Variables.Where(v => v.ContainsKey("checks")).ToList();
        Assert.Equal([true, false], lists.Select(v => v["checks"]!.GetValue<bool>()));
        Assert.Equal("cursor-20", lists[1]["after"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_repository_the_token_cannot_see_says_what_a_fine_grained_token_needs()
    {
        var github = new FakeGitHub { RepositoryHidden = true };
        var adapter = new GitHubAdapter(new HttpClient(github));

        var ex = await Assert.ThrowsAsync<SourceException>(() => adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));

        Assert.True(ex.Permanent);
        Assert.Contains("acme/payments-api", ex.Message);
        Assert.Contains("approves it", ex.Message);
    }

    [Fact]
    public async Task Single_sign_on_and_a_missing_permission_say_what_to_do()
    {
        var sso = new FakeGitHub { Error = ("FORBIDDEN", "Resource protected by organization SAML enforcement. You must grant your Personal Access token access to this organization.") };
        var ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(sso)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));
        Assert.True(ex.Permanent);
        Assert.Contains("Configure SSO", ex.Message);
        Assert.Contains("authorize it for acme", ex.Message);

        var permission = new FakeGitHub { Error = ("FORBIDDEN", "Resource not accessible by personal access token") };
        ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(permission)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));
        Assert.True(ex.Permanent);
        Assert.Contains("Pull requests", ex.Message);
    }

    [Fact]
    public async Task A_refused_token_counts_as_refused_and_says_to_add_it_again()
    {
        var github = new FakeGitHub { Status = HttpStatusCode.Unauthorized };
        var ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(github)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));

        Assert.True(ex.TokenRefused);
        Assert.Contains("rtfc account add gh-work --type github", ex.Message);
    }

    [Fact]
    public async Task A_used_up_budget_waits_for_the_reset_and_a_low_one_slows_the_next_poll()
    {
        var reset = Now.AddMinutes(20).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var limited = new FakeGitHub { Error = ("RATE_LIMITED", "API rate limit exceeded"), Headers = { ["x-ratelimit-remaining"] = "0", ["x-ratelimit-reset"] = reset } };
        var ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(limited)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));
        Assert.False(ex.Permanent);
        Assert.Equal(TimeSpan.FromMinutes(20), ex.RetryAfter);

        var secondary = new FakeGitHub { Status = HttpStatusCode.Forbidden, Body = """{"message":"You have exceeded a secondary rate limit."}""", RetryAfterSeconds = 90 };
        ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(secondary)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct));
        Assert.False(ex.Permanent);
        Assert.Equal(TimeSpan.FromSeconds(90), ex.RetryAfter);

        var low = new FakeGitHub { Remaining = 150, ResetAt = Now.AddMinutes(30) };
        var result = await new GitHubAdapter(new HttpClient(low)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);
        Assert.Equal(TimeSpan.FromMinutes(30), result.RetryAfter);
    }

    [Fact]
    public async Task Checks_the_token_may_not_read_do_not_cost_the_rest_of_the_poll()
    {
        var github = new FakeGitHub { MineError = ("FORBIDDEN", "Resource not accessible by personal access token") };
        github.PullRequests.Add(Pr(42, "Retry policy", Me, created: -600, updated: 10));
        github.Details[42] = Timeline(Comment(1, "eve", 10, "first"));

        var result = await new GitHubAdapter(new HttpClient(github)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal("eve commented: first", Assert.Single(result.Events).Summary);
    }

    [Fact]
    public async Task A_refusal_deep_inside_one_pull_request_does_not_cost_the_rest_of_the_poll()
    {
        var github = new FakeGitHub { DetailsError = ("FORBIDDEN", "Resource not accessible by personal access token") };
        github.PullRequests.Add(Pr(42, "Retry policy", Me, created: -600, updated: 10));
        github.Details[42] = Timeline(Comment(1, "eve", 10, "first"));

        var result = await new GitHubAdapter(new HttpClient(github)).PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal("eve commented: first", Assert.Single(result.Events).Summary);
    }

    [Fact]
    public async Task A_classic_token_with_only_repo_polls_unless_the_subscription_lists_teams()
    {
        var github = new FakeGitHub { RepoScopeOnly = true };
        github.PullRequests.Add(Pr(43, "Timeouts", "dan", created: -300, updated: 20));
        github.Details[43] = Timeline(ReviewRequest("RR1", "dan", 2, user: Me), ReviewRequest("RR2", "dan", 3, team: "platform"));
        var adapter = new GitHubAdapter(new HttpClient(github));

        var result = await adapter.PollAsync(Account, Selector(), new SourceCursor(Since, []), Now, Ct);

        Assert.Equal("dan asked you to review it", Assert.Single(result.Events).Summary);
        Assert.DoesNotContain(github.Queries, q => q.Contains("on Team", StringComparison.Ordinal));

        var ex = await Assert.ThrowsAsync<SourceException>(() => adapter.PollAsync(Account, Selector(teams: ["platform"]), new SourceCursor(Since, []), Now, Ct));
        Assert.True(ex.Permanent);
        Assert.Contains("The 'slug' field requires one of the following scopes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("needs `read:org` to say which team", ex.Message, StringComparison.Ordinal);
        Assert.Contains("or take `teams` out of the subscription", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Identify_answers_with_the_tokens_login_and_name()
    {
        var github = new FakeGitHub();
        var identity = await new GitHubAdapter(new HttpClient(github)).IdentifyAsync(Account with { AccountId = null }, Ct);

        Assert.Equal(Me, identity.AccountId);
        Assert.Equal($"Alex T ({Me})", identity.DisplayName);
    }

    [Theory]
    [InlineData("{}", "needs a \"repo\"")]
    [InlineData("""{"repo":"payments-api"}""", "must be owner/name")]
    [InlineData("""{"repo":"acme/../etc"}""", "must be owner/name")]
    [InlineData("""{"repo":"acme/payments-api","teams":"platform"}""", "\"teams\" must be a list")]
    [InlineData("""{"repo":"acme/payments-api","ignore":["not a login"]}""", "\"ignore\" holds")]
    public async Task A_broken_selector_is_a_permanent_error_that_says_what_is_wrong(string selector, string expected)
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() => new GitHubAdapter(new HttpClient(new FakeGitHub())).PollAsync(Account, (JsonObject)JsonNode.Parse(selector)!, SourceCursor.Empty, Now, Ct));

        Assert.True(ex.Permanent);
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("@alex-t please", true)]
    [InlineData("cc @Alex-T.", true)]
    [InlineData("(@alex-t)", true)]
    [InlineData("mail dan@alex-t.dev", false)]
    [InlineData("@alex-teams", false)]
    [InlineData("@acme/alex-t", false)]
    [InlineData("`@alex-t`", false)]
    [InlineData("alex-t without the at", false)]
    public void A_mention_is_the_login_after_an_at_sign_as_a_whole_word(string text, bool mentioned) =>
        Assert.Equal(mentioned, GitHubAdapter.Mentions(text, Me));

    [Theory]
    [InlineData("https://github.com", "https://api.github.com/graphql")]
    [InlineData("https://api.github.com", "https://api.github.com/graphql")]
    [InlineData("", "https://api.github.com/graphql")]
    [InlineData("https://acme.ghe.com", "https://api.acme.ghe.com/graphql")]
    [InlineData("https://git.acme.internal", "https://git.acme.internal/api/graphql")]
    public void The_endpoint_follows_the_accounts_url(string url, string endpoint) => Assert.Equal(endpoint, GitHubAdapter.GraphQlEndpoint(url));

    [GeneratedRegex(@"p\d+: pullRequest\(number: \d+\)")]
    private static partial Regex PullRequestAlias();

    private static JsonObject Selector(string[]? teams = null, string[]? ignore = null)
    {
        var selector = new JsonObject { ["repo"] = "acme/payments-api" };
        if (teams is not null)
        {
            selector["teams"] = new JsonArray([.. teams.Select(t => (JsonNode)t)]);
        }

        if (ignore is not null)
        {
            selector["ignore"] = new JsonArray([.. ignore.Select(t => (JsonNode)t)]);
        }

        return selector;
    }

    private static JsonObject Actor(string login, bool bot = false) => new() { ["__typename"] = bot ? "Bot" : "User", ["login"] = login };

    private static JsonObject Pr(int number, string title, string author, int created, int updated, bool draft = false, bool bot = false) => new()
    {
        ["number"] = number,
        ["title"] = title,
        ["url"] = $"https://github.com/acme/payments-api/pull/{number}",
        ["state"] = "OPEN",
        ["isDraft"] = draft,
        ["createdAt"] = At(created),
        ["updatedAt"] = At(updated),
        ["author"] = Actor(author, bot),
    };

    private static JsonObject Timeline(params JsonObject[] nodes) => new() { ["timelineItems"] = new JsonObject { ["nodes"] = new JsonArray(nodes) } };

    private static JsonObject Comment(long id, string author, int minute, string body, bool bot = false) => new()
    {
        ["__typename"] = "IssueComment",
        ["databaseId"] = id,
        ["createdAt"] = At(minute),
        ["body"] = body,
        ["author"] = Actor(author, bot),
    };

    private static JsonObject Review(long id, string author, string state, int minute, string body, params JsonObject[] inline) => Review(id, author, state, minute, body, false, inline);

    private static JsonObject Review(long id, string author, string state, int minute, string body, bool bot, params JsonObject[] inline) => new()
    {
        ["__typename"] = "PullRequestReview",
        ["databaseId"] = id,
        ["state"] = state,
        ["submittedAt"] = At(minute),
        ["createdAt"] = At(minute - 1),
        ["body"] = body,
        ["author"] = Actor(author, bot),
        ["comments"] = new JsonObject { ["totalCount"] = inline.Length, ["nodes"] = new JsonArray(inline) },
    };

    private static JsonObject InlineComment(long id, string author, string body, string? replyTo = null) => new()
    {
        ["databaseId"] = id,
        ["body"] = body,
        ["author"] = Actor(author),
        ["replyTo"] = replyTo is null ? null : new JsonObject { ["author"] = new JsonObject { ["login"] = replyTo } },
    };

    private static JsonObject ReviewRequest(string id, string actor, int minute, string? user = null, string? team = null) => new()
    {
        ["__typename"] = "ReviewRequestedEvent",
        ["id"] = id,
        ["createdAt"] = At(minute),
        ["actor"] = Actor(actor),
        ["requestedReviewer"] = user is not null ? new JsonObject { ["__typename"] = "User", ["login"] = user } : new JsonObject { ["__typename"] = "Team", ["slug"] = team },
    };

    private static JsonObject Event(string type, string id, string actor, int minute) => new()
    {
        ["__typename"] = type,
        ["id"] = id,
        ["createdAt"] = At(minute),
        ["actor"] = Actor(actor),
    };

    private static JsonObject Threads(params (long Id, string Author)[][] threads) => new()
    {
        ["reviewThreads"] = new JsonObject
        {
            ["nodes"] = new JsonArray([.. threads.Select(t => (JsonNode)new JsonObject
            {
                ["comments"] = new JsonObject { ["nodes"] = new JsonArray([.. t.Select(c => (JsonNode)new JsonObject { ["databaseId"] = c.Id, ["author"] = new JsonObject { ["login"] = c.Author } })]) },
            })]),
        },
    };

    private static JsonObject MinePr(int number, string title, string oid, params JsonObject?[] contexts) => MinePr(number, title, oid, "FAILURE", contexts);

    /// <summary>One of my open pull requests as the search returns it. A null context is a check run a fine-grained token may not read.</summary>
    private static JsonObject MinePr(int number, string title, string oid, string rollup, params JsonObject?[] contexts) => new()
    {
        ["number"] = number,
        ["title"] = title,
        ["url"] = $"https://github.com/acme/payments-api/pull/{number}",
        ["headRefOid"] = oid,
        ["statusCheckRollup"] = new JsonObject { ["state"] = rollup, ["contexts"] = new JsonObject { ["nodes"] = new JsonArray(contexts) } },
    };

    private static JsonObject CheckRun(string name, string workflow, string conclusion, int minute) => new()
    {
        ["__typename"] = "CheckRun",
        ["name"] = name,
        ["conclusion"] = conclusion,
        ["completedAt"] = At(minute),
        ["checkSuite"] = new JsonObject { ["workflowRun"] = new JsonObject { ["workflow"] = new JsonObject { ["name"] = workflow } } },
    };

    private static JsonObject Status(string context, string state, int minute, string description) => new()
    {
        ["__typename"] = "StatusContext",
        ["context"] = context,
        ["state"] = state,
        ["createdAt"] = At(minute),
        ["description"] = description,
    };

    /// <summary>
    /// GitHub's GraphQL endpoint, scripted: the list query pages through <see cref="PullRequests"/> (newest first, as the
    /// adapter asks), answers <c>mine</c> from <see cref="Mine"/>, and the aliased detail and thread queries from
    /// <see cref="Details"/> and <see cref="Threads"/> by pull request number.
    /// </summary>
    private sealed partial class FakeGitHub : HttpMessageHandler
    {
        public List<JsonObject> PullRequests { get; } = [];
        public List<JsonObject> Mine { get; } = [];
        public Dictionary<int, JsonObject> Details { get; } = [];
        public Dictionary<int, JsonObject> Threads { get; } = [];
        public List<string> Queries { get; } = [];
        public List<JsonObject> Variables { get; } = [];
        public List<string> Urls { get; } = [];
        public Dictionary<string, string> Headers { get; } = [];
        public string? Authorization { get; private set; }
        public string? UserAgent { get; private set; }
        public int PageSize { get; init; } = 20;
        public bool RepositoryHidden { get; init; }
        public (string Type, string Message)? Error { get; init; }
        public (string Type, string Message)? MineError { get; init; }
        public (string Type, string Message)? DetailsError { get; init; }

        /// <summary>A classic token with only <c>repo</c>: GitHub refuses a whole query that asks for a team's field, with no data.</summary>
        public bool RepoScopeOnly { get; init; }
        public HttpStatusCode? Status { get; init; }
        public string? Body { get; init; }
        public int? RetryAfterSeconds { get; init; }
        public int Remaining { get; init; } = 4900;
        public DateTimeOffset ResetAt { get; init; } = Now.AddMinutes(40);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Authorization = request.Headers.Authorization?.ToString();
            UserAgent = request.Headers.UserAgent.ToString();
            var payload = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var query = payload["query"]!.GetValue<string>();
            var variables = payload["variables"] as JsonObject ?? new JsonObject();
            Queries.Add(query);
            Variables.Add(variables);

            if (Status is { } status)
            {
                var failure = new HttpResponseMessage(status) { Content = new StringContent(Body ?? """{"message":"Bad credentials"}""", Encoding.UTF8, "application/json") };
                if (RetryAfterSeconds is { } seconds)
                {
                    failure.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                }

                return failure;
            }

            var response = new JsonObject();
            if (RepoScopeOnly && query.Contains("on Team", StringComparison.Ordinal))
            {
                response["errors"] = new JsonArray(new JsonObject
                {
                    ["type"] = "INSUFFICIENT_SCOPES",
                    ["locations"] = new JsonArray(new JsonObject { ["line"] = 12, ["column"] = 120 }),
                    ["message"] = "Your token has not been granted the required scopes to execute this query. The 'slug' field requires one of the following scopes: "
                        + "['read:org', 'read:discussion'], but your token has only been granted the: ['repo'] scopes. Please modify your token's scopes at: https://github.com/settings/tokens.",
                });
            }
            else if (Error is { } error)
            {
                response["data"] = null;
                response["errors"] = new JsonArray(new JsonObject { ["type"] = error.Type, ["message"] = error.Message, ["path"] = new JsonArray("repository") });
            }
            else if (query.Contains("viewer { login name }", StringComparison.Ordinal))
            {
                response["data"] = new JsonObject { ["viewer"] = new JsonObject { ["login"] = Me, ["name"] = "Alex T" } };
            }
            else if (query.Contains("pullRequests(first: 20", StringComparison.Ordinal))
            {
                response = List(variables);
            }
            else
            {
                var source = query.Contains("...Threads", StringComparison.Ordinal) ? Threads : Details;
                var repository = new JsonObject();
                foreach (Match alias in AliasPattern().Matches(query))
                {
                    var number = int.Parse(alias.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                    repository[alias.Groups[1].Value] = source.TryGetValue(number, out var node) ? node.DeepClone() : new JsonObject { ["timelineItems"] = new JsonObject { ["nodes"] = new JsonArray() } };
                }

                response["data"] = new JsonObject { ["repository"] = repository };
                if (DetailsError is { } detailsError)
                {
                    response["errors"] = new JsonArray(new JsonObject
                    {
                        ["type"] = detailsError.Type,
                        ["message"] = detailsError.Message,
                        ["path"] = new JsonArray("repository", "p0", "timelineItems", "nodes", 3, "author"),
                    });
                }
            }

            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json") };
            foreach (var (name, value) in Headers)
            {
                answer.Headers.TryAddWithoutValidation(name, value);
            }

            return answer;
        }

        private JsonObject List(JsonObject variables)
        {
            var start = variables["after"] is JsonValue after ? int.Parse(after.GetValue<string>()["cursor-".Length..], System.Globalization.CultureInfo.InvariantCulture) : 0;
            var page = PullRequests.Skip(start).Take(PageSize).ToList();
            var end = start + page.Count;
            var data = new JsonObject
            {
                ["viewer"] = new JsonObject { ["login"] = Me },
                ["rateLimit"] = new JsonObject { ["remaining"] = Remaining, ["resetAt"] = ResetAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) },
                ["repository"] = RepositoryHidden ? null : new JsonObject
                {
                    ["pullRequests"] = new JsonObject
                    {
                        ["pageInfo"] = new JsonObject { ["hasNextPage"] = end < PullRequests.Count, ["endCursor"] = $"cursor-{end}" },
                        ["nodes"] = new JsonArray([.. page.Select(p => p.DeepClone())]),
                    },
                },
            };
            var response = new JsonObject { ["data"] = data };
            if (variables["checks"]?.GetValue<bool>() == true)
            {
                data["mine"] = MineError is null ? new JsonObject { ["nodes"] = new JsonArray([.. Mine.Select(p => p.DeepClone())]) } : null;
            }

            var errors = new JsonArray();
            if (RepositoryHidden)
            {
                errors.Add(new JsonObject { ["type"] = "NOT_FOUND", ["message"] = "Could not resolve to a Repository with the name 'acme/payments-api'.", ["path"] = new JsonArray("repository") });
            }

            if (MineError is { } mineError && variables["checks"]?.GetValue<bool>() == true)
            {
                errors.Add(new JsonObject { ["type"] = mineError.Type, ["message"] = mineError.Message, ["path"] = new JsonArray("mine") });
            }

            if (errors.Count > 0)
            {
                response["errors"] = errors;
            }

            return response;
        }

        [GeneratedRegex(@"(p\d+): pullRequest\(number: (\d+)\)")]
        private static partial Regex AliasPattern();
    }
}
