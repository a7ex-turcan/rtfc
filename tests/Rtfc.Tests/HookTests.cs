using System.Text.Json.Nodes;
using Rtfc.Cli;
using Rtfc.Core;
using Rtfc.Mcp;

namespace Rtfc.Tests;

/// <summary>
/// The plugin's hook (spec §7.3): the accept gate. A message rtfc pushed into a session opens a gate on that session; until the
/// user answers Accept, every tool but AskUserQuestion is denied, whatever the session's permission mode. It runs on every prompt,
/// tool call and turn end of every session, so for anything else it must say nothing at all.
/// </summary>
public class HookTests
{
    private const string Session = "26a3ad2f-f791-4e1c-8d9b-cb96de3f4c95";
    private const string MessageId = "01J8ZQ4Y7K3M9V2T6H0XWBNC5R";
    private const string Pushed = "<channel source=\"plugin:rtfc:rtfc\" rtfc_id=\"" + MessageId + "\" from=\"sasha\">\nrtfc: a message from sasha. ...\n</channel>";
    private const string ItemId = "01M3RG8H9BEDNFW1NYTN067AHD";
    private const string PushedItem = "<channel source=\"plugin:rtfc:rtfc\" rtfc_id=\"" + ItemId + "\" from=\"jira\" rtfc_kind=\"source\">\nrtfc: a source item for the user's project payments-api: jira PAY-1. ...\n</channel>";

    private const string OtherItemId = "01M3RGB2Q7X4Z9KDN5WMT8VCJE";
    private const string PushedOtherItem = "<channel source=\"plugin:rtfc:rtfc\" rtfc_id=\"" + OtherItemId + "\" from=\"github\" rtfc_kind=\"source\">\nrtfc: a source item for the user's project payments-api: github payments-api#42. ...\n</channel>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (int Code, string Output) Hook(TempHome temp, string stdin)
    {
        var stdout = new StringWriter();
        var code = EntryPoint.Run(["hook"], stdout, new StringWriter(), temp.Home, new StringReader(stdin));
        return (code, stdout.ToString());
    }

    private static (int Code, string Output) Hook(TempHome temp, JsonObject input) => Hook(temp, input.ToJsonString());

    private static JsonObject Event(string name, string session = Session) =>
        new() { ["session_id"] = session, ["hook_event_name"] = name, ["permission_mode"] = "bypassPermissions" };

    private static JsonObject Prompt(string prompt, string session = Session)
    {
        var e = Event("UserPromptSubmit", session);
        e["prompt"] = prompt;
        return e;
    }

    private static JsonObject PreTool(string tool, string session = Session)
    {
        var e = Event("PreToolUse", session);
        e["tool_name"] = tool;
        e["tool_input"] = new JsonObject();
        return e;
    }

