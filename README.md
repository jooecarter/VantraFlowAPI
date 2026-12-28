# VantraFlowAPI

The API behind **Vantra Flow**, the Vantra suite's automation studio. Flow connects Vantra Orbit, Vantra Projects
and the web: when something happens in one app, the steps that follow run in another. The studio (SPA) is
[vantra-flow](../vantra-flow).

ASP.NET Core (.NET 10), Dapper, Azure SQL. It is laid out like VantraOrbitAPI:

```
src/VantraFlow.Api        the API
tests/VantraFlow.Api.Tests xunit (no database needed)
db/001_flow.sql           the schema: one idempotent, Azure-ready batch
db/002_failure_alerts.sql failure alerts: the per-flow setting and the workspace default
db/003_flow_versions.sql  versions: a copy of each save, to look at and restore
db/004_oauth_connectors.sql Slack, Microsoft 365 and Google: OAuth connections, waiting consents, poll cursors
db/005_workspace_invites.sql workspaces: their colour and logo, and invitations (tokens kept hashed)
db/006_ai_insights.sql    the AI builder's monthly count, time-saved figures, daily run totals, Insights' indexes
db/010_reliability.sql    error handling: auto-pause per flow, the daily failure digest (on for new workspaces)
db/013_mailboxes.sql      send from your own mailbox: SMTP mailboxes (sealed passwords) and the workspace's default sender
db/014_triggers.sql       forms (their links and answers), the date triggers' ledger and scans
db/016_notifications.sql  notifications (the bell and Inbox), and per-person settings: notification switches, job title
db/017_activity_actors.sql  the activity log says who or what did each thing (a person, an API key, a run, Flow itself), the run, and the IP and browser
tools/sqlcheck            Orbit's ScriptDom checker: every query and migration parsed as T-SQL
scripts/sqlcheck.sh
```

```
dotnet build
dotnet test
bash scripts/sqlcheck.sh
```

## What it does

- **Sign-in.** It uses the shared Vantra identity (`dbo.UserDetails` in the `Vantra` database), the suite's
  `Jwt:Key` and `Jwt:Issuer`, and Flow's own audience, `vantra-flow`. The VantraId is the token's `sub`. Password,
  Google and Microsoft sign-in work as in Orbit's `AuthController`.
- **Two-step sign-in.** Flow honours the two-step sign-in people set up in Orbit or Projects (Flow doesn't set it
  up: Orbit's Settings → Security does). Each app keeps it in its own database, so Flow asks them server to server
  with the same signed assertion it connects with (`POST api/integrations/flow/v1/2fa/status` and `…/2fa/verify`).
  When either has it on, password, Google and Microsoft sign-in answer `{ twoFactorRequired, challenge }`: a
  5-minute token for its own audience, `vantra-flow-2fa`, which is never a session. `POST /api/auth/2fa` takes it
  with the authenticator's code (or an Orbit backup code). Five tries per challenge (`flow.TwoFactorChallenges`,
  and the apps count too), spent once it signs someone in. The session then carries `amr: otp`. Listing and
  connecting an app's workspaces needs that when the person has two-step sign-in on, and the assertion carries it so
  the app checks again. If an app can't answer, sign-in stops (503 `two_factor_unavailable`).
