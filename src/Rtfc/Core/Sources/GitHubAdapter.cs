using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rtfc.Core.Sources;

/// <summary>
/// GitHub (spec §10.1), read-only, one repository per subscription, through the GraphQL API. Not the notifications feed the
/// spec first planned: those endpoints take only a classic token, whose narrowest private-repository scope is <c>repo</c>,
/// write included, and a notification names a reason (<c>comment</c>, <c>author</c>) rather than who said what. GraphQL takes a
/// fine-grained token with read-only permissions and gives the whole pull request in one query.
/// <para>
/// A poll is one query that lists the repository's pull requests by when they were last updated, down to the cursor, plus
/// the user's own open ones with the checks of their newest commit; then one query per ten changed pull requests reads the
/// newest part of their timelines. Every changed pull request is read, so a mention on one the user has no part in is caught.
/// On the user's own requests, other people's comments and reviews, approvals, requested changes, a merge, a close without
/// merging and failed checks become <c>comment_on_mine</c>, <c>approved</c>, <c>changes_requested</c>, <c>merged</c>,
/// <c>status_changed</c> and <c>build_failed_on_mine</c>; on any request, a review request naming the user (or a team the
/// subscription lists) is <c>review_requested</c>, a comment naming <c>@login</c> is <c>mentioned</c>, and an inline comment
/// in a thread the user started or wrote in is <c>reply_to_me</c>. Someone else's new request, and a draft marked ready, are
/// <c>opened</c>, which only subscriptions that name it get. A review is one event however many inline comments it carries.
/// The user's own actions and anything a bot wrote are never news; a bot may still merge, close, request a review or fail a check.
/// </para>
/// </summary>
public sealed class GitHubAdapter(HttpClient http) : ISourceAdapter
{
    public const string TypeName = "github";
    public const string DefaultUrl = "https://github.com";

    public static readonly TimeSpan FirstPollLookback = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxCatchUp = TimeSpan.FromDays(7);
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    /// <summary>Below this many points left in the hour, the next poll waits for the reset rather than spend them.</summary>
    public const int LowBudget = 200;

    private const int PageSize = 20;
    private const int MaxPages = 5;
    private const int PullRequestsPerQuery = 10;
    private const int TimelineDepth = 30;
    private const int SummaryLength = 300;

    private const string ItemTypes = "ISSUE_COMMENT, PULL_REQUEST_REVIEW, REVIEW_REQUESTED_EVENT, MERGED_EVENT, CLOSED_EVENT, READY_FOR_REVIEW_EVENT";

