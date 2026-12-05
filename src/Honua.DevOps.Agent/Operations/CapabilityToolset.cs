using Honua.DevOps.Agent.Operations.ConsoleBridge;
using Honua.DevOps.Agent.Operations.GitOps;
using Honua.DevOps.Agent.Operations.Audit;
using Honua.DevOps.Agent.Operations.OperatorPolicy;
using Microsoft.Extensions.AI;
using OperatorPolicyModel = Honua.DevOps.Agent.Operations.OperatorPolicy.OperatorPolicy;

namespace Honua.DevOps.Agent.Operations;

internal static class CapabilityToolset
{
    internal static IList<AITool> Create(
        OperationRuntime runtime,
        BackendGateway gateway,
        OperatorPolicyModel? policy = null,
        SupportGateway? supportGateway = null,
        string? defaultEdition = null,
        IAuditSink? auditSink = null)
    {
        HonuaOperationsToolkit toolkit = new(runtime, gateway, policy, supportGateway, defaultEdition, auditSink);
        ConsoleOperationBridge consoleBridge = new(runtime, gateway, policy, auditSink);
        ReleasePackageExplainer releaseExplainer = new(gateway.Configuration);

        List<AITool> tools =
        [
            CreateTool(
                (string installationId = "", string customerRequirements = "", string stack = "", string variablesJson = "", string outputDirectory = "", bool confirmed = false, string confirmation = "", string approvalReceiptJson = "", CancellationToken cancellationToken = default)
                    => toolkit.InstallHonuaAsync(installationId, customerRequirements, stack, variablesJson, outputDirectory, confirmed, confirmation, approvalReceiptJson, cancellationToken),
                "install_honua",
                "Start or resume a stateful first install. Returns installationId plus the next user question or step. Reuses discovery, requirements/topology recommendations, exact-plan provisioning, signed approval and verified handoff handlers. Currently supports aws-ecs/small only; live release qualification requires separate evidence. Refuses Lambda first-install DB initialization and unqualified targets. Always presents account, region, resources, cost drivers and plan digest before creation; never applies without existing confirmation and approved-digest gates. Supply only non-secret variablesJson; cloud identity stays short-lived in the host environment. Resume with installationId; after plan the inputs are immutable. Completion requires verified handoff and names the installed server /mcp for day-2 work."),
            CreateTool(
                () => toolkit.DescribeEnvironmentAsync(),
                "describe_environment",
                "Discover the connected Honua environment: readiness, edition, manifest scope, deploy targets, and allowed environments. Call first when the operator's request lacks an explicit service, environment, or edition."),
            CreateTool(
                (string toolFilter, bool mutatedOnly, string statusContains, int limit)
                    => toolkit.FindRecentOperationsAsync(toolFilter, mutatedOnly, statusContains, limit),
                "find_recent_operations",
                "Search the audit journal for recent operations across sessions. Returns diagnostic auditEventId, timestamp, tool, status, mutated flag, and summary. JSONL is a non-authoritative replica; auditEventId cannot be used for rollback. Use the typed server operation references for runtime actions. Filters: toolFilter (exact tool name, empty for any), mutatedOnly (true skips reads), statusContains (substring), limit (1-200, default 20)."),
            CreateTool(
                (string service, string environmentsCsv, string revision, string action, string changeSummary)
                    => toolkit.PlanGitOpsEngineAsync(service, environmentsCsv, revision, action, changeSummary),
                "plan_gitops_engine",
                "Plan the internal honua-gitops engine diff, drift, and state transitions without applying desired state."),
            CreateTool(
                (string releasePackageJson)
                    => toolkit.GenerateMetadataReleaseChangeSetAsync(releasePackageJson),
                "generate_metadata_release_changeset",
                "Generate a PR-ready desired-state change set from a validated metadata release package: deterministic branch name, commit message, PR title/body with evidence links, repo-relative file path -> content map (metadata manifests, environment overlays, optional data-script coverage, validation evidence, rollback policy), rollback commands derived from the rollback classification and known-good revision, and an overall ready/warning/blocked/unknown readiness. Read-only: renders Git artifacts in-process and never writes Git, opens a PR, applies manifests, or creates a server operation; merge/reconcile runs through the governed GitOps/approval path. Blocked when compatibility flags breaking changes."),
            CreateTool(
                (string releasePackageJson)
                    => toolkit.ExplainMetadataReleaseChangeSetAsync(releasePackageJson),
                "explain_metadata_release_changeset",
                "Summarize and explain the proposed metadata-release GitOps PR operation from a validated metadata release package without mutating state. Input is the same server-supplied release-package JSON consumed by generate_metadata_release_changeset. Returns a read-only, human-readable summary plus structured sections that explain WHAT the proposed PR would do: the target branch and files grouped by kind (manifests, overlays, scripts, evidence, rollback policy), the semantic Honua resources that change, the server compatibility/coverage verdict, and the rollback posture (classification, known-good revision, approval-gated rollback commands), with overall readiness of ready/warning/blocked/unknown. Strictly read-only: it never writes Git, opens a PR, applies manifests, calls the backend, or creates a server operation. Use this to brief an operator on a proposed change set before any governed PR/approval step."),
            CreateTool(
                (string releasePackageJson)
                    => toolkit.PlanMetadataReleaseGitOpsAsync(releasePackageJson),
                "plan_metadata_release_gitops",
                "Plan a metadata-release-aware honua-gitops run from a validated metadata release package. Fuses the PR-ready change set with the honua-gitops planner so a single read-only output carries BOTH the desired-state change set AND a metadata-release-aware gitops plan: per-environment diff/drift/state transitions tagged in-scope vs not-targeted, plus a metadata-release summary (semantic resources, compatibility verdict, breaking-change count, script coverage, rollback classification, known-good revision, blocking reasons). Default-safe and deterministic: never calls the backend, submits, rolls back, or mutates state; merge/reconcile runs through the governed GitOps/approval path. Returns a blocked plan surfacing blocking reasons when compatibility flags breaking changes, and a graceful unknown response when the document cannot be parsed."),
            CreateTool(
                (string service, string environmentsCsv, string revision, string action, string changeSummary)
                    => toolkit.DeployServiceWithGitOpsAsync(service, environmentsCsv, revision, action, changeSummary),
                "deploy_service_gitops",
                "Generate GitOps deployment actions across environments, and (only when EXECUTION_MODE=execute and the approval gate is satisfied) actuate sync/promote THROUGH the honua-server deploy-control endpoints: validate (preflight+plan), create a durable operation (submitImmediately=false), pause for external approval under pr-first or when the server requires approval, and only submit+poll to terminal when policy/approval allows. Default plan posture mutates nothing."),
            CreateTool(
                (string operationId, string reason)
                    => toolkit.RollbackGitOpsOperationAsync(operationId, reason),
                "rollback_gitops_operation",
                "Roll back a durable honua-server deploy-control operation to its prior known-good revision by operationId. Safety-gated: EXECUTION_MODE=plan (default) issues nothing; a data-affecting rollback (rollbackPlan.IsDataAffecting / non-MetadataOnly class, or unknown classification) ALWAYS requires explicit governed approval and is refused rather than auto-issued; only a non-data-affecting rollback under direct-allowed/break-glass actuates, and the server's OperatorApprovalGate is still honored (a 403 surfaces as approval-required). Never bypasses the approval gate."),
            CreateTool(
                (string packageId)
                    => toolkit.InspectMetadataReleaseAsync(packageId),
                "inspect_metadata_release",
                "Detect and diagnose the outcome of an additive metadata-release layer-evolution operation by package id (honua-server safe-rollback lifecycle). Read-only: reads the durable server operation and reports whether the post-publish Smoke health gate ran, whether the deploy was rolled back (prior-revision reactivation + reversible down-script — the metadata + DB-inclusive revert), the rollback class, the failing phase/error, and the smoke evidence. Use after submitting a layer change to confirm the closed loop fired, then propose a human-approved resolve. Never mutates server state."),
            CreateTool(
                (string customerRequirements, string scaleProfile, string complianceNeeds, string budgetProfile, string preferredCloud, bool? enableRedis = null, bool customDomain = false, bool enableGpBatch = false)
                    => toolkit.AnalyzeCustomerRequirementsAsync(customerRequirements, scaleProfile, complianceNeeds, budgetProfile, preferredCloud, enableRedis: enableRedis, customDomain: customDomain, enableGpBatch: enableGpBatch),
                "analyze_customer_requirements",
                "Analyze customer requirements and generate deployment recommendations. Fresh deployments keep shared state in PostgreSQL. Omit enableRedis or set it to false."),
            CreateTool(
                (string environment, bool enableWaf, bool useNginxProxy, bool enableEdgeRateLimiting, string trafficProfile, string riskTolerance, bool? enableRedis = null, bool customDomain = false, bool enableGpBatch = false)
                    => toolkit.RecommendDeploymentTopologyAsync(environment, enableWaf, useNginxProxy, enableEdgeRateLimiting, trafficProfile, riskTolerance, enableRedis: enableRedis, customDomain: customDomain, enableGpBatch: enableGpBatch),
                "recommend_deployment_topology",
                "Recommend deployment topology options including WAF, ingress, and edge rate limiting. Fresh deployments keep shared state in PostgreSQL. Omit enableRedis or set it to false."),
            CreateTool(
                (string ticketId, string severity, string environment, string symptoms, string requestedAction, string allowedAccessMode, int ttlMinutes, bool rollbackExpected, string attachedEvidence)
                    => toolkit.TriageSupportTicketAsync(ticketId, severity, environment, symptoms, requestedAction, allowedAccessMode, ttlMinutes, rollbackExpected, attachedEvidence),
                "triage_support_ticket",
                "Triage a support ticket: read-only diagnosis, guided-fix commands for the customer, or approval-gated operator-scoped remediation."),
            CreateTool(
                () => toolkit.ProcessPendingTicketsAsync(),
                "process_pending_tickets",
                "Pull pending support tickets from honua-support, run diagnosis against the fault catalog, and post results back."),
            CreateTool(
                (string ticketId, string severity, string environment, string symptoms, string requestedAction, string allowedAccessMode, int ttlMinutes, bool rollbackExpected, string attachedEvidence)
                    => toolkit.BuildSupportTicketConsoleViewAsync(ticketId, severity, environment, symptoms, requestedAction, allowedAccessMode, ttlMinutes, rollbackExpected, attachedEvidence),
                "get_support_ticket_console_view",
                "Build a Console-facing view of a support ticket's L2/L3 trust state: live delegated-session (access mode disabled/read-only/operator-scoped, effective TTL, absolute expiry, customer-visible and active flags), the DiagnosisScorecard (pass/fail, composite score, per-criterion checklist, failure modes, evidence), the escalation rationale (which signal/trigger caused the operator-scoped hand-off, or not-escalated), and audit-journal references. Read-only projection: runs the same diagnosis as triage but never opens a session, posts a diagnosis, or escalates."),
            CreateTool(
                (string workItemId, string kind, string currentState, string lowerEnvironment, string publishEnvironment, string previewUrl, string edition)
                    => toolkit.PlanDeliverableLifecycleAsync(workItemId, kind, currentState, lowerEnvironment, publishEnvironment, previewUrl, edition),
                "plan_deliverable_lifecycle",
                "Plan a deliverable's draft->preview->approved->published lifecycle (issue #77) bound to environments. Read-only planner: produces the lifecycle plan (ordered transitions, per-step target environment, gate, required evidence, edition requirement, and the governed Console approval action) and never generates the artifact, executes promotion, or mutates state. Single-environment draft->preview->approved is Pro; cross-environment approved->published (prod through deploy-control gated-promotion) is Enterprise — below the required edition the step is surfaced as edition-gated. Preview->Approved is emitted as a governed SuggestedAction (requiresApproval=true) via the Console approval surface; Approved->Published reuses the release-orchestration gated-promotion engine (approval-record + lower-env-evidence + smoke-contract + slo-gate-evidence). dryRun is always true."),
            CreateTool(
                (string service, string environmentsCsv, string revision, string action, string changeSummary, string owner)
                    => consoleBridge.CreateGitOpsProposalAsync(service, environmentsCsv, revision, action, changeSummary, owner),
                "create_gitops_proposal",
                "Create a Console-facing GitOps deployment proposal as a stable, evidence-linked projection. Records a durable honua-server deploy-control operation with submitImmediately=false (advisory; never executes) and returns the proposal with server operationId, deterministic idempotency key, raw backend evidence, workflow deep links, and governed submit/rollback suggestions. Stays blocked if no deploy target is configured."),
            CreateTool(
                (string service, string environmentsCsv, string architecture, string image, int maxVcpus, bool createWorkerGdalRepo, string tiersCsv, string owner)
                    => consoleBridge.PlanGpSubstrateAsync(service, environmentsCsv, architecture, image, maxVcpus, createWorkerGdalRepo, tiersCsv, owner),
                "plan_gp_substrate",
                "Plan provisioning/updating the durable PER-ENVIRONMENT geoprocessing (GP) substrate (AWS Batch compute-env Fargate-Spot, job queue, IAM, ECR, and a POOL of job-definition ephemeral-storage tiers s/m/l/xl = 20/50/100/200 GiB), recording a PLAN-FIRST, advisory deploy-control proposal (submitImmediately=false; never executes). Provisioned RARELY (when GP capability is added/updated in an env), NOT per job. Per-env config: architecture (x86_64|arm64, shared by the whole tier pool), image (empty=reuse Lambda image), maxVcpus (compute-env ceiling; 0=>256), createWorkerGdalRepo, tiersCsv (subset of s,m,l,xl; empty=all four). Binds to substrate OUTPUTS the server consumes (gp_job_queue_arn, gp_job_definition_arns map, gp_compute_environment_arn, gp_job_role_arn, gp_execution_role_arn, gp_worker_gdal_repository_url) — never input-variable names. Per-job sizing (vCPU/memory/timeout/retry + tier selection) is a SubmitJob-time runtime concern with zero infra change; use plan_gp_job_sizing for that. The real terraform apply stays behind the agent's execution/approval gates exactly like the other runtime adapters."),
            CreateTool(
                (int vcpus, int memoryMib, int timeoutSeconds, int retryAttempts, int ephemeralStorageGib, int gpuCount)
                    => consoleBridge.PlanGpJobSizingAsync(vcpus, memoryMib, timeoutSeconds, retryAttempts, ephemeralStorageGib, gpuCount),
                "plan_gp_job_sizing",
                "Compute the runtime SIZING HINT for a single geoprocessing (GP) job: select the durable job-definition tier (s/m/l/xl from ephemeralStorageGib <=20/<=50/<=100/<=200) from the per-env substrate's pre-provisioned pool and produce the AWS Batch SubmitJob overrides (loose batch.* params batch.vcpus/batch.memory_mib/batch.timeout_seconds/batch.retry_attempts/batch.ephemeral_gib) the server applies at runtime. PURE PLANNING AID: NO terraform, NO infra, NO deploy-control operation recorded — per-job sizing is a SubmitJob-time concern with zero infra change. ephemeralStorageGib above 200 exceeds the Fargate ceiling / tier pool and is an error; gpuCount>0 is an advisory note (the default Fargate-Spot substrate has no GPU tiers), not a hard reject. Returns the selected tier token, the gp_job_definition_arns.<tier> output path the server resolves, and the SubmitJob override map."),
            CreateTool(
                (string service, string environmentsCsv, string poolVmSize, string image, string acrName, int maxNodes, bool createWorkerGdalAcr, string owner)
                    => consoleBridge.PlanAzureGpSubstrateAsync(service, environmentsCsv, poolVmSize, image, acrName, maxNodes, createWorkerGdalAcr, owner),
                "plan_azure_gp_substrate",
                "Plan provisioning/updating the durable PER-ENVIRONMENT AZURE geoprocessing (GP) substrate (Azure Batch account, a SINGLE worker pool, user-assigned task identity, ACR holding the GDAL worker image, and the output blob container), recording a PLAN-FIRST, advisory deploy-control proposal (submitImmediately=false; never executes). The Azure equivalent of plan_gp_substrate. Provisioned RARELY (when GP capability is added/updated in an env), NOT per job. UNLIKE AWS, Azure sizes per-POOL and the MVP is a SINGLE pool, so there is NO tier selector. Per-env config: poolVmSize (e.g. Standard_D4s_v5, shared by the pool), maxNodes (pool autoscale ceiling; 0=>8), image (empty=ACR default), acrName, createWorkerGdalAcr. Binds to substrate OUTPUTS the server consumes (gp_batch_account_url, gp_pool_id, gp_batch_account_id, gp_task_identity_id, gp_task_identity_principal_id, gp_acr_login_server, gp_output_container_url, gp_control_plane_backend_name=honua-azure-batch) — never input-variable names. Per-job sizing (task timeout/retry/image) is a task-add-time runtime concern with zero infra change; use plan_azure_gp_job_sizing for that. The real terraform apply stays behind the agent's execution/approval gates exactly like the other runtime adapters."),
            CreateTool(
                (int taskTimeoutMinutes, int maxTaskRetryCount, string containerImage, string poolId)
                    => consoleBridge.PlanAzureGpJobSizingAsync(taskTimeoutMinutes, maxTaskRetryCount, containerImage, poolId),
                "plan_azure_gp_job_sizing",
                "Compute the runtime SIZING HINT for a single AZURE geoprocessing (GP) job. The Azure equivalent of plan_gp_job_sizing, but SIMPLER: Azure sizes per-POOL and the MVP is a SINGLE pool, so there is NO tier selection and NO vCPU/memory override (those are fixed by the provisioned pool). Sets the constant azure.batch.pool_id (resolve from the substrate output gp_pool_id; pass poolId to embed it) plus the narrow per-task overrides Azure Batch supports: azure.batch.task_timeout_minutes, azure.batch.max_task_retry_count, and optionally azure.batch.container_image. PURE PLANNING AID: NO terraform, NO infra, NO deploy-control operation recorded — per-job sizing is a task-add-time concern with zero infra change. task_timeout_minutes<=0 or max_task_retry_count outside 0..100 is an error. Returns the azure.batch.* override map the server applies at task-add time."),
            CreateTool(
                (string operationId)
                    => consoleBridge.GetGitOpsProposalAsync(operationId),
                "get_gitops_proposal",
                "View an existing GitOps proposal by stable operationId as a projection over the honua-server deploy-control operation, with raw evidence references and governed suggestions. Never scrapes Git or CI."),
            CreateTool(
                (string operationId, string decision, string actor, string reason)
                    => consoleBridge.RecordProposalDecisionAsync(operationId, decision, actor, reason),
                "record_gitops_proposal_decision",
                "Record an auditable approve or reject decision against a GitOps proposal by stable operationId, capturing the deciding actor and a reason consistent with the honua-server decision audit. Moves the proposal's canonical lifecycle toward Submitted (approve) or Rejected (reject). Records only; never submits, executes, or rolls back. Approval surfaces the governed submit suggestion that still requires an explicit governed submit."),
            CreateTool(
                (string operationId)
                    => consoleBridge.GetDevOpsOperationStatusAsync(operationId),
                "get_devops_operation_status",
                "Get the unified DevOps operation status for a stable operationId across proposal, PR, CI, promotion, smoke, SLO-watch, rollback-readiness, and rollback-execution sections that all share the operationId. PR/CI sections are marked evidence-missing rather than scraped."),
            CreateTool(
                (string service, string environment, string title, string summary, string recommendedAction, string evidenceReference, string operationId, string confidence)
                    => consoleBridge.BuildAiDevOpsBriefAsync(service, environment, title, summary, recommendedAction, evidenceReference, operationId, confidence),
                "build_ai_devops_brief",
                "Build an advisory AI DevOps brief with affected resources, raw evidence references, suggested actions (with requiresApproval/mutatesState flags), confidence, owner, status, and workflow links. Advisory only with auto-apply disabled; mutating suggestions require an explicit governed submit/rollback."),
            CreateTool(
                (string stack, string size, string action, string variablesJson, bool confirmed, string confirmation, string approvalReceiptJson, string idempotencyKey = "", string provisioningOperationId = "", CancellationToken cancellationToken = default)
                    => toolkit.ProvisionInfrastructureAsync(stack, size, action, variablesJson, confirmed, confirmation, approvalReceiptJson, cancellationToken: cancellationToken, idempotencyKey: idempotencyKey, provisioningOperationId: provisioningOperationId),
                "provision_infrastructure",
                "Provision a Honua cloud cell from the allowlisted honua-iac Terraform roots. 2026.1 supports stack=aws-ecs and size=small. action=plan returns a stable provisioningOperationId, saved-plan digest, and tokenized challenge. Supply a unique idempotencyKey for each intended plan and reuse it for retry/restart; an empty key explicitly starts a new plan. apply/destroy requires that exact saved plan plus approvalReceiptJson containing a signed honua.devops.provision-approval/v1 receipt from a configured trusted issuer, bound to the exact operation, plan, action, stack, and environment. variablesJson accepts only non-secret allowlisted Terraform values. For recovery of a failed or indeterminate destroy, action=destroy with confirmed=false, the original provisioningOperationId and a fresh idempotencyKey produces a fresh plan bound to the retained root and current parent; review it and obtain a fresh signed approval with its recoveryContextSha256. Spent approvals are never reusable. action=inspect-cleanup with provisioningOperationId reads the current operator scope's retained cleanup evidence without planning, changing claims, or running Terraform; Observe/Plan sessions may inspect, and cleanup/readiness is never implied."),
            CreateTool(
                (string stack, string baseUrl, string adminKeySecretRef, string outputDirectory, bool overwrite, string provisioningOperationId)
                    => toolkit.InstallHandoffAsync(stack, baseUrl, adminKeySecretRef, outputDirectory, overwrite, provisioningOperationId),
                "install_handoff",
                "Write a secretless, unverified CLI and honua-mcp-proxy handoff after provisioning. Requires the exact provisioningOperationId and operator-configured manifest pins for candidate, proxy version, and integrity. Returns install-handoff-written, never ready; verification is a separate evidence-producing step. Leave baseUrl and adminKeySecretRef empty: both are read from the stack's honua.operator-contract/v2 projection captured at apply time. Nonempty values must exactly match that retained contract; endpoint or secret overrides are refused. Requires execute mode, an authorized write tier, direct-allowed policy, and a retained non-production environment allowed by the current session."),
            CreateTool(
                (string handoffConfigPath, bool overwrite)
                    => toolkit.VerifyInstallHandoffAsync(handoffConfigPath, overwrite),
                "verify_install_handoff",
                "Run the exact emitted pinned proxy command, bind the endpoint and secret reference to retained apply evidence, resolve the key only for the fixed-endpoint authentication probe and child environment, verify HTTPS health without redirects, Admin authentication, MCP initialize, a paged tools/list with view=full against the closed operator roster, and a harmless Admin status call. A bare tools/list uses the server default view and would miss that roster. On complete success only, writes a content-addressed verification receipt and DevOps-produced aws-ecs provision binding joined to the stable provisioningOperationId."),
            CreateTool(
                (string releasePackageJson, string mode, string correlationId)
                    => releaseExplainer.ExplainReleasePackageAsync(releasePackageJson, mode, correlationId),
                "explain_release_package",
                "Explain a Console release package without computing compatibility or scraping Git/CI. Input is the release-package evidence JSON (server compatibility report, script coverage, PR preview, promotion gates, rollback plan). Returns a structured, evidence-linked explanation: per-section status, promotion gates, required approvals, residual risk, a rollback classification, and a human-readable summary, with overall readiness of ready/warning/blocked/unknown/rollback-required. mode is 'explanation' (read-only, default) or 'proposal' (governed handoff only; never executes). correlationId links the Console action to the server release package and downstream PR/CI/GitOps operations.")
        ];

        // Release posture: rollback is experimental/off. Do not advertise the rollback actuation
        // tool to the AI operator unless explicitly enabled. Recovery is fix-forward (roll-forward);
        // read-only rollback-lifecycle detection (inspect_metadata_release) stays available. The
        // RollbackGitOpsOperationAsync method also self-refuses when the flag is off.
        if (!runtime.RollbackEnabled)
        {
            tools.RemoveAll(tool => string.Equals(tool.Name, "rollback_gitops_operation", StringComparison.Ordinal));
        }

        if (ScopedGitConfiguration.Load() is { } gitConfiguration)
        {
            ScopedGitOpsAdapter git = new(runtime, gateway, policy ?? OperatorPolicyModel.Default, gitConfiguration, auditSink);
            tools.Add(CreateTool(
                (string releasePackageJson, string expectedBaseCommit) => git.CreateAsync(releasePackageJson, expectedBaseCommit),
                "create_scoped_gitops_pull_request",
                "Create a configuration-only review commit and GitHub PR from a compatible server metadata release package. Host fixes remote, repo, base branch and allowed config paths. Requires exact current base commit, execute mode, propose tier and durable audit. Records canonical server deployment proposal, never submits/approves it, merges, pushes main or deploys. Repeating identical inputs reconciles the deterministic review branch."));
            tools.Add(CreateTool(
                (string commitId, string expectedBaseCommit, string service, string environmentsCsv) => git.RevertAsync(commitId, expectedBaseCommit, service, environmentsCsv),
                "revert_scoped_gitops_pull_request",
                "Propose configuration recovery as a new review commit and PR reverting one immutable, single-parent config-only commit on the current configured base. All changed paths must remain in host scope. Uses the same canonical server proposal/human approval inbox; never merges, deploys or performs a direct cloud rollback."));
        }

        return tools;
    }

    internal static AITool CreateTool(Delegate function, string name, string description)
    {
        return AIFunctionFactory.Create(
            function,
            new AIFunctionFactoryOptions
            {
                MarshalResult = static (result, declaredType, _) =>
                    ValueTask.FromResult<object?>(new UnmarshaledToolResult(result, declaredType)),
                Name = name,
                Description = description
            });
    }
}
