using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Model;

/// <summary>One named provider instance of a type (docs/07 section 2). <see cref="Kind"/> selects the implementation.</summary>
public sealed record ProviderInstanceConfig(string Type, string Name, string Kind, YMap Settings);

/// <summary>
/// A provider type's instances. <see cref="Default"/> is used unless a setting names another;
/// <see cref="DryRun"/> is the instance a <c>dry_run</c> run uses instead (docs/07 section 5).
/// </summary>
public sealed record ProviderTypeConfig(string Type, string? Default, string? DryRun, IReadOnlyDictionary<string, ProviderInstanceConfig> Instances);

/// <summary>
/// API authentication (docs/02 section 7, docs/07 section 2): the local token, whose actor and roles are fixed here, and with
/// mode <c>oidc</c> bearer tokens from <see cref="Issuer"/> for <see cref="Audience"/>, the actor from the
/// <see cref="ActorClaim"/> claim and the identity-provider groups from <see cref="GroupsClaim"/> (<c>role_claim</c>). With
/// OIDC, a <see cref="TokenRef"/> keeps the local token working beside it. Mode <c>none</c> signs nobody in: every request
/// is the actor with the roles here, and the API must listen only on loopback (LOG 457).
/// </summary>
public sealed record ApiAuthConfig(string Mode, string? TokenRef, string Actor, IReadOnlyList<string> Roles)
{
    public string? Issuer { get; init; }

    public string? Audience { get; init; }

    public string GroupsClaim { get; init; } = "groups";

    public string ActorClaim { get; init; } = "sub";
}