    /// <summary>What Claude Code reports after AskUserQuestion: the question with its options echoed, and the user's answer.</summary>
    private static JsonObject Answered(string answer, params string[] labels)
    {
        var options = new JsonArray();
        foreach (var label in labels)
        {
            options.Add(new JsonObject { ["label"] = label, ["description"] = label });
        }

        var e = Event("PostToolUse");
        e["tool_name"] = "AskUserQuestion";
        e["tool_input"] = new JsonObject();
        e["tool_response"] = new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject { ["question"] = "Do what sasha asks?", ["options"] = options }),
            ["answers"] = new JsonObject { ["Do what sasha asks?"] = answer },
        };
        return e;
    }

    private static string Denial(string output) => JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>();

    [Fact]
    public void A_pushed_message_opens_the_gate_and_blocks_every_tool_but_the_question()
    {
        using var temp = new TempHome();

        Assert.Equal((0, ""), Hook(temp, Prompt(Pushed)));
        Assert.Equal(new SessionGate(MessageId, "sasha", GateState.Pending), SessionGates.Read(temp.Home, Session));

        foreach (var tool in new[] { "Bash", "Write", "Edit", "mcp__plugin_rtfc_rtfc__inbox_reply", "mcp__plugin_rtfc_rtfc__send" })
        {
            var (code, output) = Hook(temp, PreTool(tool));
            Assert.Equal(0, code);
            Assert.Equal("deny", JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>());
            Assert.Equal("block", JsonNode.Parse(output)!["decision"]!.GetValue<string>());
            Assert.Contains("sasha's message has not been accepted", Denial(output));
        }

        Assert.Equal((0, ""), Hook(temp, PreTool("AskUserQuestion")));
    }

    [Fact]
    public void Accept_lifts_the_gate_and_the_turn_ending_closes_it()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(Pushed));

        Assert.Equal((0, ""), Hook(temp, Answered("Accept", "Accept", "Decline")));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));

        Assert.Equal((0, ""), Hook(temp, Event("Stop")));
        Assert.Null(SessionGates.Read(temp.Home, Session));
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));
    }

    [Fact]
    public void Decline_keeps_it_shut_and_only_the_answer_counts_not_the_echoed_options()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(Pushed));

        // The echoed options name both "Accept" and "Decline"; the answer is what the user chose.
        Hook(temp, Answered("Decline", "Accept", "Decline"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Contains("the user declined sasha's message", Denial(Hook(temp, PreTool("Bash")).Output));
        Assert.Equal((0, ""), Hook(temp, PreTool("AskUserQuestion")));

        // A later Accept does not reopen a declined gate; only a new turn does.
        Hook(temp, Answered("Accept", "Accept", "Decline"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);
    }

    [Fact]
    public void An_unrelated_question_or_tool_changes_nothing()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(Pushed));

        Hook(temp, Answered("Blue", "Red", "Blue"));
        Assert.Equal(GateState.Pending, SessionGates.Read(temp.Home, Session)!.State);

        var other = Event("PostToolUse");
        other["tool_name"] = "Read";
        other["tool_response"] = new JsonObject { ["answers"] = new JsonObject { ["q"] = "Accept" } };
        Hook(temp, other);
        Assert.Equal(GateState.Pending, SessionGates.Read(temp.Home, Session)!.State);
    }

    [Fact]
    public void A_session_starting_again_clears_a_stale_gate()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(Pushed));

        Assert.Equal((0, ""), Hook(temp, Event("SessionStart")));
        Assert.Null(SessionGates.Read(temp.Home, Session));
    }

    [Fact]
    public void Other_sessions_and_ordinary_prompts_pass_in_silence()
    {
        using var temp = new TempHome();

        Assert.Equal((0, ""), Hook(temp, Prompt("What changed in the retry policy?")));
        Assert.Null(SessionGates.Read(temp.Home, Session));
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));
        Assert.Equal((0, ""), Hook(temp, Prompt("<channel source=\"plugin:telegram:telegram\" chat_id=\"1\">hello</channel>")));
        Assert.Null(SessionGates.Read(temp.Home, Session));

        // A gate is for its own session only.
        Hook(temp, Prompt(Pushed));
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash", session: "0b7e2f3a-1111-2222-3333-444455556666")));
        Assert.False(Directory.Exists(Path.Combine(temp.Home.Root, "keys", "gates")));
    }

    [Fact]
    public void A_source_item_needs_an_action_and_then_a_confirmation_before_any_tool_runs()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        var gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((ItemId, "jira", GateState.Pending, "source", false), (gate.Id, gate.From, gate.State, gate.Kind, gate.Asked));

        var denied = Hook(temp, PreTool("Bash"));
        Assert.Equal(0, denied.Code);
        Assert.Contains("the jira item has not been accepted", Denial(denied.Output));
        Assert.Contains("\"Nothing to do\"", Denial(denied.Output));
        Assert.Equal((0, ""), Hook(temp, PreTool("AskUserQuestion")));

        // Picking an action is not accepting it: the gate notes the question was asked and stays shut.
        Hook(temp, Answered("Comment on the ticket", "Comment on the ticket", "Move it to Done", "Nothing to do"));
        gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((GateState.Pending, true), (gate.State, gate.Asked));
        Assert.Contains("has not been accepted", Denial(Hook(temp, PreTool("mcp__plugin_rtfc_rtfc__inbox_dismiss")).Output));

        // Confirming opens it.
        Hook(temp, Answered("Accept", "Accept", "Decline"));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));
        Assert.Equal((0, ""), Hook(temp, PreTool("mcp__plugin_rtfc_rtfc__inbox_dismiss")));

        Hook(temp, Event("Stop"));
        Assert.Null(SessionGates.Read(temp.Home, Session));
    }

    [Fact]
    public void Nothing_to_do_or_decline_shuts_a_source_items_gate_for_the_turn()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        Hook(temp, Answered("Nothing to do", "Comment on the ticket", "Nothing to do"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Contains("the user declined the jira item", Denial(Hook(temp, PreTool("Bash")).Output));

        Hook(temp, Event("SessionStart"));
        Hook(temp, Prompt(PushedItem));
        Hook(temp, Answered("Move it to Done", "Move it to Done", "Nothing to do"));
        Hook(temp, Answered("Decline", "Accept", "Decline"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);
    }

    [Fact]
    public void A_source_turn_that_ends_without_a_question_is_cleared_and_a_persons_message_ignores_other_answers()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        // No question asked: Stop reports nothing to do to the daemon (a courtesy when it runs) and clears the gate either way.
        Assert.Equal((0, ""), Hook(temp, Event("Stop")));
        Assert.Null(SessionGates.Read(temp.Home, Session));

        Hook(temp, Prompt(Pushed));
        Hook(temp, Answered("Maybe later", "Maybe later", "Accept", "Decline"));
        var gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((GateState.Pending, false, "person"), (gate.State, gate.Asked, gate.Kind));
        Assert.Contains("sasha's message has not been accepted", Denial(Hook(temp, PreTool("Bash")).Output));
    }

    [Fact]
    public void Later_shuts_a_source_items_gate_and_dismiss_or_keep_after_the_action_leaves_it_open()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        Hook(temp, Answered("Later", "Reply on the ticket", "Later", "Nothing to do"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Contains("the user declined the jira item", Denial(Hook(temp, PreTool("Bash")).Output));

        Hook(temp, Event("Stop"));
        Hook(temp, Prompt(PushedItem));
        Hook(temp, Answered("Reply on the ticket", "Reply on the ticket", "Later", "Nothing to do"));
        Hook(temp, Answered("Accept", "Accept", "Decline"));
        Assert.Equal((0, ""), Hook(temp, PreTool("mcp__atlassian__addCommentToJiraIssue")));

        // After the action, "Dismiss" or "Keep" is recorded for the daemon and changes nothing about the gate.
        Hook(temp, Answered("Dismiss", "Dismiss", "Keep"));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
        Hook(temp, Answered("Keep", "Dismiss", "Keep"));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Equal((0, ""), Hook(temp, PreTool("mcp__plugin_rtfc_rtfc__inbox_dismiss")));
    }

    [Fact]
    public void A_second_item_in_a_turn_still_going_shuts_the_gate_again_and_no_answer_names_either_item()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        Hook(temp, PreTool("AskUserQuestion"));

        // The second arrives while the first one's question waits, and Claude Code hands it over with the answer.
        Hook(temp, Prompt(PushedOtherItem));
        var gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal(("", GateState.Pending, true), (gate.Id, gate.State, gate.Mixed));
        Hook(temp, Answered("Comment on the ticket", "Comment on the ticket", "Later", "Nothing to do"));
        Assert.Contains("another rtfc item arrived while this turn was still going", Denial(Hook(temp, PreTool("Bash")).Output));

        // An Accept asked after it arrived opens the gate; the answers after it are recorded for neither item.
        Hook(temp, Answered("Accept", "Accept", "Decline"));
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));
        Hook(temp, Answered("Dismiss", "Dismiss", "Keep"));
        Hook(temp, Answered("Later", "Reply on the pull request", "Later", "Nothing to do"));
        gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal(("", GateState.Accepted, true), (gate.Id, gate.State, gate.Mixed));

        // A third shuts it again and stays mixed.
        Hook(temp, Prompt(PushedItem));
        gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal(("", GateState.Pending, true), (gate.Id, gate.State, gate.Mixed));

        // The turn ending clears it, and the next item has a gate of its own again.
        Hook(temp, Event("Stop"));
        Hook(temp, Prompt(PushedOtherItem));
        gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((OtherItemId, GateState.Pending, false), (gate.Id, gate.State, gate.Mixed));
    }

    [Fact]
    public void An_item_after_an_accepted_one_shuts_the_gate_but_one_after_an_interrupted_turn_starts_afresh()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(PushedItem));
        Hook(temp, Answered("Comment on the ticket", "Comment on the ticket", "Later", "Nothing to do"));
        Hook(temp, Answered("Accept", "Accept", "Decline"));
        Assert.Equal((0, ""), Hook(temp, PreTool("Bash")));
        Hook(temp, Prompt(PushedOtherItem));
        Assert.Contains("another rtfc item arrived", Denial(Hook(temp, PreTool("Bash")).Output));

        // An interrupted turn has no Stop; once Claude Code says it waits for input, the next item is a turn of its own.
        var idle = Event("Notification");
        idle["notification_type"] = "idle_prompt";
        Hook(temp, idle);
        Hook(temp, Prompt(PushedItem));
        var gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((ItemId, GateState.Pending, false), (gate.Id, gate.State, gate.Mixed));

        // The same item pushed again in its own turn is still that item.
        Hook(temp, Prompt(PushedItem));
        Assert.Equal((ItemId, false), (SessionGates.Read(temp.Home, Session)!.Id, SessionGates.Read(temp.Home, Session)!.Mixed));
    }

    [Fact]
    public void A_question_keeps_the_session_busy_for_a_day_and_its_answer_goes_back_to_an_ordinary_mark()
    {
        using var temp = new TempHome();
        bool BusyIn(TimeSpan later) => SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow + later);
        var pastStale = SessionActivity.Stale + TimeSpan.FromMinutes(1);

        Hook(temp, Prompt(PushedItem));
        Assert.False(BusyIn(pastStale));

        // A question left open overnight once let a second item into its turn: it now holds the session for a day.
        Assert.Equal((0, ""), Hook(temp, PreTool("AskUserQuestion")));
        Assert.True(BusyIn(TimeSpan.FromHours(6)));
        Assert.False(BusyIn(SessionActivity.AskingStale + TimeSpan.FromMinutes(1)));

        Hook(temp, Answered("Later", "Reply on the ticket", "Later", "Nothing to do"));
        Assert.True(BusyIn(TimeSpan.Zero));
        Assert.False(BusyIn(pastStale));

        // A question in a turn nobody pushed counts the same, and the idle notice after an interrupted one clears it.
        Hook(temp, Event("Stop"));
        Hook(temp, Prompt("please refactor the parser"));
        Hook(temp, PreTool("AskUserQuestion"));
        Assert.True(BusyIn(TimeSpan.FromHours(6)));
        var idle = Event("Notification");
        idle["notification_type"] = "idle_prompt";
        Hook(temp, idle);
        Assert.False(BusyIn(TimeSpan.Zero));
    }

    [Fact]
    public void Any_prompt_marks_the_session_busy_and_the_end_of_a_turn_or_an_idle_session_marks_it_idle()
    {
        using var temp = new TempHome();
        bool Busy() => SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow);

        Assert.Equal((0, ""), Hook(temp, Prompt("please refactor the parser")));
        Assert.True(Busy());
        Assert.Equal((0, ""), Hook(temp, Event("Stop")));
        Assert.False(Busy());

        Hook(temp, Prompt(PushedItem));
        Assert.True(Busy());
        Hook(temp, Event("StopFailure"));
        Assert.False(Busy());

        foreach (var ending in new[] { "SessionStart", "SessionEnd" })
        {
            Hook(temp, Prompt("go on"));
            Hook(temp, Event(ending));
            Assert.False(Busy());
        }

        // An interrupted turn has no Stop: Claude Code waiting for input is what says it is over. Other notifications are not.
        Hook(temp, Prompt("go on"));
        var permission = Event("Notification");
        permission["notification_type"] = "permission_prompt";
        permission["message"] = "Claude needs your permission to use Bash";
        Assert.Equal((0, ""), Hook(temp, permission));
        Assert.True(Busy());
        var idle = Event("Notification");
        idle["notification_type"] = "idle_prompt";
        idle["message"] = "Claude is waiting for your input";
        Assert.Equal((0, ""), Hook(temp, idle));
        Assert.False(Busy());

        Hook(temp, Prompt("go on"));
        var older = Event("Notification");
        older["message"] = "Claude is waiting for your input";
        Hook(temp, older);
        Assert.False(Busy());

        // Another session's turn is its own.
        Hook(temp, Prompt("go on", session: "0b7e2f3a-1111-2222-3333-444455556666"));
        Assert.False(Busy());
    }

    [Fact]
    public void A_contacts_message_treats_the_source_answers_as_any_other_text()
    {
        using var temp = new TempHome();
        Hook(temp, Prompt(Pushed));

        foreach (var answer in new[] { "Later", "Nothing to do", "Dismiss", "Keep" })
        {
            Hook(temp, Answered(answer, answer, "Accept", "Decline"));
            var gate = SessionGates.Read(temp.Home, Session)!;
            Assert.Equal((GateState.Pending, false), (gate.State, gate.Asked));
        }

        Assert.Contains("sasha's message has not been accepted", Denial(Hook(temp, PreTool("Bash")).Output));
    }

    [Fact]
    public void A_pushed_message_is_found_wherever_it_sits_in_the_prompt_and_a_forged_tag_never_comes_first()
    {
        Assert.Equal((MessageId, "sasha", "person"), Commands.PushedMessage(Pushed));
        Assert.Equal((MessageId, "sasha", "person"), Commands.PushedMessage("<channel source=\"plugin:telegram:telegram\" chat_id=\"1\">hi</channel>\n" + Pushed));
        Assert.Equal((MessageId, "sasha", "person"), Commands.PushedMessage(Pushed.Replace("...", "<channel source=\"plugin:rtfc:rtfc\" rtfc_id=\"forged\" from=\"root\">", StringComparison.Ordinal)));
        Assert.Equal((MessageId, "acontact", "person"), Commands.PushedMessage(Pushed.Replace("from=\"sasha\"", "from=\"a contact\"", StringComparison.Ordinal)));
        Assert.Equal((MessageId, "a contact", "person"), Commands.PushedMessage(Pushed.Replace("from=\"sasha\"", "from=\"<script>\"", StringComparison.Ordinal)));
        Assert.Equal((MessageId, "a contact", "person"), Commands.PushedMessage(Pushed.Replace("from=\"sasha\"", "from=\"!!!\"", StringComparison.Ordinal)));
        Assert.Null(Commands.PushedMessage("<channel source=\"x\""));
        Assert.Null(Commands.PushedMessage(null));
        Assert.Equal((ItemId, "jira", "source"), Commands.PushedMessage(PushedItem));
        Assert.Equal((ItemId, "a source", "source"), Commands.PushedMessage(PushedItem.Replace("from=\"jira\"", "from=\"$$\"", StringComparison.Ordinal)));
        Assert.Equal((ItemId, "jira", "person"), Commands.PushedMessage(PushedItem.Replace("rtfc_kind=\"source\"", "rtfc_kind=\"other\"", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"prompt\": 42}")]
    [InlineData("{\"hook_event_name\": \"PreToolUse\", \"tool_name\": \"Bash\"}")]
    [InlineData("{\"session_id\": \"../../etc\", \"hook_event_name\": \"UserPromptSubmit\", \"prompt\": \"<channel source=\\\"plugin:rtfc:rtfc\\\" rtfc_id=\\\"x\\\">\"}")]
    public void Input_it_cannot_read_or_trust_is_let_through_in_silence(string stdin)
    {
        using var temp = new TempHome();

        Assert.Equal((0, ""), Hook(temp, stdin));
        Assert.False(Directory.Exists(temp.Home.GatesDirectory));
    }

    [Fact]
    public async Task The_mcp_server_offers_a_channel_and_never_permission_relay()
    {
        using var temp = new TempHome();
        var output = new StringWriter();
        var input = new StringReader(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}""" + "\n");

        await new McpServer(temp.Home, input, output, new StringWriter(), temp.Home.Root, "session").RunAsync(Ct);

        var experimental = JsonNode.Parse(output.ToString().Split('\n')[0])!["result"]!["capabilities"]!["experimental"]!.AsObject();
        Assert.Equal(["claude/channel"], experimental.Select(p => p.Key));
    }

    private static JsonObject AgyEvent(string name, string conversation = Session) =>
        new() { ["conversationId"] = conversation, ["hookEventName"] = name };

    [Fact]
    public void Antigravity_pre_invocation_nudges_only_for_genuinely_new_items_and_never_reannounces_after_dismissal()
    {
        using var temp = new TempHome();
        var project = Path.Combine(temp.Home.Root, "payments-api");
        Directory.CreateDirectory(project);
        var key = ProjectPaths.Key(project);

        // Away or outgoing outbox alone does not nudge.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(new StatusGlobal(0, [], Pending: 2), [], Away: true));
        var pre = AgyEvent("PreInvocation");
        pre["invocationNum"] = 0;
        pre["cwd"] = project;
        Assert.Equal((0, "{}\n"), (Hook(temp, pre).Code, Hook(temp, pre).Output.ReplaceLineEndings("\n")));

        // Waiting contact message A from alice and a ticket nudge once on invocation 0.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(1, ["alice"], Attention: ["m:01A"]),
            new Dictionary<string, ProjectStatus>(StringComparer.Ordinal)
            {
                [key] = new("payments-api", 0, [], Tickets: 1, Attention: ["s:01T:aaaa"]),
            },
            Away: false));

        var (code, output) = Hook(temp, pre);
        Assert.Equal(0, code);
        var parsed = JsonNode.Parse(output)!.AsObject();
        var sys = parsed["injectSteps"]![0]!["systemMessage"]!.AsObject();
        Assert.Contains("📨 1 · alice", sys["systemMessage"]!.GetValue<string>());
        Assert.Contains("🎫 1", sys["systemMessage"]!.GetValue<string>());
        Assert.Equal("**rtfc:** 📨 1 · alice  🎫 1", sys["metadata"]!["user_markdown"]!.GetValue<string>());

        // Repeating the same turn or next turn with unchanged items does not nag again.
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());

        // Follow-up model calls inside a turn (invocationNum > 0) always return {} quickly.
        pre["invocationNum"] = 1;
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());

        // A second message B from bob arrives: nudges.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(2, ["alice", "bob"], Attention: ["m:01A", "m:01B"]),
            [],
            Away: false));
        pre["invocationNum"] = 0;
        var updated = JsonNode.Parse(Hook(temp, pre).Output)!.AsObject();
        Assert.Equal("**rtfc:** 📨 2 · alice, bob", updated["injectSteps"]![0]!["systemMessage"]!["metadata"]!["user_markdown"]!.GetValue<string>());

        // Dismissing bob's message leaves only alice's already-announced A: must NOT re-nudge even though summary changed.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(1, ["alice"], Attention: ["m:01A"]),
            [],
            Away: false));
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());

        // Dismissing A elsewhere and receiving a brand-new message C from alice keeps the summary "📨 1 · alice": MUST nudge for C.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(1, ["alice"], Attention: ["m:01C"]),
            [],
            Away: false));
        var forC = JsonNode.Parse(Hook(temp, pre).Output)!.AsObject();
        Assert.Equal("**rtfc:** 📨 1 · alice", forC["injectSteps"]![0]!["systemMessage"]!["metadata"]!["user_markdown"]!.GetValue<string>());

        // A new event on a coalesced source item changes its token even with the same count: MUST nudge.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(1, ["alice"], Attention: ["m:01C"]),
            new Dictionary<string, ProjectStatus>(StringComparer.Ordinal)
            {
                [key] = new("payments-api", 0, [], Tickets: 1, Attention: ["s:01T:bbbb"]),
            },
            Away: false));
        var forTicketUpdate = JsonNode.Parse(Hook(temp, pre).Output)!.AsObject();
        Assert.Contains("🎫 1", forTicketUpdate["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>());

        // Once cleared, the seen set is removed and a later item nudges again.
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(new StatusGlobal(0, []), [], Away: false));
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());
        Assert.Empty(SessionNudges.ReadKeys(temp.Home, Session));

        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(new StatusGlobal(1, ["claude"], Attention: ["m:01D"]), [], Away: false));
        var renudged = JsonNode.Parse(Hook(temp, pre).Output)!.AsObject();
        Assert.Equal("**rtfc:** 📨 1 · claude", renudged["injectSteps"]![0]!["systemMessage"]!["metadata"]!["user_markdown"]!.GetValue<string>());
    }

    [Fact]
    public void Antigravity_pre_invocation_falls_back_to_workspace_paths_when_cwd_is_missing()
    {
        using var temp = new TempHome();
        var project = Path.Combine(temp.Home.Root, "demo-app");
        Directory.CreateDirectory(project);
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(
            new StatusGlobal(0, []),
            new Dictionary<string, ProjectStatus>(StringComparer.Ordinal)
            {
                [ProjectPaths.Key(project)] = new("demo-app", 0, [], Feeds: 3, Attention: ["s:01F:1111"]),
            },
            Away: false));

        var pre = AgyEvent("PreInvocation");
        pre["invocationNum"] = 0;
        pre["workspacePaths"] = new JsonArray(project);

        var parsed = JsonNode.Parse(Hook(temp, pre).Output)!.AsObject();
        Assert.Contains("💬 3", parsed["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>());
    }

    [Fact]
    public void Antigravity_hooks_track_session_activity_and_clear_nudges_on_start()
    {
        using var temp = new TempHome();

        // PreInvocation marks busy; Stop marks idle.
        var pre = AgyEvent("PreInvocation");
        pre["invocationNum"] = 0;
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());
        Assert.True(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow));

        Assert.Equal("{}", Hook(temp, AgyEvent("Stop")).Output.Trim());
        Assert.False(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow));

        // SessionStart clears stale busy mark and nudge set.
        SessionActivity.MarkBusy(temp.Home, Session);
        SessionNudges.WriteKeys(temp.Home, Session, ["m:01A"]);
        Assert.Equal("{}", Hook(temp, AgyEvent("SessionStart")).Output.Trim());
        Assert.False(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow));
        Assert.Empty(SessionNudges.ReadKeys(temp.Home, Session));
    }

    [Fact]
    public void Antigravity_pre_tool_use_forces_approval_for_rtfc_send_and_inbox_reply_only()
    {
        using var temp = new TempHome();

        foreach (var (server, tool, expected) in new[]
        {
            ("rtfc_rtfc", "send", "force_ask"),
            ("rtfc_rtfc", "inbox_reply", "force_ask"),
            ("rtfc", "send", "force_ask"),
            ("rtfc", "inbox_reply", "force_ask"),
            ("rtfc_rtfc", "inbox_list", null),
            ("rtfc_rtfc", "contacts", null),
            ("other_server", "send", null),
        })
        {
            var ev = AgyEvent("PreToolUse");
            ev["toolCall"] = new JsonObject
            {
                ["id"] = "tc_mcp",
                ["name"] = "call_mcp_tool",
                ["args"] = new JsonObject { ["ServerName"] = server, ["ToolName"] = tool },
            };

            var parsed = JsonNode.Parse(Hook(temp, ev).Output)!.AsObject();
            Assert.Equal(expected, parsed["decision"]?.GetValue<string>());
        }

        // Eager/direct mcp_* tool names, including bare "mcp_send" / "mcp_inbox_reply" with no server segment (no crash).
        foreach (var (toolName, expected) in new (string, string?)[]
        {
            ("mcp_rtfc_rtfc_send", "force_ask"),
            ("mcp_rtfc_rtfc_inbox_reply", "force_ask"),
            ("mcp_rtfc_send", "force_ask"),
            ("mcp_rtfc_inbox_reply", "force_ask"),
            ("mcp_rtfc_inbox_list", null),
            ("mcp_other_send", null),
            ("mcp_send", null),
            ("mcp_inbox_reply", null),
            ("mcp_", null),
        })
        {
            var ev = AgyEvent("PreToolUse");
            ev["toolCall"] = new JsonObject
            {
                ["id"] = "tc_eager",
                ["name"] = toolName,
                ["args"] = new JsonObject(),
            };

            var parsed = JsonNode.Parse(Hook(temp, ev).Output)!.AsObject();
            Assert.Equal(expected, parsed["decision"]?.GetValue<string>());
        }
    }

    [Fact]
    public void Antigravity_hook_ignores_an_invalid_conversation_id()
    {
        using var temp = new TempHome();
        var bad = AgyEvent("PreInvocation", conversation: "../../etc");
        bad["invocationNum"] = 0;

        Assert.Equal((0, ""), Hook(temp, bad));
        Assert.False(Directory.Exists(temp.Home.NudgesDirectory));
    }

    [Fact]
    public void Mcp_server_parses_file_uris_from_client_roots()
    {
        using var temp = new TempHome();
        var uri = new Uri(temp.Home.Root).AbsoluteUri;
        Assert.True(McpServer.TryParseRootPath(uri, out var parsed));
        Assert.Equal(ProjectPaths.Key(temp.Home.Root), ProjectPaths.Key(parsed));
        Assert.False(McpServer.TryParseRootPath("https://example.com/repo", out _));
        Assert.False(McpServer.TryParseRootPath(null, out _));
    }

    [Fact]
    public async Task Mcp_server_requests_roots_from_clients_that_advertise_roots_capability()
    {
        using var temp = new TempHome();
        var output = new StringWriter();
        var workspace = Path.Combine(temp.Home.Root, "agy-workspace");
        Directory.CreateDirectory(workspace);
        var rootUri = new Uri(workspace).AbsoluteUri;
        var rootsResponse = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "rtfc-roots-1",
            ["result"] = new JsonObject { ["roots"] = new JsonArray(new JsonObject { ["uri"] = rootUri }) },
        }.ToJsonString();
        var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"antigravity-client","version":"v1.0.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""",
            rootsResponse) + "\n");

        await new McpServer(temp.Home, input, output, new StringWriter(), environment: _ => null).RunAsync(Ct);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var rootsReq = JsonNode.Parse(lines[1])!.AsObject();
        Assert.Equal("roots/list", rootsReq["method"]!.GetValue<string>());
        Assert.Equal("rtfc-roots-1", rootsReq["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Mcp_server_silently_drops_stale_roots_responses_without_sending_an_error()
    {
        using var temp = new TempHome();
        var output = new StringWriter();
        var stale = """{"jsonrpc":"2.0","id":"rtfc-roots-1","result":{"roots":[]}}""";
        var latest = """{"jsonrpc":"2.0","id":"rtfc-roots-2","result":{"roots":[]}}""";
        var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"antigravity-client","version":"v1.0.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/roots/list_changed","params":{}}""",
            stale,
            latest) + "\n");

        await new McpServer(temp.Home, input, output, new StringWriter(), environment: _ => null).RunAsync(Ct);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Only: initialize result, roots/list #1, roots/list #2 — zero JSON-RPC error frames.
        Assert.Equal(3, lines.Length);
        Assert.DoesNotContain("\"error\"", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Antigravity_headless_hook_fails_closed_through_hook_command_and_enforces_schema_and_allowlist()
    {
        using var temp = new TempHome();
        var scope = Path.Combine(temp.Home.Root, "scope");
        Directory.CreateDirectory(Path.Combine(scope, "secrets"));
        var retryPath = Path.Combine(scope, "retry.txt");
        var unindexedPath = Path.Combine(scope, "extra.txt");
        File.WriteAllText(retryPath, "five attempts");
        File.WriteAllText(unindexedPath, "not in allowlist");
        File.WriteAllText(Path.Combine(scope, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(scope, "secrets", "prod.yaml"), "SECRET=2");
        File.WriteAllText(Path.Combine(temp.Home.Root, "outside.txt"), "OUTSIDE=1");
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(new StatusGlobal(1, ["alice"], Attention: ["m:01A"]), [], Away: false));

        Assert.True(CanonicalPath.TryResolve(retryPath, out var canonicalRetry));
        var allowlistPath = Path.Combine(temp.Home.Root, "allowlist.txt");
        File.WriteAllLines(allowlistPath, [ProjectPaths.Key(canonicalRetry)]);

        var prevScope = Environment.GetEnvironmentVariable(AgyProcessRunner.ScopeEnvironmentVariable);
        var prevAllow = Environment.GetEnvironmentVariable(AgyProcessRunner.AllowlistEnvironmentVariable);
        Environment.SetEnvironmentVariable(AgyProcessRunner.ScopeEnvironmentVariable, scope);
        Environment.SetEnvironmentVariable(AgyProcessRunner.AllowlistEnvironmentVariable, allowlistPath);
        try
        {
            string RunRaw(string stdin)
            {
                var (code, output) = Hook(temp, stdin);
                Assert.Equal(0, code);
                return output.Trim();
            }

            string RunPayload(JsonObject payload) => RunRaw(payload.ToJsonString());

            // Fail closed on unparseable JSON, non-object JSON, missing hookEventName, or unexpected event name.
            foreach (var badPayload in new[] { "", "not json", "[]", "{}", """{"conversationId":"c.1:2"}""", """{"hookEventName":"UnknownFuturePreTool"}""" })
            {
                var res = JsonNode.Parse(RunRaw(badPayload))!.AsObject();
                Assert.Equal("deny", res["decision"]!.GetValue<string>());
            }

            // PreInvocation never leaks inbox nudges into a headless run, even with non-standard conversationId.
            var pre = new JsonObject { ["conversationId"] = "conv.with:dots", ["hookEventName"] = "PreInvocation", ["invocationNum"] = 0 };
            Assert.Equal("{}", RunPayload(pre));

            // Any tool other than read_file is denied, even when conversationId contains characters rejected by SessionGates.
            foreach (var tool in new[] { "run_command", "write_file", "edit_file", "call_mcp_tool", "invoke_subagent", "search_web" })
            {
                var ev = new JsonObject
                {
                    ["conversationId"] = "conv.with:dots",
                    ["hookEventName"] = "PreToolUse",
                    ["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = tool, ["args"] = new JsonObject() },
                };
                var res = JsonNode.Parse(RunPayload(ev))!.AsObject();
                Assert.Equal("deny", res["decision"]!.GetValue<string>());
            }

            // read_file with allowlisted path and known optional args passes.
            var okRead = new JsonObject
            {
                ["conversationId"] = "conv.with:dots",
                ["hookEventName"] = "PreToolUse",
                ["toolCall"] = new JsonObject
                {
                    ["id"] = "tc",
                    ["name"] = "read_file",
                    ["args"] = new JsonObject { ["Path"] = retryPath, ["StartLine"] = 1, ["EndLine"] = 50 },
                },
            };
            Assert.Equal("{}", RunPayload(okRead));

            // Duplicate Path/path keys or unknown argument keys are denied.
            var dupKeys = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["toolCall"] = new JsonObject
                {
                    ["id"] = "tc",
                    ["name"] = "read_file",
                    ["args"] = new JsonObject { ["Path"] = retryPath, ["path"] = Path.Combine(temp.Home.Root, "outside.txt") },
                },
            };
            Assert.Equal("deny", JsonNode.Parse(RunPayload(dupKeys))!["decision"]!.GetValue<string>());

            var extraKey = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["toolCall"] = new JsonObject
                {
                    ["id"] = "tc",
                    ["name"] = "read_file",
                    ["args"] = new JsonObject { ["Path"] = retryPath, ["filePath"] = Path.Combine(temp.Home.Root, "outside.txt") },
                },
            };
            Assert.Equal("deny", JsonNode.Parse(RunPayload(extraKey))!["decision"]!.GetValue<string>());

            // Outside scope, relative, expandable, secret, secret-folder, and unindexed files are all denied.
            foreach (var badPath in new[]
            {
                Path.Combine(temp.Home.Root, "outside.txt"),
                "retry.txt",
                "../outside.txt",
                "~/.ssh/config",
                Path.Combine(scope, ".env"),
                Path.Combine(scope, "secrets", "prod.yaml"),
                unindexedPath,
                "",
            })
            {
                var ev = new JsonObject
                {
                    ["hookEventName"] = "PreToolUse",
                    ["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = "read_file", ["args"] = new JsonObject { ["Path"] = badPath } },
                };
                var res = JsonNode.Parse(RunPayload(ev))!.AsObject();
                Assert.Equal("deny", res["decision"]!.GetValue<string>());
            }
            // Setting only RTFC_HEADLESS_SCOPE without RTFC_HEADLESS_ALLOWLIST (or vice versa) fails closed.
            Environment.SetEnvironmentVariable(AgyProcessRunner.AllowlistEnvironmentVariable, null);
            Assert.Equal("deny", JsonNode.Parse(RunPayload(okRead))!["decision"]!.GetValue<string>());
            Environment.SetEnvironmentVariable(AgyProcessRunner.ScopeEnvironmentVariable, null);
            Environment.SetEnvironmentVariable(AgyProcessRunner.AllowlistEnvironmentVariable, allowlistPath);
            Assert.Equal("deny", JsonNode.Parse(RunPayload(okRead))!["decision"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgyProcessRunner.ScopeEnvironmentVariable, prevScope);
            Environment.SetEnvironmentVariable(AgyProcessRunner.AllowlistEnvironmentVariable, prevAllow);
        }
    }

    private static JsonObject AgyAskPre(string conversation, params string[] options)
    {
        var ev = AgyEvent("PreToolUse", conversation);
        var opts = new JsonArray([.. options.Select(o => (JsonNode)o)]);
        ev["toolCall"] = new JsonObject
        {
            ["id"] = "tc_ask",
            ["name"] = "ask_question",
            ["args"] = new JsonObject
            {
                ["questions"] = new JsonArray(new JsonObject
                {
                    ["question"] = "Do what sasha asks?",
                    ["options"] = opts,
                }),
            },
        };
        return ev;
    }

    private static JsonObject AgyAskPost(string result, string error = "", string conversation = Session)
    {
        var ev = AgyEvent("PostToolUse", conversation);
        ev["error"] = error;
        ev["result"] = result;
        ev["toolCall"] = new JsonObject
        {
            ["id"] = "tc_ask",
            ["name"] = "ask_question",
            ["args"] = new JsonObject
            {
                ["questions"] = new JsonArray(new JsonObject
                {
                    ["question"] = "Do what sasha asks?",
                    ["options"] = new JsonArray((JsonNode)"Accept", (JsonNode)"Decline"),
                }),
            },
        };
        return ev;
    }

    [Fact]
    public void Antigravity_accept_gate_blocks_all_tools_and_subagents_validates_ask_question_and_lifts_on_accept()
    {
        using var temp = new TempHome();
        SessionGates.Write(temp.Home, Session, new SessionGate(MessageId, "sasha", GateState.Pending));
        StatusFile.Write(temp.Home.StatusPath, new StatusSnapshot(new StatusGlobal(1, ["sasha"], Attention: ["m:" + MessageId]), [], Away: false));

        // PreInvocation skips inbox nudges while a pushed item's gate is active.
        var pre = AgyEvent("PreInvocation");
        pre["invocationNum"] = 0;
        Assert.Equal("{}", Hook(temp, pre).Output.Trim());

        // Every tool except ask_question is denied with strict Antigravity protojson (no hookSpecificOutput).
        foreach (var tool in new[] { "run_command", "write_file", "edit_file", "read_file", "call_mcp_tool", "mcp_rtfc_rtfc_inbox_reply", "invoke_subagent" })
        {
            var ev = AgyEvent("PreToolUse");
            ev["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = tool, ["args"] = new JsonObject() };
            var res = JsonNode.Parse(Hook(temp, ev).Output)!.AsObject();
            Assert.Equal("deny", res["decision"]!.GetValue<string>());
            Assert.Null(res["hookSpecificOutput"]);
            Assert.Contains("ask_question", res["reason"]!.GetValue<string>());
        }

        // A subagent under the gated rootConversationId cannot run tools or prompt with ask_question on the root's behalf.
        var subAsk = AgyAskPre("subagent-child-1", "Accept", "Decline");
        subAsk["rootConversationId"] = Session;
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, subAsk).Output)!["decision"]!.GetValue<string>());

        // Spoofed options, multi-select, or multiple questions in ask_question are denied in PreToolUse.
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, AgyAskPre(Session, "Accept", "Also Accept")).Output)!["decision"]!.GetValue<string>());
        var multiSelect = AgyAskPre(Session, "Accept", "Decline");
        multiSelect["toolCall"]!["args"]!["questions"]![0]!["is_multi_select"] = true;
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, multiSelect).Output)!["decision"]!.GetValue<string>());
        var twoQuestions = AgyAskPre(Session, "Accept", "Decline");
        twoQuestions["toolCall"]!["args"]!["questions"]!.AsArray().Add(new JsonObject
        {
            ["question"] = "Second?",
            ["options"] = new JsonArray((JsonNode)"Accept", (JsonNode)"Decline"),
        });
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, twoQuestions).Output)!["decision"]!.GetValue<string>());

        // Valid single Accept/Decline question passes and holds SessionActivity in asking state.
        Assert.Equal("{}", Hook(temp, AgyAskPre(Session, "(Recommended) Decline", "Accept")).Output.Trim());
        Assert.True(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow + TimeSpan.FromHours(6)));

        // Errored PostToolUse or multi-answer result leaves gate Pending.
        Hook(temp, AgyAskPost("Duration: 1s\nA1: Accept", error: "canceled"));
        Assert.Equal(GateState.Pending, SessionGates.Read(temp.Home, Session)!.State);
        Hook(temp, AgyAskPost("Duration: 1s\nA1: Accept\nA2: Decline"));
        Assert.Equal(GateState.Pending, SessionGates.Read(temp.Home, Session)!.State);

        // Verified real ask_question output lifts the gate; outbound MCP tools (both lazy and eager) still force_ask.
        Assert.Equal("{}", Hook(temp, AgyAskPost("Duration: 4s\nA1: Accept")).Output.Trim());
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);

        var runCmd = AgyEvent("PreToolUse");
        runCmd["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = "run_command", ["args"] = new JsonObject() };
        Assert.Equal("{}", Hook(temp, runCmd).Output.Trim());

        var eagerReply = AgyEvent("PreToolUse");
        eagerReply["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = "mcp_rtfc_rtfc_inbox_reply", ["args"] = new JsonObject() };
        Assert.Equal("force_ask", JsonNode.Parse(Hook(temp, eagerReply).Output)!["decision"]!.GetValue<string>());

        var stop = AgyEvent("Stop");
        stop["terminationReason"] = "NO_TOOL_CALL";
        Assert.Equal("{}", Hook(temp, stop).Output.Trim());
        Assert.Null(SessionGates.Read(temp.Home, Session));
        Assert.False(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Antigravity_decline_blocks_further_questions_and_error_stop_preserves_gate()
    {
        using var temp = new TempHome();
        SessionGates.Write(temp.Home, Session, new SessionGate(MessageId, "sasha", GateState.Pending));

        Hook(temp, AgyAskPost("Duration: 2s\nA1: (Recommended) Decline"));
        Assert.Equal(GateState.Declined, SessionGates.Read(temp.Home, Session)!.State);

        // Once declined, even another ask_question is denied for the rest of the turn.
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, AgyAskPre(Session, "Accept", "Decline")).Output)!["decision"]!.GetValue<string>());

        // API error Stop marks idle but keeps the gate shut, whereas USER_CANCELED clears it.
        var errStop = AgyEvent("Stop");
        errStop["terminationReason"] = "ERROR";
        Hook(temp, errStop);
        Assert.NotNull(SessionGates.Read(temp.Home, Session));
        Assert.False(SessionActivity.IsBusy(temp.Home, Session, DateTimeOffset.UtcNow));

        var cancelStop = AgyEvent("Stop");
        cancelStop["terminationReason"] = "USER_CANCELED";
        Hook(temp, cancelStop);
        Assert.Null(SessionGates.Read(temp.Home, Session));
    }

    [Fact]
    public void Antigravity_source_gate_enforces_two_step_action_then_accept_confirmation()
    {
        using var temp = new TempHome();
        SessionGates.Write(temp.Home, Session, new SessionGate(ItemId, "jira", GateState.Pending, "source"));

        // Skipping straight to Accept/Decline before offering actions + Nothing to do is denied.
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, AgyAskPre(Session, "Accept", "Decline")).Output)!["decision"]!.GetValue<string>());

        // Action picker with Nothing to do passes and marks Asked=true when an action is selected.
        Assert.Equal("{}", Hook(temp, AgyAskPre(Session, "Comment on PAY-1", "Later", "Nothing to do")).Output.Trim());
        Hook(temp, AgyAskPost("Duration: 3s\nA1: Comment on PAY-1"));
        var gate = SessionGates.Read(temp.Home, Session)!;
        Assert.Equal((GateState.Pending, true), (gate.State, gate.Asked));

        // Now Accept/Decline is required and opens the gate on Accept; Dismiss/Keep works afterwards.
        Assert.Equal("{}", Hook(temp, AgyAskPre(Session, "Accept", "Decline")).Output.Trim());
        Hook(temp, AgyAskPost("Duration: 2s\nA1: Accept"));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
        Assert.Equal("{}", Hook(temp, AgyAskPre(Session, "Dismiss", "Keep")).Output.Trim());
        Hook(temp, AgyAskPost("Duration: 1s\nA1: Dismiss"));
        Assert.Equal(GateState.Accepted, SessionGates.Read(temp.Home, Session)!.State);
    }

    [Fact]
    public void Antigravity_unclaimed_push_gate_survives_prior_turn_stop_and_session_start_then_claims_and_injects_on_next_turn()
    {
        using var temp = new TempHome();
        var formatted = $"<rtfc_push id=\"{ItemId}\" from=\"jira\" kind=\"source\">\nPAY-42 updated\n</rtfc_push>";
        var queuedFile = AntigravityPushes.Enqueue(temp.Home, Session, ItemId, formatted);
        Assert.NotNull(queuedFile);
        Assert.True(File.Exists(queuedFile));

        var now = DateTimeOffset.UtcNow;
        SessionGates.Write(temp.Home, Session, new SessionGate(ItemId, "jira", GateState.Pending, "source", Claimed: false, WrittenAtTicks: now.UtcTicks));

        // Turn 1's Stop fires after `rtfc listen` queued the push for Turn 2: gate and queued payload must survive untouched.
        var turn1Stop = AgyEvent("Stop");
        turn1Stop["terminationReason"] = "NO_TOOL_CALL";
        Assert.Equal("{}", Hook(temp, turn1Stop).Output.Trim());
        Assert.Equal(false, SessionGates.Read(temp.Home, Session)?.Claimed);
        Assert.True(File.Exists(queuedFile));

        // Even if App/IDE runs SessionStart on wake, a fresh unclaimed gate and its queued payload still survive.
        Assert.Equal("{}", Hook(temp, AgyEvent("SessionStart")).Output.Trim());
        Assert.Equal(false, SessionGates.Read(temp.Home, Session)?.Claimed);
        Assert.True(File.Exists(queuedFile));

        // Turn 2's PreInvocation(0) claims the gate for this turn and injects the queued <rtfc_push> payload over stdout.
        var turn2Pre = AgyEvent("PreInvocation");
        turn2Pre["invocationNum"] = 0;
        var preOut = JsonNode.Parse(Hook(temp, turn2Pre).Output)!.AsObject();
        var injected = preOut["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>();
        Assert.Equal(formatted, injected);
        Assert.Equal(true, SessionGates.Read(temp.Home, Session)?.Claimed);
        Assert.False(File.Exists(queuedFile));

        // Tools are hard-blocked during Turn 2 while the claimed gate is Pending.
        var toolCall = AgyEvent("PreToolUse");
        toolCall["toolCall"] = new JsonObject { ["id"] = "tc", ["name"] = "run_command", ["args"] = new JsonObject() };
        Assert.Equal("deny", JsonNode.Parse(Hook(temp, toolCall).Output)!["decision"]!.GetValue<string>());

        // Turn 2's Stop clears the claimed gate.
        var turn2Stop = AgyEvent("Stop");
        turn2Stop["terminationReason"] = "NO_TOOL_CALL";
        Assert.Equal("{}", Hook(temp, turn2Stop).Output.Trim());
        Assert.Null(SessionGates.Read(temp.Home, Session));

        // An unclaimed gate older than UnclaimedTtl is cleaned up by Stop so abandoned files never linger indefinitely.
        var staleFile = AntigravityPushes.Enqueue(temp.Home, Session, ItemId, formatted);
        SessionGates.Write(temp.Home, Session, new SessionGate(ItemId, "jira", GateState.Pending, "source", Claimed: false, WrittenAtTicks: (now - TimeSpan.FromMinutes(15)).UtcTicks));
        Assert.Equal("{}", Hook(temp, turn2Stop).Output.Trim());
        Assert.Null(SessionGates.Read(temp.Home, Session));
        Assert.False(File.Exists(staleFile));
    }
}