- **Workspaces.** Flow has its own workspaces (`flow.Workspaces`), with owner, admin and member roles. Your first
  visit makes one for you, and you can make more (`Workspaces:MaxOwned`, 20 each). Each workspace links to one Orbit
  workspace and one Projects workspace through its connections. Only owners and admins connect apps. Every
  workspace endpoint checks the caller's role on the server (`Services/Workspaces/WorkspaceRules.cs`, as Orbit's):
  - owners and admins rename it, set its time zone, colour and logo (a PNG, JPEG or WebP data URL, 100,000
    characters at most), invite people, change roles and remove people;
  - only an owner makes someone an owner, changes or removes an owner, hands the workspace over (they become an
    owner, you an admin) or deletes it; there is always at least one owner, so the last one can't leave;
  - inviting an address that has a Vantra account adds them at once and emails them a note. Anyone else gets an
    invitation (db/005): a link to `{App:BaseUrl}/invite/{token}`, emailed through the email service, good for 14
    days. The token is 32 random bytes; only its SHA-256 is stored, it travels in request bodies (never a URL) and
    is never logged, so a resend makes a new link. Opening the link signed out keeps it until the person signs in
    or signs up, then accepts it as that account (its email must be the invited address). Invitations can be
    resent (one a minute) or revoked. 100 invitations and adds a day per workspace, 30 a minute per person;
  - **deleting** a workspace (its name typed to confirm) switches its flows off, disconnects its Orbit and
    Projects connections in those apps (Flow's webhooks removed, its key revoked) and revokes its Slack and Google
    grants at the provider (best effort: an app that can't be reached is reported, not waited for), then deletes
    its runs, run logs and queued events, and, in one transaction, its flows and versions, connections, tokens,
    poll cursors, invitations, usage, members and the workspace. A delete that fails part way can be run again.
- **Connections.** Each connection has a connect step, triggers and actions:
  - **Connect.** Flow signs a two-minute assertion (audience `vantra-flow-to-orbit` or `vantra-flow-to-projects`).
    The app checks that the person owns or administers the workspace they chose there, and hands back an API key
    named "Vantra Flow". Flow seals the key (AES-256-GCM, bound to the connection's row) and never shows it.
  - **Triggers.** Flow registers a signed webhook in the app: one per Orbit table that a flow listens to, and one
    per Projects workspace. Events land at `POST /api/events/{app}/{subscription}`. Flow checks the signature and
    the freshness of the event, de-duplicates it and queues it.
  - **Actions.** Flow calls the app's API with the connection's key. Orbit uses REST API v1 with an
    Idempotency-Key. Projects uses its `api/integrations/flow/v1`.
- **Engine.** It is adapted from Orbit's automation engine (`Services/Automations`). Flow adds:
  - runs across apps;
  - step outputs that later steps use as tokens (`{{steps.s1.id}}`);
  - delays;
  - if / else branches;
  - "Repeat for each": the steps inside run once per item of a list from the trigger or an earlier step
    (`{{loop.item…}}`), at most 100 items (a test: the first 3), stopping or carrying on when an item fails, with
    each item's result in the run log;
  - paths: up to five, each with its own condition, tried top to bottom, and an optional "otherwise" (if / else
    keeps its own shape, so older flows run as they did);
  - "Only continue if": a filter with and / or groups; when it doesn't pass the run stops and succeeds (inside a
    Repeat for each, just that item stops);
  - the formatter: text (trim, case, replace, split, extract with a regular expression under a 250 ms limit),
    numbers (format, round, maths), dates (parse, format, add or subtract, time zone) and lookup tables, each with
    one clear result, `{{steps.id.output}}`;
  - "Set variable": set, add to or append to a run's variable, read later as `{{vars.name}}` (it carries across a
    loop's items, so a loop can count or collect);
  - "Run another flow": starts a flow whose trigger is "Called by another flow" with the inputs you give it
    (`{{trigger.input…}}`), without waiting; flows can call each other at most three deep;
  - retries with backoff;
  - a run log with each step's input, output, error and duration;
  - Replay.

  A run starts from a snapshot of the flow's definition. The run records its position, so a delay or a retry
  picks up exactly where it stopped.
- **Workers.** `FlowWorker` works the event queue and the runs under leases (UPDLOCK + READPAST), so it is safe
  with several instances. It fires schedule slots once a minute, in the workspace's time zone, and prunes old
  data hourly. **The App Service needs "Always On".**
- **Limits.**
  - Each workspace has a monthly run quota and a per-minute rate.
  - Each step has a 30-second timeout.
  - A flow has at most 25 steps.
  - Email has a daily cap per workspace and goes through Orbit's `EmailService` (Microsoft Graph, else SMTP).
  - The HTTP request step goes through Orbit's `NetworkGuard`: public addresses only, checked at connect time.
- **Loop protection.** Flow's writes reach the apps' webhooks marked with its own key: `source.kind = "api"` with
  `keyId` in Orbit, and `via.apiKeyId` in Projects. Flow skips those events unless the flow opts in. A flow that
  starts more than `Flow:FlowRunsPerMinute` runs in a minute is paused.
- **Webhook trigger.** Each webhook flow gets an unguessable address, `/api/hooks/fhk_…`, and can have an
  optional HMAC secret. With a secret, callers send `X-Flow-Signature: sha256=hex(HMAC(secret, "{X-Flow-Timestamp}.{body}"))`
  and the timestamp must be within five minutes.

- **Orbit email sequences.** Triggers "Someone replied to a sequence", "Booked a meeting from a sequence" and "Finished a
  sequence without a reply" (one sequence, or any: `config.sequenceId`), and the action "Add to sequence" (a record id,
  e.g. `{{trigger.record.id}}`, or an email address to find the record by; it hands on `{ enrollmentId, state, skipped,
  reason }`, and someone already in a sequence, unsubscribed or without an address is skipped, not a failure). A
  sequence trigger subscribes on the scope `seq:{id}` or `seq:*` through Orbit's sequence-level webhooks
  (`/api/v1/sequences/webhooks`, signed as table webhooks are); the events carry the sequence, record, table, address and
  time, never the reply's subject or text (Orbit leaves them out). The builder's dropdown lists the workspace's sequences
  (`…/apps/orbit/schema`'s `sequences`). Until Orbit has sequences (its db/072), the entries show but switching such a
  flow on, or running the action, fails with Orbit's own "Sequences aren't switched on in this Orbit workspace yet."

- **Forms, date triggers and buttons** (db/014; `Services/Triggers`, `FormsController`, `AppLinksController`, `TriggersController`).
  - **A form** (`form / form.submitted`): a title, a description and up to 20 questions (short text, long text, email, number,
    date, date range, single choice, checkbox, and person: team forms only, filled with whoever is signed in) in the flow's
    definition; who can fill it in (team members of this Flow workspace, signed in with the shared Vantra identity, or anyone
    with the link); a button label (default "Send") and a confirmation. Saving makes its link, `{App:BaseUrl}/f/{token}/{slug}`:
    the slug is unique per workspace, the 12-character token unguessable (`flow.FlowForms`). Each answer starts one run with
    `trigger.answers.{key}` (keys slugged from the labels and kept when a label changes), `trigger.submittedBy` (team forms)
    and `trigger.submittedAt`. The page (`GET api/forms/{token}`, `POST …/submit`) checks, in order: the flow is on; a team form's
    Flow session and membership (401 `sign_in`, 403 `not_member`); a honeypot and a signed stamp (a bot's answer gets a pretend
    success); Turnstile when `Forms:Turnstile:SiteKey` and `SecretKey` are set (Orbit's public forms' settings); 30 requests a
    minute per address, 20 answers an hour per address per public form and 300 an hour per form (429 `form_busy`); each answer
    at most 5,000 characters and 40,000 altogether, as data, never HTML; then the run quota (over it: "This form isn't taking
    answers right now."). The same submission key twice starts one run. Answers are never logged. "Show it in Orbit and
    Projects" (team forms) lists the form under Requests in those apps.
  - **Before or after a date** (`orbit / date.relative` on a table's date field; `projects / date.relative` on tasks' due
    dates): an amount of minutes, hours, days or weeks before, on the day or after, a time of day and a time zone for date-only
    values (date-and-time values keep their own time), and an optional "Only if" condition (the condition model of "Record
    matches"). **A task becomes overdue** (`projects / task.overdue`): the morning after its due day (09:00 by default, in the
    workspace's time zone), unless it's done. The worker scans each date flow every three minutes under a lease
    (`flow.DateCursors`), asking Orbit's REST API v1 for the records in a range of days (`filter[field][gte]`, `[lte]`; an Orbit
    without range filters is paged, up to 2,000 records) and Projects for its due tasks (`v1/tasks/due`). Each (flow, record,
    date value, offset) fires once (`flow.DateFirings`), so a changed date moves its run. After downtime it fires what came due
    in the last 24 hours, never older, and never before the flow was switched on or saved. Runs go through the plan's quota,
    the loop breaker and pauses like any other (a run over the quota is logged as skipped). The builder's "Coming up" is
    `POST api/w/{ws}/flows/{id}/coming-up`.
  - **A button on a record** (`orbit / button.record` on a table, `projects / button.record` on tasks): an optional label (the
    flow's name otherwise) and subtitle (made from its steps otherwise). The run gets `trigger.record`, read fresh through the
    connection, and `trigger.runBy` (id, name, email); it runs as the connection, as every Flow run does.
  - **Orbit and Projects ask Flow** server to server (`POST api/apps/{orbit|projects}/v1/buttons`, `…/forms`, `…/run`): the
    same signed assertion Flow sends them, the other way round. The app's API signs a two-minute JWT for its signed-in person
    (`sub` their VantraId, `app_ws` the app workspace, `jti` a nonce, `name`) with the shared key (`FlowIntegration:SharedKey`
    there, `Connectors:SharedKey` here, else `Jwt:Key`) and its own audience, `vantra-orbit-to-flow` or `vantra-projects-to-flow`,
    in `X-App-Assertion`. Flow checks the signature, the audience, the expiry and lifetime, and spends the nonce once
    (`flow.FiredKeys`); then that a live connection links that app workspace to a Flow workspace the person is a member of;
    and, for a run, that the flow is on and is that app's button for that table (or tasks). The app checks first that the
    person can see the record. No CORS: browsers never call these, and no Flow token reaches one.
  - **Before db/014** the studio hides the new triggers (`GET api/w/{ws}/triggers/status`), switching such a flow on is
    refused, forms answer 503 `not_ready`, the date scan waits and Requests are empty; existing flows are unaffected.

- **Failure alerts.** "Email me when this flow fails" on a flow, and a workspace default (email a flow's creator)
  for flows that don't choose. At most one email per flow per hour: the first failure at once, the rest of the
  hour's in one digest, with a link to the newest failed run (`App:BaseUrl`). Within the daily email cap.
- **Actions.** Orbit: create, update and find records, add a comment to a record, and add someone to an email sequence. Projects: create projects
  and tasks, find tasks, update a task (status, assignee, due date) and add a comment.

- **Vantra Orbit reports** ("Get a report", `orbit / report.get`; `Services/Connectors/ReportStep.cs`): config { dashboardId,
  range: lastWeek | last7 | monthToDate | lastMonth, makePdf }. Orbit works the dashboard out as the person who connected it
  (its REST API v1 `reports` route: Orbit's own numbers, only what they can see). Each number widget is an output named by
  its title as a slug (`revenue_won`, `revenue_won_text`, `revenue_won_change`, `revenue_won_change_text`), usable in later
  steps and in Paths conditions; plus `dashboard`, `range`, `link` and, with makePdf, `pdf`: a **file output**. Files a step
  makes are kept in `flow.RunFiles` (db/015; 10 MB each, 7 days, only for the run that made them, pruned hourly). The
  **Send email** step attaches them (`attachments`: `{{steps.<id>.pdf}}`, 15 MB in all) from Vantra Flow's mailbox, a
  Microsoft 365 or Google account, or an SMTP mailbox. Teams and Slack get the link. The builder's report picker lists
  the connected workspace's dashboards (`…/apps/orbit/schema` → `dashboards`, `filesReady`), and
  `POST api/w/{ws}/apps/orbit/report-preview { dashboardId, range }` gives the panel today's numbers. **Before db/015**
  "Make a PDF" and Attachments are hidden, and a step that asks for a PDF fails with a plain message; the numbers work.

- **The Flows list's outline** (`Services/Engine/FlowOutline.cs`): each flow in `GET api/w/{ws}/flows` carries `outline`
  `{ trigger: { app, event, config }, actions: [{ app, action, name?, config }], actionCount }` — the trigger's few settings
  that say what it watches (a table, a project, a sequence, a form's title, a schedule's time and days) and the first three
  actions with where they send or write (a table, a project, who an email goes to, a channel; an HTTP request's host only).
  Whitelisted keys and short plain values: never a body, a header, a secret or a credential. The SPA names the tables and
  projects from its own schema.

- **Vantra Orbit rows** ("Export rows", `orbit / rows.export`; `Services/Connectors/RowsStep.cs`): config { tableId, viewId,
  range: yesterday | today | last7 | lastWeek | monthToDate | lastMonth | all, format: xlsx | csv }. Orbit reads the view (its
  filters, sort and columns) as the person who connected it — hidden tables and secret fields never go in — and keeps the rows
  added in the range (REST API v1 `POST /api/v1/tables/{id}/export`). Outputs: `file` (the .xlsx or .csv, a **file output** in
  `flow.RunFiles` that Send email attaches: `{{steps.<id>.file}}`), `file_name`, `row_count` (for Paths: "Row count more than
  0"), `rows` (the first 500 as a list for For each: `{ id, url, createdAt, fields: { Column: text } }`), `rows_cut`,
  `truncated` (more than the file's 10,000), `table`, `view`, `range`, `link`. **Before db/015** there's no file output; the
  count and the rows work. Orbit's table lists (`…/apps/orbit/schema` → `tables`) carry each table's `space`, `folder` and
  `views` as Orbit sends them (an older Orbit sends none: the pickers just don't group).

- **Schedule page** (`Controllers/ScheduleController.cs`, `Services/Schedule/ScheduleBoard.cs`): everything set to run on its
  own, across Flow, Orbit and Projects. No migration.
  ```
  GET  api/w/{ws}/schedule?from=&to=&zone=        → { items, paused, orbit: { connected, available, reason }, notices } (45 days at most)
  POST api/w/{ws}/schedule/flows/{id}/run         → { runId }  a scheduled flow, now (as the developer API's Run now: the plan applies)
  POST api/w/{ws}/schedule/reports/{id}/enabled   { enabled } → { schedule }   an Orbit report: pause or resume
  POST api/w/{ws}/schedule/reports/{id}/send      → { status }  an Orbit report, sent to its recipients now (Orbit rate-limits it)
  ```
  Items: schedule flows' slots (`ScheduleRules.Occurrences`: the worker's own `Matches`, minute by minute, in the
  workspace's zone), date flows' runs (the "Coming up" scan, counts only: `DateTriggers.UpcomingAsync`; Projects' overdue
  tasks are date triggers too) and Orbit's report schedules — dashboards and spreadsheets of rows (`reportKind: rows`, with
  Orbit's `meta` line, "Spreadsheet · Leads · added yesterday"; changed in Orbit: `canEdit: false`) — (Orbit's `GET /api/v1/reports/schedules` with the connection's
  key: what the person who connected Orbit can see there, a recipient count and never an address). Runs are grouped by day
  in the viewer's zone (`zone`): a frequent schedule shows its first run each day and how many more. Paused schedule and date
  flows, and paused reports, come back in `paused`; pausing or resuming a flow is its own switch (`flows/{id}/enable`).
  Members of the workspace see what Flow shows them elsewhere; changing an Orbit report needs the connection's person's
  rights in Orbit (Orbit checks). Orbit's answers and the date scans are cached for 60 seconds (15 when the app didn't
  answer); if Orbit can't be reached the rest shows with a notice, and before Orbit's db/074 (or on an older Orbit) its
  reports are left out (`orbit.reason: not_ready`). Nothing from a record, and no address, is logged or returned.

  **Editing from the page** (`Services/Schedule/ScheduleEdit.cs`):
  ```
  PUT  api/w/{ws}/flows/{id}/schedule             { version, trigger: { event, config } } → { flow, errors }
  POST api/w/{ws}/flows/{id}/coming-up            { definition, days: 3 } → { days: [{ at, count, more }] }  the next days a date flow runs, with records
  GET  api/w/{ws}/schedule/reports/{id}           → { schedule, details, cards, limits, members }  an Orbit report to edit
  PUT  api/w/{ws}/schedule/reports/{id}           { version, title, …, recipients: { members, keep, add } } → the same, as saved
  ```
  A flow's panel changes only when it runs: a schedule's cadence (every day, on these days, every hour, every month on day
  N), days and time; a date trigger's amount, days or weeks, before / on / after, field and time; an overdue trigger's time.
  The rest of the flow is kept, and it's saved through the builder's own `SaveAsync` (the same checks; a version kept with
  the note "Changed on the Schedule page"). Anyone who can edit flows may. It names the version it read: a flow saved
  meanwhile answers 409 `changed`. A trigger the panel can't show (every 15 minutes, every 6 hours, the last day of the
  month, minutes before a date) answers 409 `unsupported`, and the board marks it `editable: false`.
  An Orbit report is changed in Orbit (`PUT /api/v1/reports/schedules/{id}`), which checks the connection's person's rights,
  the people and the 20 limit. Outside addresses only ever come back masked (`f•••@example.com`) with an id; the panel adds
  new ones as typed. Only the fields the panel shows go each way.

- **Outside apps** (db/004): Slack, Microsoft 365 and Google, connected with OAuth 2.0 per Flow workspace (owners
  and admins). One shared callback, `{App:ApiBaseUrl}/api/oauth/{provider}/callback`; the consent's state is sealed and
  spent once, and the studio claims the result as the same person, so a link someone else started can't attach your
  account to their workspace. Tokens are sealed (AES-256-GCM, bound to the row), refreshed before they expire, and
  revoked at the provider on disconnect where it can be (Slack, Google). A refresh the provider refuses ends the
  connection and pauses the flows that need it. Each provider stays hidden ("Not set up yet") until its settings exist.
  - **Slack**: send a channel message, send a direct message; "New message in channel" through the Events API
    (`POST /api/oauth/slack/events`, signed with `Connectors:Slack:SigningSecret`). Messages Flow's own app posted
    only start flows that opted in; thread replies and other bots' posts only when the trigger asks.
  - **Microsoft 365** (Graph, delegated): send an email as you, post to a Teams channel, create a calendar event;
    "New email in Outlook" polls the inbox with a delta link.
  - **Google**: send an email as you (Gmail); add, find and update a row in a Google Sheet; "New email in Gmail"
    (the mailbox's history) and "New row in a sheet" poll.
  - Polling runs on the worker's minute tick, a cursor per flow under a lease, every `Connectors:PollSeconds` (120),
    backing off on failures (doubling to an hour, and at least as long as a 429 asks). A saved or re-enabled flow
    starts from what arrives after.
- **Plans and billing** (db/008). Flow is sold and billed on its own, per workspace (not per seat), by the month's
  runs: Free (100 runs, 3 active flows, core apps), Starter (2,000, unlimited flows), Pro (10,000, premium apps and
  steps, AI builder credits) and Business (50,000, priority support). The numbers are `Billing:*` settings; the
  amounts are Stripe prices (`Stripe:Prices:{key}`), and the studio's display copy is one file there.
  - **Premium** apps and steps — Slack, Microsoft 365, Google, HTTP requests, webhooks, sub-flows, paths and
    approvals (`Billing:PremiumApps`, `Billing:PremiumSteps`, plus a catalog entry's own `Premium` flag) — can be
    added on any plan but switched on only on Pro and Business.
  - **Enforced on the server.** At the month's quota new runs are logged as skipped; owners get an email at 80% and
    at 100%, once each a month. Switching a flow on checks the active-flow limit and premium steps (402 with `code`
    `plan_flows` or `plan_premium` and `upgradeTo`). A flow that's on can't be saved with premium steps its plan
    lacks. Replay counts as a run.
  - **Trial.** 14 days of Pro for a new workspace, starting when billing goes live: every workspace that existed
    before db/008 (and any made before Stripe is set up) stays on Pro until then, and its 14 days start the
    moment `Stripe:SecretKey` is set. Owners hear three days before a trial ends, with how many flows Free wouldn't
    cover.
  - **Downgrades** never delete anything. Every five minutes the worker switches off what a workspace's plan no
    longer covers — premium flows, then the least recently run over the active-flow limit — with the reason on each
    flow and one email to its owners. They stay off until switched on again (after an upgrade).
  - **Stripe**, as Vantra Projects: a customer per workspace; Checkout for one price (a running trial carries over);
    the billing portal under Flow's own configuration (switch between Flow's prices, cancel at period end, invoices
    and the card); and `POST /api/billing/webhook`, signature-verified, each event handled once, the subscription
    re-read from Stripe. It handles `checkout.session.completed`, `customer.subscription.created`, `.updated` and
    `.deleted`, and `invoice.payment_failed` (an email to owners, once per invoice). Everything Flow makes in Stripe
    is stamped `vantra_app=flow`; anything else on a shared Stripe account (Projects') is ignored. Owners and admins
    manage billing; everyone in the workspace sees the plan. Without `Stripe:SecretKey` the plan still shows, as
    "Not set up yet", and checkout answers 503 `billing_off`.
- **Team and organisation** (db/011). Folders (one level; deleting one moves its flows to the top), tags with
  colours, and an owner per flow (its creator until an owner or admin changes it): `GET …/organise` and the folder,
  tag and owner endpoints. Comments on a flow with @mentions of the workspace's members, emailed (the server's
  sender, as the author) at most once an hour per person per flow. The activity log: who created, edited (with the
  version), switched on or off, renamed, deleted, moved or re-owned a flow, connected or disconnected an app, changed
  a member's role or the workspace's settings (`GET …/activity`, owners and admins; `GET …/flows/{id}/activity`,
  members). Duplicate (into this or another of your workspaces), export as a JSON file and import one: exports never
  hold secrets, sealed values or connection tokens (secrets, flows and connections by name only; credential-looking
  headers emptied), imports are checked strictly against the catalog (128 KB at most) and start switched off. Members
  comment and edit; owners and admins manage folders and tags, change owners and read the log.
- **Send from your own mailbox** (db/013; `Services/Mail`, `Controllers/MailboxesController.cs`). The Send email step's
  `from`: left out (or `default`) follows the workspace's default sender, and with none Vantra Flow's own mailbox, so older
  flows send as before; `vantraflow`; `microsoft` or `google` (the workspace's Microsoft 365 or Google connection, sent
  through the same code as the Outlook and Gmail send actions, `OAuthActions.SendMailAsync`); or `smtp:<mailbox id>`.
  Reply-to is kept. A sender that's gone or refuses its sign-in fails the step with the mailbox named ("The mailbox
  x@example.com is disconnected. Reconnect it in Connections."), and On error applies. The run's output names who sent
  it (`sentFrom`). Each person still gets their own email, within the daily cap, and each mailbox sends at most 30 a minute.
  - **SMTP mailboxes** (owners and admins add, edit and remove them; everyone else sees the address only): host, port
    (25, 465, 587 or 2525), STARTTLS or SSL/TLS, username, password, From address and name. Saving connects and signs in
    first (MailKit, nothing sent); then "Send test email" sends one to the person asking. The host must resolve to public
    addresses only (`NetworkGuard`'s ranges, checked on what's dialled), TLS is always on, and connects, commands and the
    whole try have timeouts (10, 20 and 45 seconds). The password is sealed (AES-256-GCM, bound to the workspace and the
    mailbox), never logged or returned, and wiped when the mailbox is removed. 10 connects and test emails a minute per person.
  - **Default sender** (`GET …/senders`, `PUT …/senders/default`, owners and admins): what steps on "Workspace default" use.
    Flow's own emails (failure alerts, digests, approvals, mentions, invitations) always come from Vantra Flow.
  - **Plans**: Microsoft 365 and Google are premium apps, so sending from an own mailbox follows them: Outlook counts as
    Microsoft 365, Gmail as Google and an SMTP mailbox as `smtp` (in `Billing:PremiumApps`). A step that names one makes its
    flow premium; a step on the default is checked as it sends; setting an own mailbox as the default needs the plan (402).
- **Notifications** (db/016; `Services/Notifications`, `NotificationsController`). Per person and workspace
  (`flow.Notifications`), kept 90 days:
  ```
  GET  api/w/{ws}/notifications?before={id}&take=30&unread=true → { available, items, unread, next }
  GET  api/w/{ws}/notifications/unread                         → { available, unread }
  POST api/w/{ws}/notifications/{id}/read   { read? = true }   → 204
  POST api/w/{ws}/notifications/read-all                       → { marked }
  GET  api/me/notification-prefs                               → { available, prefs: { kind: { app, email } } }
  PUT  api/me/notification-prefs   { kind: { app?, email? } }  → the same, as saved
  ```
  Raised where things happen, best effort (a notification never fails what it follows), only to members:
  - `approval`: an Approval step asks you (each approver). Its email is the approval email with its Approve and Reject
    links, which now goes only to approvers with that email switch on. Deciding (or its time running out) marks everyone's
    note read.
  - `flow_failed`: a run of a flow you own failed (`OwnerId`, else its creator). One note per flow per hour, counted up
    ("failed 3 times"), unread again. Its email is the failure alert (below): no second email.
  - `flow_paused`: Flow switched a flow off: auto-pause ("failed 3 times and was paused") or the loop breaker. Its owner,
    the owners and admins, emailed by their switch; this replaces auto-pause's own email to owners.
  - `connection`: a connection needs signing in again (Orbit or Projects revoked Flow's key, a provider refused its token
    or refresh, Slack removed Flow), with how many flows were paused. Who connected it, the owners and admins; once a day
    per connection.
  - `report_sent`: a scheduled flow that gets an Orbit report or exports rows emailed it: "sent to 4 people" (its owner).
  - `members`: someone joined (added, or accepted an invitation) or left or was removed (owners and admins, not whoever
    did it).

  Switches per kind, in the app and by email: everything in the app; email for approvals, failures and pauses. A kind
  switched off in the app is still kept (so it groups and emails once) but not listed or counted. **Failure alerts fold
  in**: once db/016 has run, the workspace default ("email a flow's owner when it fails") goes to the flow's owner rather
  than its creator, and the person's "A flow I own fails" email switch has the last word over both the default and a
  flow's own "Email me when this flow fails". The daily failure digest is unchanged. Plan downgrades keep their own
  email. **Before db/016** the reads answer `{ available: false }` (the studio's bell shows the last day's failed runs),
  writes 503 `not_ready`, nothing is raised and every email goes exactly as before.
- **Profile** (`ProfileController`, `Data/ProfileStore.cs`): `GET` / `PUT api/me/profile { firstName, lastName, jobTitle?,
  timeZone?, photo? }`, on the shared identity (`Vantra.dbo.UserDetails`), so Orbit and Projects show the same: the name
  (Flow's member lists follow it), and once VantraProjectsAPI's db/96 has added them the photo (`Avatar`, a PNG, JPEG or
  WebP data URL, 400,000 characters at most, "" removes it) and time zone (`Timezone`, in Projects' shape
  "Europe/London (GMT)"). The email is read only (changed in Projects, which confirms it). The job title is kept in Flow
  (`flow.UserProfiles`, db/016), as Orbit and Projects each keep their own per workspace. Password and two-step sign-in
  stay where they're managed (Projects and Orbit), since Flow keeps no sessions to sign out.
- **Versions.** Every save keeps a copy (the newest 100 per flow): `GET …/flows/{id}/versions`, one by number, and
  restore, which saves it again as the newest. Runs record the version they ran.

- **AI flow builder** (`Controllers/AiController.cs`, `Services/Ai`). People describe an automation in plain words
  (`POST api/w/{ws}/ai/draft { prompt, definition? }`) and get a draft to review: a name, a short explanation, the
  definition and the apps it needs. It's never saved or switched on there. The call is OpenAI chat completions, as
  Orbit's AI, with Structured Outputs (a strict JSON schema) and a 45-second timeout. The instructions summarise the
  catalog straight from `FlowCatalog` (so new triggers and actions are offered with no change), the step types, and the
  workspace's connected apps, Orbit tables and Projects projects. No key, token or secret is sent: with "Ask AI" in the
  builder the current flow goes too, its headers and secret-looking values replaced and put back from the flow after.
  The answer is held to the catalog (unknown apps, triggers, actions and step types dropped, ids made unique, size
  limits kept) and checked as a save is; what the request didn't say is left empty for the builder's "to fix" list.
  Each draft costs one of the plan's AI credits for the month (Pro 200, Business 1,000, Free and Starter none: 402
  `plan_ai` with the tier to upgrade to), held under `Ai:MonthlyCap` when that's set (before plans are in force, it's
  `Ai:MonthlyCap` or 200); a call that fails is refunded. Drafting is limited to 6 a minute per person and 20 a minute
  per workspace. Off ("Not set up yet") until
  `OpenAI:ApiKey` and `OpenAI:Model` are both set.
- **Insights** (`GET api/w/{ws}/insights?days=7|30|90&flowId=`): runs per day (succeeded and failed), the success rate
  against the period before, median and 95th-percentile duration, the busiest flows and those that fail most, the
  steps that fail most with their commonest errors, the time saved (steps run in succeeded runs × minutes per step, 2 by
  default, or a flow's own minutes per run; owners and admins set them, `PUT …/insights/time-saved`) and this month's
  runs against the plan's quota, read through `IRunLimits` alone. Added up in SQL. Once db/006 has run, the hourly prune adds
  the runs it deletes to their flow's day (`flow.RunDays`) in the same transaction, so the 90 days hold up after the
  runs are gone; durations and failing steps cover the runs still kept (`Flow:KeepRunsDays`).
- **Appearance and the workspace cover**, on the shared identity database (VantraProjectsAPI `db/shared/003`):
  `GET` / `PUT api/me/appearance` read and merge how Flow, Orbit and Projects look for you (`theme`, `nav`, `density`,
  `reduceMotion`, `accent`, `aiRibbon`; a null is kept, so an app never clears what it doesn't show), and
  `GET` / `PUT api/w/{ws}/details` the shared workspace's `description` (500 at most) and `cover` (a PNG, JPEG or WebP
  data URL of 400,000 characters at most) or `coverPreset` (a CSS gradient), never both. Members read them, owners and
  admins change them. Until `db/shared/003` has run, appearance answers `{ available: false }` (PUT 404 `not_ready`) and
  the studio keeps it in the browser, and the details answer `{ available: false }` (PUT 409 `not_ready`).

Until db/001 has run, every endpoint except sign-in and `/api/health` answers 503 `not_ready`, and the worker
waits. Until db/002 has run, failure alerts are hidden, their endpoints answer 503 `not_ready`, and none are sent.
Until db/003 has run, saves keep no versions and the version endpoints answer 503 `not_ready`. Until db/004 has run,
the outside apps are hidden, their endpoints answer 503 `not_ready`, and nothing polls. Until db/005 has run, the
workspace colour, logo and invitations are hidden and their endpoints answer 503 `not_ready`; adding someone who
already has a Vantra account, renaming, leaving, handing over and deleting all work. Until db/006 has run, the AI builder answers
503 `not_ready`, Insights reads only the runs still kept and its time-saved settings answer 503 `not_ready`, and the
prune keeps no daily totals. Until db/008 has run, plans
aren't enforced (the server's run quota applies as before), Plan & billing reads as not set up, checkout answers 503
`not_ready`, and the Stripe webhook answers 503 so Stripe keeps its events and retries. Until db/011 has run, folders,
tags, owners, comments and the activity log answer 503 `not_ready` (the studio hides them) and nothing is logged;
duplicate, export and import work. Until db/013 has run, SMTP mailboxes and the default sender answer 503 `not_ready` (the studio
hides them), and every Send email step sends from Vantra Flow or the Microsoft 365 or Google account it names. Until db/014 has
run, forms, date triggers and buttons are hidden and can't be switched on, form pages answer 503 `not_ready` and nothing is
scanned.

## Settings

Set these in App Service configuration, never in the repo:

| Setting | |
|---|---|
| `ConnectionStrings:Vantra` | the shared identity database (the same as Orbit's) |
| `ConnectionStrings:VantraFlow` | Flow's own database |
| `Jwt:Key` | the suite's shared signing key (32+ characters) |
| `App:BaseUrl` | the studio's origin, e.g. `https://flow.vantrasoftware.com` |
| `App:ApiBaseUrl` | this API's public origin: Orbit and Projects deliver events here |
| `Cors:AllowedOrigins:0` | the studio's origin |
| `Connectors:SecretKey` | base64 of 32 random bytes; seals connection keys and secrets (recommended) |
| `Connectors:SharedKey` | optional; signs the connect assertion (set the same value as `FlowIntegration:SharedKey` on Orbit and Projects) |
| `Connectors:Orbit:ApiUrl`, `Connectors:Orbit:AppUrl` | defaults to the live Orbit |
| `Connectors:Projects:ApiUrl`, `Connectors:Projects:AppUrl` | defaults to the live Projects |
| `Graph:*` or `Smtp:*` | the email sender (the same as Orbit's) |
| `Google:ClientId`, `Microsoft:ClientId` | social sign-in |
| `Connectors:Slack:ClientId`, `…:ClientSecret`, `…:SigningSecret` | the Slack connector |
| `Connectors:Microsoft:ClientId`, `…:ClientSecret`, `…:Tenant` (optional) | the Microsoft 365 connector |
| `Connectors:Google:ClientId`, `…:ClientSecret` | the Google connector |
| `Connectors:PollSeconds` | optional; how often polling triggers poll (default 120) |
| `Flow:MonthlyRuns`, `Flow:EmailsPerDay`, … | limits (see appsettings.json) |
| `Stripe:SecretKey` | Stripe's secret key: billing goes live (and trials start) when it's set |
| `Stripe:WebhookSecret` | the signing secret of the webhook endpoint `{App:ApiBaseUrl}/api/billing/webhook` |
| `Stripe:Prices:starter_month`, `…:starter_year`, `…:pro_month`, `…:pro_year`, `…:business_month`, `…:business_year` | a Stripe price id each, with GBP, EUR, AUD and CAD currency options |
| `Billing:TrialDays`, `Billing:Tiers:{tier}:Runs`, `…:ActiveFlows`, `…:Premium`, `…:AiCredits`, `…:PrioritySupport`, `Billing:PremiumApps`, `Billing:PremiumSteps` | optional; the plans' numbers (see appsettings.json) |
| `Workspaces:MaxOwned` | optional; how many workspaces one person may own (default 20) |
| `OpenAI:ApiKey`, `OpenAI:Model` | the AI flow builder (both needed; a model with Structured Outputs) |
| `Ai:MonthlyCap` | optional; a ceiling on AI drafts per workspace per month, over the plan's credits (0 turns drafting off) |
| `Forms:Turnstile:SiteKey`, `Forms:Turnstile:SecretKey` | optional; Cloudflare Turnstile on public forms (the same values as Orbit's; off unless both are set) |

A deploy writes the new files over `/home/site/wwwroot` while the old version still answers, so the start-up command (set by
the workflow) copies the app to `/tmp/app` and runs from there.

Deploys run through `.github/workflows/main_vantraflow.yml` to the `vantraflow` App Service. It uses the
`AZUREAPPSERVICE_CLIENTID`, `AZUREAPPSERVICE_TENANTID` and `AZUREAPPSERVICE_SUBSCRIPTIONID` secrets. Run
`db/001_flow.sql`, then `db/002_failure_alerts.sql`, then `db/003_flow_versions.sql`, then `db/004_oauth_connectors.sql`, then `db/005_workspace_invites.sql`, then `db/006_ai_insights.sql`, then `db/007_steps_apps.sql`, then `db/008_plans.sql`, then `db/010_reliability.sql`, then `db/011_team.sql`, then `db/012_developer_api.sql`, then `db/013_mailboxes.sql`, then `db/014_triggers.sql`, then `db/015_run_files.sql`, then `db/016_notifications.sql`, then `db/017_activity_actors.sql`, by hand against the `vantraflow` database, connected to it, each
as one batch.