/// <summary>
/// The agent worker's endpoint (docs/02 section 4.2; LOG 68, LOG 91): where it listens, the URLs at which sandboxes
/// reach its replicas, the model proxy's base URL as sandboxes see it, the secret every replica signs step tokens
/// with, and the sandbox client executable it copies into each sandbox.
/// </summary>
public sealed record AgentWorkerConfig(
    string? Listen,
    IReadOnlyList<string> Urls,
    string? ModelBaseUrl,
    string? TokenKeyRef,
    string? SandboxClient)
{
    public static readonly AgentWorkerConfig None = new(null, [], null, null, null);

    /// <summary>How often an agent's commits are pushed to the hidden reference. A fixed default, not a setting (LOG 91); tests shorten it.</summary>
    public TimeSpan CommitInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>The installation layer (docs/07 section 2), as far as M3 reads it.</summary>
public sealed record InstallationConfig(
    string TemporalAddress,
    string TemporalNamespace,
    string TaskQueue,
    long ContinueAsNewEvents,
    IReadOnlyDictionary<string, ProviderTypeConfig> Providers,
    ApiAuthConfig ApiAuth,
    long DefaultAttempts,
    long DefaultRaces,
    string Location,
    bool Development = false,
    AgentWorkerConfig? AgentWorker = null)
{
    /// <summary><c>temporal.payload_codec</c> (docs/02 section 5): encrypts what the engine sends Temporal. Null: payloads as they are.</summary>
    public PayloadCodecConfig? PayloadCodec { get; init; }

    /// <summary><c>observability.otlp_endpoint</c> (docs/02 section 8): where traces are exported with OTLP; null exports none.</summary>
    public string? OtlpEndpoint { get; init; }
}

/// <summary>A payload codec: its name (<c>aes_gcm</c>, the only one in version 1) and the secret holding its key.</summary>
public sealed record PayloadCodecConfig(string Name, string KeyRef);

/// <summary>
/// A library source of the organisation layer (docs/08 section 3): a <c>directory</c> at <see cref="Path"/>, relative to the
/// organisation file, or a <c>git</c> <see cref="Repository"/> at <see cref="Ref"/>, a branch or tag (its default branch when null).
/// </summary>
public sealed record LibrarySourceConfig(string Name, string Source, string Path, string? Repository = null, string? Ref = null);

/// <summary>A cap: a value, and whether a request may exceed it (docs/05 section 3.1).</summary>
public sealed record Cap<T>(T Value, bool Locked);

/// <summary>An approval rule (docs/05 section 3.2). <see cref="Auto"/> allows auto-resolution; a locked false refuses a template that asks for it.</summary>
public sealed record ApprovalRule(string Match, IReadOnlyList<string> Roles, long MinCount, bool FromChat, Cap<bool> Auto)
{
    public bool Matches(string type) => new DecisionTypeItem(Match, null, new SourceLocation("", 0, 0)).Matches(type) || Match == "*";
}

/// <summary>The policy the organisation layer sets, as far as M3 enforces it (docs/05 section 3).</summary>
public sealed record PolicyConfig(
    IReadOnlyList<ApprovalRule> Approval,
    long? AttemptsPerStep,
    long? AttemptsPerRun,
    IReadOnlyList<string>? AllowedRoles,
    Cap<bool>? RequireChecks,
    long HardPerStep = ConfigurationReader.DefaultHardPerStep,
    long HardPerRun = ConfigurationReader.DefaultHardPerRun)
{
    /// <summary>
    /// F1 (docs/05 section 2): <c>merge.default_branch.engine_may_merge</c>, the repository patterns whose default branch
    /// the engine may merge into without asking. Empty, the default: a person approves each merge into a default branch.
    /// </summary>
    public IReadOnlyList<string> EngineMayMerge { get; init; } = [];

    /// <summary>
    /// <c>merge.default_branch.require_protection</c>: a run on a repository whose default branch is unprotected is refused
    /// (check 24). False, the default: the person starting the run may accept it.
    /// </summary>
    public bool RequireProtection { get; init; }

    /// <summary>
    /// F11 (docs/05 section 1): <c>budgets.max_work_items.ceiling</c>, the most descendant runs any run tree may create. A
    /// root template's <c>budget.max_work_items</c> must not exceed it (check 22); with none, it is the tree's budget. Null: no ceiling.
    /// </summary>
    public long? MaxWorkItems { get; init; }

    /// <summary>
    /// <c>merge.require_tested</c> (docs/05 section 3.1): locked true, an <c>scm.merge</c> cannot turn <c>require_tested</c>
    /// off, as <see cref="RequireChecks"/> holds <c>require_checks</c> (LOG 342). Null: not set.
    /// </summary>
    public Cap<bool>? RequireTested { get; init; }

    /// <summary>
    /// <c>admin_includes_approver</c> (docs/05 section 3.3): whether an administrator holds <c>approver</c> too, so may answer
    /// any decision. False keeps the two apart: an administrator then needs the approver role as well.
    /// </summary>
    public bool AdminIncludesApprover { get; init; } = true;

    /// <summary>The first approval rule whose pattern matches the decision type, or null.</summary>
    public ApprovalRule? RuleFor(string type) => Approval.FirstOrDefault(r => r.Matches(type));

    /// <summary>
    /// <c>policy.overrides</c> (docs/05 section 5): the people roles for a run-time override key, a variant included, replacing
    /// its default in <see cref="FeatureFlow.Model.Overrides"/>. Empty: the defaults.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Overrides { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary><c>planning.require_review</c> (docs/05 section 3.1): per template name pattern, whether agent patches need a person's review. The first match applies.</summary>
    public IReadOnlyList<ReviewRule> RequireReview { get; init; } = [];
}

/// <summary>A <c>planning.require_review</c> entry: a template name pattern and whether review is required there, as a cap.</summary>
public sealed record ReviewRule(string Match, Cap<bool> Value);

/// <summary>A people role (docs/05 section 3.3) as the identity provider's groups that hold it.</summary>
public sealed record PeopleRoleConfig(IReadOnlyList<string> IdpGroups);

/// <summary>A library agent role's runtime and model (<c>role_mapping</c>, docs/07 section 3). The <c>default</c> entry serves roles with none.</summary>
public sealed record AgentRoleMapping(string AgentRuntime, string? Model);

/// <summary>Where one notification event goes (<c>notifications.routing</c>).</summary>
public sealed record NotificationRoute(string Channel);

/// <summary>
/// <c>notifications</c> (docs/07 section 3, docs/06 section 3.10): the channel per event name, and which events are sent at
/// all. Empty: nothing is sent. <see cref="ReminderInterval"/>, <c>reminder_interval</c>: how often an open wait is reminded;
/// null, never (LOG 401).
/// </summary>
public sealed record NotificationsConfig(IReadOnlyDictionary<string, NotificationRoute> Routing, IReadOnlyList<string> Events)
{
    public static readonly NotificationsConfig None = new(new Dictionary<string, NotificationRoute>(), []);

    /// <summary>The shortest <see cref="ReminderInterval"/> configuration accepts.</summary>
    public static readonly TimeSpan MinimumReminderInterval = TimeSpan.FromMinutes(1);

    public TimeSpan? ReminderInterval { get; init; }
}

/// <summary>
/// A team (<c>teams.&lt;name&gt;</c>, docs/07 section 3): the repositories it owns, by pattern, its approval rules, which come
/// before the organisation's for a run in its scope, and its people roles, which apply only in its scope (docs/05 section 3.3).
/// </summary>
public sealed record TeamConfig(
    string Name,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<ApprovalRule> Approval,
    IReadOnlyDictionary<string, PeopleRoleConfig> Roles);

/// <summary>The organisation layer (docs/07 section 3). The reader fills what it reads; the rest keeps the defaults below.</summary>
public sealed record OrganisationConfig(string Name, IReadOnlyList<LibrarySourceConfig> Libraries, PolicyConfig Policy, string Location)
{
    /// <summary><c>roles</c>: people roles to identity-provider groups. Empty: only the local token's own roles exist.</summary>
    public IReadOnlyDictionary<string, PeopleRoleConfig> Roles { get; init; } = new Dictionary<string, PeopleRoleConfig>();

    /// <summary><c>library_overrides</c>: a library's role, task or prompt to the one every run uses in its place (docs/08 section 4.1).</summary>
    public IReadOnlyDictionary<LibraryReference, LibraryReference> LibraryOverrides { get; init; } = new Dictionary<LibraryReference, LibraryReference>();

    /// <summary><c>role_mapping</c>: library agent roles to runtime and model.</summary>
    public IReadOnlyDictionary<string, AgentRoleMapping> RoleMapping { get; init; } = new Dictionary<string, AgentRoleMapping>();

    public NotificationsConfig Notifications { get; init; } = NotificationsConfig.None;

    public IReadOnlyDictionary<string, TeamConfig> Teams { get; init; } = new Dictionary<string, TeamConfig>();
}

/// <summary>
/// Reads installation and organisation files, refusing unknown keys (docs/07 section 1: a key set where it
/// may not be is an error, never ignored). Keys the design defines and M3 does not yet read are refused with
/// a message saying so, so a file never appears to configure something that has no effect.
/// </summary>
public static class ConfigurationReader
{
    public static readonly IReadOnlyList<string> ProviderTypes =
    [
        "sandbox", "agent_runtime", "vcs", "code_host", "ci", "tracker", "findings_source", "validator",
        "notifications", "artifact_store", "record_store", "secrets", "credential_broker",
    ];

    const long DefaultHandOverEvents = 5120;

    /// <summary>
    /// The lowest hand-over threshold a run may have. One resume writes some 20 events before its first step
    /// (start, loading the lock, the first record), so a threshold near that would hand over without end.
    /// </summary>
    public const long MinimumHandOverEvents = 100;

    /// <summary>
    /// The hard attempt ceilings when the organisation sets none (F4; docs/05 section 5): a steerer may grant
    /// attempts up to them, an administrator beyond.
    /// </summary>
    public const long DefaultHardPerStep = 8;

    public const long DefaultHardPerRun = 400;

    public static InstallationConfig? ReadInstallation(string text, string file, DiagnosticBag d)
    {
        if (MapReader.Of(YamlText.Parse(text, file, d), d, "the installation") is not { } r)
            return null;
        Header(r, "installation");
        string address = "localhost:7233", ns = "default", queue = "feature-flow-orchestration";
        long events = DefaultHandOverEvents;
        PayloadCodecConfig? codec = null;
        if (MapReader.Of(r.Node("temporal"), d, "temporal") is { } t)
        {
            if (MapReader.Of(t.Node("payload_codec"), d, "temporal.payload_codec") is { } pc)
            {
                codec = new PayloadCodecConfig(pc.Enum("name", ["aes_gcm"], required: true) ?? "aes_gcm", pc.String("key_ref", required: true) ?? "");
                pc.Finish();
            }

            address = t.String("address") ?? address;
            ns = t.String("namespace") ?? ns;
            queue = t.String("task_queue") ?? queue;
            events = t.Int("continue_as_new_events") ?? events;
            if (events < MinimumHandOverEvents)
                t.Error($"temporal.continue_as_new_events must be at least {MinimumHandOverEvents}, not {events}", t.Map.Location);
            t.Finish();
        }

        var providers = new Dictionary<string, ProviderTypeConfig>(StringComparer.Ordinal);
        if (MapReader.Of(r.Node("providers"), d, "providers") is { } p)
        {
            foreach (var (key, node) in p.Map.Entries)
            {
                p.Node(key.Text);
                // Toolsets are not in version 1 (F19, LOG 339): refused, not accepted and left unused.
                if (key.Text == "toolset")
                {
                    p.Error("providers.toolset is not supported in version 1; remove it", key.Location);
                    continue;
                }

                if (key.Text == "session_surface")
                {
                    p.Error("providers.session_surface is no longer a setting: every session hands off to the person's own agent tool; remove it", key.Location);
                    continue;
                }

                if (!ProviderTypes.Contains(key.Text))
                {
                    p.Error($"unknown provider type '{key.Text}'", key.Location);
                    continue;
                }

                if (MapReader.Of(node, d, $"providers.{key.Text}") is not { } pt)
                    continue;
                var instances = new Dictionary<string, ProviderInstanceConfig>(StringComparer.Ordinal);
                if (MapReader.Of(pt.Node("instances"), d, $"providers.{key.Text}.instances") is { } inst)
                    foreach (var (name, settings) in inst.Map.Entries)
                    {
                        inst.Node(name.Text);
                        var map = settings as YMap ?? new YMap([], settings.Location);
                        var kind = map["provider"].ScalarText() ?? name.Text;
                        instances[name.Text] = new ProviderInstanceConfig(key.Text, name.Text, kind,
                            new YMap(map.Entries.Where(e => e.Key.Text != "provider").ToList(), map.Location));
                    }

                var def = pt.String("default");
                var dry = pt.String("dry_run");
                foreach (var named in new[] { def, dry })
                    if (named is not null && !instances.ContainsKey(named))
                        pt.Error($"providers.{key.Text} names instance '{named}', which is not in its instances", pt.Map.Location);
                pt.Finish();
                providers[key.Text] = new ProviderTypeConfig(key.Text, def ?? (instances.Count == 1 ? instances.Keys.First() : null), dry, instances);
            }
        }

        var auth = new ApiAuthConfig("local_token", null, "local", ["viewer", "approver", "steerer", "admin"]);
        if (MapReader.Of(r.Node("api"), d, "api") is { } api)
        {
            if (MapReader.Of(api.Node("auth"), d, "api.auth") is { } a)
            {
                var mode = a.Enum("mode", ["local_token", "oidc", "none"], required: true) ?? "local_token";
                var oidc = mode == "oidc";
                // No sign-in has no token and no identity provider: a key for either would have no effect, so it is refused (LOG 457).
                if (mode == "none")
                    foreach (var key in new[] { "token_ref", "issuer", "audience", "role_claim", "actor_claim" })
                        if (a.Node(key) is { } unused)
                            a.Error($"api.auth.{key} has no use with mode none", unused.Location);
                var roles = a.StringList("roles");
                foreach (var role in roles.Where(x => !PeopleRoleNames.Contains(x)))
                    a.Error($"api.auth.roles: '{role}' is not a people role; the roles are {string.Join(", ", PeopleRoleNames)}", a.Map.Location);
                var actor = a.String("actor") ?? "local";
                // F8: actor policy is an automatic answer's, never a person's (docs/04 section 4.2).
                if (actor == PeopleRoles.PolicyActor)
                    a.Error($"api.auth.actor: '{PeopleRoles.PolicyActor}' is the actor of automatic answers and cannot be a person", a.Map.Location);
                auth = new ApiAuthConfig(mode, mode == "none" ? null : a.String("token_ref", required: !oidc), actor, roles.Count == 0 ? auth.Roles : roles)
                {
                    Issuer = oidc ? a.String("issuer", required: true) : null,
                    Audience = oidc ? a.String("audience", required: true) : null,
                    GroupsClaim = oidc ? a.String("role_claim") ?? "groups" : "groups",
                    ActorClaim = oidc ? a.String("actor_claim") ?? "sub" : "sub",
                };
                if (auth.Issuer is { } issuer && (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback))
                    a.Error($"api.auth.issuer must be an https URL (http only for a loopback issuer), not '{issuer}'", a.Map.Location);
                a.Finish();
            }

            api.Finish();
        }

        long attempts = 3, races = 10;
        if (MapReader.Of(r.Node("defaults"), d, "defaults") is { } def2)
        {
            if (MapReader.Of(def2.Node("limits"), d, "defaults.limits") is { } l)
            {
                attempts = l.Int("attempts") ?? attempts;
                races = l.Int("races") ?? races;
                l.Finish();
            }

            def2.Finish();
        }

        var agentWorker = AgentWorkerConfig.None;
        if (MapReader.Of(r.Node("agent_worker"), d, "agent_worker") is { } aw)
        {
            var client = aw.String("sandbox_client");
            agentWorker = new AgentWorkerConfig(aw.String("listen"), aw.StringList("urls"), aw.String("model_base_url"), aw.String("token_key_ref"),
                client is null ? null : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file) ?? ".", client)));
            if (agentWorker.Listen is not null && agentWorker.Urls.Count == 0)
                aw.Error("agent_worker.urls must list the URLs at which sandboxes reach the agent worker", aw.Map.Location);
            if (agentWorker.Listen is not null && agentWorker.TokenKeyRef is null)
                aw.Error("agent_worker.token_key_ref must name the secret every replica signs step tokens with", aw.Map.Location);
            aw.Finish();
        }

        // Replica counts are the deployment's; pools by sandbox capability are not in version 1 (LOG 318).
        if (r.Has("workers"))
        {
            r.Node("workers");
            r.Error("workers is not supported in version 1; remove it", r.Map["workers"]!.Location);
        }

        string? otlpEndpoint = null;
        if (MapReader.Of(r.Node("observability"), d, "observability") is { } o)
        {
            otlpEndpoint = o.String("otlp_endpoint", required: true);
            if (otlpEndpoint is not null && (!Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var otlp) || otlp.Scheme != Uri.UriSchemeHttps && otlp.Scheme != Uri.UriSchemeHttp))
                o.Error($"observability.otlp_endpoint must be an http or https URL, not '{otlpEndpoint}'", o.Map.Location);
            o.Finish();
        }

        // A development installation may configure the test doubles; composition refuses them otherwise (LOG 107, L4).
        var development = r.Bool("development") ?? false;
        r.Finish();
        return new InstallationConfig(address, ns, queue, events, providers, auth, attempts, races, file, development, agentWorker)
        {
            PayloadCodec = codec,
            OtlpEndpoint = otlpEndpoint,
        };
    }

    public static OrganisationConfig? ReadOrganisation(string text, string file, DiagnosticBag d)
    {
        if (MapReader.Of(YamlText.Parse(text, file, d), d, "the organisation") is not { } r)
            return null;
        Header(r, "organisation");
        var name = r.String("name", required: true) ?? "";
        var libraries = new List<LibrarySourceConfig>();
        foreach (var item in LibraryItemReader.Seq(r.Node("libraries"), d, "libraries"))
            if (MapReader.Of(item, d, "a library source") is { } l)
            {
                var source = l.Enum("source", ["directory", "git", "package"], required: true);
                var libName = l.String("name", required: true) ?? "";
                if (source == "package")
                    l.Error("the package library source is not supported in version 1; use directory or git", l.Map.Location);
                LibrarySourceConfig lib;
                if (source == "git")
                {
                    var reference = l.String("ref");
                    if (reference is not null && (reference.Length == 0 || reference.StartsWith('-')))
                        l.Error($"libraries.{libName}.ref must be a branch or tag name, not '{reference}'", l.Map.Location);
                    var repository = l.String("repository", required: true) ?? "";
                    // Credentials come from the host's Git setup (LOG 286, 289): a URL holding one would reach logs and errors.
                    if (Uri.TryCreate(repository, UriKind.Absolute, out var url) && url.UserInfo.Length > 0
                        && (url.UserInfo.Contains(':') || url.Scheme is "http" or "https"))
                        l.Error($"libraries.{libName}.repository must not hold credentials; use the host's Git credentials", l.Map.Location);
                    var path = l.String("path") ?? "";
                    if (Path.IsPathRooted(path) || path.Split('/', '\\').Contains(".."))
                        l.Error($"libraries.{libName}.path must be a folder inside the repository, not '{path}'", l.Map.Location);
                    lib = new LibrarySourceConfig(libName, "git", path, repository, reference);
                }
                else
                {
                    lib = new LibrarySourceConfig(libName, source ?? "directory", l.String("path", required: true) ?? "");
                }

                l.Finish();
                libraries.Add(lib);
            }

        var policy = new PolicyConfig([], null, null, null, null);
        if (MapReader.Of(r.Node("policy"), d, "policy") is { } p)
        {
            var rules = ReadApproval(p.Node("approval"), "policy.approval", d);
            var adminIncludesApprover = p.Bool("admin_includes_approver") ?? true;

            long? perStep = null, perRun = null;
            long hardStep = DefaultHardPerStep, hardRun = DefaultHardPerRun;
            if (MapReader.Of(p.Node("attempts"), d, "policy.attempts") is { } at)
            {
                if (MapReader.Of(at.Node("ceiling"), d, "policy.attempts.ceiling") is { } c)
                {
                    perStep = c.Int("per_step");
                    perRun = c.Int("per_run");
                    c.Finish();
                }

                if (MapReader.Of(at.Node("hard_ceiling"), d, "policy.attempts.hard_ceiling") is { } h)
                {
                    hardStep = h.Int("per_step") ?? hardStep;
                    hardRun = h.Int("per_run") ?? hardRun;
                    h.Finish();
                }

                if (perStep > hardStep || perRun > hardRun)
                    at.Error("policy.attempts.ceiling may not exceed policy.attempts.hard_ceiling", at.Map.Location);

                at.Finish();
            }

            IReadOnlyList<string>? allowed = null;
            var requireReview = new List<ReviewRule>();
            if (MapReader.Of(p.Node("planning"), d, "policy.planning") is { } pl)
            {
                allowed = pl.Has("allowed_roles") ? pl.StringList("allowed_roles") : null;
                foreach (var item in LibraryItemReader.Seq(pl.Node("require_review"), d, "policy.planning.require_review"))
                    if (MapReader.Of(item, d, "a policy.planning.require_review entry") is { } rr)
                    {
                        var match = rr.String("match", required: true);
                        var value = BoolCap(rr, "value", d);
                        if (value is null)
                            rr.Error("a policy.planning.require_review entry needs a value", rr.Map.Location);
                        rr.Finish();
                        if (match is not null && value is not null)
                            requireReview.Add(new ReviewRule(match, value));
                    }

                pl.Finish();
            }

            Cap<bool>? requireChecks = null, requireTested = null;
            IReadOnlyList<string> engineMayMerge = [];
            var requireProtection = false;
            if (MapReader.Of(p.Node("merge"), d, "policy.merge") is { } m)
            {
                requireChecks = BoolCap(m, "require_checks", d);
                requireTested = BoolCap(m, "require_tested", d);
                if (MapReader.Of(m.Node("default_branch"), d, "policy.merge.default_branch") is { } db)
                {
                    engineMayMerge = db.StringList("engine_may_merge");
                    requireProtection = db.Bool("require_protection") ?? false;
                    db.Finish();
                }

                m.Finish();
            }

            long? maxWorkItems = null;
            if (MapReader.Of(p.Node("budgets"), d, "policy.budgets") is { } budgets)
            {
                if (MapReader.Of(budgets.Node("max_work_items"), d, "policy.budgets.max_work_items") is { } items)
                {
                    maxWorkItems = items.Int("ceiling");
                    if (maxWorkItems is null or < 1)
                        items.Error("policy.budgets.max_work_items needs a ceiling of at least 1", items.Map.Location);
                    items.Finish();
                }

                budgets.Finish();
            }

            // Its only key, allowed, is not in version 1 (LOG 270).
            NotInVersion1(p, "toolsets", "policy.toolsets");

            var overrides = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (MapReader.Of(p.Node("overrides"), d, "policy.overrides") is { } o)
                foreach (var (key, _) in o.Map.Entries)
                {
                    var roles = o.StringList(key.Text);
                    if (!FeatureFlow.Model.Overrides.IsKey(key.Text))
                        o.Error($"policy.overrides.{key.Text}: not a run-time override key; the keys are {string.Join(", ", FeatureFlow.Model.Overrides.DefaultRoles.Keys)}", key.Location);
                    else if (key.Text is FeatureFlow.Model.Overrides.Answer or FeatureFlow.Model.Overrides.AnswerQuestion)
                        o.Error($"policy.overrides.{key.Text}: who may answer is set by policy.approval, not here", key.Location);
                    else if (roles.Count == 0)
                        o.Error($"policy.overrides.{key.Text} must name at least one people role", key.Location);
                    else
                        overrides[key.Text] = PeopleRoleList(roles, $"policy.overrides.{key.Text}", o, key.Location);
                }

            p.Finish();
            policy = new PolicyConfig(rules, perStep, perRun, allowed, requireChecks, hardStep, hardRun)
            {
                EngineMayMerge = engineMayMerge, MaxWorkItems = maxWorkItems, Overrides = overrides, RequireReview = requireReview,
                RequireTested = requireTested, RequireProtection = requireProtection, AdminIncludesApprover = adminIncludesApprover,
            };
        }

        var people = ReadPeopleRoles(r.Node("roles"), "roles", d);
        var roleMapping = new Dictionary<string, AgentRoleMapping>(StringComparer.Ordinal);
        if (MapReader.Of(r.Node("role_mapping"), d, "role_mapping") is { } rm)
            foreach (var (key, node) in rm.Map.Entries)
            {
                rm.Node(key.Text);
                if (MapReader.Of(node, d, $"role_mapping.{key.Text}") is not { } m)
                    continue;
                var runtime = m.String("agent_runtime", required: true);
                var model = m.String("model");
                m.Finish();
                if (runtime is not null)
                    roleMapping[key.Text] = new AgentRoleMapping(runtime, model);
            }

        var notifications = NotificationsConfig.None;
        if (MapReader.Of(r.Node("notifications"), d, "notifications") is { } n)
        {
            var routing = new Dictionary<string, NotificationRoute>(StringComparer.Ordinal);
            if (MapReader.Of(n.Node("routing"), d, "notifications.routing") is { } rt)
                foreach (var (key, node) in rt.Map.Entries)
                {
                    rt.Node(key.Text);
                    if (MapReader.Of(node, d, $"notifications.routing.{key.Text}") is not { } route)
                        continue;
                    var channel = route.String("channel", required: true);
                    route.Finish();
                    if (channel is not null)
                        routing[key.Text] = new NotificationRoute(channel);
                }

            notifications = new NotificationsConfig(routing, n.StringList("events"));
            if (n.String("reminder_interval") is { } every)
            {
                if (Durations.Parse(every) is { } interval && interval >= NotificationsConfig.MinimumReminderInterval)
                    notifications = notifications with { ReminderInterval = interval };
                else
                    n.Error($"notifications.reminder_interval: '{every}' is not a duration of at least 1m (such as 30m, 4h or 1d)", n.Node("reminder_interval")!.Location);
            }

            n.Finish();
        }

        var teams = new Dictionary<string, TeamConfig>(StringComparer.Ordinal);
        if (MapReader.Of(r.Node("teams"), d, "teams") is { } tm)
            foreach (var (key, node) in tm.Map.Entries)
            {
                tm.Node(key.Text);
                if (ReadTeam(key.Text, node, d) is { } team)
                    teams[key.Text] = team;
            }

        var libraryOverrides = ReadLibraryOverrides(r.Node("library_overrides"), d);
        foreach (var key in new[] { "library_inputs", "timeouts" })
            NotInVersion1(r, key, key);
        r.Finish();
        return new OrganisationConfig(name, libraries, policy, file)
        {
            Roles = people,
            LibraryOverrides = libraryOverrides,
            RoleMapping = roleMapping,
            Notifications = notifications,
            Teams = teams,
        };
    }

    static readonly IReadOnlyList<string> ReplaceableTypes = ["roles", "tasks", "prompts"];

    /// <summary>
    /// <c>library_overrides</c>: each item to its replacement, of the same type. A replacement is not itself replaced, so a run's
    /// content is found in one step. Whether both items exist is checked where the libraries are read.
    /// </summary>
    static Dictionary<LibraryReference, LibraryReference> ReadLibraryOverrides(YNode? node, DiagnosticBag d)
    {
        var overrides = new Dictionary<LibraryReference, LibraryReference>();
        if (MapReader.Of(node, d, "library_overrides") is not { } r)
            return overrides;
        LibraryReference? Item(string text, SourceLocation at)
        {
            if (LibraryReference.TryParse(text) is not { } item)
                r.Error("library_overrides: " + (LibraryReference.ConstraintRefusal(text) ?? $"'{text}' is not a library reference, such as std:tasks/review_change"), at);
            else if (!ReplaceableTypes.Contains(item.Type))
                r.Error($"library_overrides: {item}: only {string.Join(", ", ReplaceableTypes)} can be replaced, not {item.Type}", at);
            else
                return item;
            return null;
        }

        foreach (var (key, value) in r.Map.Entries)
        {
            r.Node(key.Text);
            if (Item(key.Text, key.Location) is not { } item || Item(value.ScalarText() ?? "", value.Location) is not { } replacement)
                continue;
            if (item.Type != replacement.Type)
                r.Error($"library_overrides: {item} cannot be replaced by {replacement}, which is of another type", value.Location);
            else
                overrides[item] = replacement;
        }

        foreach (var (item, replacement) in overrides)
            if (overrides.ContainsKey(replacement))
                r.Error($"library_overrides: {item} is replaced by {replacement}, which is itself replaced; name the item to use", r.Map[item.ToString()]!.Location);
        return overrides;
    }

    /// <summary>The people roles of docs/05 section 3.3. No other name is a people role.</summary>
    public static readonly IReadOnlyList<string> PeopleRoleNames = [PeopleRoles.Viewer, PeopleRoles.Approver, PeopleRoles.Steerer, PeopleRoles.Admin];

    /// <summary>Approval rules (docs/05 section 3.2), in order: the first matching rule applies.</summary>
    static List<ApprovalRule> ReadApproval(YNode? node, string context, DiagnosticBag d)
    {
        var rules = new List<ApprovalRule>();
        foreach (var item in LibraryItemReader.Seq(node, d, context))
            if (MapReader.Of(item, d, $"a {context} rule") is { } a)
            {
                var match = a.String("match", required: true) ?? "*";
                var roles = PeopleRoleList(a.StringList("roles"), $"{context} '{match}' roles", a, a.Map.Location);
                if (roles.Count == 0)
                    a.Error($"{context} '{match}' must name at least one people role", a.Map.Location);
                var minCount = a.Int("min_count") ?? 1;
                if (minCount < 1)
                    a.Error($"{context} '{match}': min_count must be at least 1", a.Map.Location);
                rules.Add(new ApprovalRule(match, roles, minCount, a.Bool("from_chat") ?? false, BoolCap(a, "auto", d) ?? new Cap<bool>(false, false)));
                a.Finish();
            }

        return rules;
    }

    static IReadOnlyList<string> PeopleRoleList(IReadOnlyList<string> roles, string context, MapReader r, SourceLocation location)
    {
        foreach (var role in roles.Where(x => !PeopleRoleNames.Contains(x)))
            r.Error($"{context}: '{role}' is not a people role; the roles are {string.Join(", ", PeopleRoleNames)}", location);
        return roles.Where(PeopleRoleNames.Contains).ToList();
    }

    /// <summary><c>roles</c>: each people role to the identity-provider groups that hold it.</summary>
    static Dictionary<string, PeopleRoleConfig> ReadPeopleRoles(YNode? node, string context, DiagnosticBag d)
    {
        var roles = new Dictionary<string, PeopleRoleConfig>(StringComparer.Ordinal);
        if (MapReader.Of(node, d, context) is not { } r)
            return roles;
        foreach (var (key, value) in r.Map.Entries)
        {
            r.Node(key.Text);
            if (!PeopleRoleNames.Contains(key.Text))
            {
                r.Error($"{context}.{key.Text}: not a people role; the roles are {string.Join(", ", PeopleRoleNames)}", key.Location);
                continue;
            }

            if (MapReader.Of(value, d, $"{context}.{key.Text}") is not { } role)
                continue;
            var groups = role.StringList("idp_groups");
            if (groups.Count == 0)
                role.Error($"{context}.{key.Text} must list its idp_groups", role.Map.Location);
            role.Finish();
            roles[key.Text] = new PeopleRoleConfig(groups);
        }

        return roles;
    }

    /// <summary>
    /// A team (docs/07 section 3, LOG 204, 217): the repositories it owns, approval rules that may only raise <c>min_count</c>,
    /// and people roles it adds holders to for its own runs. A team never relaxes the organisation (docs/07 section 1).
    /// </summary>
    static TeamConfig? ReadTeam(string name, YNode node, DiagnosticBag d)
    {
        var context = $"teams.{name}";
        if (MapReader.Of(node, d, context) is not { } t)
            return null;
        var repositories = t.StringList("repositories");
        if (repositories.Count == 0)
            t.Error($"{context} must list the repositories it owns (patterns such as acme/payments-*)", t.Map.Location);
        var approval = new List<ApprovalRule>();
        if (MapReader.Of(t.Node("policy"), d, $"{context}.policy") is { } p)
        {
            // A team's rule only raises min_count over the rule that governs the type (LOG 217): roles, chat and auto stay the organisation's.
            foreach (var item in LibraryItemReader.Seq(p.Node("approval"), d, $"{context}.policy.approval"))
                if (MapReader.Of(item, d, $"a {context}.policy.approval rule") is { } a)
                {
                    var match = a.String("match", required: true);
                    var minCount = a.Int("min_count");
                    if (minCount is null or < 1)
                        a.Error($"{context}.policy.approval '{match}' needs a min_count of at least 1", a.Map.Location);
                    foreach (var (key, _) in a.Map.Entries.Where(e => e.Key.Text is not ("match" or "min_count")))
                    {
                        a.Node(key.Text);
                        a.Error($"{context}.policy.approval '{match}': a team's rule sets only match and min_count; {key.Text} is the organisation's", key.Location);
                    }

                    a.Finish();
                    if (match is not null && minCount is > 0)
                        approval.Add(new ApprovalRule(match, [], minCount.Value, false, new Cap<bool>(false, false)));
                }

            foreach (var (key, _) in p.Map.Entries.Where(e => e.Key.Text != "approval"))
            {
                p.Node(key.Text);
                p.Error($"{context}.policy.{key.Text}: a team's policy holds approval rules only; caps are the organisation's", key.Location);
            }

            p.Finish();
        }

        var roles = ReadPeopleRoles(t.Node("roles"), $"{context}.roles", d);
        t.Finish();
        return new TeamConfig(name, repositories, approval, roles);
    }

    /// <summary>A key the design once had that version 1 leaves out (LOG 268 to 270): refused, its content unread.</summary>
    internal static void NotInVersion1(MapReader r, string key, string name)
    {
        if (!r.Has(key))
            return;
        r.Node(key);
        r.Error($"{name} is not supported in version 1; remove it", r.Map[key]!.Location);
    }

    static void Header(MapReader r, string kind)
    {
        var version = r.String("api_version", required: true);
        if (version is not null and not LibraryItemReader.ApiVersion)
            r.Error($"api_version must be {LibraryItemReader.ApiVersion}", r.Map.Location);
        var k = r.String("kind", required: true);
        if (k is not null && k != kind)
            r.Error($"kind must be {kind}, not '{k}'", r.Map.Location);
    }

    /// <summary>A boolean cap: a bare value (unlocked) or <c>{ value, locked }</c>.</summary>
    static Cap<bool>? BoolCap(MapReader r, string key, DiagnosticBag d)
    {
        if (!r.Has(key))
            return null;
        if (r.Map[key] is YMap)
        {
            var c = MapReader.Of(r.Node(key), d, key)!;
            var value = c.Bool("value");
            var locked = c.Bool("locked") ?? false;
            c.Finish();
            if (value is null)
                c.Error($"{key} needs a value", c.Map.Location);
            return value is null ? null : new Cap<bool>(value.Value, locked);
        }

        return r.Bool(key) is { } b ? new Cap<bool>(b, false) : null;
    }
}

/// <summary>
/// A host's refusal to start (docs/07 section 7): the configuration does not validate, or names something the host cannot
/// use. Its message is for the operator, so a host prints it alone, with no stack trace, and exits 2 (LOG 494).
/// </summary>
public sealed class StartupRefusal(string message) : Exception(message);