    private const string ListQuery = """
        query($owner: String!, $name: String!, $after: String, $checks: Boolean!, $mine: String!) {
          viewer { login }
          rateLimit { remaining resetAt }
          repository(owner: $owner, name: $name) {
            pullRequests(first: 20, after: $after, orderBy: {field: UPDATED_AT, direction: DESC}) {
              pageInfo { hasNextPage endCursor }
              nodes { number title url state isDraft createdAt updatedAt author { __typename login } }
            }
          }
          mine: search(type: ISSUE, first: 20, query: $mine) @include(if: $checks) {
            nodes {
              ... on PullRequest {
                number title url headRefOid
                statusCheckRollup {
                  state
                  contexts(first: 50) {
                    nodes {
                      __typename
                      ... on CheckRun { name conclusion completedAt checkSuite { workflowRun { workflow { name } } } }
                      ... on StatusContext { context state createdAt description }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    private const string DetailsFragment = """
        fragment Details on PullRequest {
          timelineItems(last: 30, itemTypes: [ITEM_TYPES]) {
            nodes {
              __typename
              ... on IssueComment { databaseId createdAt body author { __typename login } }
              ... on PullRequestReview {
                databaseId state submittedAt createdAt body author { __typename login }
                comments(first: 20) { totalCount nodes { databaseId body author { __typename login } replyTo { author { login } } } }
              }
              ... on ReviewRequestedEvent { id createdAt actor { __typename login } requestedReviewer { __typename ... on User { login } TEAM_FIELDS } }
              ... on MergedEvent { id createdAt actor { __typename login } }
              ... on ClosedEvent { id createdAt actor { __typename login } }
              ... on ReadyForReviewEvent { id createdAt actor { __typename login } }
            }
          }
        }
        """;

    /// <summary>
    /// The details fragment for one subscription. A team's slug is asked for only when the subscription lists teams: a classic
    /// token needs <c>read:org</c> for any field of a team, and GitHub refuses the whole query over it, not just the field.
    /// </summary>
    private static string Details(Target target) => DetailsFragment
        .Replace("ITEM_TYPES", ItemTypes, StringComparison.Ordinal)
        .Replace("TEAM_FIELDS", target.Teams.Count > 0 ? "... on Team { slug }" : "", StringComparison.Ordinal);

    private const string ThreadsFragment = """
        fragment Threads on PullRequest {
          reviewThreads(last: 100) { nodes { comments(first: 50) { nodes { databaseId author { login } } } } }
        }
        """;

    public string Type => TypeName;

    public async Task<SourceIdentity> IdentifyAsync(SourceAccount account, CancellationToken cancellationToken)
    {
        var (data, _) = await QueryAsync(account, "query { viewer { login name } }", new JsonObject(), DateTimeOffset.UtcNow, null, cancellationToken).ConfigureAwait(false);
        var viewer = data["viewer"] as JsonObject;
        var login = viewer?["login"]?.GetValue<string>();
        if (string.IsNullOrEmpty(login))
        {
            throw new SourceException("GitHub answered without a login; is it a personal access token?", permanent: true);
        }

        var name = viewer?["name"]?.GetValue<string>();
        return new SourceIdentity(login, string.IsNullOrWhiteSpace(name) ? login : $"{name} ({login})", TimeZone: null);
    }

    public async Task<PollResult> PollAsync(SourceAccount account, JsonObject selector, SourceCursor cursor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var target = Target.From(selector);
        var since = cursor.Watermark ?? now - FirstPollLookback;
        if (now - since > MaxCatchUp)
        {
            since = now - MaxCatchUp;
        }

        var window = since - Overlap;
        var poll = new Poll(target, window, now, new HashSet<string>(cursor.BoundaryIds, StringComparer.Ordinal));
        var latest = since;
        string? me = null;
        TimeSpan? retryAfter = null;
        JsonArray? mine = null;
        var changed = new List<JsonObject>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var variables = new JsonObject
            {
                ["owner"] = target.Owner,
                ["name"] = target.Name,
                ["after"] = after,
                ["checks"] = page == 0,
                ["mine"] = $"repo:{target.Owner}/{target.Name} is:pr is:open author:@me",
            };
            var (data, _) = await QueryAsync(account, ListQuery, variables, now, target, cancellationToken).ConfigureAwait(false);
            me ??= (data["viewer"] as JsonObject)?["login"]?.GetValue<string>();
            if (page == 0)
            {
                mine = (data["mine"] as JsonObject)?["nodes"] as JsonArray;
                retryAfter = BudgetWait(data["rateLimit"] as JsonObject, now);
            }

            var list = (data["repository"] as JsonObject ?? throw Invisible(account, target))["pullRequests"] as JsonObject;
            var stop = false;
            foreach (var pr in (list?["nodes"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var updated = ParseTime(pr["updatedAt"]?.GetValue<string>());
                if (updated is null || updated < window)
                {
                    stop = true;
                    break;
                }

                if (updated > latest)
                {
                    latest = updated.Value;
                }

                changed.Add(pr);
            }

            var info = list?["pageInfo"] as JsonObject;
            after = info?["endCursor"]?.GetValue<string>();
            if (stop || info?["hasNextPage"]?.GetValue<bool>() != true || after is null)
            {
                break;
            }
        }

        if (string.IsNullOrEmpty(me))
        {
            throw new SourceException("GitHub answered without the token's login.");
        }

        poll.Me = me;
        var details = new Dictionary<int, JsonObject>();
        foreach (var chunk in changed.Chunk(PullRequestsPerQuery))
        {
            var numbers = chunk.Select(pr => pr["number"]?.GetValue<int>() ?? 0).Where(n => n > 0).ToArray();
            var read = await ReadPullRequestsAsync(account, target, numbers, "Details", Details(target), now, cancellationToken).ConfigureAwait(false);
            foreach (var (number, node) in read)
            {
                details[number] = node;
            }
        }

        // A reply in a thread someone else started points at that thread's first comment, not at the user's reply in it. Only
        // the threads say whether the user wrote in one, so they are read for the few pull requests that need it.
        var needThreads = changed.Where(pr => !poll.IsMe(pr["author"] as JsonObject) && details.TryGetValue(Number(pr), out var d) && poll.NeedsThreads(d)).Select(Number).ToArray();
        if (needThreads.Length > 0)
        {
            var threads = await ReadPullRequestsAsync(account, target, needThreads, "Threads", ThreadsFragment, now, cancellationToken).ConfigureAwait(false);
            foreach (var (_, node) in threads)
            {
                poll.LearnThreads(node);
            }
        }

        foreach (var pr in changed)
        {
            poll.PullRequestEvents(pr, details.GetValueOrDefault(Number(pr)));
        }

        foreach (var pr in (mine ?? []).OfType<JsonObject>())
        {
            poll.FailedChecks(pr);
        }

        var events = poll.Events;
        events.Sort((a, b) => a.OccurredAt.CompareTo(b.OccurredAt));
        foreach (var e in events.Where(e => !poll.Timeless.Contains(e.ExternalId)))
        {
            if (e.OccurredAt > latest)
            {
                latest = e.OccurredAt;
            }
        }

        var watermark = latest > since ? latest : now - TimeSpan.FromMinutes(1);
        var boundary = poll.Timeless.Concat(poll.Candidates.Where(c => c.At >= watermark - Overlap).Select(c => c.Id)).Distinct(StringComparer.Ordinal).Take(500).ToArray();
        return new PollResult(events, new SourceCursor(watermark, boundary), retryAfter);
    }

    private static int Number(JsonObject pr) => pr["number"]?.GetValue<int>() ?? 0;

    /// <summary>Reads one fragment for several pull requests in one query, as aliases <c>p0</c>, <c>p1</c>, …: one request, not one each.</summary>
    private async Task<List<(int Number, JsonObject Node)>> ReadPullRequestsAsync(
        SourceAccount account, Target target, int[] numbers, string fragmentName, string fragment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var query = new StringBuilder("query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) {");
        for (var i = 0; i < numbers.Length; i++)
        {
            query.Append(CultureInfo.InvariantCulture, $" p{i}: pullRequest(number: {numbers[i]}) {{ ...{fragmentName} }}");
        }

        query.Append(" } }\n").Append(fragment);
        var (data, _) = await QueryAsync(account, query.ToString(), new JsonObject { ["owner"] = target.Owner, ["name"] = target.Name }, now, target, cancellationToken).ConfigureAwait(false);
        var repository = data["repository"] as JsonObject ?? throw Invisible(account, target);
        var read = new List<(int, JsonObject)>();
        for (var i = 0; i < numbers.Length; i++)
        {
            if (repository[$"p{i.ToString(CultureInfo.InvariantCulture)}"] is JsonObject node)
            {
                read.Add((numbers[i], node));
            }
        }

        return read;
    }

    /// <summary>The subscription's selector: <c>repo</c> as <c>owner/name</c>, and the optional <c>teams</c> and <c>ignore</c> lists.</summary>
    public sealed record Target(string Owner, string Name, HashSet<string> Teams, HashSet<string> Ignore)
    {
        public static Target From(JsonObject selector)
        {
            var repo = selector["repo"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (string.IsNullOrWhiteSpace(repo))
            {
                throw new SourceException("A GitHub subscription needs a \"repo\" selector, e.g. \"acme/payments-api\".", permanent: true);
            }

            var parts = repo.Split('/');
            if (parts.Length != 2 || !IsOwner(parts[0]) || !IsRepoName(parts[1]))
            {
                throw new SourceException($"The GitHub repository \"{repo}\" must be owner/name: an owner of letters, digits and '-', a name of letters, digits, '-', '_' and '.'.", permanent: true);
            }

            return new Target(parts[0], parts[1], Names(selector, "teams", IsTeamSlug), Names(selector, "ignore", IsOwner));
        }

        private static HashSet<string> Names(JsonObject selector, string field, Func<string, bool> valid)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selector[field] is null)
            {
                return names;
            }

            if (selector[field] is not JsonArray list)
            {
                throw new SourceException($"A GitHub subscription's \"{field}\" must be a list of names.", permanent: true);
            }

            foreach (var entry in list)
            {
                var name = entry is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                if (name is null || !valid(name))
                {
                    throw new SourceException($"A GitHub subscription's \"{field}\" holds something that is not a {(field == "teams" ? "team slug" : "login")}.", permanent: true);
                }

                names.Add(name);
            }

            return names;
        }
    }

    private static bool IsOwner(string value) => value.Length is > 0 and <= 39 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool IsRepoName(string value) => value.Length is > 0 and <= 100 && value is not ("." or "..") && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsTeamSlug(string value) => value.Length is > 0 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>One poll's reading of what it fetched: who the user is, what counts as a bot, and the events found so far.</summary>
    private sealed class Poll(Target target, DateTimeOffset window, DateTimeOffset now, HashSet<string> seen)
    {
        private readonly HashSet<long> _afterMine = [];

        public string Me { get; set; } = "";
        public List<SourceEvent> Events { get; } = [];
        public List<(string Id, DateTimeOffset At)> Candidates { get; } = [];

        /// <summary>Failed rollups, which carry no time: kept in the boundary for as long as they last, and never moving the watermark.</summary>
        public HashSet<string> Timeless { get; } = new(StringComparer.Ordinal);

        public bool IsMe(JsonObject? actor) => string.Equals(Login(actor), Me, StringComparison.OrdinalIgnoreCase);

        /// <summary>A GitHub App's account, anything named <c>…[bot]</c>, or a login the subscription lists under <c>ignore</c>.</summary>
        public bool IsBot(JsonObject? actor) =>
            actor?["__typename"]?.GetValue<string>() == "Bot"
            || (Login(actor) is { } login && (login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) || target.Ignore.Contains(login)));

        private bool Quiet(JsonObject? actor) => IsMe(actor) || IsBot(actor);

        /// <summary>Whether a pull request someone else wrote has a new review with an inline reply that only its thread can place.</summary>
        public bool NeedsThreads(JsonObject details) => Reviews(details).Any(r => !Quiet(r["author"] as JsonObject)
            && !Mentions(r, Me) && !RepliesToMe(r) && InlineComments(r).Any(c => c["replyTo"] is JsonObject));

        public void LearnThreads(JsonObject node)
        {
            foreach (var thread in ((node["reviewThreads"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var wrote = false;
                foreach (var comment in ((thread["comments"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (wrote && comment["databaseId"]?.GetValue<long>() is { } id)
                    {
                        _afterMine.Add(id);
                    }

                    wrote |= IsMe(comment["author"] as JsonObject);
                }
            }
        }

        private IEnumerable<JsonObject> Reviews(JsonObject details) => TimelineNodes(details).Where(n => Kind(n) == "PullRequestReview" && ReviewTime(n) > window);

        public void PullRequestEvents(JsonObject pr, JsonObject? details)
        {
            var number = Number(pr).ToString(CultureInfo.InvariantCulture);
            var key = $"github:{target.Owner}/{target.Name}#{number}";
            var title = $"{target.Name}#{number} {pr["title"]?.GetValue<string>() ?? ""}".Trim();
            var url = pr["url"]?.GetValue<string>() is { } u && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? u : $"https://github.com/{target.Owner}/{target.Name}/pull/{number}";
            var author = pr["author"] as JsonObject;
            var authorMe = IsMe(author);
            var nodes = details is null ? [] : TimelineNodes(details).ToList();
            var askedMe = false;

            // A draft opened and marked ready since the last poll is simply opened: it is not a draft any more.
            var openedNow = ParseTime(pr["createdAt"]?.GetValue<string>()) > window && !seen.Contains($"{key}:opened");

            void Add(string id, string type, string actor, string summary, DateTimeOffset? at)
            {
                if (at is not { } time || time <= window)
                {
                    return;
                }

                Candidates.Add((id, time));
                if (seen.Add(id))
                {
                    Events.Add(new SourceEvent(id, key, type, actor, title, summary, url, time));
                }
            }

            foreach (var node in nodes)
            {
                var actor = node["actor"] as JsonObject;
                var who = Name(actor ?? node["author"] as JsonObject);
                switch (Kind(node))
                {
                    case "ReviewRequestedEvent" when !IsMe(actor) && RequestedReviewer(node) is { } reviewer:
                        {
                            var at = ParseTime(node["createdAt"]?.GetValue<string>());
                            var again = nodes.Any(n => Kind(n) == "ReviewRequestedEvent" && RequestedReviewer(n) == reviewer && ParseTime(n["createdAt"]?.GetValue<string>()) < at);
                            var whom = reviewer.Length == 0 ? "you" : $"the {reviewer} team";
                            Add($"{key}:rr:{node["id"]?.GetValue<string>()}", SourceEventType.ReviewRequested, who, $"{who} asked {whom} to review it{(again ? " again" : "")}", at);
                            askedMe |= at > window;
                            break;
                        }

                    case "IssueComment" when !Quiet(node["author"] as JsonObject):
                        {
                            var body = node["body"]?.GetValue<string>();
                            var (type, verb) = GitHubAdapter.Mentions(body, Me) ? (SourceEventType.Mentioned, "mentioned you") : authorMe ? (SourceEventType.CommentOnMine, "commented") : ((string?)null, (string?)null);
                            if (type is not null)
                            {
                                Add($"{key}:c:{Id(node)}", type, who, Said(who, verb!, body, 0), ParseTime(node["createdAt"]?.GetValue<string>()));
                            }

                            break;
                        }

                    case "PullRequestReview" when !Quiet(node["author"] as JsonObject) && node["state"]?.GetValue<string>() is "APPROVED" or "CHANGES_REQUESTED" or "COMMENTED":
                        {
                            var state = node["state"]!.GetValue<string>();
                            var inline = InlineComments(node).ToList();
                            var count = (node["comments"] as JsonObject)?["totalCount"]?.GetValue<int>() ?? inline.Count;
                            var text = node["body"]?.GetValue<string>() is { Length: > 0 } body && !string.IsNullOrWhiteSpace(body) ? body : inline.Select(c => c["body"]?.GetValue<string>()).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b));
                            var (type, verb) = (authorMe, state) switch
                            {
                                (true, "APPROVED") => (SourceEventType.Approved, "approved it"),
                                (true, "CHANGES_REQUESTED") => (SourceEventType.ChangesRequested, "requested changes"),
                                _ when Mentions(node, Me) => (SourceEventType.Mentioned, "mentioned you"),
                                _ when RepliesToMe(node) || inline.Any(c => c["databaseId"]?.GetValue<long>() is { } id && _afterMine.Contains(id)) => (SourceEventType.ReplyToMe, "replied to your comment"),
                                (true, _) => (SourceEventType.CommentOnMine, "commented"),
                                _ => ((string?)null, (string?)null),
                            };
                            if (type is not null)
                            {
                                Add($"{key}:r:{Id(node)}", type, who, Said(who, verb!, text, count), ReviewTime(node));
                            }

                            break;
                        }

                    case "MergedEvent" when authorMe && !IsMe(actor):
                        Add($"{key}:merged", SourceEventType.Merged, who, $"{who} merged it", ParseTime(node["createdAt"]?.GetValue<string>()));
                        break;

                    case "ClosedEvent" when authorMe && !IsMe(actor) && pr["state"]?.GetValue<string>() == "CLOSED":
                        Add($"{key}:closed:{node["id"]?.GetValue<string>()}", SourceEventType.StatusChanged, who, $"{who} closed it without merging", ParseTime(node["createdAt"]?.GetValue<string>()));
                        break;

                    case "ReadyForReviewEvent" when !authorMe && !Quiet(actor) && !openedNow:
                        Add($"{key}:ready:{node["id"]?.GetValue<string>()}", SourceEventType.Opened, who, $"{who} marked it ready for review", ParseTime(node["createdAt"]?.GetValue<string>()));
                        break;
                }
            }

            // Someone else's new pull request, unless it asked the user to review it: that event already says it is new.
            if (!authorMe && !IsBot(author) && !askedMe && pr["state"]?.GetValue<string>() == "OPEN")
            {
                var who = Name(author);
                Add($"{key}:opened", SourceEventType.Opened, who, pr["isDraft"]?.GetValue<bool>() == true ? $"{who} opened it as a draft" : $"{who} opened it", ParseTime(pr["createdAt"]?.GetValue<string>()));
            }
        }

        /// <summary>
        /// The failed checks of the newest commit of one of the user's open pull requests. One event per check per commit, so a
        /// re-run that fails again is not news, and a new push that fails is. A fine-grained token reads commit statuses but not
        /// check runs, which GitHub hands it as empty entries; when the rollup failed and nothing that failed could be named, one
        /// event says the checks failed, once per commit.
        /// </summary>
        public void FailedChecks(JsonObject pr)
        {
            var number = Number(pr).ToString(CultureInfo.InvariantCulture);
            var key = $"github:{target.Owner}/{target.Name}#{number}";
            var title = $"{target.Name}#{number} {pr["title"]?.GetValue<string>() ?? ""}".Trim();
            var url = pr["url"]?.GetValue<string>() is { } u && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? u : $"https://github.com/{target.Owner}/{target.Name}/pull/{number}";
            var oid = pr["headRefOid"]?.GetValue<string>();
            var rollup = pr["statusCheckRollup"] as JsonObject;
            if (oid is null || rollup is null)
            {
                return;
            }

            var contexts = (rollup["contexts"] as JsonObject)?["nodes"] as JsonArray ?? [];
            var named = false;
            foreach (var context in contexts.OfType<JsonObject>())
            {
                var (name, failed, at, detail) = Kind(context) switch
                {
                    "CheckRun" => (
                        ((((context["checkSuite"] as JsonObject)?["workflowRun"] as JsonObject)?["workflow"] as JsonObject)?["name"]?.GetValue<string>() is { Length: > 0 } workflow ? $"{workflow} / " : "")
                            + (context["name"]?.GetValue<string>() ?? "a check"),
                        context["conclusion"]?.GetValue<string>() is "FAILURE" or "TIMED_OUT" or "STARTUP_FAILURE",
                        ParseTime(context["completedAt"]?.GetValue<string>()),
                        context["conclusion"]?.GetValue<string>() == "TIMED_OUT" ? "timed out" : null),
                    "StatusContext" => (
                        context["context"]?.GetValue<string>() ?? "a status",
                        context["state"]?.GetValue<string>() is "FAILURE" or "ERROR",
                        ParseTime(context["createdAt"]?.GetValue<string>()),
                        context["description"]?.GetValue<string>()),
                    _ => ("", false, null, null),
                };
                named |= failed;
                if (!failed || at is not { } time || time <= window)
                {
                    continue;
                }

                var id = $"{key}:check:{oid}:{name}";
                Candidates.Add((id, time));
                if (seen.Add(id))
                {
                    Events.Add(new SourceEvent(id, key, SourceEventType.BuildFailedOnMine, name, title, $"{name} failed" + (detail is { Length: > 0 } d ? $": {Shorten(d)}" : ""), url, time));
                }
            }

            if (!named && rollup["state"]?.GetValue<string>() is "FAILURE" or "ERROR")
            {
                var id = $"{key}:check:{oid}";
                var hidden = contexts.Any(c => c is null);
                Timeless.Add(id);
                if (seen.Add(id))
                {
                    Events.Add(new SourceEvent(id, key, SourceEventType.BuildFailedOnMine, "GitHub checks", title,
                        hidden ? "Checks failed on the newest commit; the token cannot read which (fine-grained tokens are not shown check runs)" : "Checks failed on the newest commit", url, now));
                }
            }
        }

        /// <summary>The user, or one of the subscription's teams, as a requested reviewer: "" for the user, the slug for a team.</summary>
        private string? RequestedReviewer(JsonObject node) => node["requestedReviewer"] as JsonObject is { } reviewer
            ? Kind(reviewer) switch
            {
                "User" when IsMe(reviewer) => "",
                "Team" when reviewer["slug"]?.GetValue<string>() is { } slug && target.Teams.Contains(slug) => slug,
                _ => null,
            }
            : null;

        private bool RepliesToMe(JsonObject review) => InlineComments(review).Any(c => IsMe((c["replyTo"] as JsonObject)?["author"] as JsonObject));

        private static bool Mentions(JsonObject review, string me) =>
            GitHubAdapter.Mentions(review["body"]?.GetValue<string>(), me) || InlineComments(review).Any(c => GitHubAdapter.Mentions(c["body"]?.GetValue<string>(), me));
    }

    private static IEnumerable<JsonObject> TimelineNodes(JsonObject details) => ((details["timelineItems"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>();

    private static IEnumerable<JsonObject> InlineComments(JsonObject review) => ((review["comments"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>();

    private static string? Kind(JsonObject node) => node["__typename"]?.GetValue<string>();

    private static string? Login(JsonObject? actor) => actor?["login"]?.GetValue<string>();

    private static string Name(JsonObject? actor) => Login(actor) is { Length: > 0 } login ? login : "Someone";

    private static string Id(JsonObject node) => node["databaseId"]?.GetValue<long>().ToString(CultureInfo.InvariantCulture) ?? node["id"]?.GetValue<string>() ?? "";

    private static DateTimeOffset? ReviewTime(JsonObject review) => ParseTime(review["submittedAt"]?.GetValue<string>() ?? review["createdAt"]?.GetValue<string>());

    /// <summary>"Eve requested changes: Please rename this (3 comments)": the review's text, or its first inline comment's, and how many it holds.</summary>
    private static string Said(string who, string verb, string? text, int comments) =>
        $"{who} {verb}" + (string.IsNullOrWhiteSpace(text) ? "" : $": {Shorten(text)}") + (comments > 1 ? $" ({comments.ToString(CultureInfo.InvariantCulture)} comments)" : "");

    /// <summary>
    /// <c>@login</c> as GitHub links it: not part of a longer word, an e-mail address or a team (<c>@org/team</c>). Case does not
    /// matter, as it does not for logins.
    /// </summary>
    public static bool Mentions(string? text, string login)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(login))
        {
            return false;
        }

        var needle = "@" + login;
        for (var i = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(needle, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = i == 0 ? ' ' : text[i - 1];
            var end = i + needle.Length;
            var after = end < text.Length ? text[end] : ' ';
            if (!char.IsAsciiLetterOrDigit(before) && before is not ('_' or '-' or '/' or '`') && !char.IsAsciiLetterOrDigit(after) && after is not ('-' or '/' or '_'))
            {
                return true;
            }
        }

        return false;
    }

    public static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= SummaryLength ? line : line[..(SummaryLength - 3)] + "...";
    }

    private static bool PathStartsWith(JsonObject error, string field) => (error["path"] as JsonArray)?.FirstOrDefault() is JsonValue v && v.TryGetValue<string>(out var s) && s == field;

    /// <summary>Waits for the hour's reset once the points left run low, so a busy hour does not end in refusals.</summary>
    private static TimeSpan? BudgetWait(JsonObject? rateLimit, DateTimeOffset now)
    {
        if (rateLimit?["remaining"]?.GetValue<int>() is not { } remaining || remaining >= LowBudget || ParseTime(rateLimit["resetAt"]?.GetValue<string>()) is not { } reset)
        {
            return null;
        }

        return Clamp(reset - now);
    }

    private static TimeSpan Clamp(TimeSpan wait) => wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait;

    private static SourceException Invisible(SourceAccount account, Target? target) => new(
        $"GitHub shows the token for {account.Name} no repository {(target is null ? "" : $"{target.Owner}/{target.Name} ")}(it answers as if there were none). "
        + "A fine-grained token sees only the repositories picked when it was made, under the owner chosen as its resource owner; if that owner is an organization "
        + "that requires approval of fine-grained tokens, the token reads only public repositories until an owner of the organization approves it.",
        permanent: true);

    /// <summary>
    /// One GraphQL call. GitHub answers most trouble with 200 and an <c>errors</c> list; this turns the kinds that polling again
    /// would not fix (a repository the token cannot see, single sign-on, a missing permission) into permanent errors whose text
    /// says what to do, and a used-up budget into a wait. Errors under <c>mine</c>, the checks part, and below a pull request
    /// are returned instead: a fine-grained token is not shown check runs, and the rest of the poll is still worth having.
    /// </summary>
    private async Task<(JsonObject Data, List<JsonObject> Errors)> QueryAsync(
        SourceAccount account, string query, JsonObject variables, DateTimeOffset now, Target? target, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlEndpoint(account.BaseUrl))
        {
            Content = new StringContent(new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("rtfc", EntryPoint.Version.Split('+')[0]));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException($"GitHub did not answer: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceException("GitHub timed out.");
        }

        using (response)
        {
            var body = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            var root = Parse(body);
            var message = Message(root) ?? (body.Length <= 200 ? body : body[..200]);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new SourceException(
                    $"GitHub refused the token for {account.Name} (401: {message}). It has expired or was revoked; make a new one and run `rtfc account add {account.Name} --type github` again.",
                    permanent: true, tokenRefused: true);
            }

            if (RateLimited(response, message, now) is { } wait)
            {
                throw new SourceException($"GitHub is rate-limiting the token for {account.Name}; waiting {(int)Math.Ceiling(wait.TotalMinutes)} min.", retryAfter: wait);
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw Refused(account, target, message);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SourceException($"GitHub answered {(int)response.StatusCode}: {message}", retryAfter: response.Headers.RetryAfter?.Delta);
            }

            if (root is null)
            {
                throw new SourceException("GitHub answered with something other than a JSON object.");
            }

            var errors = (root["errors"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var data = root["data"] as JsonObject;
            var returned = new List<JsonObject>();
            foreach (var error in errors)
            {
                var type = error["type"]?.GetValue<string>();
                var text = error["message"]?.GetValue<string>() ?? "";
                if (type == "RATE_LIMITED")
                {
                    var reset = Header(response, "x-ratelimit-reset") is { } epoch && long.TryParse(epoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                        ? Clamp(DateTimeOffset.FromUnixTimeSeconds(seconds) - now)
                        : TimeSpan.FromMinutes(15);
                    throw new SourceException($"GitHub's hourly budget for the token for {account.Name} is used up; waiting {(int)Math.Ceiling(reset.TotalMinutes)} min.", retryAfter: reset);
                }

                // The checks part, or anything deeper than a pull request itself: a node the query could not fill, such as a check
                // run a fine-grained token is not shown, which the rest of the answer does not need.
                if (data is not null && (PathStartsWith(error, "mine") || (error["path"] as JsonArray)?.Count > 2))
                {
                    returned.Add(error);
                    continue;
                }

                if (type == "NOT_FOUND" && PathStartsWith(error, "repository"))
                {
                    throw Invisible(account, target);
                }

                if (type == "FORBIDDEN" || text.Contains("not accessible", StringComparison.OrdinalIgnoreCase))
                {
                    throw Refused(account, target, text);
                }

                if (type == "INSUFFICIENT_SCOPES" || text.Contains("not been granted the required scopes", StringComparison.OrdinalIgnoreCase))
                {
                    throw Unscoped(account, target, text);
                }

                throw new SourceException($"GitHub answered with an error: {OneLine(text)}");
            }

            return (data ?? throw new SourceException("GitHub answered without data."), returned);
        }
    }

    private static SourceException Refused(SourceAccount account, Target? target, string message)
    {
        var owner = target?.Owner ?? "the organization";
        var hint = message.Contains("SAML", StringComparison.OrdinalIgnoreCase)
            ? $" {owner} uses SAML single sign-on: on GitHub, under Settings, Developer settings, Personal access tokens, choose Configure SSO next to the token and authorize it for {owner}."
            : " A fine-grained token needs read-only access to Metadata, Pull requests and Commit statuses on the repository; an organization can also forbid personal access tokens, or a lifetime over its limit.";
        return new SourceException($"GitHub refused the token for {account.Name}: {OneLine(message)}.{hint}", permanent: true);
    }

    /// <summary>A classic token without a scope the query needs; GitHub then refuses the whole query, so nothing comes through.</summary>
    private static SourceException Unscoped(SourceAccount account, Target? target, string message)
    {
        var hint = target?.Teams.Count > 0
            ? " The subscription lists `teams`, and a classic token needs `read:org` to say which team a review was asked of: add read:org to the token on GitHub (Settings, Developer settings, Personal access tokens, Tokens (classic)), or take `teams` out of the subscription."
            : " Add the scope GitHub names to the token on GitHub (Settings, Developer settings, Personal access tokens, Tokens (classic)), or use a fine-grained token with read-only Pull requests and Commit statuses.";
        return new SourceException($"GitHub refused a query for {account.Name}: {OneLine(message)}.{hint}", permanent: true);
    }

    /// <summary>A primary or secondary rate limit, by status and headers: how long to wait, or null when it is not one.</summary>
    private static TimeSpan? RateLimited(HttpResponseMessage response, string message, DateTimeOffset now)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            return null;
        }

        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return Clamp(delta);
        }

        if (Header(response, "x-ratelimit-remaining") == "0" && Header(response, "x-ratelimit-reset") is { } epoch
            && long.TryParse(epoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return Clamp(DateTimeOffset.FromUnixTimeSeconds(seconds) - now);
        }

        // A secondary limit without a header: GitHub asks for at least a minute, and more when it keeps happening.
        return response.StatusCode == HttpStatusCode.TooManyRequests || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromMinutes(5) : null;
    }

    private static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new SourceException($"GitHub's answer broke off: {ex.Message}");
        }
    }

    private static JsonObject? Parse(string body)
    {
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The message of a REST-style error (<c>{"message": …}</c>) or the first GraphQL error.</summary>
    private static string? Message(JsonObject? root) =>
        root?["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text
        : (root?["errors"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["message"] is JsonValue e && e.TryGetValue<string>(out var first) ? first
        : null;

    private static string OneLine(string text)
    {
        var line = new string(text.ReplaceLineEndings(" ").Where(c => !char.IsControl(c)).ToArray()).Trim().TrimEnd('.');
        return line.Length <= 300 ? line : line[..297] + "...";
    }

    /// <summary>
    /// github.com and api.github.com mean the public API; a GitHub Enterprise Cloud host under <c>ghe.com</c> answers at
    /// <c>api.&lt;host&gt;/graphql</c>; any other host is taken for GitHub Enterprise Server, at <c>&lt;host&gt;/api/graphql</c>.
    /// Only github.com was tried against the real thing.
    /// </summary>
    public static string GraphQlEndpoint(string baseUrl)
    {
        var uri = Uri.TryCreate(string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl, UriKind.Absolute, out var parsed) ? parsed : new Uri(DefaultUrl);
        var host = uri.Host.ToLowerInvariant();
        if (host is "github.com" or "api.github.com")
        {
            return "https://api.github.com/graphql";
        }

        if (host.EndsWith(".ghe.com", StringComparison.Ordinal))
        {
            return host.StartsWith("api.", StringComparison.Ordinal) ? $"https://{host}/graphql" : $"https://api.{host}/graphql";
        }

        return $"{uri.GetLeftPart(UriPartial.Authority)}/api/graphql";
    }
}
