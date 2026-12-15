using VantraFlow.Api.Data;
using VantraFlow.Api.Models;

namespace VantraFlow.Api.Services.Team;

/// <summary>What the activity log records (<c>flow.Activity.Kind</c>).</summary>
public static class ActivityKinds
{
    public const string FlowCreated = "flow.created";
    /// <summary>Saved: the version it became is on the line.</summary>
    public const string FlowEdited = "flow.edited";
    public const string FlowEnabled = "flow.enabled";
    public const string FlowDisabled = "flow.disabled";
    public const string FlowRenamed = "flow.renamed";
    public const string FlowDeleted = "flow.deleted";
    public const string FlowMoved = "flow.moved";
    public const string FlowOwner = "flow.owner";
    public const string ConnectionAdded = "connection.added";
    public const string ConnectionRemoved = "connection.removed";
    public const string MemberRole = "member.role";
    public const string SettingsChanged = "settings.changed";
    public const string FolderChanged = "folder.changed";
    /// <summary>Switched off by Flow after failing too many times in a row (actor <c>system</c>).</summary>
    public const string FlowPaused = "flow.paused";

    // db/017 on: runs, approvals, secrets, keys and webhooks, and the developer API.
    /// <summary>Started by hand (Run now), or by the API.</summary>
    public const string RunStarted = "run.started";
    public const string RunReplayed = "run.replayed";
    public const string RunRetried = "run.retried";
    public const string RunCancelled = "run.cancelled";
    /// <summary>A run that failed (actor <c>automation</c>). Runs that succeed are on the Runs page, not here.</summary>
    public const string RunFailed = "run.failed";
    public const string ApprovalDecided = "approval.decided";
    public const string SecretAdded = "secret.added";
    public const string SecretChanged = "secret.changed";
    public const string SecretDeleted = "secret.deleted";
    public const string KeyCreated = "key.created";
    public const string KeyRevoked = "key.revoked";
    public const string WebhookAdded = "webhook.added";
    public const string WebhookChanged = "webhook.changed";
    public const string WebhookRemoved = "webhook.removed";
    public const string WorkspaceTransferred = "member.owner";
    public const string MemberLeft = "member.left";

    // The developer API (actor apikey): each successful change it makes.
    public const string ApiFlowEnabled = "api.flow.enabled";
    public const string ApiFlowDisabled = "api.flow.disabled";
    public const string ApiRunStarted = "api.run.started";
    public const string ApiRunReplayed = "api.run.replayed";
    public const string ApiWebhookAdded = "api.webhook.added";
    public const string ApiWebhookChanged = "api.webhook.changed";
    public const string ApiWebhookRemoved = "api.webhook.removed";
    public const string ApiWebhookTested = "api.webhook.tested";
    /// <summary>Any other change through the API (a new endpoint not yet named here).</summary>
    public const string ApiOther = "api.other";

    public static readonly IReadOnlyList<string> All =
    [
        FlowCreated, FlowEdited, FlowEnabled, FlowDisabled, FlowRenamed, FlowDeleted, FlowMoved, FlowOwner, FlowPaused,
        ConnectionAdded, ConnectionRemoved, MemberRole, SettingsChanged, FolderChanged,
        RunStarted, RunReplayed, RunRetried, RunCancelled, RunFailed, ApprovalDecided,
        SecretAdded, SecretChanged, SecretDeleted, KeyCreated, KeyRevoked, WebhookAdded, WebhookChanged, WebhookRemoved,
        WorkspaceTransferred, MemberLeft,
        ApiFlowEnabled, ApiFlowDisabled, ApiRunStarted, ApiRunReplayed, ApiWebhookAdded, ApiWebhookChanged, ApiWebhookRemoved, ApiWebhookTested, ApiOther,
    ];

    /// <summary>The filter's groups.</summary>
    public static readonly IReadOnlyList<string> Groups = ["flow", "run", "approval", "connection", "member", "settings", "folder", "secret", "key", "webhook", "api"];

    /// <summary>The filter's types: a group (<see cref="Groups"/>) or one kind.</summary>
    public static string? Prefix(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        var t = type.Trim().ToLowerInvariant();
        if (All.Contains(t)) return t;
        return Groups.Contains(t) ? t + "." : "";
    }
}

/// <summary>How long the activity log keeps a line.</summary>
public static class ActivityRules
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(365);
}

/// <summary>Who or what did it (<c>flow.Activity.ActorType</c>, db/017).</summary>
public static class ActivityActors
{
    public const string User = "user";
    public const string ApiKey = "apikey";
    public const string Automation = "automation";
    public const string System = "system";
    public static readonly IReadOnlyList<string> All = [User, ApiKey, Automation, System];

    /// <summary>The engine, as an actor.</summary>
    public const string EngineId = "flow";
    public const string EngineName = "Vantra Flow";
}

/// <summary>One change to record. <c>Version</c>: a save's version; <c>Detail</c>: a short line (an old name, an app, a role).</summary>
public sealed record ActivityEntry(Guid WorkspaceId, string ActorId, string? ActorName, string Kind, string? FlowId = null, string? FlowName = null,
    int? Version = null, string? Detail = null)
{
    /// <summary><see cref="ActivityActors"/>; a person by default.</summary>
    public string ActorType { get; init; } = ActivityActors.User;
    public string? RunId { get; init; }
    public string? Ip { get; init; }
    public string? UserAgent { get; init; }
}

/// <summary>Writes the activity log (<see cref="ActivityLog"/>; a fake in tests).</summary>
public interface IActivityLog
{
    /// <summary>
    /// Records a change once it has been made. Never throws, and does nothing until db/011 has run; lines that aren't a
    /// person's (keys, runs, Flow itself) wait for db/017.
    /// </summary>
    Task WriteAsync(ActivityEntry entry);
}

/// <summary>The activity log over <see cref="ITeamStore"/>: best effort, so a change never fails for want of its log line.</summary>
public sealed class ActivityLog(ITeamStore store, ILogger<ActivityLog> log) : IActivityLog
{
    public async Task WriteAsync(ActivityEntry e)
    {
        try
        {
            if (!await store.ReadyAsync()) return;
            await store.InsertActivityAsync(new ActivityRow(0, e.WorkspaceId, DateTime.UtcNow, Cut(e.ActorId, 64)!, Cut(e.ActorName, 160), e.Kind,
                Cut(e.FlowId, 40), Cut(e.FlowName, 160), e.Version, Cut(e.Detail, 400),
                ActivityActors.All.Contains(e.ActorType) ? e.ActorType : ActivityActors.User, Cut(e.RunId, 40), Cut(e.Ip, 64), Cut(e.UserAgent, 200)));
        }
        catch (Exception x)
        {
            // Only the kind: never the names or details (personal data).
            log.LogWarning(x, "An activity line ({Kind}) wasn't written", e.Kind);
        }
    }

    public static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    /// <summary>An address as the log keeps it (IPv4 for a mapped one).</summary>
    public static string? Ip(System.Net.IPAddress? ip) => ip is null ? null : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    /// <summary>Where a request came from: its address and browser.</summary>
    public static ActivityEntry From(ActivityEntry e, HttpContext? http) => http is null ? e
        : e with { Ip = e.Ip ?? Ip(http.Connection.RemoteIpAddress), UserAgent = e.UserAgent ?? (http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? Cut(ua, 200) : null) };
}
