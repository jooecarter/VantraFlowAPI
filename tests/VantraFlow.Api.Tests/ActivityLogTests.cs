using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using VantraFlow.Api.Controllers;
using VantraFlow.Api.Data;
using VantraFlow.Api.Models;
using VantraFlow.Api.Services.Engine;
using VantraFlow.Api.Services.Team;
using Xunit;

namespace VantraFlow.Api.Tests;

/// <summary>
/// The activity log's wider reach (db/017): who or what did it (a person, an API key, a run, Flow itself), the run,
/// and where from; the API's changes, failed runs and auto-pause; the filters; and the yearly prune.
/// </summary>
public sealed class ActivityLogTests
{
    private readonly FakeWorkspaces db = new();
    private readonly FakeTeam team = new(new FakeFlows());
    private readonly Guid ws;

    public ActivityLogTests()
    {
        ws = db.Add("Northwind", ("alex", FlowRoles.Owner), ("priya", FlowRoles.Admin), ("tom", FlowRoles.Member));
    }

    private ActivityController Activity(string sub) => new(db, team) { ControllerContext = TeamHttp.As(sub, new FakeActivity()) };

    private static string Sql => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "db", "017_activity_actors.sql"));

    [Fact]
    public void The_migration_is_azure_ready_stops_without_db_011_and_makes_the_probes_index_last()
    {
        var sql = Sql;
        Assert.DoesNotMatch(new Regex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase), sql);
        Assert.DoesNotMatch(new Regex(@"^\s*USE\s", RegexOptions.Multiline | RegexOptions.IgnoreCase), sql);
        foreach (var parser in new TSqlParser[] { new TSql160Parser(true), new TSql170Parser(true) })
        {
            parser.Parse(new StringReader(sql), out var errors);
            Assert.Empty(errors);
        }
        var outside = Regex.Replace(sql, @"EXEC\(N'(?:[^']|'')*'\);", "EXEC(...);");
        Assert.DoesNotMatch(new Regex(@"\b(CREATE\s+(UNIQUE\s+)?INDEX|CREATE\s+TABLE|ALTER\s+TABLE)\b", RegexOptions.IgnoreCase), outside);
        Assert.True(sql.IndexOf("THROW 51017", StringComparison.Ordinal) < sql.IndexOf("EXEC(N'", StringComparison.Ordinal));
        var last = Regex.Matches(sql, @"CREATE\s+(?:UNIQUE\s+)?INDEX\s+(\w+)", RegexOptions.IgnoreCase).Last().Groups[1].Value;
        Assert.Equal("IX_Activity_At", last);
        Assert.Contains("IX_Activity_At", TeamRepository.ActorsProbeSql);
        Assert.DoesNotContain("check_constraints", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("definition", TeamRepository.ActorsProbeSql, StringComparison.OrdinalIgnoreCase);
        foreach (var t in ActivityActors.All) Assert.Contains($"N''{t}''", sql);
    }

    [Fact]
    public void Both_reads_give_every_column_the_row_needs_so_the_log_reads_before_and_after_db_017()
    {
        static string[] Cols(string sql) =>
            Regex.Matches(Regex.Match(sql, @"SELECT TOP \(@Limit\)(.*?)FROM", RegexOptions.Singleline).Groups[1].Value, @"(?:AS\s+)?(\w+)\s*(?:,|$)")
                .Select(m => m.Groups[1].Value).ToArray();
        var full = Cols(TeamRepository.ActivitySql);
        Assert.Equal(full, Cols(TeamRepository.ActivityOldSql));
        Assert.Equal(typeof(ActivityRow).GetConstructors()[0].GetParameters().Select(p => p.Name), full, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("ActorType", TeamRepository.InsertActivitySql);
        Assert.DoesNotContain("ActorType", TeamRepository.InsertActivityOldSql);
    }

    [Fact]
    public async Task Lines_keep_who_or_what_did_it_the_run_and_where_from()
    {
        var writer = new ActivityLog(team, NullLogger<ActivityLog>.Instance);
        await writer.WriteAsync(new ActivityEntry(ws, "key_1", "Zapier", ActivityKinds.ApiFlowEnabled, "flw_a", "Welcome")
            { ActorType = ActivityActors.ApiKey, Ip = "203.0.113.9", UserAgent = new string('u', 400), RunId = "frn_1" });
        await writer.WriteAsync(new ActivityEntry(ws, "tom", "Tom", ActivityKinds.FlowEdited) { ActorType = "hacker" });
        Assert.Equal((ActivityActors.ApiKey, "203.0.113.9", 200, "frn_1"), (team.Activity[0].ActorType, team.Activity[0].Ip, team.Activity[0].UserAgent!.Length, team.Activity[0].RunId));
        Assert.Equal(ActivityActors.User, team.Activity[1].ActorType);

        // Before db/017 only people's changes are kept.
        team.ActorsReady = false;
        await writer.WriteAsync(new ActivityEntry(ws, "flow", "Vantra Flow", ActivityKinds.RunFailed) { ActorType = ActivityActors.Automation });
        await writer.WriteAsync(new ActivityEntry(ws, "tom", "Tom", ActivityKinds.FlowDeleted));
        Assert.Equal(3, team.Activity.Count);
    }

    [Fact]
    public void A_request_adds_its_address_and_browser()
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("::ffff:198.51.100.7");
        http.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0)";
        var e = ActivityLog.From(new ActivityEntry(ws, "tom", "Tom", ActivityKinds.FlowEdited), http);
        Assert.Equal(("198.51.100.7", "Mozilla/5.0 (Windows NT 10.0)"), (e.Ip, e.UserAgent));
        Assert.Null(ActivityLog.From(new ActivityEntry(ws, "tom", "Tom", ActivityKinds.FlowEdited), new DefaultHttpContext()).UserAgent);
    }

    private static ActionContext Api(string method, string path, string action, string? id = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        var route = new RouteData();
        if (id is not null) route.Values["id"] = id;
        return new ActionContext(http, route, new ControllerActionDescriptor { ActionName = action });
    }

    private DevCaller Caller() => new(new ApiKeyRow("key_9", ws, "Accounts sync", "vfk_abc", [], "flows:write", null, "alex", "Alex", DateTime.UtcNow, null, null, null),
        new HashSet<string>(), ws, "Northwind");

    [Fact]
    public void The_api_logs_each_change_it_makes_with_the_key_never_the_body()
    {
        var enabled = DevKeyFilter.Logged(Api("POST", "/api/v1/flows/flw_a/enable", nameof(ApiV1Controller.Enable), "flw_a"),
            new OkObjectResult(new JsonObject { ["id"] = "flw_a", ["name"] = "Welcome new leads" }), Caller())!;
        Assert.Equal((ActivityKinds.ApiFlowEnabled, ActivityActors.ApiKey, "key_9", "Accounts sync"), (enabled.Kind, enabled.ActorType, enabled.ActorId, enabled.ActorName));
        Assert.Equal(("flw_a", "Welcome new leads", "POST /api/v1/flows/flw_a/enable → 200"), (enabled.FlowId, enabled.FlowName, enabled.Detail));

        var run = DevKeyFilter.Logged(Api("POST", "/api/v1/flows/flw_a/runs", nameof(ApiV1Controller.RunNow), "flw_a"),
            new ObjectResult(new JsonObject { ["id"] = "frn_7", ["flowId"] = "flw_a", ["flowName"] = "Welcome", ["data"] = "secret" }) { StatusCode = 202 }, Caller())!;
        Assert.Equal((ActivityKinds.ApiRunStarted, "frn_7", "flw_a"), (run.Kind, run.RunId, run.FlowId));
        Assert.DoesNotContain("secret", run.Detail);

        Assert.Equal(ActivityKinds.ApiWebhookRemoved,
            DevKeyFilter.Logged(Api("DELETE", "/api/v1/webhooks/wh_1", nameof(ApiV1Controller.DeleteWebhook), "wh_1"), new NoContentResult(), Caller())!.Kind);
        Assert.Equal(ActivityKinds.ApiOther, DevKeyFilter.Logged(Api("POST", "/api/v1/new", "Something"), new OkResult(), Caller())!.Kind);
    }

    [Fact]
    public void Reads_refusals_and_idempotent_repeats_arent_logged()
    {
        Assert.Null(DevKeyFilter.Logged(Api("GET", "/api/v1/flows", nameof(ApiV1Controller.Enable)), new OkObjectResult(new JsonObject()), Caller()));
        Assert.Null(DevKeyFilter.Logged(Api("POST", "/api/v1/flows/x/enable", nameof(ApiV1Controller.Enable), "x"),
            new ObjectResult(new { error = "no" }) { StatusCode = 404 }, Caller()));
        Assert.Null(DevKeyFilter.Logged(Api("POST", "/api/v1/flows/x/runs", nameof(ApiV1Controller.RunNow), "x"),
            new ContentResult { StatusCode = 202, Content = "{}" }, Caller()));
    }

    [Fact]
    public void A_failed_run_is_logged_by_the_engine_with_the_step_never_the_error()
    {
        var def = FlowDefinition.Parse("""{"trigger":{"app":"schedule","event":"interval","config":{}},"steps":[{"id":"s1","type":"action","app":"http","action":"request","name":"Post to CRM","config":{}}]}""")!;
        var state = new RunState
        {
            Id = "frn_9", WorkspaceId = ws, FlowId = "flw_a", Definition = def, Data = new JsonObject(), Position = "s1",
            Status = RunStatuses.Failed, Error = "jo@example.com was refused",
        };
        var run = new RunRow(1, "frn_9", ws, "flw_a", "Welcome new leads", 4, "{}", "{}", null, "s1", 0, RunStatuses.Failed, false, null, null, 1,
            state.Error, DateTime.UtcNow, null, null, DateTime.UtcNow);
        var line = FlowWorker.FailedLine(run, state);
        Assert.Equal((ActivityActors.Automation, ActivityKinds.RunFailed, "frn_9", "Welcome new leads", 4), (line.ActorType, line.Kind, line.RunId, line.FlowName, line.Version));
        Assert.Equal("Stopped at “Post to CRM”", line.Detail);
        Assert.DoesNotContain("example.com", line.Detail);
    }

    private void Line(string actor, string type, string kind, DateTime at, string? flow = null, string? detail = null) =>
        team.Activity.Add(new ActivityRow(team.Activity.Count + 1, ws, at, actor, actor, kind, null, flow, null, detail, type, null, "203.0.113.1", "Mozilla/5.0"));

    [Fact]
    public async Task Owners_filter_by_actor_type_dates_and_text_and_only_they_see_where_from()
    {
        var d = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        Line("alex", ActivityActors.User, ActivityKinds.FlowEdited, d, "Welcome new leads");
        Line("key_9", ActivityActors.ApiKey, ActivityKinds.ApiFlowEnabled, d.AddDays(2), "Welcome new leads");
        Line("flow", ActivityActors.Automation, ActivityKinds.RunFailed, d.AddDays(4), "Invoice chaser", "Stopped at “Email”");

        var keys = Http.Body<ActivityPageDto>(await Activity("priya").Workspace(ws, null, null, null, null, null, actorType: "apikey"));
        Assert.Equal(ActivityKinds.ApiFlowEnabled, Assert.Single(keys.Items).Kind);
        Assert.Equal(("203.0.113.1", "Mozilla/5.0"), (keys.Items[0].Ip, keys.Items[0].UserAgent));

        var range = Http.Body<ActivityPageDto>(await Activity("priya").Workspace(ws, null, null, null, null, null, from: "2026-12-12", to: "2026-12-12"));
        Assert.Equal("key_9", Assert.Single(range.Items).ActorId);

        var found = Http.Body<ActivityPageDto>(await Activity("priya").Workspace(ws, null, null, null, null, null, q: "chaser"));
        Assert.Equal(ActivityKinds.RunFailed, Assert.Single(found.Items).Kind);
        Assert.Equal(ActivityKinds.FlowEdited, Assert.Single(Http.Body<ActivityPageDto>(await Activity("priya").Workspace(ws, null, null, "flow", null, null)).Items).Kind);
        Assert.Equal(ActivityKinds.RunFailed, Assert.Single(Http.Body<ActivityPageDto>(await Activity("priya").Workspace(ws, null, null, "run", null, null)).Items).Kind);

        Assert.Equal(400, Http.Status(await Activity("priya").Workspace(ws, null, null, null, null, null, actorType: "robot")));
        Assert.Equal(400, Http.Status(await Activity("priya").Workspace(ws, null, null, null, null, null, from: "12/10/2026")));
        Assert.Equal(400, Http.Status(await Activity("priya").Workspace(ws, null, null, "nonsense", null, null)));
        Assert.Equal(403, Http.Status(await Activity("tom").Workspace(ws, null, null, null, null, null)));
    }

    [Fact]
    public async Task A_flows_own_history_shows_who_but_not_where_from()
    {
        team.Activity.Add(new ActivityRow(1, ws, DateTime.UtcNow, "alex", "Alex", ActivityKinds.FlowEdited, "flw_a", "Welcome", 3, null, ActivityActors.User, null,
            "203.0.113.1", "Mozilla/5.0"));
        var line = Assert.Single(Http.Body<ActivityPageDto>(await Activity("tom").Flow(ws, "flw_a", null, null)).Items);
        Assert.Equal(("alex", null, null), (line.ActorId, line.Ip, line.UserAgent));
    }

    [Fact]
    public async Task Lines_older_than_a_year_are_pruned()
    {
        var now = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
        Line("alex", ActivityActors.User, ActivityKinds.FlowEdited, now.AddDays(-400));
        Line("alex", ActivityActors.User, ActivityKinds.FlowEdited, now.AddDays(-10));
        Assert.Equal(1, await team.PruneActivityAsync(now - ActivityRules.Keep));
        Assert.Single(team.Activity);
    }

    [Fact]
    public void The_filter_takes_the_new_groups_and_kinds()
    {
        Assert.Equal("run.", ActivityKinds.Prefix("run"));
        Assert.Equal("api.", ActivityKinds.Prefix("api"));
        Assert.Equal("secret.", ActivityKinds.Prefix("secret"));
        Assert.Equal(ActivityKinds.RunFailed, ActivityKinds.Prefix("run.failed"));
        Assert.Equal("", ActivityKinds.Prefix("nope"));
        Assert.Equal(ActivityKinds.All.Count, ActivityKinds.All.Distinct().Count());
        Assert.All(ActivityKinds.All, k => Assert.True(k.Length <= 32, k));
        Assert.All(ActivityKinds.All, k => Assert.Contains(k[..k.IndexOf('.')], ActivityKinds.Groups));
    }

    [Fact]
    public void A_webhooks_address_is_logged_as_its_host_only()
    {
        Assert.Equal("hooks.example.com", DeveloperController.HostOf("https://hooks.example.com/catch/123?token=abc"));
        Assert.Equal("a webhook", DeveloperController.HostOf("not a url"));
        Assert.Equal("Approved “Pay the supplier”", ApprovalsController.ApprovalLine("approved", "Pay the supplier"));
        Assert.Equal("Rejected", ApprovalsController.ApprovalLine("rejected", null));
    }
}
