using System.ComponentModel;
using System.Text.Json;

using Honua.DevOps.Agent.Operations.Actuation;
using Honua.DevOps.Agent.Operations.Audit;
using Honua.DevOps.Agent.Operations.DesiredState;
using Honua.DevOps.Agent.Operations.ConsoleBridge;
using Honua.DevOps.Agent.Operations.Deliverable;
using Honua.DevOps.Agent.Operations.GitOps;
using Honua.DevOps.Agent.Operations.GuidedFix;
using Honua.DevOps.Agent.Operations.OperatorPolicy;
using Honua.DevOps.Agent.Operations.Troubleshooting;
using Honua.DevOps.Agent.Operations.ReleaseOrchestration;
using Honua.DevOps.Agent.Operations.RuntimeAdapters;
using Honua.DevOps.Agent.Operations.ServiceBundleReconciliation;
using OperatorPolicyModel = Honua.DevOps.Agent.Operations.OperatorPolicy.OperatorPolicy;

namespace Honua.DevOps.Agent.Operations;

// Partial across per-domain files: the primary constructor and the
// shared helpers live here; cohesive tool groups (e.g. support triage) live in
// sibling HonuaOperationsToolkit.*.cs files so a domain change stays in that file.
// All parts compose into the single MCP surface via CapabilityToolset.
internal sealed partial class HonuaOperationsToolkit(
    OperationRuntime runtime,
    BackendGateway gateway,
    OperatorPolicyModel? policy = null,
    SupportGateway? supportGateway = null,
    string? defaultEdition = null,
    IAuditSink? auditSink = null,
    IProvisioningProcessRunner? provisioningProcessRunner = null,
    IInstallHandoffVerifier? installHandoffVerifier = null,
    IApprovalSignatureProvider? approvalSignatureProvider = null,
    AuditRecoveryStore? auditRecoveryStore = null)
{
    // Approval-receipt signature provider. Resolved once per toolkit
    // so the configured mode cannot change underneath a single session; the KMS client
    // it may wrap constructs its SDK client lazily, so nothing here touches AWS unless
    // kms-mac is actually configured and used.
    private readonly IApprovalSignatureProvider _approvalSignatureProvider =
        approvalSignatureProvider ?? ApprovalSignatureProviders.FromRuntime(runtime);

    internal IApprovalSignatureProvider ApprovalSignatureProvider => _approvalSignatureProvider;

    // One actuation spine per toolkit instance. It is the single write
    // authority for this session: every mutating backend call is issued under a grant it
    // minted, and its at-most-once ledger makes a retry or a concurrent delivery resume the
    // original operation instead of starting a second one.
    private readonly ActuationSpine _spine = new(runtime, policy ?? OperatorPolicyModel.Default, auditSink, auditRecoveryStore);

    private OperatorPolicyModel EffectivePolicy => policy ?? OperatorPolicyModel.Default;

    internal string SessionEdition => string.IsNullOrWhiteSpace(defaultEdition) ? "community" : defaultEdition!.Trim().ToLowerInvariant();

    [Description("Search the operator's diagnostic audit journal. Returns auditEventId, timestamp, tool, status, summary, mutated flag, and execution tier. auditEventId identifies one audit emission and is not a canonical runtime operationId. Filter by tool name (exact match), mutatedOnly (true to skip read-only calls), or statusContains (substring match). Returns up to `limit` most-recent matches.")]
    public Task<OperationSearchResult> FindRecentOperationsAsync(
        string toolFilter,
        bool mutatedOnly,
        string statusContains,
        int limit,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        int safeLimit = limit < 1 ? 20 : Math.Min(limit, 200);
        bool? mutatedToggle = mutatedOnly ? true : null;
        OperationSearchResult result = OperationJournal.Find(
            EffectivePolicy.AuditHookTarget,
            string.IsNullOrWhiteSpace(toolFilter) ? null : toolFilter,
            mutatedToggle,
            string.IsNullOrWhiteSpace(statusContains) ? null : statusContains,
            safeLimit);
        return Task.FromResult(result);
    }

    [Description("Describe the connected Honua environment: readiness, edition and feature capabilities, manifest scope, deploy targets, and approved environments. Call this first whenever the operator's request lacks an explicit service, environment, or edition so subsequent tool calls are grounded in real state.")]
    public async Task<OperationResponse> DescribeEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        Task<BackendCallResult> readinessTask = gateway.ProbeHonuaAsync(cancellationToken);
        Task<BackendJsonResult> capabilitiesTask = gateway.GetCapabilitySnapshotAsync(cancellationToken);
        Task<BackendJsonResult> manifestTask = gateway.ExportManifestSnapshotAsync(cancellationToken);
        await Task.WhenAll(readinessTask, capabilitiesTask, manifestTask);
        BackendCallResult readiness = readinessTask.Result;
        using BackendJsonResult capabilities = capabilitiesTask.Result;
        using BackendJsonResult manifest = manifestTask.Result;

        string detectedEdition = TryReadEditionFromCapabilities(capabilities) ?? SessionEdition;

        List<string> findings =
        [
            $"Readiness probe: {readiness.Detail} ({readiness.Endpoint}).",
            $"Capabilities snapshot: {capabilities.CallResult.Detail} ({capabilities.CallResult.Endpoint}).",
            $"Manifest snapshot: {manifest.CallResult.Detail} ({manifest.CallResult.Endpoint}).",
            $"Detected edition: {detectedEdition} (session default: {SessionEdition}).",
            $"Allowed environments: {string.Join(", ", runtime.AllowedEnvironments)}.",
            $"GitOps tool: {runtime.GitOpsTool}.",
            $"Execution mode/tier: {runtime.ExecutionMode.ToString().ToLowerInvariant()}/{runtime.ExecutionTier.ToConfigValue()}.",
            $"Deploy target id: {(string.IsNullOrWhiteSpace(runtime.DeployTargetId) ? "unset" : runtime.DeployTargetId!)}.",
            $"Terraform local path: {(string.IsNullOrWhiteSpace(runtime.TerraformLocalPath) ? "unset" : runtime.TerraformLocalPath!)} (targets: {string.Join(", ", runtime.TerraformDeploymentTargets)}).",
            $"Capabilities excerpt: {capabilities.CallResult.PayloadPreview}",
            $"Manifest excerpt: {manifest.CallResult.PayloadPreview}"
        ];

        bool allOk = readiness.IsSuccess && capabilities.CallResult.IsSuccess && manifest.CallResult.IsSuccess;

        return new OperationResponse(
            Status: allOk ? "environment-described" : "environment-degraded",
            Summary: $"Honua environment description (edition={detectedEdition}, ready={readiness.IsSuccess}).",
            Findings: findings,
            Actions:
            [
                "Use the detected edition when invoking edition-gated tools; do not guess.",
                "Reference allowed environments and deploy target id from this snapshot before scheduling deploys.",
                "If readiness or capabilities failed, fix configuration (HONUA_DEVOPS_HONUA_API_BASE_URL / HONUA_DEVOPS_HONUA_API_KEY) before any mutating call."
            ],
            ValidationChecks:
            [
                "Readiness probe returns success.",
                "Capabilities snapshot exposes an edition value.",
                "Manifest export returns a non-empty payload."
            ],
            Risks:
            [
                "Acting without grounding in this snapshot risks calling against the wrong edition or environment.",
                "Stale capability data may mask runtime drift; re-run describe before mutating operations."
            ],
            BackendSteps:
            [
                OperationBackendStep.From("describe:readiness", readiness, mutatesState: false),
                OperationBackendStep.From("describe:capabilities", capabilities.CallResult, mutatesState: false),
                OperationBackendStep.From("describe:manifest", manifest.CallResult, mutatesState: false)
            ]);
    }

    private static string? TryReadEditionFromCapabilities(BackendJsonResult capabilities)
    {
        if (!capabilities.CallResult.IsSuccess || capabilities.Payload is null)
        {
            return null;
        }

        return BackendGateway.ExtractEditionFromCapabilities(capabilities.Payload);
    }

    [Description("Generate GitOps deployment actions across environments via Honua API using validated Terraform templates.")]
    public async Task<OperationResponse> DeployServiceWithGitOpsAsync(
        string service,
        string environmentsCsv,
        string revision,
        string action,
        string changeSummary,
        CancellationToken cancellationToken = default)
    {
        string normalizedService = ValidateServiceName(service);
        string[] targetEnvironments = ParseEnvironments(environmentsCsv);
        string normalizedRevision = ValidateRevision(Normalize(revision, "HEAD"), "revision");
        string normalizedAction = ValidateAction(action);
        string normalizedChangeSummary = SanitizeFreeText(changeSummary, "not provided");
        string normalizedGitOpsTool = ValidateGitOpsTool(runtime.GitOpsTool);
        string normalizedTerraformRepository = SanitizePayloadValue(runtime.TerraformRepository, "terraform repository");
        string normalizedTerraformRef = ValidateRevision(runtime.TerraformRef, "terraform ref");
        string[] normalizedDeploymentTargets = SelectPlannerTargets();

        // Release posture: cross-environment promotion is experimental/off. A `promote` action or
        // any multi-environment deploy is a cross-environment promotion; refuse it and keep the
        // single-environment forward path. Retained behind HONUA_DEVOPS_EXPERIMENTAL_CROSS_ENV_PROMOTION.
        if (!runtime.CrossEnvironmentPromotionEnabled &&
            (normalizedAction.Equals("promote", StringComparison.OrdinalIgnoreCase) || targetEnvironments.Length > 1))
        {
            return ReleaseCapabilityGate.BuildCrossEnvironmentPromotionDisabledResponse(
                targetEnvironments,
                normalizedAction);
        }

        DeploymentAuthorization authorization = AuthorizeDeployment(targetEnvironments, normalizedAction);
        RuntimeAdapterRequest adapterRequest = new(
            Service: normalizedService,
            Environments: targetEnvironments,
            Revision: normalizedRevision,
            Action: normalizedAction,
            ChangeSummary: normalizedChangeSummary,
            GitOpsTool: normalizedGitOpsTool,
            TerraformRepository: normalizedTerraformRepository,
            TerraformRef: normalizedTerraformRef,
            TerraformLocalPath: runtime.TerraformLocalPath,
            DryRun: authorization.DryRun,
            ExecutionMode: runtime.ExecutionMode,
            ExecutionTier: runtime.ExecutionTier);
        IReadOnlyList<RuntimeAdapterWorkflow> adapterWorkflows = RuntimeAdapterRegistry.ResolveMany(normalizedDeploymentTargets)
            .Select(adapter => adapter.BuildWorkflow(adapterRequest))
            .ToArray();
        IReadOnlyList<RuntimeAdapterCapability> adapterCapabilities = adapterWorkflows
            .Select(workflow => workflow.Capability)
            .ToArray();
        // Planning only. Every call on this path is a read, a plan, or a dryRun-pinned
        // manifest preview: it cannot write, and no caller flag can make it write (#153).
        using GitOpsDeployBackendResult backendResult = await gateway.PlanGitOpsDeployAsync(
            normalizedService,
            targetEnvironments,
            normalizedRevision,
            normalizedAction,
            normalizedChangeSummary,
            normalizedGitOpsTool,
            normalizedTerraformRepository,
            normalizedTerraformRef,
            normalizedDeploymentTargets,
            runtime.ExecutionMode,
            runtime.ExecutionTier,
            runtime.AllowedEnvironments,
            runtime.DeployTargetId,
            cancellationToken);
        ReleaseOrchestrationPlan releaseOrchestration = ReleaseOrchestrationPlanner.Build(
            adapterWorkflows,
            targetEnvironments,
            normalizedAction,
            authorization.DryRun,
            authorization.PolicyGate);
        ServiceBundleReconciliationPlan serviceBundleReconciliation = ServiceBundleReconciliationPlanner.Build(
            normalizedService,
            targetEnvironments,
            gateway.Configuration,
            backendResult.CapabilitiesPayload,
            backendResult.CapabilitiesResult.PayloadPreview,
            backendResult.ExportPayload,
            backendResult.ExportResult.PayloadPreview,
            adapterWorkflows,
            normalizedRevision);
        GitOpsPlan gitOpsPlan = GitOpsPlanner.Build(
            normalizedService,
            targetEnvironments,
            normalizedRevision,
            normalizedAction,
            normalizedGitOpsTool,
            authorization.DryRun,
            authorization.PolicyGate,
            backendResult,
            releaseOrchestration,
            serviceBundleReconciliation);

        // Phase 1 actuation spine: for the mutating actions (sync/apply/promote) actuate
        // THROUGH the server deploy-control endpoints via the GitOps executors. The executor
        // re-derives the safety decision from EXECUTION_MODE + approval mode + the per-request
        // dry-run verdict, so with the default plan posture this returns plan-only and touches
        // nothing. Read-only actions (plan/dry-run) and dryRun authorizations skip actuation.
        // The desired-state write itself. It is handed to the actuator, which issues it only
        // after the durable operation exists and its approval gate is satisfied; when the
        // authorization resolved to dry-run there is nothing to apply.
        ManifestApplyRequest? desiredState = authorization.DryRun
            ? null
            : BackendGateway.BuildGitOpsManifestRequest(
                normalizedService,
                targetEnvironments,
                normalizedRevision,
                normalizedAction,
                normalizedChangeSummary,
                normalizedGitOpsTool,
                normalizedTerraformRepository,
                normalizedTerraformRef,
                normalizedDeploymentTargets,
                dryRun: false,
                runtime.ExecutionMode,
                runtime.ExecutionTier,
                runtime.AllowedEnvironments);

        GitOpsExecutionResult? execution = await MaybeActuateGitOpsAsync(
            normalizedService,
            targetEnvironments,
            normalizedRevision,
            normalizedAction,
            normalizedChangeSummary,
            authorization,
            desiredState,
            cancellationToken);

        List<string> actionsList =
        [
            authorization.WorkflowGuidance,
            $"Use GitOps tool `{normalizedGitOpsTool}` for staged promotion: {string.Join(" -> ", targetEnvironments)}.",
            $"Source infrastructure templates from `{normalizedTerraformRepository}` at ref `{normalizedTerraformRef}`.",
            $"Validated deployment targets: {string.Join(", ", normalizedDeploymentTargets)}.",
            $"Runtime adapter capability matrix: {string.Join(" | ", adapterCapabilities.Select(capability => capability.ToSummary()))}.",
            "Use Honua GitOps primitives from honua-server issues #351/#363: apply, dryRun, prune, drift detection, approval gates.",
            "Enforce health and integration checks before promoting to next environment."
        ];
        actionsList.AddRange(BuildOperatorPolicyActions());
        actionsList.AddRange(BuildRuntimeAdapterActions(adapterWorkflows, authorization.DryRun));
        actionsList.AddRange(BuildReleaseOrchestrationActions(releaseOrchestration, IsBoundNativeEks()));
        actionsList.AddRange(BuildServiceBundleReconciliationActions(serviceBundleReconciliation));
        actionsList.AddRange(BuildGitOpsPlanActions(gitOpsPlan, includeCommands: !IsBoundNativeEks()));

        List<string> deployFindings =
        [
            $"Honua API endpoint: {backendResult.CombinedResult.Endpoint}",
            $"Backend result: {backendResult.CombinedResult.Detail}",
            $"Response excerpt: {backendResult.CombinedResult.PayloadPreview}",
            $"Change summary: {normalizedChangeSummary}.",
            $"Runtime adapter families: {string.Join(", ", adapterCapabilities.Select(capability => $"{capability.Target}={capability.Family}"))}.",
            $"Release strategy: {releaseOrchestration.Strategy}.",
            $"Migration mode: {releaseOrchestration.MigrationMode}.",
            $"Promotion gate: {releaseOrchestration.PromotionPolicy.Gate}.",
            $"Rollback fallback mode: {releaseOrchestration.RollbackPolicy.FallbackMode}.",
            $"ServiceBundle reconciliation strategy: {serviceBundleReconciliation.Strategy}.",
            $"ServiceBundle export mode: {serviceBundleReconciliation.ExportMode}.",
            $"ServiceBundle current state: {serviceBundleReconciliation.CurrentStateSummary}.",
            $"GitOps diff summary: {gitOpsPlan.DiffSummary}.",
            $"GitOps drift summary: {gitOpsPlan.DriftSummary}.",
            $"GitOps actual state source: {gitOpsPlan.ActualStateSource}.",
            $"Deploy-control target: {Normalize(runtime.DeployTargetId, "not configured")}.",
            $"Approval mode: {EffectivePolicy.ApprovalMode.ToConfigValue()}.",
            $"Audit hook target: {EffectivePolicy.AuditHookTarget}.",
            $"Support session access: {EffectivePolicy.SupportSession.Access.ToConfigValue()} ({EffectivePolicy.SupportSession.TtlMinutes}m TTL).",
            $"Execution tier `{runtime.ExecutionTier.ToConfigValue()}` resolved to {(authorization.DryRun ? "dry-run" : "write-enabled")} behavior."
        ];
        if (execution is not null)
        {
            // The plain-language rollout state leads; plan and configuration details are diagnostics.
            deployFindings.Insert(0, $"Rollout: {RolloutJourneyStatus.Label(RolloutJourneyStatus.From(execution))}.");
            deployFindings.Add($"GitOps actuation status: {execution.Status} (mutated={execution.Mutated}).");
            deployFindings.AddRange(execution.Findings.Select(finding => $"Actuation: {finding}"));
        }

        // The response Status reflects the actuation outcome when one ran; otherwise it keeps
        // the prior plan-only / execute-enabled / backend-error contract.
        string responseStatus = !backendResult.CombinedResult.IsSuccess
            ? "backend-error"
            : execution is not null
                ? MapActuationStatus(execution.Status)
                : runtime.ExecutionMode == ExecutionMode.Execute ? "execute-enabled" : "plan-only";

        IReadOnlyList<OperationBackendStep> backendSteps = BuildGitOpsBackendSteps(backendResult);
        if (execution is not null && execution.BackendSteps.Count > 0)
        {
            backendSteps = [.. backendSteps, .. execution.BackendSteps];
        }

        return new OperationResponse(
            Status: responseStatus,
            Summary: $"GitOps deployment plan for `{normalizedService}` across {string.Join(", ", targetEnvironments)}.",
            Findings: deployFindings,
            Actions: actionsList,
            ValidationChecks:
            [
                authorization.ValidationGuidance,
                ..BuildOperatorPolicyValidationChecks(),
                ..BuildRuntimeAdapterValidationChecks(adapterWorkflows),
                ..gitOpsPlan.RequiredEvidence,
                ..ReleaseOrchestrationPlanner.FlattenEvidenceRequirements(releaseOrchestration),
                ..ServiceBundleReconciliationPlanner.FlattenEvidenceRequirements(serviceBundleReconciliation),
                "Deployment diff matches approved scope and Terraform template version.",
                "Each environment passes validation before promotion."
            ],
            Risks:
            [
                authorization.RiskGuidance,
                ..BuildOperatorPolicyRisks(),
                ..BuildRuntimeAdapterRisks(adapterWorkflows),
                ..releaseOrchestration.PromotionPolicy.Blockers.Select(blocker => $"Promotion blocker: {blocker}."),
                ..releaseOrchestration.RollbackPolicy.Triggers.Select(trigger => $"Rollback trigger: {trigger}."),
                "Environment drift can invalidate promotion assumptions.",
                "Template drift from validated Terraform repo can cause inconsistent infra state."
            ],
            Evidence: BuildDeploymentEvidence(
                normalizedTerraformRepository,
                normalizedTerraformRef,
                normalizedDeploymentTargets,
                adapterWorkflows,
                releaseOrchestration,
                serviceBundleReconciliation,
                gitOpsPlan,
                authorization,
                backendResult.CombinedResult),
            GitOpsPlan: gitOpsPlan,
            ReleaseOrchestration: releaseOrchestration,
            ServiceBundleReconciliation: serviceBundleReconciliation,
            BackendSteps: backendSteps,
            Actuation: execution is null
                ? null
                : execution.ToActuationResult(
                    actuatorId: $"honua.gitops.{normalizedAction}",
                    action: normalizedAction,
                    target: runtime.DeployTargetId ?? normalizedService));
    }

    // Decide whether this deploy request should actuate through the deploy-control executors,
    // and run the matching executor when it should. Returns null when no actuation applies
    // (read-only actions, or actions that are not yet wired to an executor); a non-null result
    // always carries the actuation status + backend steps to fold into the response. The
    // executors themselves stay default-safe: with EXECUTION_MODE=plan they return plan-only
    // and never touch the backend, so this is a no-op mutation-wise in the default posture.
    private async Task<GitOpsExecutionResult?> MaybeActuateGitOpsAsync(
        string service,
        IReadOnlyList<string> environments,
        string revision,
        string action,
        string reason,
        DeploymentAuthorization authorization,
        ManifestApplyRequest? desiredState,
        CancellationToken cancellationToken)
    {
        // Only sync/apply and promote create-and-submit through the executor here. Rollback is
        // surfaced through the dedicated RollbackGitOpsOperationAsync tool because it operates
        // on an existing operationId. plan/dry-run never actuate.
        bool isPromote = action.Equals("promote", StringComparison.OrdinalIgnoreCase);
        bool isSync = action is "sync" or "apply";
        if (!isPromote && !isSync)
        {
            return null;
        }

        string idempotencyKey = ConsoleOperationBridge.BuildProposalIdempotencyKey(
            Normalize(runtime.DeployTargetId, "unconfigured"),
            service,
            environments,
            revision,
            action);
        string correlationId = $"honua-devops:{action}:{service}";
        bool targetsProd = environments.Any(runtime.IsProductionEnvironment);
        string priority = targetsProd ? "high" : "normal";
        Dictionary<string, string> parameters = new(StringComparer.Ordinal)
        {
            ["service"] = service,
            ["environments"] = string.Join(",", environments),
            ["action"] = action,
            ["source"] = $"honua-devops:{action}"
        };

        if (isPromote)
        {
            PromotionExecutor promotionExecutor = new(runtime, gateway, EffectivePolicy, _spine, ProtectedRecoveryIntentLedger());
            return await promotionExecutor.ExecutePromotionAsync(
                revision,
                currentRevision: null,
                reason,
                idempotencyKey,
                correlationId,
                priority,
                parameters,
                authorization.DryRun,
                authorization.PolicyGate,
                cancellationToken,
                desiredState);
        }

        GitOpsExecutor executor = new(runtime, gateway, EffectivePolicy, spine: _spine, intentLedger: ProtectedRecoveryIntentLedger());
        return await executor.ExecuteSyncAsync(
            revision,
            currentRevision: null,
            reason,
            idempotencyKey,
            correlationId,
            priority,
            parameters,
            authorization.DryRun,
            authorization.PolicyGate,
            cancellationToken,
            desiredState);
    }

    // Approved sync/submit intent is recorded only where protected recovery is enabled, so a
    // later recovery can compare-and-set against it and the next reconcile honors quarantine.
    private IDesiredIntentLedger? ProtectedRecoveryIntentLedger()
        => runtime.ProtectedRecoveryEnabled ? DesiredIntentLedgerFactory.Create(EffectivePolicy.AuditHookTarget) : null;

    // Maps the executor's actuation status onto the tool's response Status vocabulary.
    private static string MapActuationStatus(string actuationStatus)
        => actuationStatus switch
        {
            GitOpsExecutionStatus.ExperimentalDisabled => "experimental-disabled",
            GitOpsExecutionStatus.PlanOnly => "plan-only",
            GitOpsExecutionStatus.AwaitingApproval => "awaiting-approval",
            GitOpsExecutionStatus.Succeeded => "execute-succeeded",
            GitOpsExecutionStatus.InProgress => "execute-in-progress",
            GitOpsExecutionStatus.RolledBack => "rolled-back",
            GitOpsExecutionStatus.Failed => "execute-failed",
            GitOpsExecutionStatus.Indeterminate => "indeterminate",
            GitOpsExecutionStatus.ApprovalRequired => "approval-required",
            GitOpsExecutionStatus.ContractUnavailable => "contract-unavailable",
            _ => "execute-enabled"
        };

    [Description("Roll back a durable honua-server deploy-control operation to its prior known-good revision by operationId. Safety-gated: with EXECUTION_MODE=plan (default) nothing is issued; a data-affecting rollback (rollbackPlan.IsDataAffecting / non-MetadataOnly class, or an unknown classification) ALWAYS requires explicit governed approval and is refused here rather than auto-issued; only a non-data-affecting rollback under a direct-allowed/break-glass approval mode is issued, and even then the server's OperatorApprovalGate is honored (a 403 surfaces as approval-required). Emits backend steps and the rollback classification as evidence.")]
    public async Task<OperationResponse> RollbackGitOpsOperationAsync(
        string operationId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        RollbackExecutionAttempt attempt = await ExecuteGovernedRollbackAsync(
            operationId,
            reason,
            ["prod"],
            cancellationToken);
        if (attempt.CapabilityRefusal is not null)
        {
            return attempt.CapabilityRefusal;
        }

        GitOpsExecutionResult execution = attempt.Execution!;
        string normalizedOperationId = attempt.OperationId;

        List<string> findings =
        [
            $"Rollback target operation: {normalizedOperationId}.",
            $"Actuation status: {execution.Status} (mutated={execution.Mutated}).",
            ..execution.Findings,
            $"Approval mode: {EffectivePolicy.ApprovalMode.ToConfigValue()}.",
            $"Audit hook target: {EffectivePolicy.AuditHookTarget}."
        ];

        return new OperationResponse(
            Status: MapActuationStatus(execution.Status),
            Summary: $"GitOps rollback for deploy-control operation `{normalizedOperationId}` ({execution.Status}).",
            Findings: findings,
            Actions:
            [
                "Rollback actuates through the deploy-control rollback endpoint; the agent never bypasses the OperatorApprovalGate.",
                execution.Status == GitOpsExecutionStatus.ApprovalRequired
                    ? "Surface the operationId and rollback classification for governed approval before retrying."
                    : "Verify post-rollback health and capture rollback evidence.",
                .. execution.BlockingReasons.Select(reasonText => $"Blocking: {reasonText}.")
            ],
            ValidationChecks:
            [
                "rollback-actuates-through-deploy-control",
                "data-affecting-rollback-requires-explicit-approval",
                "plan-mode-issues-no-rollback",
                "operator-approval-gate-never-bypassed"
            ],
            Risks:
            [
                "A data-affecting rollback can lose or rewrite data; only governed, evidenced approval should authorize it.",
                "Rolling back after long reconcile windows can diverge from the last known-good revision."
            ],
            BackendSteps: execution.BackendSteps,
            Actuation: execution.ToActuationResult(
                actuatorId: "honua.gitops.rollback",
                action: "rollback",
                target: normalizedOperationId));
    }

    // The sole toolkit path for rollback actuation. It applies the release capability gate,
    // validates the operation id, resolves execution tier / approval policy, and delegates to
    // RollbackExecutor for server-side classification before any rollback POST is possible.
    // Runbooks and auto-remediation must use this coordinator instead of the raw gateway.
    private async Task<RollbackExecutionAttempt> ExecuteGovernedRollbackAsync(
        string operationId,
        string reason,
        IReadOnlyList<string> targetEnvironments,
        CancellationToken cancellationToken)
    {
        OperationResponse? capabilityRefusal = ReleaseCapabilityGate.GetRollbackRefusal(runtime);
        if (capabilityRefusal is not null)
        {
            return new RollbackExecutionAttempt(operationId, capabilityRefusal, null);
        }

        string normalizedOperationId = DeploymentInputs.Normalize(operationId, string.Empty);
        if (normalizedOperationId.Length is < 1 or > 200 ||
            normalizedOperationId.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new InvalidOperationException("Operation id must be 1-200 characters with no whitespace or control characters.");
        }

        string normalizedReason = SanitizeFreeText(reason, "not provided");
        DeploymentAuthorization authorization = AuthorizeDeployment(targetEnvironments, "rollback");
        RollbackExecutor rollbackExecutor = new(runtime, gateway, EffectivePolicy, _spine);
        GitOpsExecutionResult execution = await rollbackExecutor.ExecuteRollbackAsync(
            normalizedOperationId,
            normalizedReason,
            authorization.DryRun,
            authorization.PolicyGate,
            cancellationToken);

        if (execution.Status == GitOpsExecutionStatus.ExperimentalDisabled)
        {
            return new RollbackExecutionAttempt(
                normalizedOperationId,
                ReleaseCapabilityGate.BuildRollbackDisabledResponse(),
                null);
        }

        return new RollbackExecutionAttempt(normalizedOperationId, null, execution);
    }

    private sealed record RollbackExecutionAttempt(
        string OperationId,
        OperationResponse? CapabilityRefusal,
        GitOpsExecutionResult? Execution);

    [Description("Detect and diagnose the outcome of an additive metadata-release layer-evolution operation by package id (honua-server metadata-release lifecycle). Read-only: it reads the durable server operation, reports whether the post-publish Smoke health gate ran, whether the deploy was rolled back (metadata reactivation + reversible down-script, i.e. DB-inclusive), the rollback class, the failing phase/error, and the smoke evidence. Use this after submitting a layer change to confirm the safe-rollback closed loop fired, then propose a human-approved resolve. It never mutates server state.")]
    public async Task<OperationResponse> InspectMetadataReleaseAsync(
        string packageId,
        CancellationToken cancellationToken = default)
    {
        string normalizedPackageId = DeploymentInputs.Normalize(packageId, string.Empty);
        if (normalizedPackageId.Length is < 1 or > 200 ||
            normalizedPackageId.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new InvalidOperationException("Package id must be 1-200 characters with no whitespace or control characters.");
        }

        using BackendJsonResult result = await gateway.GetMetadataReleaseOperationByPackageJsonAsync(
            normalizedPackageId,
            cancellationToken);

        if (!result.CallResult.IsSuccess || result.Payload is null)
        {
            return new OperationResponse(
                Status: "metadata-release-not-found",
                Summary: $"No metadata-release operation could be read for package `{normalizedPackageId}` ({result.CallResult.Detail}).",
                Findings:
                [
                    $"Honua API endpoint: {result.CallResult.Endpoint}",
                    $"Backend result: {result.CallResult.Detail}",
                    "The metadata-release lifecycle keeps its durable operation record in PostgreSQL; a 404/503 here may mean the operation was never submitted or the server cannot reach its database."
                ],
                Actions:
                [
                    "Confirm the layer change was submitted via POST /api/v1/admin/metadata/releases/operations.",
                    "Confirm the server's PostgreSQL connection (ConnectionStrings__DefaultConnection) is configured and reachable."
                ],
                ValidationChecks: ["metadata-release-operation-readable"],
                Risks: ["Without the durable operation record the safe-rollback loop cannot be observed or diagnosed."],
                Evidence: BuildPlannerEvidence(
                    $"ai-devops:metadata-release:{normalizedPackageId}",
                    "inspect_metadata_release",
                    [],
                    null,
                    "read-only-detect",
                    "metadata-release-not-found",
                    result.CallResult.PayloadPreview,
                    result.CallResult.Endpoint,
                    result.CallResult.Detail));
        }

        JsonElement root = result.Payload.RootElement;
        string? operationId = DeployOperationReader.ReadOperationId(root);
        string? status = DeployOperationReader.ReadStatus(root);
        string? stage = DeployOperationReader.ReadMetadataReleaseStage(root);
        string? phase = DeployOperationReader.ReadCurrentPhase(root);
        string? error = DeployOperationReader.ReadErrorMessage(root);
        string rollbackClass = DeployOperationReader.ReadRollbackClass(root) ?? "unclassified";
        bool dataAffecting = DeployOperationReader.ReadRollbackIsDataAffecting(root);
        bool hasSmokeEvidence = DeployOperationReader.HasSmokeEvidence(root);
        bool rolledBack = DeployOperationReader.IsRolledBack(status);
        bool manualIntervention = DeployOperationReader.IsManualInterventionRequired(status);
        bool succeeded = DeployOperationReader.IsSuccess(status);

        // Detect-loop classification: the AI uses this to decide whether to propose a resolve.
        string detectStatus = rolledBack
            ? "rolled-back-detected"
            : succeeded
                ? "release-succeeded"
                : manualIntervention
                    ? "manual-intervention-required"
                    : "in-progress";

        List<string> findings =
        [
            $"Metadata-release operation: {operationId ?? "unknown"} (package `{normalizedPackageId}`).",
            $"Server status: {status ?? "unknown"}; stage: {stage ?? "unknown"}.",
            $"Health gate (post-publish Smoke): {(hasSmokeEvidence ? "ran — smoke evidence recorded" : "no smoke evidence recorded yet")}.",
            $"Current phase: {phase ?? "(none)"}.",
            $"Error/failure message: {error ?? "(none)"}.",
            $"Rollback classification: class={rollbackClass}; dataAffecting={dataAffecting}.",
            rolledBack
                ? "Deploy was ROLLED BACK: the reconciler reactivated the prior Metadata v2 revision and executed the reversible down-script (drop-added-column). This is the metadata + DB-inclusive revert."
                : succeeded
                    ? "Release completed: the additive field is live and the smoke check passed."
                    : manualIntervention
                        ? "Operation parked at ManualInterventionRequired (e.g. snapshot-required rollback is deferred); operator action needed."
                        : "Operation is still advancing through the additive lifecycle."
        ];

        return new OperationResponse(
            Status: detectStatus,
            Summary: $"Metadata-release `{normalizedPackageId}` is `{status ?? "unknown"}` at stage `{stage ?? "unknown"}`"
                + (rolledBack ? " — safe rollback (metadata + DB) confirmed." : "."),
            Findings: findings,
            Actions:
            [
                rolledBack
                    ? "Diagnose the smoke failure from the recorded phase/error, then propose a human-approved resolve (fix the layer change or its ETL and re-submit)."
                    : succeeded
                        ? "No remediation needed; capture the success evidence."
                        : "Re-inspect until the operation reaches a terminal state before proposing remediation.",
                "Resolve proposals are advisory; re-submission of a corrected metadata release goes through the governed create path and is human-approved.",
                .. DeployOperationReader.ReadBlockingReasons(root).Select(reasonText => $"Blocking: {reasonText}.")
            ],
            ValidationChecks:
            [
                "metadata-release-operation-readable",
                "smoke-health-gate-evidence-present",
                "rollback-reverts-metadata-and-db-downscript",
                "resolve-proposal-is-human-approved"
            ],
            Risks:
            [
                "A rolled-back release means the attempted layer change is NOT live; downstream consumers still see the prior schema.",
                "Snapshot-required (data-affecting, non-reversible) releases are refused by the server and need operator-managed recovery."
            ],
            Evidence: BuildPlannerEvidence(
                $"ai-devops:metadata-release:{normalizedPackageId}",
                "inspect_metadata_release",
                [],
                operationId,
                "read-only-detect",
                detectStatus,
                result.CallResult.PayloadPreview,
                result.CallResult.Endpoint,
                result.CallResult.Detail),
            BackendSteps: [OperationBackendStep.From("read-metadata-release", result.CallResult, mutatesState: false)]);
    }

    [Description("Plan the internal honua-gitops engine state transitions, diff, and drift without applying desired state.")]
    public async Task<OperationResponse> PlanGitOpsEngineAsync(
        string service,
        string environmentsCsv,
        string revision,
        string action,
        string changeSummary,
        CancellationToken cancellationToken = default)
    {
        string normalizedService = ValidateServiceName(service);
        string[] targetEnvironments = ParseEnvironments(environmentsCsv);
        string normalizedRevision = ValidateRevision(Normalize(revision, "HEAD"), "revision");
        string normalizedAction = ValidateAction(action);
        string normalizedChangeSummary = SanitizeFreeText(changeSummary, "not provided");
        string normalizedGitOpsTool = ValidateGitOpsTool(runtime.GitOpsTool);
        string normalizedTerraformRepository = SanitizePayloadValue(runtime.TerraformRepository, "terraform repository");
        string normalizedTerraformRef = ValidateRevision(runtime.TerraformRef, "terraform ref");
        string[] normalizedDeploymentTargets = SelectPlannerTargets();
        DeploymentAuthorization authorization = AuthorizeDeployment(targetEnvironments, normalizedAction) with
        {
            DryRun = true,
            PolicyGate = "gitops-engine-plan",
            WorkflowGuidance = "Plan the internal honua-gitops engine only; do not apply desired state in this path."
        };

        RuntimeAdapterRequest adapterRequest = new(
            Service: normalizedService,
            Environments: targetEnvironments,
            Revision: normalizedRevision,
            Action: normalizedAction,
            ChangeSummary: normalizedChangeSummary,
            GitOpsTool: normalizedGitOpsTool,
            TerraformRepository: normalizedTerraformRepository,
            TerraformRef: normalizedTerraformRef,
            TerraformLocalPath: runtime.TerraformLocalPath,
            DryRun: true,
            ExecutionMode: runtime.ExecutionMode,
            ExecutionTier: runtime.ExecutionTier);
        IReadOnlyList<RuntimeAdapterWorkflow> adapterWorkflows = RuntimeAdapterRegistry.ResolveMany(normalizedDeploymentTargets)
            .Select(adapter => adapter.BuildWorkflow(adapterRequest))
            .ToArray();
        IReadOnlyList<RuntimeAdapterCapability> adapterCapabilities = adapterWorkflows
            .Select(workflow => workflow.Capability)
            .ToArray();

        using GitOpsDeployBackendResult backendResult = await gateway.PlanGitOpsRunAsync(cancellationToken);
        ReleaseOrchestrationPlan releaseOrchestration = ReleaseOrchestrationPlanner.Build(
            adapterWorkflows,
            targetEnvironments,
            normalizedAction,
            dryRun: true,
            authorization.PolicyGate);
        ServiceBundleReconciliationPlan serviceBundleReconciliation = ServiceBundleReconciliationPlanner.Build(
            normalizedService,
            targetEnvironments,
            gateway.Configuration,
            backendResult.CapabilitiesPayload,
            backendResult.CapabilitiesResult.PayloadPreview,
            backendResult.ExportPayload,
            backendResult.ExportResult.PayloadPreview,
            adapterWorkflows,
            normalizedRevision);
        GitOpsPlan gitOpsPlan = GitOpsPlanner.Build(
            normalizedService,
            targetEnvironments,
            normalizedRevision,
            normalizedAction,
            normalizedGitOpsTool,
            dryRun: true,
            authorization.PolicyGate,
            backendResult,
            releaseOrchestration,
            serviceBundleReconciliation);

        List<string> actionsList =
        [
            authorization.WorkflowGuidance,
            $"Inspect internal `{normalizedGitOpsTool}` transitions before any apply path for {string.Join(" -> ", targetEnvironments)}.",
            $"Source infrastructure templates from `{normalizedTerraformRepository}` at ref `{normalizedTerraformRef}`.",
            $"Validated deployment targets: {string.Join(", ", normalizedDeploymentTargets)}.",
            $"Runtime adapter capability matrix: {string.Join(" | ", adapterCapabilities.Select(capability => capability.ToSummary()))}.",
            "Use this plan-only engine output to review diff, drift, and approval transitions before deploy_service_gitops."
        ];
        actionsList.AddRange(BuildOperatorPolicyActions());
        actionsList.AddRange(BuildRuntimeAdapterActions(adapterWorkflows, dryRun: true));
        actionsList.AddRange(BuildReleaseOrchestrationActions(releaseOrchestration, IsBoundNativeEks()));
        actionsList.AddRange(BuildServiceBundleReconciliationActions(serviceBundleReconciliation));
        actionsList.AddRange(BuildGitOpsPlanActions(gitOpsPlan, includeCommands: !IsBoundNativeEks()));

        return new OperationResponse(
            Status: backendResult.CombinedResult.IsSuccess ? "gitops-engine-plan" : "backend-error",
            Summary: $"honua-gitops engine plan for `{normalizedService}` across {string.Join(", ", targetEnvironments)}.",
            Findings:
            [
                $"Honua API endpoint: {backendResult.CombinedResult.Endpoint}",
                $"Backend result: {backendResult.CombinedResult.Detail}",
                $"Response excerpt: {backendResult.CombinedResult.PayloadPreview}",
                $"Change summary: {normalizedChangeSummary}.",
                $"Runtime adapter families: {string.Join(", ", adapterCapabilities.Select(capability => $"{capability.Target}={capability.Family}"))}.",
                $"Release strategy: {releaseOrchestration.Strategy}.",
                $"ServiceBundle current state: {serviceBundleReconciliation.CurrentStateSummary}.",
                $"GitOps diff summary: {gitOpsPlan.DiffSummary}.",
                $"GitOps drift summary: {gitOpsPlan.DriftSummary}.",
                $"GitOps actual state source: {gitOpsPlan.ActualStateSource}."
            ],
            Actions: actionsList,
            ValidationChecks:
            [
                authorization.ValidationGuidance,
                ..BuildOperatorPolicyValidationChecks(),
                ..BuildRuntimeAdapterValidationChecks(adapterWorkflows),
                ..gitOpsPlan.RequiredEvidence,
                ..ReleaseOrchestrationPlanner.FlattenEvidenceRequirements(releaseOrchestration),
                ..ServiceBundleReconciliationPlanner.FlattenEvidenceRequirements(serviceBundleReconciliation),
                "Review state transitions before approving any write-capable GitOps path."
            ],
            Risks:
            [
                authorization.RiskGuidance,
                ..BuildOperatorPolicyRisks(),
                ..BuildRuntimeAdapterRisks(adapterWorkflows),
                "Snapshot-only planning can drift from reality if actual state changes before apply.",
                ..releaseOrchestration.PromotionPolicy.Blockers.Select(blocker => $"Promotion blocker: {blocker}.")
            ],
            Evidence: BuildDeploymentEvidence(
                normalizedTerraformRepository,
                normalizedTerraformRef,
                normalizedDeploymentTargets,
                adapterWorkflows,
                releaseOrchestration,
                serviceBundleReconciliation,
                gitOpsPlan,
                authorization,
                backendResult.CombinedResult),
            GitOpsPlan: gitOpsPlan,
            ReleaseOrchestration: releaseOrchestration,
            ServiceBundleReconciliation: serviceBundleReconciliation);
    }

    [Description(
        "Generate a PR-ready desired-state change set from a validated metadata release package (issue #57, first slice). " +
        "Input is the server-supplied release-package JSON: semantic resources, target environments, compatibility report, " +
        "optional data-script coverage, and rollback policy. Returns a deterministic, secret-free change set: a stable " +
        "branch name, commit message, PR title/body with evidence links, a repo-relative file path -> content map " +
        "(metadata manifests, environment overlays, optional data-script coverage, validation evidence, rollback policy), " +
        "rollback commands derived from the rollback classification and known-good revision, and an overall readiness of " +
        "ready/warning/blocked/unknown. Read-only: it renders Git artifacts in-process and never writes Git, opens a PR, " +
        "applies manifests, or creates a server operation; merge/reconcile runs through the governed GitOps/approval path. " +
        "Returns a blocked change set when compatibility flags breaking changes, and an unknown projection when the " +
        "document cannot be parsed.")]
    public Task<OperationResponse> GenerateMetadataReleaseChangeSetAsync(
        string releasePackageJson,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        if (!MetadataReleaseChangeSetBuilder.TryBuild(releasePackageJson, out MetadataReleaseChangeSet changeSet, out string? error))
        {
            return Task.FromResult(new OperationResponse(
                Status: MetadataChangeSetReadiness.Unknown,
                Summary: "Metadata release package could not be turned into a change set: the supplied document was empty or malformed.",
                Findings:
                [
                    $"Parse error: {error ?? "unknown"}",
                    "No desired-state files were generated."
                ],
                Actions:
                [
                    "Supply a valid metadata release-package JSON document (server compatibility report, semantic resources, environments, rollback policy).",
                    "No Git artifacts were produced; nothing was written."
                ],
                ValidationChecks:
                [
                    "release-package-json-required",
                    "change-set-read-only-no-git-write"
                ],
                Risks:
                [
                    "Readiness is unknown because no release-package evidence could be interpreted."
                ]));
        }

        List<string> findings =
        [
            $"Release package: {changeSet.ReleasePackageId} ({changeSet.Service} -> {string.Join(", ", changeSet.TargetEnvironments)} @ {changeSet.DesiredRevision})",
            $"Readiness: {changeSet.Readiness}",
            $"Branch: {changeSet.BranchName}",
            $"Semantic resources: {changeSet.SemanticResources.Count}",
            $"Generated files: {changeSet.Files.Count} ({string.Join(", ", changeSet.Files.Select(file => file.Path))})",
            $"Rollback classification: {changeSet.RollbackClassification}; known-good revision: {changeSet.KnownGoodRevision ?? "unknown"}",
            $"Evidence references: {changeSet.EvidenceLinks.Count}"
        ];
        findings.AddRange(changeSet.BlockingReasons.Select(reason => $"Blocking: {reason}"));

        List<string> actions =
        [
            "Change set is read-only; honua-devops renders Git artifacts but never writes Git, opens a PR, or applies manifests.",
            $"Open or update branch `{changeSet.BranchName}` with the generated files, then route merge/reconcile through the governed GitOps/approval path.",
            .. changeSet.RollbackCommands.Count > 0
                ? new[] { $"Rollback commands prepared ({changeSet.RollbackCommands.Count}); they require explicit governed approval before running." }
                : Array.Empty<string>(),
            .. changeSet.Warnings.Select(warning => $"Warning: {warning}")
        ];

        return Task.FromResult(new OperationResponse(
            Status: changeSet.Readiness,
            Summary: $"Metadata release change set for `{changeSet.Service}` {changeSet.DesiredRevision} -> {string.Join(", ", changeSet.TargetEnvironments)} ({changeSet.Readiness}).",
            Findings: findings,
            Actions: actions,
            ValidationChecks:
            [
                "change-set-read-only-no-git-write",
                "branch-and-commit-deterministic",
                "generated-files-secret-free",
                "rollback-commands-derived-from-classification",
                "compatibility-report-interpreted-not-computed"
            ],
            Risks:
            [
                changeSet.Readiness == MetadataChangeSetReadiness.Blocked
                    ? "Change set is blocked by the supplied compatibility report; do not open a PR until the breaking change is resolved."
                    : "Change set reflects the supplied release-package evidence and can drift before merge.",
                changeSet.RollbackClassification == MetadataRollbackClass.Irreversible
                    ? "Rollback is classified irreversible; only a forward fix can recover this release."
                    : "Acting on the change set still requires the governed approval/submit path."
            ],
            MetadataReleaseChangeSet: changeSet));
    }

    [Description(
        "Summarize and explain the proposed metadata-release GitOps PR operation from a validated metadata release package " +
        "(issue #57, AI DevOps explanation). Input is the same server-supplied release-package JSON consumed by " +
        "generate_metadata_release_changeset. Returns a read-only, human-readable summary plus structured sections that explain " +
        "WHAT the proposed PR would do: the target branch and files grouped by kind (manifests, overlays, scripts, evidence, " +
        "rollback policy), the semantic Honua resources that change, the server compatibility/coverage verdict, the rollback " +
        "posture (classification, known-good revision, approval-gated rollback commands), and an overall readiness of " +
        "ready/warning/blocked/unknown. Strictly read-only: it interprets the supplied evidence and renders an explanation " +
        "in-process; it never writes Git, opens a PR, applies manifests, calls the backend, or creates a server operation. " +
        "Returns an unknown explanation when the document cannot be parsed.")]
    public Task<OperationResponse> ExplainMetadataReleaseChangeSetAsync(
        string releasePackageJson,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        if (!MetadataReleaseChangeSetBuilder.TryBuild(releasePackageJson, out MetadataReleaseChangeSet changeSet, out string? error))
        {
            return Task.FromResult(new OperationResponse(
                Status: MetadataChangeSetReadiness.Unknown,
                Summary: "Proposed metadata release operation could not be explained: the supplied document was empty or malformed.",
                Findings:
                [
                    $"Parse error: {error ?? "unknown"}",
                    "No proposed PR operation could be derived; nothing was interpreted."
                ],
                Actions:
                [
                    "Supply a valid metadata release-package JSON document (server compatibility report, semantic resources, environments, rollback policy).",
                    "Explanation is read-only; no Git artifacts were produced and no backend call was made."
                ],
                ValidationChecks:
                [
                    "release-package-json-required",
                    "changeset-explanation-read-only-no-mutation"
                ],
                Risks:
                [
                    "Readiness is unknown because no release-package evidence could be interpreted."
                ]));
        }

        MetadataChangeSetExplanation explanation = MetadataReleaseChangeSetBuilder.Explain(changeSet);

        List<string> findings =
        [
            $"Release package: {explanation.ReleasePackageId} ({explanation.Service} -> {string.Join(", ", explanation.TargetEnvironments)} @ {explanation.DesiredRevision})",
            $"Readiness: {explanation.Readiness}",
            $"Proposed branch: {explanation.BranchName}",
            $"Rollback classification: {explanation.RollbackClassification}; known-good revision: {explanation.KnownGoodRevision ?? "unknown"}",
            $"Evidence references: {explanation.EvidenceLinks.Count}",
            .. explanation.Sections.Select(section => $"Section `{section.Section}`: {section.Status} — {section.Detail}")
        ];
        findings.AddRange(explanation.BlockingReasons.Select(reason => $"Blocking: {reason}"));

        List<string> actions =
        [
            "Explanation is read-only; honua-devops interprets the supplied evidence and never writes Git, opens a PR, applies manifests, calls the backend, or creates a server operation.",
            explanation.Readiness == MetadataChangeSetReadiness.Blocked
                ? $"Do not open a PR on branch `{explanation.BranchName}` until the blocking compatibility evidence is resolved."
                : $"If approved, open or update branch `{explanation.BranchName}`, then route merge/reconcile through the governed GitOps/approval path.",
            .. explanation.Warnings.Select(warning => $"Warning: {warning}"),
            .. explanation.RollbackCommands.Count > 0
                ? new[] { $"Rollback commands prepared ({explanation.RollbackCommands.Count}); they require explicit governed approval before running." }
                : Array.Empty<string>()
        ];

        return Task.FromResult(new OperationResponse(
            Status: explanation.Readiness,
            Summary: explanation.Summary,
            Findings: findings,
            Actions: actions,
            ValidationChecks:
            [
                "changeset-explanation-read-only-no-mutation",
                "proposed-pr-operation-interpreted-not-executed",
                "compatibility-report-interpreted-not-computed",
                "rollback-posture-derived-from-classification"
            ],
            Risks:
            [
                explanation.Readiness == MetadataChangeSetReadiness.Blocked
                    ? "Proposed operation is blocked by the supplied compatibility report; do not open a PR until the breaking change is resolved."
                    : "Explanation reflects the supplied release-package evidence and can drift before the PR is opened or merged.",
                explanation.RollbackClassification == MetadataRollbackClass.Irreversible
                    ? "Rollback is classified irreversible; only a forward fix can recover this release."
                    : "Acting on this explanation still requires the governed approval/submit path."
            ],
            MetadataReleaseChangeSet: changeSet));
    }

    [Description(
        "Plan a metadata-release-aware honua-gitops run from a validated metadata release package (issue #57 fast-follow). " +
        "Input is the same server-supplied release-package JSON consumed by generate_metadata_release_changeset. Fuses the " +
        "PR-ready change set with the honua-gitops planner so a single read-only output carries BOTH the desired-state change " +
        "set AND a metadata-release-aware gitops plan: per-environment diff/drift/state transitions tagged in-scope vs " +
        "not-targeted, plus a metadata-release summary (semantic resources, compatibility verdict, breaking-change count, " +
        "script coverage, rollback classification, known-good revision, blocking reasons). Default-safe and deterministic: it " +
        "never calls the backend, submits, rolls back, or mutates state; merge/reconcile runs through the governed " +
        "GitOps/approval path. Returns a blocked plan (surfacing blocking reasons) when compatibility flags breaking changes, " +
        "and a graceful unknown response when the release-package document cannot be parsed.")]
    public Task<OperationResponse> PlanMetadataReleaseGitOpsAsync(
        string releasePackageJson,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        if (!MetadataReleaseChangeSetBuilder.TryBuild(releasePackageJson, out MetadataReleaseChangeSet changeSet, out string? error))
        {
            return Task.FromResult(new OperationResponse(
                Status: MetadataChangeSetReadiness.Unknown,
                Summary: "Metadata release package could not be turned into a gitops plan: the supplied document was empty or malformed.",
                Findings:
                [
                    $"Parse error: {error ?? "unknown"}",
                    "No change set and no gitops plan were produced."
                ],
                Actions:
                [
                    "Supply a valid metadata release-package JSON document (server compatibility report, semantic resources, environments, rollback policy).",
                    "No Git artifacts were produced and no backend call was made; nothing was written."
                ],
                ValidationChecks:
                [
                    "release-package-json-required",
                    "metadata-release-gitops-plan-read-only-no-backend-call"
                ],
                Risks:
                [
                    "Readiness is unknown because no release-package evidence could be interpreted."
                ]));
        }

        // Project the change set's service / target environments / desired revision onto the
        // existing honua-gitops planner. This is read-only and backend-free: an offline backend
        // result (no manifest export, no capability probe) feeds the planner so the plan is fully
        // derived from the supplied release package and deterministic for a given input.
        string normalizedGitOpsTool = ValidateGitOpsTool(runtime.GitOpsTool);
        string planService = ValidateServiceName(changeSet.Service);
        string planRevision = ValidateRevision(changeSet.DesiredRevision, "desired revision");
        IReadOnlyList<string> planEnvironments = changeSet.TargetEnvironments;
        const string policyGate = "metadata-release-gitops-plan";

        using GitOpsDeployBackendResult backendResult = BuildOfflineGitOpsBackendResult();

        RuntimeAdapterRequest adapterRequest = new(
            Service: planService,
            Environments: planEnvironments,
            Revision: planRevision,
            Action: "plan",
            ChangeSummary: $"metadata release {changeSet.ReleasePackageId}",
            GitOpsTool: normalizedGitOpsTool,
            TerraformRepository: SanitizePayloadValue(runtime.TerraformRepository, "terraform repository"),
            TerraformRef: ValidateRevision(runtime.TerraformRef, "terraform ref"),
            TerraformLocalPath: runtime.TerraformLocalPath,
            DryRun: true,
            ExecutionMode: runtime.ExecutionMode,
            ExecutionTier: runtime.ExecutionTier);
        IReadOnlyList<RuntimeAdapterWorkflow> adapterWorkflows = RuntimeAdapterRegistry
            .ResolveMany(SelectPlannerTargets())
            .Select(adapter => adapter.BuildWorkflow(adapterRequest))
            .ToArray();

        ReleaseOrchestrationPlan releaseOrchestration = ReleaseOrchestrationPlanner.Build(
            adapterWorkflows,
            planEnvironments,
            requestedAction: "plan",
            dryRun: true,
            policyGate);
        ServiceBundleReconciliationPlan serviceBundleReconciliation = ServiceBundleReconciliationPlanner.Build(
            planService,
            planEnvironments,
            gateway.Configuration,
            backendResult.CapabilitiesPayload,
            backendResult.CapabilitiesResult.PayloadPreview,
            backendResult.ExportPayload,
            backendResult.ExportResult.PayloadPreview);
        GitOpsPlan gitOpsPlan = GitOpsPlanner.Build(
            planService,
            planEnvironments,
            planRevision,
            requestedAction: "plan",
            normalizedGitOpsTool,
            dryRun: true,
            policyGate,
            backendResult,
            releaseOrchestration,
            serviceBundleReconciliation);
        gitOpsPlan = GitOpsPlanner.AttachMetadataRelease(gitOpsPlan, changeSet);
        GitOpsMetadataReleaseSummary metadataRelease = gitOpsPlan.MetadataRelease!;

        List<string> findings =
        [
            $"Release package: {changeSet.ReleasePackageId} ({changeSet.Service} -> {string.Join(", ", changeSet.TargetEnvironments)} @ {changeSet.DesiredRevision})",
            $"Readiness: {changeSet.Readiness}",
            $"Semantic resources: {metadataRelease.SemanticResources.Count}",
            $"Compatibility: {metadataRelease.CompatibilityStatus} (breaking={metadataRelease.BreakingChanges}, warnings={metadataRelease.Warnings}).",
            $"Script coverage: {metadataRelease.ScriptCoverage}.",
            $"Rollback classification: {metadataRelease.RollbackClassification}; known-good revision: {metadataRelease.KnownGoodRevision ?? "unknown"}.",
            $"GitOps diff summary: {gitOpsPlan.DiffSummary}.",
            $"GitOps drift summary: {gitOpsPlan.DriftSummary}.",
            $"GitOps actual state source: {gitOpsPlan.ActualStateSource}."
        ];
        findings.AddRange(changeSet.BlockingReasons.Select(reason => $"Blocking: {reason}"));

        List<string> actions =
        [
            "Metadata-release gitops plan is read-only; honua-devops fuses the change set with the planner in-process and never writes Git, opens a PR, applies manifests, calls the backend, or creates a server operation.",
            $"Review the metadata-release-aware plan, then route merge/reconcile for branch `{changeSet.BranchName}` through the governed GitOps/approval path."
        ];
        actions.AddRange(BuildMetadataReleasePlanActions(metadataRelease));
        actions.AddRange(BuildGitOpsPlanActions(gitOpsPlan, includeCommands: !IsBoundNativeEks()));

        return Task.FromResult(new OperationResponse(
            Status: changeSet.Readiness,
            Summary: $"Metadata-release gitops plan for `{changeSet.Service}` {changeSet.DesiredRevision} -> {string.Join(", ", changeSet.TargetEnvironments)} ({changeSet.Readiness}; compatibility {metadataRelease.CompatibilityStatus}).",
            Findings: findings,
            Actions: actions,
            ValidationChecks:
            [
                "metadata-release-gitops-plan-read-only-no-backend-call",
                "plan-derived-from-release-package-deterministic",
                "compatibility-report-interpreted-not-computed",
                "metadata-target-status-tagged-per-environment",
                ..gitOpsPlan.RequiredEvidence,
                "Review state transitions before approving any write-capable GitOps path."
            ],
            Risks:
            [
                changeSet.Readiness == MetadataChangeSetReadiness.Blocked
                    ? "Plan is blocked by the supplied compatibility report; do not reconcile until the breaking change is resolved."
                    : "Plan reflects the supplied release-package evidence and can drift before merge.",
                metadataRelease.RollbackClassification == MetadataRollbackClass.Irreversible
                    ? "Rollback is classified irreversible; only a forward fix can recover this release."
                    : "Acting on the plan still requires the governed approval/submit path.",
                "Snapshot-only planning can drift from reality if actual state changes before apply."
            ],
            GitOpsPlan: gitOpsPlan,
            ReleaseOrchestration: releaseOrchestration,
            ServiceBundleReconciliation: serviceBundleReconciliation,
            MetadataReleaseChangeSet: changeSet));
    }

    [Description("Analyze customer requirements through Honua API and generate deployment recommendations.")]
    public async Task<OperationResponse> AnalyzeCustomerRequirementsAsync(
        string customerRequirements,
        string scaleProfile,
        string complianceNeeds,
        string budgetProfile,
        string preferredCloud,
        CancellationToken cancellationToken = default,
        bool? enableRedis = null, bool customDomain = false, bool enableGpBatch = false)
    {
        if (enableRedis == true)
        {
            return RedisTopologyRefusal();
        }

        BackendCallResult backendResult = await gateway.RequestRequirementsAnalysisAsync(
            customerRequirements,
            scaleProfile,
            complianceNeeds,
            budgetProfile,
            preferredCloud,
            runtime.TerraformRepository,
            runtime.TerraformRef,
            RecommendTargetsForCloud(preferredCloud),
            cancellationToken);

        string cloud = Normalize(preferredCloud, "cloud-agnostic");
        string[] recommendedTargets = RecommendTargetsForCloud(preferredCloud);
        return new OperationResponseBuilder()
            .Status(backendResult.IsSuccess ? "solution-ready" : "backend-error")
            .Summary($"Deployment recommendation request targeting {cloud}.")
            .WithBackend(backendResult, "Honua API")
            .AddFinding($"Terraform template source: {runtime.TerraformRepository}@{runtime.TerraformRef}")
            .AddFinding($"Recommended deployment targets: {string.Join(", ", recommendedTargets)}")
            .AddActions([
                "Map customer requirements to validated Terraform deployment templates.",
                "Select target runtime from validated set: azure-functions, lambda, eks, aks, ecs, aca.",
                "Select topology by risk and performance profile: WAF/no-WAF, nginx/no-proxy, edge rate limiting.",
                "Produce staged GitOps rollout with rollback and operational ownership."
            ])
            .AddValidationChecks([
                $"Budget profile ({Normalize(budgetProfile, "balanced")}) aligns with recommended architecture.",
                "Proposed design satisfies required security and availability constraints."
            ])
            .AddRisks([
                "Missing non-functional requirements can produce under- or over-sized topology.",
                "Cost-only optimization can undercut resiliency for critical workloads."
            ])
            .Build() with { Topology = new(AdvisoryTerraformTarget,
                false, customDomain, false, enableGpBatch) };
    }

    private string AdvisoryTerraformTarget => ProvisioningRuntimeProfile.Resolve(runtime.RuntimeKind).TerraformTarget;

    private static OperationResponse RedisTopologyRefusal() => new OperationResponseBuilder()
        .Status("unsupported-redis-topology")
        .Summary("Fresh Honua provisioning keeps shared state in PostgreSQL.")
        .AddActions(["Omit enableRedis or set it to false."])
        .Build();

    [Description("Recommend deployment topology via Honua API, including WAF, ingress, and edge rate limiting choices.")]
    public async Task<OperationResponse> RecommendDeploymentTopologyAsync(
        string environment,
        bool enableWaf,
        bool useNginxProxy,
        bool enableEdgeRateLimiting,
        string trafficProfile,
        string riskTolerance,
        CancellationToken cancellationToken = default,
        bool? enableRedis = null, bool customDomain = false, bool enableGpBatch = false)
    {
        if (enableRedis == true)
        {
            return RedisTopologyRefusal();
        }

        BackendCallResult backendResult = await gateway.RequestTopologyRecommendationAsync(
            environment,
            enableWaf,
            useNginxProxy,
            enableEdgeRateLimiting,
            trafficProfile,
            riskTolerance,
            runtime.TerraformRepository,
            runtime.TerraformRef,
            cancellationToken);

        return new OperationResponseBuilder()
            .Status(backendResult.IsSuccess ? "plan-ready" : "backend-error")
            .Summary($"Topology recommendation for `{environment}`.")
            .WithBackend(backendResult, "Honua API")
            .AddFinding($"Terraform template source: {runtime.TerraformRepository}@{runtime.TerraformRef}")
            .AddFinding($"Validated deployment targets: {string.Join(", ", runtime.TerraformDeploymentTargets)}")
            .AddActions([
                $"WAF decision: {(enableWaf ? "enable with managed protections" : "disabled; enforce compensating controls at edge")}.",
                $"Ingress decision: {(useNginxProxy ? "nginx policy gateway" : "direct ingress with service-level policy controls")}.",
                $"Rate limiting: {(enableEdgeRateLimiting ? "enforce at edge" : "enforce via service policy + monitoring")}.",
                "Select matching Terraform template module and roll out through GitOps."
            ])
            .AddValidationChecks([
                "Synthetic load test confirms latency and failure behavior targets.",
                "Security controls align with risk tolerance and compliance needs."
            ])
            .AddRisks([
                "No-WAF posture increases exposure to application-layer attacks.",
                "Skipping validated template modules can introduce config drift."
            ])
            .Build() with { Topology = new(AdvisoryTerraformTarget,
                false, customDomain, enableWaf, enableGpBatch) };
    }

    [Description(
        "Plan a deliverable's draft->preview->approved->published lifecycle (issue #77) bound to environments. " +
        "Read-only planner: it produces the lifecycle plan (ordered transitions, per-step target environment, gate, " +
        "required evidence, edition requirement, and the governed Console approval action) and does NOT generate the " +
        "deliverable artifact, execute promotion, or mutate state. Inputs: workItemId + kind identify the deliverable; " +
        "currentState (draft/preview/approved/published, default draft) is where the lifecycle starts; lowerEnvironment " +
        "is the preview/approval target; publishEnvironment (default prod) is the cross-environment promotion target. " +
        "Edition gating: single-environment draft->preview->approved is Pro; cross-environment approved->published " +
        "(prod through deploy-control gated-promotion) is Enterprise — below the required edition the corresponding " +
        "step is surfaced as edition-gated rather than executed. The Preview->Approved gate is emitted as a governed " +
        "SuggestedAction with requiresApproval=true via the Console approval surface; Approved->Published reuses the " +
        "release-orchestration gated-promotion engine (approval-record + lower-env-evidence + smoke-contract + " +
        "slo-gate-evidence). dryRun is always true.")]
    public Task<OperationResponse> PlanDeliverableLifecycleAsync(
        string workItemId,
        string kind,
        string currentState,
        string lowerEnvironment,
        string publishEnvironment,
        string previewUrl,
        string edition,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        string normalizedWorkItemId = SanitizePayloadValue(workItemId, "work item ID");
        string normalizedKind = Normalize(kind, "deliverable").Trim().ToLowerInvariant();
        DeliverableLifecycleState currentLifecycleState = DeliverableLifecycleStateExtensions.ParseOrDraft(currentState);
        string normalizedEdition = NormalizeEdition(edition);

        // Pro is the floor for the single-environment lifecycle (draft->preview->approved).
        if (!EditionAtLeast(normalizedEdition, "pro"))
        {
            return Task.FromResult(BuildEditionGateResponse("plan_deliverable_lifecycle", normalizedEdition, "pro"));
        }

        // Resolve the lower (preview/approval) and publish (promotion) environments against
        // the allowed set; never plan against an environment the runtime does not permit.
        string normalizedLowerEnvironment = ParseEnvironments(lowerEnvironment).First();
        string normalizedPublishEnvironment = ParseEnvironments(Normalize(publishEnvironment, "prod")).First();
        string? normalizedPreviewUrl = string.IsNullOrWhiteSpace(previewUrl)
            ? null
            : SanitizePayloadValue(previewUrl, "preview URL");

        string deliverableId = $"{normalizedWorkItemId}:{normalizedKind}";
        string approvalOperationId = $"deliverable-lifecycle:{deliverableId}";

        bool enterpriseUnlocked = EditionAtLeast(normalizedEdition, "enterprise");

        // Reuse the release-orchestration gated-promotion engine for Approved->Published
        // rather than writing a new promotion engine. Only build it when the cross-env step
        // is both planned (from Approved or earlier) and unlocked at Enterprise; below
        // Enterprise the step is surfaced as edition-gated with no executable plan.
        bool crossEnvPlanned = currentLifecycleState <= DeliverableLifecycleState.Approved;
        ReleaseOrchestrationPlan? promotionPlan = null;
        if (crossEnvPlanned && enterpriseUnlocked)
        {
            string[] promotionEnvironments = new[] { normalizedLowerEnvironment, normalizedPublishEnvironment }
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            RuntimeAdapterRequest adapterRequest = new(
                Service: deliverableId,
                Environments: promotionEnvironments,
                Revision: "deliverable-artifact",
                Action: "promote",
                ChangeSummary: $"publish deliverable `{deliverableId}` from `{normalizedLowerEnvironment}` to `{normalizedPublishEnvironment}`",
                GitOpsTool: ValidateGitOpsTool(runtime.GitOpsTool),
                TerraformRepository: SanitizePayloadValue(runtime.TerraformRepository, "terraform repository"),
                TerraformRef: ValidateRevision(runtime.TerraformRef, "terraform ref"),
                TerraformLocalPath: runtime.TerraformLocalPath,
                DryRun: true,
                ExecutionMode: runtime.ExecutionMode,
                ExecutionTier: runtime.ExecutionTier);
            IReadOnlyList<RuntimeAdapterWorkflow> adapterWorkflows = RuntimeAdapterRegistry
                .ResolveMany(ValidateDeploymentTargets(runtime.TerraformDeploymentTargets))
                .Select(adapter => adapter.BuildWorkflow(adapterRequest))
                .ToArray();
            promotionPlan = ReleaseOrchestrationPlanner.Build(
                adapterWorkflows,
                promotionEnvironments,
                "promote",
                dryRun: true,
                "deliverable-publish-gated-promotion");
        }

        Operations.Deliverable.Deliverable deliverable = new(
            DeliverableId: deliverableId,
            WorkItemId: normalizedWorkItemId,
            Kind: normalizedKind,
            State: currentLifecycleState,
            Environment: normalizedLowerEnvironment,
            PreviewUrl: normalizedPreviewUrl,
            Provenance:
            [
                new EvidenceRef(
                    Type: "work-item",
                    Source: "work-intake",
                    RawRef: normalizedWorkItemId,
                    Url: null,
                    Summary: $"Deliverable `{deliverableId}` references work item `{normalizedWorkItemId}`.",
                    CapturedAt: "planner",
                    Sensitivity: EvidenceSensitivity.Internal)
            ]);

        IDeliverableApprovalTrigger approvalTrigger = new ConsoleApprovalTrigger();
        DeliverableLifecyclePlan lifecyclePlan = DeliverableLifecyclePlanner.Build(
            deliverable,
            normalizedLowerEnvironment,
            normalizedPublishEnvironment,
            normalizedEdition,
            approvalTrigger,
            promotionPlan,
            approvalOperationId);
        DeliverableProjection projection = DeliverableProjection.From(lifecyclePlan, deliverable);
        SuggestedAction? approvalAction = DeliverableLifecyclePlanner.FindApprovalAction(lifecyclePlan);

        List<string> findings =
        [
            $"Deliverable: {deliverableId} (kind={normalizedKind}, work item={normalizedWorkItemId}).",
            $"Current state: {currentLifecycleState.ToConfigValue()}; lower env={normalizedLowerEnvironment}; publish env={normalizedPublishEnvironment}.",
            $"Caller edition: {normalizedEdition}; cross-env promotion planned={crossEnvPlanned}, unlocked={enterpriseUnlocked}.",
            $"Preview link available: {!string.IsNullOrWhiteSpace(normalizedPreviewUrl)} (never fabricated)."
        ];
        findings.AddRange(lifecyclePlan.Transitions.Select(transition =>
            $"Transition {transition.FromState.ToConfigValue()} -> {transition.ToState.ToConfigValue()}: " +
            $"env={transition.TargetEnvironment}, gate={transition.Gate}, edition={transition.RequiredEdition}, " +
            $"evidence=[{string.Join(", ", transition.RequiredEvidence)}]."));

        List<string> actions =
        [
            "Lifecycle is plan-only: honua-devops does not generate the artifact, execute promotion, or mutate deliverable state here.",
            $"Draft -> Preview renders in lower environment `{normalizedLowerEnvironment}` (Pro); write the preview link and provenance card back to the work item.",
            "Preview -> Approved routes the governed Console approval action through the approval surface; honua-devops never approves on its own."
        ];
        if (approvalAction is not null)
        {
            actions.Add($"Approval action `{approvalAction.Id}` (requiresApproval={approvalAction.RequiresApproval}, source={projection.Transitions.First(t => t.ToState == "approved").ApprovalSource}).");
        }
        if (crossEnvPlanned && enterpriseUnlocked)
        {
            actions.Add($"Approved -> Published promotes to `{normalizedPublishEnvironment}` via the gated-promotion engine (Enterprise); requires {string.Join(" + ", DeliverableLifecyclePlanner.PublishEvidence)}.");
        }
        else if (crossEnvPlanned)
        {
            actions.Add($"Approved -> Published is edition-gated: cross-environment promotion to `{normalizedPublishEnvironment}` requires Enterprise (current edition `{normalizedEdition}`).");
        }

        return Task.FromResult(new OperationResponse(
            Status: "deliverable-lifecycle-plan",
            Summary: $"Deliverable lifecycle plan for `{deliverableId}` ({currentLifecycleState.ToConfigValue()} -> published) across `{normalizedLowerEnvironment}` -> `{normalizedPublishEnvironment}`.",
            Findings: findings,
            Actions: actions,
            ValidationChecks:
            [
                "deliverable-lifecycle-read-only-no-artifact-generation",
                "deliverable-lifecycle-no-promotion-execution",
                "preview-link-not-fabricated",
                "preview-to-approved-requires-governed-approval",
                .. DeliverableLifecyclePlanner.FlattenEvidenceRequirements(lifecyclePlan)
            ],
            Risks:
            [
                "Plan reflects the supplied work item and environments and can drift before the artifact is built.",
                "Cross-environment promotion to prod must remain Enterprise-gated and routed through the governed deploy-control path.",
                "Preview -> Approved must clear the Console approval surface; never auto-advance the lifecycle."
            ],
            DeliverableLifecycle: projection));
    }

    private OperationResponse BuildEditionGateResponse(string toolName, string currentEdition, string requiredEdition)
    {
        return new OperationResponse(
            Status: "edition-gated",
            Summary: $"Tool `{toolName}` requires `{requiredEdition}` edition; current edition is `{currentEdition}`.",
            Findings:
            [
                $"Current edition: {currentEdition}.",
                $"Required edition: {requiredEdition}.",
                "Community is limited to read-only health diagnostics; Pro adds troubleshooting, tuning, capacity, and migration planning; Enterprise adds runbook execution, incident response, and auto-remediation."
            ],
            Actions:
            [
                $"Run this workflow in `{requiredEdition}` edition or use a lower-tier read-only diagnostic tool.",
                "Keep any generated plan read-only until edition and approval gates are satisfied."
            ],
            ValidationChecks:
            [
                "Edition is recorded in the operation evidence.",
                "Write-capable workflows have explicit approval and audit context."
            ],
            Risks:
            [
                "Bypassing edition gates can expose unsupported or unsafe operational actions."
            ]);
    }

    private OperationEvidence BuildPlannerEvidence(
        string scope,
        string requestedAction,
        IReadOnlyList<string> targetEnvironments,
        string? desiredRevision,
        string policyGate,
        string gateStatus,
        string? diffSummary,
        string backendEndpoint = "local-planner",
        string backendDetail = "not-sent")
    {
        bool writeReady = runtime.ExecutionMode == ExecutionMode.Execute &&
            gateStatus.Contains("ready", StringComparison.OrdinalIgnoreCase) &&
            !gateStatus.Contains("approval-required", StringComparison.OrdinalIgnoreCase) &&
            !gateStatus.Contains("confirmation-required", StringComparison.OrdinalIgnoreCase) &&
            !gateStatus.Contains("plan", StringComparison.OrdinalIgnoreCase);

        return new OperationEvidence(
            Scope: scope,
            RequestedAction: requestedAction,
            EffectiveAction: writeReady ? requestedAction : "plan-only",
            DryRun: !writeReady,
            ExecutionMode: runtime.ExecutionMode.ToString().ToLowerInvariant(),
            ExecutionTier: runtime.ExecutionTier.ToConfigValue(),
            TargetEnvironments: targetEnvironments,
            CurrentRevision: null,
            DesiredRevision: desiredRevision,
            GitOpsTool: runtime.GitOpsTool,
            TerraformRepository: runtime.TerraformRepository,
            TerraformRef: runtime.TerraformRef,
            DeploymentTargets: runtime.TerraformDeploymentTargets,
            PolicyGate: policyGate,
            ApprovalMode: EffectivePolicy.ApprovalMode.ToConfigValue(),
            AuditHookTarget: EffectivePolicy.AuditHookTarget,
            SupportSessionAccess: EffectivePolicy.SupportSession.Access.ToConfigValue(),
            SupportSessionTtlMinutes: EffectivePolicy.SupportSession.TtlMinutes,
            SupportSessionCustomerVisible: EffectivePolicy.SupportSession.CustomerVisible,
            BreakGlassPostActionReviewRequired: EffectivePolicy.BreakGlassPostActionReviewRequired,
            RequiredChecks:
            [
                "edition-gate",
                "approval-context",
                "audit-evidence"
            ],
            DiffSummary: diffSummary,
            GateStatus: gateStatus,
            BackendEndpoint: backendEndpoint,
            BackendDetail: backendDetail);
    }

    private static string[] SplitCsv(string value, string fallback)
    {
        string[] items = Normalize(value, fallback)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return items.Length == 0 ? [fallback] : items;
    }

    private string NormalizeEdition(string edition)
    {
        string fallback = SessionEdition;
        string resolved = Normalize(edition, fallback).ToLowerInvariant();
        return resolved switch
        {
            "community" => "community",
            "pro" => "pro",
            "professional" => "pro",
            "enterprise" => "enterprise",
            _ => fallback
        };
    }

    private bool EditionAtLeast(string currentEdition, string requiredEdition)
    {
        return EditionRank(currentEdition) >= EditionRank(requiredEdition);
    }

    private int EditionRank(string edition)
    {
        return NormalizeEdition(edition) switch
        {
            "enterprise" => 3,
            "pro" => 2,
            _ => 1
        };
    }

    private static string Scope(string service, string environment, string timeframe)
    {
        return $"service `{Normalize(service, "unknown")}` in `{Normalize(environment, "unknown")}` during `{Normalize(timeframe, "recent window")}`";
    }

    private static bool Contains(string value, params string[] probes)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return probes.Any(probe => value.Contains(probe, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string? value, string fallback)
        => DeploymentInputs.Normalize(value, fallback);

    // Project a honua-support ticket onto the support-context-v1 superset (honua-console#170).
    // Prefer the structured `context` block the console persisted on the ticket; fall back to
    // the ticket's own top-level fields for what the console did not supply, and map the
    // triage-resolved `environment` onto the contract's envKind enum. Only fields devops
    // actually knows are populated — absent values are left null so SupportGateway omits them.
    private static SupportContext BuildAutoBundleContext(
        System.Text.Json.JsonElement ticketElement,
        string environment)
    {
        bool hasContext = ticketElement.TryGetProperty("context", out System.Text.Json.JsonElement contextEl)
            && contextEl.ValueKind == System.Text.Json.JsonValueKind.Object;

        string? ContextString(string name)
            => hasContext ? ReadString(contextEl, name) : null;

        string? envKind = ContextString("envKind") ?? MapEnvKind(environment);
        string? appVersion = ContextString("appVersion") ?? ReadString(ticketElement, "appVersion");
        string? commit = ContextString("commit") ?? ReadString(ticketElement, "commit");
        string? route = ContextString("route") ?? ReadString(ticketElement, "route");

        SupportContextUser? user = null;
        SupportContextTenant? tenant = null;
        IReadOnlyList<SupportContextRecentError>? recentErrors = null;
        if (hasContext)
        {
            user = BuildContextUser(contextEl);
            tenant = BuildContextTenant(contextEl);
            recentErrors = BuildContextRecentErrors(contextEl);
        }

        // Fall back to a top-level ticket `tenant` object/string when the console context did
        // not carry one, so the owning customer still rides along when honua-support knows it.
        tenant ??= BuildTopLevelTenant(ticketElement);

        return new SupportContext(
            User: user,
            Tenant: tenant,
            EnvKind: envKind,
            AppVersion: appVersion,
            Commit: commit,
            Route: route,
            RecentErrors: recentErrors,
            InstanceUrl: ContextString("instanceUrl"),
            ScopedKey: null);
    }

    private static SupportContextUser? BuildContextUser(System.Text.Json.JsonElement contextEl)
    {
        if (!contextEl.TryGetProperty("user", out System.Text.Json.JsonElement userEl)
            || userEl.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        string? id = ReadString(userEl, "id");
        string? email = ReadString(userEl, "email");
        string? displayName = ReadString(userEl, "displayName");
        if (id is null && email is null && displayName is null)
        {
            return null;
        }

        return new SupportContextUser(id, email, displayName);
    }

    private static SupportContextTenant? BuildContextTenant(System.Text.Json.JsonElement contextEl)
    {
        if (!contextEl.TryGetProperty("tenant", out System.Text.Json.JsonElement tenantEl)
            || tenantEl.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        string? id = ReadString(tenantEl, "id");
        string? name = ReadString(tenantEl, "name");
        return id is null && name is null ? null : new SupportContextTenant(id, name);
    }

    private static SupportContextTenant? BuildTopLevelTenant(System.Text.Json.JsonElement ticketElement)
    {
        if (ticketElement.TryGetProperty("tenant", out System.Text.Json.JsonElement tenantEl))
        {
            if (tenantEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                string? id = ReadString(tenantEl, "id");
                string? name = ReadString(tenantEl, "name");
                return id is null && name is null ? null : new SupportContextTenant(id, name);
            }

            if (tenantEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? value = tenantEl.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : new SupportContextTenant(Id: value);
            }
        }

        return ReadString(ticketElement, "tenantId") is { } tenantId
            ? new SupportContextTenant(Id: tenantId)
            : null;
    }

    private static IReadOnlyList<SupportContextRecentError>? BuildContextRecentErrors(System.Text.Json.JsonElement contextEl)
    {
        if (!contextEl.TryGetProperty("recentErrors", out System.Text.Json.JsonElement errorsEl)
            || errorsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return null;
        }

        List<SupportContextRecentError> errors = [];
        foreach (System.Text.Json.JsonElement errorEl in errorsEl.EnumerateArray())
        {
            if (errorEl.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                continue;
            }

            string? timestamp = ReadString(errorEl, "timestamp");
            string? message = ReadString(errorEl, "message");
            string? correlationId = ReadString(errorEl, "correlationId");
            string? path = ReadString(errorEl, "path");
            int? statusCode = errorEl.TryGetProperty("statusCode", out System.Text.Json.JsonElement statusEl)
                && statusEl.ValueKind == System.Text.Json.JsonValueKind.Number
                && statusEl.TryGetInt32(out int parsedStatus)
                    ? parsedStatus
                    : null;

            if (timestamp is null && message is null && correlationId is null && path is null && statusCode is null)
            {
                continue;
            }

            errors.Add(new SupportContextRecentError(timestamp, message, correlationId, path, statusCode));
        }

        return errors.Count == 0 ? null : errors;
    }

    private static string? ReadString(System.Text.Json.JsonElement element, string name)
        => element.TryGetProperty(name, out System.Text.Json.JsonElement value)
            && value.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!.Trim()
                : null;

    // Map a free-text ticket environment onto the support-context-v1 envKind enum
    // (saas | on-prem | dedicated | dev | staging | production | unknown). Drives whether the
    // honua-support collector pulls telemetry server-side or requests an on-prem bundle.
    // Returns null for an absent/"unknown" environment so the field is omitted rather than
    // asserting a topology devops cannot confirm.
    private static string? MapEnvKind(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        return environment.Trim().ToLowerInvariant() switch
        {
            "saas" => "saas",
            "on-prem" or "onprem" or "on_prem" => "on-prem",
            "dedicated" => "dedicated",
            "dev" or "development" => "dev",
            "staging" or "stage" => "staging",
            "prod" or "production" => "production",
            "unknown" => null,
            _ => null
        };
    }

    private string[] ParseEnvironments(string value)
        => DeploymentInputs.ParseEnvironments(value, runtime.AllowedEnvironments);

    private string[] RecommendTargetsForCloud(string? preferredCloud)
    {
        if (string.IsNullOrWhiteSpace(preferredCloud))
        {
            return runtime.TerraformDeploymentTargets;
        }

        string cloud = preferredCloud.Trim().ToLowerInvariant();
        if (cloud.Contains("azure", StringComparison.Ordinal))
        {
            return runtime.TerraformDeploymentTargets
                .Where(target => target is "aks" or "aca" or "azure-functions")
                .ToArray();
        }

        if (cloud.Contains("aws", StringComparison.Ordinal) || cloud.Contains("amazon", StringComparison.Ordinal))
        {
            return runtime.TerraformDeploymentTargets
                .Where(target => target is "eks" or "ecs" or "lambda")
                .ToArray();
        }

        return runtime.TerraformDeploymentTargets;
    }

    private static string ValidateServiceName(string value)
        => DeploymentInputs.ValidateServiceName(value);

    private static string ValidateRevision(string value, string fieldName)
        => DeploymentInputs.ValidateRevision(value, fieldName);

    private static string ValidateAction(string value)
        => DeploymentInputs.ValidateAction(value);

    private DeploymentAuthorization AuthorizeDeployment(
        IReadOnlyList<string> targetEnvironments,
        string action)
    {
        bool targetsProd = targetEnvironments.Any(runtime.IsProductionEnvironment);
        bool requestedDryRun = action is "plan" or "dry-run";
        bool executionEnabled = runtime.ExecutionMode == ExecutionMode.Execute && !requestedDryRun;
        OperatorPolicyModel policy = EffectivePolicy;

        if (executionEnabled)
        {
            switch (policy.ApprovalMode)
            {
                case ApprovalMode.PrFirst when runtime.ExecutionTier != ExecutionTier.BreakGlass:
                    throw new InvalidOperationException(
                        "Approval mode `pr-first` blocks direct execution. Use plan/propose flow or set approval mode to `direct-allowed`.");
                case ApprovalMode.BreakGlassOnly when runtime.ExecutionTier != ExecutionTier.BreakGlass:
                    throw new InvalidOperationException(
                        "Approval mode `break-glass-only` allows direct execution only in the `break-glass` tier.");
            }
        }

        return runtime.ExecutionTier switch
        {
            ExecutionTier.Observe => new DeploymentAuthorization(
                DryRun: true,
                PolicyGate: "observe-only",
                RequiredChecks:
                [
                    "telemetry-snapshot",
                    "drift-review"
                ],
                WorkflowGuidance: "Observe tier is read-only; emit evidence and hand the change off for proposal or execution.",
                ValidationGuidance: "Capture current health, drift, and release evidence without mutating any environment.",
                RiskGuidance: "Read-only evidence can still be incomplete if backend telemetry is stale."),
            ExecutionTier.Plan => new DeploymentAuthorization(
                DryRun: true,
                PolicyGate: "plan-only",
                RequiredChecks:
                [
                    "manifest-diff",
                    "target-validation"
                ],
                WorkflowGuidance: "Plan tier produces dry-run output only; use it to validate scope before any write-capable tier runs.",
                ValidationGuidance: "Review the diff, runtime target, and environment sequence before approval.",
                RiskGuidance: "A correct plan can still fail later if environment drift changes after approval."),
            ExecutionTier.Propose => new DeploymentAuthorization(
                DryRun: true,
                PolicyGate: "proposal-required",
                RequiredChecks:
                [
                    "manifest-diff",
                    "approval-context"
                ],
                WorkflowGuidance: "Propose tier prepares desired state and approval-ready evidence, but does not execute writes.",
                ValidationGuidance: "Capture the desired change and approval context in Git or the operator review flow.",
                RiskGuidance: "Proposal-only flows can drift from reality if they are executed long after creation."),
            ExecutionTier.ExecuteLowerEnv when targetsProd => throw new InvalidOperationException(
                "Execution tier `execute-lower-env` cannot target `prod`. Use `promote-prod` or `break-glass` for production changes."),
            ExecutionTier.ExecuteLowerEnv => new DeploymentAuthorization(
                DryRun: !executionEnabled,
                PolicyGate: executionEnabled ? "lower-env-execution" : "lower-env-plan-only",
                RequiredChecks:
                [
                    "manifest-diff",
                    "smoke-contract",
                    "release-evidence"
                ],
                WorkflowGuidance: "Execute-lower-env tier may write to non-prod environments after validation gates are satisfied.",
                ValidationGuidance: "Require lower-environment smoke and evidence capture before requesting prod promotion.",
                RiskGuidance: "Skipping staging evidence weakens the later prod promotion decision."),
            ExecutionTier.PromoteProd when targetsProd && action != "promote" => throw new InvalidOperationException(
                "Execution tier `promote-prod` requires action `promote` when targeting `prod`."),
            ExecutionTier.PromoteProd => new DeploymentAuthorization(
                DryRun: !executionEnabled,
                PolicyGate: targetsProd ? "prod-promotion-gated" : "promotion-prep",
                RequiredChecks:
                [
                    "lower-env-evidence",
                    "smoke-contract",
                    "release-evidence",
                    "approval-record"
                ],
                WorkflowGuidance: targetsProd
                    ? "Promote-prod tier is active; only a validated promotion into `prod` should execute."
                    : "Promote-prod tier is active, but this request only targets lower environments.",
                ValidationGuidance: targetsProd
                    ? "Require approved lower-environment evidence and release validation before prod promotion."
                    : "Validate lower environments before opening a prod promotion request.",
                RiskGuidance: targetsProd
                    ? "Prod promotion without validated release evidence increases rollback risk."
                    : "Using prod-promotion credentials for non-prod work can blur audit boundaries."),
            ExecutionTier.BreakGlass => new DeploymentAuthorization(
                DryRun: !executionEnabled,
                PolicyGate: executionEnabled ? "break-glass" : "break-glass-plan-only",
                RequiredChecks:
                [
                    "incident-context",
                    "operator-justification",
                    "rollback-intent"
                ],
                WorkflowGuidance: "Break-glass tier may execute directly, but only for exceptional recovery or urgent operator action.",
                ValidationGuidance: "Record incident context, operator justification, and rollback intent with the execution evidence.",
                RiskGuidance: "Break-glass bypasses normal guardrails and should be treated as elevated operational risk."),
            _ => throw new InvalidOperationException("Unsupported execution tier.")
        };
    }

    private static string ValidateGitOpsTool(string value)
    {
        string tool = Normalize(value, "honua-gitops");
        if (tool.Length is < 1 or > 64)
        {
            throw new InvalidOperationException("GitOps tool name must be 1-64 characters.");
        }

        if (tool.Any(character =>
                !(char.IsLetterOrDigit(character) || character is '-' or '_' or '.' or '/')))
        {
            throw new InvalidOperationException(
                "GitOps tool contains invalid characters.");
        }

        return tool;
    }

    private static string SanitizePayloadValue(string value, string fieldName)
    {
        string sanitized = SanitizeFreeText(value, string.Empty);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            throw new InvalidOperationException($"{fieldName} must not be empty.");
        }

        return sanitized;
    }

    private static string SanitizeFreeText(string? value, string fallback)
        => DeploymentInputs.SanitizeFreeText(value, fallback);

    private static string[] ValidateDeploymentTargets(IEnumerable<string> targets)
    {
        string[] sanitized = targets
            .Where(target => !string.IsNullOrWhiteSpace(target))
            .Select(target => target.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (sanitized.Length == 0)
        {
            throw new InvalidOperationException("Terraform deployment targets must not be empty.");
        }

        string[] invalid = sanitized
            .Where(target =>
                target.Length > 60 ||
                !char.IsLetterOrDigit(target[0]) ||
                target.Any(character =>
                    !(char.IsLetterOrDigit(character) || character is '-' or '_')))
            .ToArray();

        if (invalid.Length > 0)
        {
            throw new InvalidOperationException(
                $"Terraform deployment targets contain invalid values: {string.Join(", ", invalid)}.");
        }

        return sanitized;
    }

    private static IEnumerable<string> BuildRuntimeAdapterActions(
        IEnumerable<RuntimeAdapterWorkflow> workflows,
        bool dryRun)
    {
        foreach (RuntimeAdapterWorkflow workflow in workflows)
        {
            yield return $"Adapter validate ({workflow.Capability.Target}): {workflow.Validate.Summary}";
            yield return $"Adapter plan infra ({workflow.Capability.Target}): {Guidance(workflow.PlanInfrastructure)}";
            yield return dryRun
                ? $"Adapter plan release ({workflow.Capability.Target}): {Guidance(workflow.PlanRelease)}"
                : $"Adapter apply release ({workflow.Capability.Target}): {Guidance(workflow.ApplyRelease)}";
            yield return $"Adapter verify ({workflow.Capability.Target}): {Guidance(workflow.Verify)}";
            string recoveryLabel = workflow.Capability.Target == "eks" ? "recovery" : "rollback";
            yield return $"Adapter {recoveryLabel} ({workflow.Capability.Target}): {Guidance(workflow.Rollback)}";
        }
    }

    private static string Guidance(RuntimeAdapterStepPlan step)
        => step.SuggestedCommands.FirstOrDefault() ?? step.Summary;

    private bool IsBoundNativeEks()
        => runtime.RuntimeKind == "aws-eks"
            && runtime.RuntimeBackend == "honua-kubernetes-deployment"
            && !string.IsNullOrWhiteSpace(runtime.ServerTargetId)
            && !string.IsNullOrWhiteSpace(runtime.DeployTargetId);

    private string[] SelectPlannerTargets()
    {
        string[] configured = ValidateDeploymentTargets(runtime.TerraformDeploymentTargets);
        if (runtime.RuntimeKind == "aws-eks")
        {
            if (!IsBoundNativeEks() || !configured.Contains("eks", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Native EKS planning requires the exact host backend, registered Server/deploy target, and EKS target.");
            }

            return ["eks"];
        }

        string[] selected = configured.Where(target => !target.Equals("eks", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected.Length == 0)
        {
            throw new InvalidOperationException("EKS planning requires a bound aws-eks host runtime and registered Server/deploy target.");
        }

        return selected;
    }

    private IEnumerable<string> BuildOperatorPolicyActions()
    {
        yield return $"Operator policy approval mode: `{EffectivePolicy.ApprovalMode.ToConfigValue()}`.";
        yield return $"Audit hook target: `{EffectivePolicy.AuditHookTarget}`.";
        yield return $"Support session access: `{EffectivePolicy.SupportSession.Access.ToConfigValue()}` with TTL `{EffectivePolicy.SupportSession.TtlMinutes}` minutes and customer-visible `{EffectivePolicy.SupportSession.CustomerVisible}`.";

        if (EffectivePolicy.BreakGlassPostActionReviewRequired)
        {
            yield return "Break-glass actions require post-action review.";
        }
    }

    private IEnumerable<string> BuildOperatorPolicyValidationChecks()
    {
        yield return "approval-policy";
        yield return "audit-hook";

        if (EffectivePolicy.SupportSession.Access != SupportSessionAccess.Disabled)
        {
            yield return "support-session-ttl";
        }

        if (EffectivePolicy.BreakGlassPostActionReviewRequired)
        {
            yield return "post-action-review";
        }
    }

    private IEnumerable<string> BuildOperatorPolicyRisks()
    {
        if (EffectivePolicy.ApprovalMode == ApprovalMode.DirectAllowed)
        {
            yield return "Direct execution policy increases the chance of bypassing review compared to PR-first posture.";
        }

        if (EffectivePolicy.SupportSession.Access != SupportSessionAccess.Disabled)
        {
            yield return "Delegated support access must stay scoped and time-bound to avoid silent privilege expansion.";
        }
    }

    private static IEnumerable<string> BuildRuntimeAdapterValidationChecks(IEnumerable<RuntimeAdapterWorkflow> workflows)
    {
        return workflows
            .SelectMany(workflow => workflow.Verify.ValidationChecks)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> BuildRuntimeAdapterRisks(IEnumerable<RuntimeAdapterWorkflow> workflows)
    {
        return workflows
            .SelectMany(workflow => workflow.Rollback.Risks)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> BuildReleaseOrchestrationActions(
        ReleaseOrchestrationPlan plan,
        bool nativeEksBound)
    {
        yield return $"Promotion policy `{plan.PromotionPolicy.Gate}` requires: {string.Join(", ", plan.PromotionPolicy.RequiredEvidence)}";
        if (nativeEksBound)
        {
            // Generic rollback stage text is not the native EKS or Server recovery path.
            yield return "EKS release progression requires a verified honua-kubernetes-deployment Server target, a durable proposed operation, and separate human approval before submission.";
            yield return "On EKS failure, inspect the Server operation and propose a corrected revision; only qualified server-sealed protected recovery may restore a prior version.";
            yield break;
        }

        yield return $"Rollback policy `{plan.RollbackPolicy.FallbackMode}` triggers on: {string.Join(", ", plan.RollbackPolicy.Triggers)}";

        foreach (ReleasePromotionStep step in plan.PromotionSequence)
        {
            string path = step.SourceEnvironment is null
                ? $"bootstrap -> {step.TargetEnvironment}"
                : $"{step.SourceEnvironment} -> {step.TargetEnvironment}";
            yield return $"Promotion sequence `{path}` via gate `{step.Gate}` requires: {string.Join(", ", step.RequiredEvidence)}";
        }

        foreach (ReleaseStagePlan stage in plan.Stages)
        {
            yield return $"Release stage `{stage.Kind.ToConfigValue()}` ({stage.ExecutionCondition}): {stage.Summary}";
        }

        foreach (ReleaseRollbackSemanticsPlan rollback in plan.RollbackSemantics)
        {
            yield return $"Rollback `{rollback.ChangeClass}`: {rollback.RecoveryPath}";
        }
    }

    private static IEnumerable<string> BuildServiceBundleReconciliationActions(ServiceBundleReconciliationPlan plan)
    {
        yield return $"ServiceBundle export mode: `{plan.ExportMode}` with long-running handling `{plan.LongRunningOperationMode}`.";
        yield return $"ServiceBundle current state: {plan.CurrentStateSummary}";

        foreach (ServiceBundleDriftScope scope in plan.DriftScopes)
        {
            yield return $"ServiceBundle drift `{scope.Scope}`: export `{scope.ExportSource}` -> compare via `{scope.ComparisonMode}`";
        }

        foreach (ServiceBundleReconciliationOperation operation in plan.Operations)
        {
            yield return $"ServiceBundle reconcile `{operation.Surface}` ({operation.Availability}): read `{operation.ReadSource}` -> write `{operation.WriteTarget}`";
            yield return $"ServiceBundle diff `{operation.Surface}`: {operation.DiffSummary}";
        }
    }

    // Surface the metadata-release projection as plan action lines so an agent/Console reading the
    // response sees the compatibility verdict, semantic resources, script coverage, rollback posture,
    // and any blocking reasons alongside the gitops diff/drift/transition lines.
    private static IEnumerable<string> BuildMetadataReleasePlanActions(GitOpsMetadataReleaseSummary summary)
    {
        yield return $"Metadata release `{summary.ReleasePackageId}` readiness: {summary.Readiness}; compatibility: {summary.CompatibilityStatus} (breaking={summary.BreakingChanges}, warnings={summary.Warnings}).";
        yield return $"Metadata release script coverage: {summary.ScriptCoverage}.";
        yield return $"Metadata release rollback classification: {summary.RollbackClassification}; known-good revision: {summary.KnownGoodRevision ?? "unknown"}.";

        foreach (MetadataResourceSummary resource in summary.SemanticResources)
        {
            yield return $"Metadata semantic resource `{resource.Kind}/{resource.Name}`: {resource.Action}.";
        }

        foreach (string reason in summary.BlockingReasons)
        {
            yield return $"Metadata release blocking reason: {reason}";
        }
    }

    // Build an offline gitops backend result for the metadata-release plan path: no manifest export,
    // no capability probe, no network. The planner treats the absent payloads as actual-state-pending
    // so the plan is derived solely from the supplied release package and is deterministic.
    private GitOpsDeployBackendResult BuildOfflineGitOpsBackendResult()
    {
        BackendCallResult exportSkipped = new(
            IsSuccess: false,
            Endpoint: BackendGateway.BuildEndpoint(gateway.Configuration.HonuaApiBaseUri, gateway.Configuration.HonuaManifestExportPath).ToString(),
            Detail: "metadata-release plan: manifest export skipped (read-only, no backend call)",
            PayloadPreview: "export not requested");
        BackendCallResult capabilitiesSkipped = new(
            IsSuccess: false,
            Endpoint: BackendGateway.BuildEndpoint(gateway.Configuration.HonuaApiBaseUri, gateway.Configuration.HonuaAdminCapabilitiesPath).ToString(),
            Detail: "metadata-release plan: capability probe skipped (read-only, no backend call)",
            PayloadPreview: "capabilities not requested");
        BackendCallResult applySkipped = new(
            IsSuccess: true,
            Endpoint: BackendGateway.BuildEndpoint(gateway.Configuration.HonuaApiBaseUri, gateway.Configuration.HonuaManifestApplyPath).ToString(),
            Detail: "metadata-release plan: manifest apply skipped (read-only)",
            PayloadPreview: "apply not requested");

        return new GitOpsDeployBackendResult(
            ApplyResult: applySkipped,
            ExportResult: exportSkipped,
            CapabilitiesResult: capabilitiesSkipped,
            CombinedResult: exportSkipped,
            ExportPayload: null,
            CapabilitiesPayload: null);
    }

    private static IEnumerable<string> BuildGitOpsPlanActions(GitOpsPlan plan, bool includeCommands = true)
    {
        yield return $"GitOps engine `{plan.Engine}` gate status: {plan.GateStatus}.";
        yield return $"GitOps diff summary: {plan.DiffSummary}.";
        yield return $"GitOps drift summary: {plan.DriftSummary}.";

        foreach (GitOpsEnvironmentPlan environment in plan.Environments)
        {
            yield return $"GitOps state `{environment.Environment}`: desired `{environment.DesiredRevision}`, actual `{environment.ActualRevision}`, diff `{environment.DiffStatus}`.";

            foreach (GitOpsDriftStatus drift in environment.Drift)
            {
                yield return $"GitOps drift `{environment.Environment}/{drift.Scope}`: {drift.Status}.";
            }

            foreach (GitOpsCommandPlan command in includeCommands ? environment.Commands : Enumerable.Empty<GitOpsCommandPlan>())
            {
                string approvalSuffix = command.RequiresApproval ? " (approval-gated)" : string.Empty;
                yield return $"GitOps command `{environment.Environment}/{command.Operation}`{approvalSuffix}: {command.Command}";
            }
        }

        foreach (GitOpsStateTransitionPlan transition in includeCommands ? plan.StateTransitions : Enumerable.Empty<GitOpsStateTransitionPlan>())
        {
            string mutation = transition.MutatesState ? "mutating" : "read-only";
            string approval = transition.RequiresApproval ? "approval-required" : "no-approval";
            yield return $"GitOps transition `{transition.Environment}/{transition.Operation}`: {transition.FromState} -> {transition.ToState} ({mutation}, {approval}). {transition.Summary}";
        }
    }

    // Steps for the PLANNING path only. Every one of them is non-mutating by construction:
    // `ApplyResult` here is the dryRun-pinned manifest preview, not a write, so it is named
    // and flagged as such (issue #153). The real `manifest-apply` step is contributed by the
    // typed actuator, and only when it actually applied desired state. The audit `Mutated`
    // flag is derived from these steps, so a preview must never be flagged mutating.
    private static IReadOnlyList<OperationBackendStep> BuildGitOpsBackendSteps(
        GitOpsDeployBackendResult backendResult)
    {
        List<OperationBackendStep> steps =
        [
            OperationBackendStep.From("manifest-export", backendResult.ExportResult, mutatesState: false),
            OperationBackendStep.From("capabilities", backendResult.CapabilitiesResult, mutatesState: false),
            OperationBackendStep.From("manifest-preview", backendResult.ApplyResult, mutatesState: false)
        ];

        if (backendResult.DeployPreflightResult is not null)
        {
            steps.Add(OperationBackendStep.From("deploy-preflight", backendResult.DeployPreflightResult, mutatesState: false));
        }

        if (backendResult.DeployPlanResult is not null)
        {
            steps.Add(OperationBackendStep.From("deploy-plan", backendResult.DeployPlanResult, mutatesState: false));
        }

        if (backendResult.DeployOperationStatusResult is not null)
        {
            steps.Add(OperationBackendStep.From("deploy-operation-status", backendResult.DeployOperationStatusResult, mutatesState: false));
        }

        if (backendResult.ManifestDriftResult is not null)
        {
            steps.Add(OperationBackendStep.From("manifest-drift", backendResult.ManifestDriftResult, mutatesState: false));
        }

        return steps;
    }

    private OperationEvidence BuildDeploymentEvidence(
        string terraformRepository,
        string terraformRef,
        IReadOnlyList<string> deploymentTargets,
        IReadOnlyList<RuntimeAdapterWorkflow> adapterWorkflows,
        ReleaseOrchestrationPlan releaseOrchestration,
        ServiceBundleReconciliationPlan serviceBundleReconciliation,
        GitOpsPlan gitOpsPlan,
        DeploymentAuthorization authorization,
        BackendCallResult backendResult)
    {
        return new OperationEvidence(
            Scope: $"gitops-deploy:{string.Join("+", gitOpsPlan.Environments.Select(environment => environment.Environment))}",
            RequestedAction: gitOpsPlan.RequestedAction,
            EffectiveAction: gitOpsPlan.EffectiveAction,
            DryRun: authorization.DryRun,
            ExecutionMode: runtime.ExecutionMode.ToString().ToLowerInvariant(),
            ExecutionTier: runtime.ExecutionTier.ToConfigValue(),
            TargetEnvironments: gitOpsPlan.Environments.Select(environment => environment.Environment).ToArray(),
            CurrentRevision: GitOpsPlanner.BuildCurrentRevisionSummary(gitOpsPlan),
            DesiredRevision: gitOpsPlan.Environments.FirstOrDefault()?.DesiredRevision,
            GitOpsTool: gitOpsPlan.Engine,
            TerraformRepository: terraformRepository,
            TerraformRef: terraformRef,
            DeploymentTargets: deploymentTargets.ToArray(),
            PolicyGate: authorization.PolicyGate,
            ApprovalMode: EffectivePolicy.ApprovalMode.ToConfigValue(),
            AuditHookTarget: EffectivePolicy.AuditHookTarget,
            SupportSessionAccess: EffectivePolicy.SupportSession.Access.ToConfigValue(),
            SupportSessionTtlMinutes: EffectivePolicy.SupportSession.TtlMinutes,
            SupportSessionCustomerVisible: EffectivePolicy.SupportSession.CustomerVisible,
            BreakGlassPostActionReviewRequired: EffectivePolicy.BreakGlassPostActionReviewRequired,
            RequiredChecks: authorization.RequiredChecks
                .Concat(BuildOperatorPolicyValidationChecks())
                .Concat(gitOpsPlan.RequiredEvidence)
                .Concat(BuildRuntimeAdapterValidationChecks(adapterWorkflows))
                .Concat(ReleaseOrchestrationPlanner.FlattenEvidenceRequirements(releaseOrchestration))
                .Concat(ServiceBundleReconciliationPlanner.FlattenEvidenceRequirements(serviceBundleReconciliation))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            DiffSummary: gitOpsPlan.DiffSummary,
            GateStatus: gitOpsPlan.GateStatus,
            BackendEndpoint: backendResult.Endpoint,
            BackendDetail: backendResult.Detail);
    }

    private sealed record DeploymentAuthorization(
        bool DryRun,
        string PolicyGate,
        IReadOnlyList<string> RequiredChecks,
        string WorkflowGuidance,
        string ValidationGuidance,
        string RiskGuidance);
}
