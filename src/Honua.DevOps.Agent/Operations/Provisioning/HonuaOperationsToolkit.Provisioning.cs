using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.DevOps.Agent.Operations.OperatorPolicy;
using Honua.DevOps.Agent.Operations.Actuation;

namespace Honua.DevOps.Agent.Operations;

internal sealed partial class HonuaOperationsToolkit
{
    private static readonly Regex RegionPattern = new(
        "^[a-z]{2}(?:-gov)?-[a-z]+-[0-9]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NamePrefixPattern = new(
        "^[a-z][a-z0-9-]{0,30}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // `terraform show` renders each planned change as e.g.
    //   "  # aws_ecs_service.honua will be updated in-place"
    //   "  # aws_db_instance.honua must be replaced"
    //   "  # aws_s3_bucket.logs will be destroyed"
    private static readonly Regex PlanResourceChangePattern = new(
        @"^\s*#\s+(?<address>[^\s]+)\s+(?<verb>will be created|will be updated in-place|will be destroyed|must be replaced|will be replaced|has moved|will be read)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PlanSummaryPattern = new(
        @"Plan:\s+(?<add>[0-9]+)\s+to add,\s+(?<change>[0-9]+)\s+to change,\s+(?<destroy>[0-9]+)\s+to destroy\.",
        RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> AllowedAwsEcsVariables = new(StringComparer.Ordinal)
    {
        "region",
        "environment",
        "name_prefix",
        "honua_image",
        "console_image",
        "task_cpu_architecture",
        "db_publicly_accessible",
        "enable_postgis",
        "domain_name",
        "route53_zone_id",
        "alb_certificate_arn",
        "domain_alias_record_enabled",
        "alb_enable_http_redirect",
        "subject_alternative_names",
        "desired_count",
        "max_capacity",
        "deployment_mode",
        "canary_enabled",
        "alb_deletion_protection",
        "alb_access_logs_enabled",
        "alb_access_logs_force_destroy",
        "tags",
        AwsManagedKeyCustody.InputName
    };

    // Closed operator roster. Not the unshipped analysis profile or esri-gp
    // tools, and not the opt-in 385-tool admin catalog. tools/list must use
    // view=full; the server default view is only the 12-tool meta surface.
    private static readonly string[] OperatorHandoffRoster =
    [
        "honua_admin_server_status",
        "honua_admin_api_key_list",
        "honua_admin_api_key_effective_permissions",
        "honua_admin_connections_create",
        "honua_admin_connections_test",
        "honua_admin_import_upload_url",
        "honua_admin_layer_publish",
        "honua_admin_services_access_policy_set",
        "honua_ingest_dataset",
        "honua_publish_service",
        "honua_studio_get_version",
        "honua_validate_plan",
        "honua_execute_plan",
        "honua_list_layers",
        "honua_describe_layer",
        "honua_query_features"
    ];

    private static readonly HashSet<string> SecretVariableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "honua_admin_password",
        "honua_connection_encryption_master_key",
        "db_password",
        "existing_db_connection_string",
        "redis_connection_string"
    };

    [Description("Plan, apply, or break-glass destroy an allowlisted honua-iac stack through the governed exact-plan substrate, with plan-before-mutation and approval gates.")]
    private async Task<OperationResponse> ProvisionInfrastructureCoreAsync(
        string stack,
        string size,
        string action,
        string variablesJson,
        bool confirmed,
        string confirmation,
        string approvalReceiptJson = "",
        CancellationToken cancellationToken = default,
        string? reservedPlanToken = null,
        DestroyRecoverySeed? recoverySeed = null)
    {
        string normalizedStack = NormalizeToken(stack);
        string normalizedSize = NormalizeToken(size);
        string normalizedAction = NormalizeToken(action);

        if (!ProvisioningStackCatalog.TryResolve(normalizedStack, out ProvisioningStack? provisioningStack))
        {
            return ProvisioningRefusal(
                "unsupported-stack",
                $"Stack `{normalizedStack}` is not available. 2026.1 allows only: {string.Join(", ", ProvisioningStackCatalog.Ids)}.",
                ["Choose the host-authorized ECS or Lambda stack. Native Helm handoff requires actual installed workload evidence."],
                ["Never resolve a caller-controlled stack directly to a filesystem path."]);
        }

        string canonicalStack = provisioningStack!.Id;
        if (canonicalStack != ProvisioningRuntimeProfile.Resolve(runtime.RuntimeKind).StackId)
            return ProvisioningRefusal("runtime-stack-mismatch", "The requested stack does not match the host-authorized runtime.", [], []);
        if (!provisioningStack.Sizes.Contains(normalizedSize))
        {
            return ProvisioningRefusal(
                "unsupported-size",
                $"Size `{normalizedSize}` is not available for `{canonicalStack}`. Allowed: {string.Join(", ", provisioningStack.Sizes)}.",
                ["Choose size=small or plan a reviewed custom topology outside this tool."],
                ["Unreviewed size values could bypass the single-node development contract."]);
        }

        string canonicalSize = normalizedSize;

        if (normalizedAction is not ("plan" or "apply" or "destroy"))
        {
            return ProvisioningRefusal(
                "invalid-action",
                "Action must be `plan`, `apply`, or `destroy`.",
                ["Use plan first. Request apply or destroy only after reviewing the returned plan."],
                []);
        }

        if (runtime.ExecutionTier == ExecutionTier.Observe)
        {
            return ProvisioningRefusal(
                "tier-gated",
                "Terraform init/plan is unavailable at the observe tier.",
                ["Register the operator at execution tier plan or higher."],
                ["Terraform init writes local provider metadata even when cloud state is not mutated."]);
        }

        if (canonicalStack == "aws-eks" && normalizedAction != "destroy")
            return ProvisioningRefusal(
                "managed-key-custody-unqualified",
                "Fresh native EKS provisioning has no qualified managed key custody path.",
                ["Choose the AWS ECS or Lambda root configured with managed key custody."], []);

        // The `terraform` executable is a runtime prerequisite this process does not ship.
        // Checking for it up front turns an opaque "process did not start" Win32 failure
        // into an actionable refusal — notably for the published MCP container, whose
        // chiseled final image contains only the operator binary.
        if (!(provisioningProcessRunner ?? SystemProvisioningProcessRunner.Instance).CanRun("terraform"))
        {
            return ProvisioningRefusal(
                "terraform-unavailable",
                "The `terraform` executable was not found on PATH. No process was started.",
                [
                    "Install Terraform on the host running honua-devops and ensure it is on PATH.",
                    "In the published MCP container, mount a Terraform binary and the honua-iac checkout, e.g. "
                        + "`-v /usr/local/bin/terraform:/usr/local/bin/terraform:ro -v /path/to/honua-iac:/honua-iac:ro "
                        + "-e PATH=/usr/local/bin:/usr/bin:/bin -e HONUA_DEVOPS_TERRAFORM_LOCAL_PATH=/honua-iac` "
                        + "(see docs/QUICKSTART-MCP.md).",
                    "The container image deliberately does not redistribute the Terraform binary."
                ],
                ["Provisioning is fail-closed when the Terraform runtime cannot be proven present."]);
        }

        if (!TryResolveSubstrate(out TerraformExactSubstrate? substrate, out OperationResponse? substrateRefusal))
        {
            return substrateRefusal!;
        }

        string terraformRoot;
        try
        {
            terraformRoot = substrate!.ResolveQualifiedRoot(provisioningStack.TerraformRootName);
        }
        catch (InvalidOperationException exception)
        {
            return ProvisioningRefusal(
                "terraform-root-invalid",
                Redaction.Scrub(exception.Message),
                ["Set HONUA_DEVOPS_TERRAFORM_LOCAL_PATH to a current honua-iac checkout."],
                ["Provisioning is fail-closed when the deployable root cannot be proven."]);
        }

        Dictionary<string, object?> variables;
        AwsManagedKeyCustody? custody = null;
        try
        {
            variables = ParseProvisioningVariables(canonicalStack, variablesJson);
            if (canonicalStack is "aws-ecs" or "aws-lambda")
                custody = AwsManagedKeyCustody.BindInput(terraformRoot, variables, normalizedAction);
        }
        catch (InvalidOperationException exception)
        {
            return ProvisioningRefusal(
                "variables-invalid",
                Redaction.Scrub(exception.Message),
                ["Provide only non-secret allowlisted values in variablesJson."],
                ["Secret-shaped and unknown variables are rejected before any process starts."]);
        }

        string environment = (string)variables["environment"]!;
        if (canonicalStack == "aws-lambda" && runtime.DeployTargetId !=
            $"{variables["name_prefix"]}-{environment}-honua-{variables["lambda_alias_name"]}")
            return ProvisioningRefusal("runtime-target-mismatch", "The proposed Lambda function/alias identity does not match the host-authorized registered plan target.", [], []);
        if (canonicalStack == "aws-eks" && runtime.DeployTargetId != (string)variables["target_id"]!)
            return ProvisioningRefusal("runtime-target-mismatch", "The native EKS root target does not match the host-authorized deploy target.", [], []);
        if (!runtime.AllowedEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase))
        {
            return ProvisioningRefusal(
                "environment-not-allowed",
                $"Environment `{environment}` is not in HONUA_DEVOPS_ALLOWED_ENVIRONMENTS.",
                ["Choose an explicitly allowed non-production environment."],
                ["The environment allowlist is an operator-controlled boundary."]);
        }

        if (normalizedAction is "apply" or "destroy")
        {
            OperationResponse? mutationRefusal = AuthorizeTerraformMutation(normalizedAction, environment);
            if (mutationRefusal is not null)
            {
                return mutationRefusal;
            }

            if (normalizedAction == "apply" || confirmed)
            {
                string loadError = "A reviewed saved plan token is required.";
                if (!confirmed || !TryLoadSavedPlan(
                        confirmation,
                        normalizedAction,
                        canonicalStack,
                        canonicalSize,
                        environment,
                        terraformRoot,
                        approvalReceiptJson,
                        out SavedTerraformPlan? savedPlan,
                        out ProvisionApprovalReceipt? approvalReceipt,
                        out loadError))
                {
                    if (loadError.StartsWith("audit-sink-unavailable:", StringComparison.Ordinal))
                    {
                        return ProvisioningRefusal(
                            "audit-sink-unavailable",
                            loadError["audit-sink-unavailable:".Length..].Trim(),
                            [],
                            ["Repair the configured audit sink before retrying the exact plan."]);
                    }

                    return ProvisioningRefusal(
                        "confirmation-required",
                        loadError,
                        [
                            normalizedAction == "apply"
                                ? "Run action=plan, review the returned plan, then repeat action=apply with its exact tokenized confirmation challenge."
                                : "Run action=destroy with confirmed=false, review the returned destroy plan, then repeat with its exact tokenized confirmation challenge."
                        ],
                        [normalizedAction == "destroy" ? "Destroy can permanently remove data." : "Apply creates or changes billable cloud resources."]);
                }

                if (((normalizedAction == "apply" || runtime.RuntimeKind != "aws-ecs") && savedPlan!.Manifest.VariablesDigest is null) ||
                    savedPlan!.Manifest.VariablesDigest is { } reviewedVariables && reviewedVariables != ComputeVariablesDigest(variables))
                    return ProvisioningRefusal("idempotency-conflict", "The apply arguments do not match the exact variables reserved by the reviewed saved plan.", [], []);

                return await ApplySavedPlanAsync(
                    substrate!,
                    provisioningStack,
                    savedPlan!,
                    approvalReceipt!,
                    approvalReceiptJson,
                    (normalizedAction, custody),
                    cancellationToken);
            }
        }

        if (!HasSecretInput(terraformRoot, canonicalStack, variables))
        {
            return ProvisioningRefusal(
                "secret-input-required",
                "Required Terraform secrets are not configured. No process was started.",
                [
                    "Configure the selected root's required secret variables out of band, using its gitignored terraform.tfvars or host TF_VAR inputs; no secret values belong in variablesJson.",
                    "Resolve secret-store references outside this tool; variablesJson never accepts secret material."
                ],
                ["Terraform cannot plan this root without the required secret inputs."]);
        }

        DeployIdentityContract? deployIdentity = null;
        if (canonicalStack == "aws-ecs")
        {
            OperationResponse? identityRefusal = ReadDeployIdentity(variables, out deployIdentity);
            if (identityRefusal is not null) return identityRefusal;
        }

        CleanupExpiredSavedPlans();
        string planDirectory = CreatePlanDirectory(out string planToken, reservedPlanToken);
        string provisioningOperationId = $"urn:honua:provisioning:{planToken}";
        string variableFile = Path.Combine(planDirectory, "small.auto.tfvars.json");
        string planFile = Path.Combine(planDirectory, "honua.tfplan");
        string planMetadataFile = planFile + ".metadata.json";
        bool keepPlanDirectory = false;
        try
        {
            var planVariables = new Dictionary<string, object?>(variables, StringComparer.Ordinal);
            if (deployIdentity is not null)
            {
                var tags = variables.TryGetValue("tags", out object? suppliedTags)
                    ? new Dictionary<string, string>((Dictionary<string, string>)suppliedTags!, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                tags[DeployIdentityContract.DigestTag] = deployIdentity.Digest;
                planVariables["tags"] = tags;
                // Pin the whole supported topology, including disabled optional features,
                // above ambient TF_VAR or terraform.tfvars defaults.
                foreach (string name in new[] { "domain_name", "route53_zone_id", "alb_certificate_arn" })
                    planVariables.TryAdd(name, "");
                planVariables["waf_web_acl_arn"] = "";
                string contractFile = Path.Combine(planDirectory, "deploy-identity-contract.json");
                await File.WriteAllTextAsync(contractFile, deployIdentity.Json, cancellationToken);
                ProtectSavedPlan(contractFile);
            }
            await File.WriteAllTextAsync(
                variableFile,
                JsonSerializer.Serialize(planVariables, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);
            ProtectSavedPlan(variableFile);
            IReadOnlyDictionary<string, string>? planEnvironment = SubstrateEnvironment(requireApproval: false);
            // Protected host evidence is qualified for Linux/WSL. Other hosts keep
            // their existing plan behavior but cannot export this evidence.
            PrivatePlanHostEvidence.Snapshot? inputWitness = null;
            bool hostEvidenceEligible = false;
            if (PrivatePlanHostEvidence.IsSupportedHost)
            {
                try
                {
                    hostEvidenceEligible = PrivatePlanHostEvidence.IsExportEligibleInputClosure(
                        terraformRoot, planEnvironment);
                    if (hostEvidenceEligible)
                    {
                        inputWitness = PrivatePlanHostEvidence.Capture(terraformRoot, variableFile, planEnvironment);
                        if (!PrivatePlanHostEvidence.IsSafeGeneratedOnlySnapshot(inputWitness, variableFile))
                            throw new InvalidDataException("Private host evidence input closure changed during capture.");
                    }
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    return ProvisioningRefusal("exact-plan-input-unsupported",
                        "The Terraform input closure cannot be witnessed by this host; no plan was started.", [], []);
                }
            }

            IProvisioningProcessRunner runner = provisioningProcessRunner ?? SystemProvisioningProcessRunner.Instance;
            if (deployIdentity is not null)
            {
                OperationResponse? callerRefusal = await CheckDeployCallerAsync(deployIdentity, runner, substrate!.IacRoot, cancellationToken);
                if (callerRefusal is not null) return callerRefusal;
            }
            List<OperationBackendStep> steps = [];

            // The substrate owns init/backend resolution, the short-lived-identity
            // check, the input digest, the state read, and the saved-plan binding.
            // honua-devops supplies the root, the action, the inputs and the actor,
            // and consumes the metadata document the wrapper writes.
            string planActorId = recoverySeed is null ? $"honua-devops:{provisioningOperationId}"
                : RecoveryActor(recoverySeed, provisioningOperationId);
            List<string> planArguments =
            [
                substrate!.PlanScript,
                "--root", terraformRoot,
                "--action", normalizedAction == "destroy" ? "destroy" : "apply",
                "--plan-out", planFile,
                "--metadata-out", planMetadataFile,
                "--var-file", variableFile,
                "--actor", planActorId,
                "--target-id", ResolveTargetId(canonicalStack, environment),
                "--expires-in", SavedPlanLifetimeSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ];

            ProvisioningProcessResult planResult = await runner.RunAsync(
                "bash",
                planArguments,
                substrate.IacRoot,
                TimeSpan.FromMinutes(20),
                planEnvironment,
                cancellationToken);
            steps.Add(ToBackendStep("terraform-exact-plan", canonicalStack, planResult, mutatesState: false));
            if (!planResult.Succeeded)
            {
                // A typed refusal is a governed decision with a specific cause and a
                // specific fix; it must not be flattened into "terraform failed".
                if (TerraformExactRefusal.TryParse(planResult, out TerraformExactRefusal? refusal))
                {
                    return SubstrateRefusal(refusal!, "plan", steps);
                }

                return TerraformFailure("terraform-plan-failed", "Terraform plan failed; apply was not attempted.", planResult, steps);
            }

            string planSummary = ReadPlanSummary(planResult.StandardOutput);
            if (!File.Exists(planFile) || !File.Exists(planMetadataFile))
            {
                return TerraformFailure(
                    "terraform-plan-artifact-missing",
                    "The exact-plan wrapper reported success but did not produce the saved-plan/metadata pair; apply is blocked.",
                    new ProvisioningProcessResult(1, string.Empty, "saved plan or metadata artifact missing", false),
                    steps);
            }

            ExactPlanMetadata? planMetadata;
            string metadataError;
            byte[] metadataBytes;
            try
            {
                metadataBytes = PrivatePlanHostEvidence.ReadMetadata(planMetadataFile);
                if (!ExactPlanMetadata.TryRead(
                        Encoding.UTF8.GetString(metadataBytes),
                        await File.ReadAllTextAsync(substrate.ExactPlanSchemaPath, cancellationToken),
                        out planMetadata,
                        out metadataError))
                {
                    return ProvisioningRefusal(
                        "exact-plan-metadata-invalid",
                        Redaction.Scrub(metadataError),
                        ["Update the honua-iac checkout so its wrapper and published schema agree."],
                        ["An unreadable plan binding cannot be approved; no apply was started."]);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return ProvisioningRefusal(
                    "exact-plan-metadata-invalid",
                    Redaction.Scrub(exception.Message),
                    ["Confirm the honua-iac checkout ships `infrastructure/terraform/contracts`."],
                    []);
            }

            // Reviewable evidence. `terraform show` against the SAVED PLAN is read-only and
            // is the only way an MCP caller can see which resources, replacements, and
            // deletions it is being asked to confirm. Without it the response tells the
            // caller to "review the complete plan" while handing it only three numbers.
            ExactPlanMetadata metadata = planMetadata!;
            // The wrapper's source identity is relative to the IaC checkout;
            // the host manifest keeps the resolved absolute execution path.
            string sourceTerraformRoot = Path.GetRelativePath(substrate.IacRoot, terraformRoot);
            if (deployIdentity is not null && !deployIdentity.MatchesAssumedRole(metadata.AssumedRoleArn, metadata.AccountId))
                return ProvisioningRefusal("deploy-identity-role-required", "The plan metadata was produced under a different deployment identity.", [], []);
            if (metadata.SavedPlanSha256 != ComputeSha256(planFile))
                return ProvisioningRefusal("exact-plan-metadata-invalid", "The plan metadata names different saved-plan bytes.", [], []);
            if (metadata.ActorId != planActorId || metadata.TerraformRoot != sourceTerraformRoot ||
                metadata.TargetId != ResolveTargetId(canonicalStack, environment) ||
                metadata.Action != (normalizedAction == "destroy" ? "destroy" : "apply"))
                return ProvisioningRefusal("exact-plan-metadata-invalid",
                    "The exact-plan metadata names a different actor, root, target, or action; this plan cannot be approved.", [], []);
            if (inputWitness is not null &&
                !PrivatePlanHostEvidence.MatchesMetadata(inputWitness, Encoding.UTF8.GetString(metadataBytes)))
                return ProvisioningRefusal("exact-plan-input-mismatch",
                    "The exact-plan metadata differs from the inputs captured before execution; this plan cannot be approved.", [], []);
            if (!ExactPlanCanonicalDigest.Matches(Encoding.UTF8.GetString(metadataBytes)))
                return ProvisioningRefusal("exact-plan-metadata-invalid",
                    "The exact-plan metadata canonical digest is invalid; this plan cannot be approved.", [], []);

            ProvisioningProcessResult showResult = await runner.RunAsync(
                "terraform",
                ["show", "-no-color", planFile],
                terraformRoot,
                TimeSpan.FromMinutes(5),
                environment: null,
                cancellationToken);
            steps.Add(ToBackendStep("terraform-show", canonicalStack, showResult, mutatesState: false));
            TerraformPlanReview planReview = BuildPlanReview(showResult);

            ProvisioningEvidenceReference? recovery = recoverySeed is null ? null
                : BuildRecoveryContext(recoverySeed, provisioningOperationId, metadata, variableFile, planMetadataFile);
            bool destroyPlan = normalizedAction == "destroy";
            ProtectSavedPlan(planFile);
            ProtectSavedPlan(planMetadataFile);
            SavePlanManifest(
                planDirectory,
                new SavedTerraformPlanManifest(
                    planToken,
                    provisioningOperationId,
                    canonicalStack,
                    canonicalSize,
                    environment,
                    terraformRoot,
                    DateTimeOffset.UtcNow,
                    destroyPlan,
                    planSummary,
                    ComputeSha256(planFile),
                    provisioningStack.TerraformRootName,
                    planMetadataFile,
                    metadata,
                    VariablesDigest: ComputeVariablesDigest(variables), Recovery: recovery));
            if (inputWitness is not null)
            {
                try
                {
                    PrivatePlanHostEvidence.Save(planDirectory, provisioningOperationId, planActorId,
                        terraformRoot, sourceTerraformRoot!, metadata.SavedPlanSha256, metadata, metadataBytes, inputWitness);
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    return ProvisioningRefusal("exact-plan-host-evidence-invalid",
                        "The private host evidence could not be bound to the saved plan; this plan cannot be approved.", [], []);
                }
            }
            keepPlanDirectory = true;
            string nextAction = destroyPlan ? "destroy" : "apply";
            string challenge = $"{nextAction}:{canonicalStack}:{environment}:{planToken}";

            return new OperationResponse(
                Status: destroyPlan ? "terraform-destroy-plan-ready" : "terraform-plan-ready",
                Summary: destroyPlan
                    ? $"Terraform destroy plan ready for `{canonicalStack}` in `{environment}`: {planSummary}"
                    : $"Terraform plan ready for `{canonicalStack}` size `{canonicalSize}` in `{environment}`: {planSummary}",
                Findings:
                [
                    hostEvidenceEligible
                        ? "Protected host evidence: eligible; export requires a fresh protected sidecar and exact saved-plan checks."
                        : "Protected host evidence: host-evidence-unsupported; this legacy plan has no exportable host input witness.",
                    $"Deployable root: {terraformRoot}.",
                    $"Saved plan token: {planToken} (expires in {SavedPlanLifetimeSeconds / 60} minutes).",
                    "Planned through the honua-iac governed exact-plan substrate (`scripts/terraform-exact-plan.sh`); no hand-rolled Terraform argv was used.",
                    "Generated variables were restricted to the selected runtime non-secret small-plan allowlist.",
                    // The value an approval must bind to. Without it in the response the
                    // caller cannot issue an approval the apply wrapper will accept.
                    .. deployIdentity is null ? Array.Empty<string>() : new[] {
                        $"Topology: {JsonSerializer.Serialize(deployIdentity.Topology)}.",
                        $"Deploy identity role: {deployIdentity.RoleArn}; contract sha256: {deployIdentity.Digest} (bound in saved-plan input tags).",
                        $"Exact deploy identity actions_by_service: {JsonSerializer.Serialize(deployIdentity.ActionsByService)}"
                    },
                    $"Approval binds to plan_metadata_digest: {metadata.PlanMetadataDigest}.",
                    $"Saved plan sha256: {metadata.SavedPlanSha256}.",
                    $"Backend: {metadata.BackendKind} (remote={metadata.BackendIsRemote}) workspace `{metadata.Workspace}`, backend_config_digest {metadata.BackendConfigDigest}.",
                    $"Prior state lineage {metadata.StateLineageBefore ?? "(none)"} serial {metadata.StateSerialBefore?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}.",
                    $"Execution identity: {metadata.AssumedRoleArn} in account {metadata.AccountId} ({metadata.CredentialKind}).",
                    $"IaC revision {metadata.IacRevision}, Terraform {metadata.TerraformVersion}, provider lock {metadata.ProviderLockDigest}.",
                    $"Release qualified: {metadata.ReleaseQualified.ToString().ToLowerInvariant()} (evidence mode: {metadata.EvidenceMode}).",
                    $"Planned resource changes ({planReview.ChangeCount} shown{(planReview.Truncated ? ", truncated" : string.Empty)}):",
                    .. planReview.ResourceChanges,
                    planReview.DestructiveChanges.Count == 0
                        ? "No replacements or deletions are present in this plan."
                        : $"DESTRUCTIVE changes in this plan: {string.Join("; ", planReview.DestructiveChanges)}.",
                    $"Redacted plan digest (sha256 of the reviewed `terraform show` output): {planReview.ReviewDigest}."
                ],
                Actions:
                [
                    "Review the planned resource changes listed above before mutation; replacements and deletions are called out explicitly.",
                    $"Issue a honua.devops.provision-approval/v1 receipt binding planMetadataDigest={metadata.PlanMetadataDigest}.",
                    $"Repeat with action={nextAction}, confirmed=true, and confirmation={challenge}. The saved plan, not a newly generated plan, will be applied.",
                    metadata.ReleaseQualified
                        ? "This plan is release-qualified; retain the metadata digest as approval evidence."
                        : "This plan is NOT release-qualified and the apply wrapper will refuse it with `unqualified-plan-refused`."
                ],
                ValidationChecks:
                [
                    "exact-plan wrapper succeeded",
                    "plan metadata validated against terraform-exact-plan.v1.schema.json",
                    destroyPlan ? "terraform destroy plan succeeded" : "terraform plan succeeded",
                    "saved-plan artifact exists and is token-bound",
                    "no apply process started"
                ],
                Risks:
                [
                    $"The saved plan expires at {metadata.ExpiresAtUtc:O} and the apply wrapper refuses it afterwards with `plan-expired`.",
                    "Saved Terraform plans can contain sensitive values; this artifact is kept in the current user's protected temporary directory and deleted after use or expiry.",
                    metadata.IsOfflineEvidence
                        ? "This plan was produced in HONUA_IAC_OFFLINE fixture mode and is stamped `offline-test`; it is not evidence about any real cloud account."
                        : "State substitution or drift between now and apply is refused by the substrate, not silently reconciled."
                ],
                BackendSteps: steps,
                ProvisioningLineage: new ProvisioningLineage(
                    provisioningOperationId,
                    PlanSha256: ComputeSha256(planFile),
                    PlanMetadataDigest: metadata.PlanMetadataDigest,
                    EvidenceRefs:
                    [
                        GetEvidenceStore().Put("plan", await File.ReadAllBytesAsync(planFile, cancellationToken)),
                        GetEvidenceStore().Put("plan-metadata", await File.ReadAllBytesAsync(planMetadataFile, cancellationToken)),
                        .. deployIdentity is null ? Array.Empty<ProvisioningEvidenceReference>() : new[] {
                            GetEvidenceStore().Put("deploy-identity-contract", Encoding.UTF8.GetBytes(deployIdentity.Json)) }
                    ]))
            {
                ProvisioningRecovery = recovery is null ? null : RecoveryProjection(recovery),
                ConfirmationChallenge = challenge,
                Topology = deployIdentity?.Topology,
                DeployIdentity = deployIdentity is null ? null : new(deployIdentity.RoleArn, deployIdentity.Digest, deployIdentity.ActionsByService),
                ApprovalRequest = new ProvisionApprovalRequest(
                    provisioningOperationId,
                    ComputeSha256(planFile),
                    metadata.PlanMetadataDigest,
                    nextAction,
                    canonicalStack,
                    environment,
                    metadata.ExpiresAtUtc) { RecoveryContextSha256 = recovery?.Sha256 }
            };
        }
        finally
        {
            if (!keepPlanDirectory)
            {
                DeletePlanDirectory(planDirectory);
            }
        }
    }

    [Description("Write a secretless Honua CLI/MCP handoff from the stack's honua.operator-contract/v2 endpoint and admin-key secret reference.")]
    public async Task<OperationResponse> InstallHandoffAsync(
        string stack,
        string baseUrl,
        string adminKeySecretRef,
        string outputDirectory,
        bool overwrite,
        string provisioningOperationId = "",
        CancellationToken cancellationToken = default)
    {
        var profile = ProvisioningRuntimeProfile.Resolve(runtime.RuntimeKind);
        var canonicalStack = profile.StackId;
        if (runtime.RuntimeKind is not ("aws-ecs" or "aws-lambda" or "aws-eks"))
            return ProvisioningRefusal("runtime-handoff-unavailable", "This runtime requires an actual qualified native workload install and observed handoff; cluster-only facts cannot establish it.", [], []);
        if (!string.Equals(NormalizeToken(stack), canonicalStack, StringComparison.Ordinal))
        {
            return ProvisioningRefusal(
                "unsupported-stack",
                "The requested stack does not match the host-authorized install runtime.",
                ["Choose the exact stack retained in the successful host-authorized apply."],
                []);
        }

        OperationResponse? entryPolicy = AuthorizeTerraformMutation("install-handoff", DefaultProvisioningEnvironment);
        if (entryPolicy is not null) return entryPolicy;

        List<OperationBackendStep> steps = [];

        string rootProvisioningOperationId = provisioningOperationId.Trim();
        if (!rootProvisioningOperationId.StartsWith("urn:honua:provisioning:", StringComparison.Ordinal)
            || rootProvisioningOperationId.Length > 200)
        {
            return ProvisioningRefusal(
                "provisioning-operation-required",
                "install_handoff requires the stable provisioningOperationId returned by the plan/apply lineage.",
                ["Pass the exact provisioningOperationId; do not invent or substitute a server operation id."],
                []);
        }
        using FileStream lineageLock = await AcquireLineageLockAsync(rootProvisioningOperationId, cancellationToken);
        if (!_spine.TryAuthorizeLocalMutation(
                action: "install-handoff",
                target: outputDirectory,
                idempotencyKey: $"honua-devops:install-handoff:{rootProvisioningOperationId}",
                desiredState: rootProvisioningOperationId,
                out string auditRefusal))
        {
            return ProvisioningRefusal(
                "audit-sink-unavailable",
                $"Durable audit evidence is unavailable: {auditRefusal}. Handoff files were not written.",
                [],
                ["Repair the configured audit sink before retrying the handoff."]);
        }
        if (!TryLoadProvisioningState(rootProvisioningOperationId, out ProvisioningState? provisioningState)
            || provisioningState!.Stack != canonicalStack
            || provisioningState.Action != "apply")
        {
            return ProvisioningRefusal(
                "provisioning-evidence-missing",
                "No DevOps-produced successful apply evidence exists for this provisioningOperationId.",
                ["Run the exact governed plan and apply before generating the install handoff."],
                ["Caller-authored provisioning bindings are not accepted."]);
        }

        if (!string.Equals(provisioningState.OperatorContractSchemaVersion, OperatorContract.ExpectedSchemaVersion, StringComparison.Ordinal))
        {
            return ProvisioningRefusal(
                "operator-contract-version-unsupported",
                "The recorded apply does not carry the credential-free v2 operator contract.",
                ["Re-run the governed apply with the current honua-iac v2 producer before creating a handoff."],
                ["Legacy or missing contract versions are never upgraded by relabeling stored evidence."]);
        }
        if (runtime.RuntimeKind == "aws-eks")
        {
            try { GetEvidenceStore().ValidateAppliedLineage(provisioningState.Lineage, requireHandoff: false); }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { return ProvisioningRefusal("native-eks-execution-unsealed", "The exact EKS apply evidence no longer joins to its approved plan and execution receipt.", [], []); }
            if (provisioningState.OperatorContractStatus != "unqualified" ||
                !NativeEksExecutionSeal.Matches(GetEvidenceStore(), provisioningState.Lineage,
                    provisioningState.Execution, provisioningState.ExecReceiptSha256,
                    provisioningState.OperatorContractDigest, provisioningState.RuntimeFacts,
                    provisioningState.RuntimeImageDigest, provisioningState.Endpoint, provisioningState.AdminKeySecretRef))
                return ProvisioningRefusal("native-eks-execution-unsealed",
                    "The configured EKS output lacks a matching release-qualified exact-executor post-state seal.", [], []);
        }
        else if (provisioningState.OperatorContractStatus != "qualified")
            return ProvisioningRefusal("operator-contract-unqualified", "The applied operator contract cannot back a handoff.", [], []);

        // Both runtime profiles use only the endpoint and locator retained by the applied contract.
        string contractEndpoint = provisioningState.Endpoint ?? string.Empty;
        string contractSecretRef = provisioningState.AdminKeySecretRef ?? string.Empty;
        if (string.IsNullOrWhiteSpace(contractEndpoint) || string.IsNullOrWhiteSpace(contractSecretRef))
        {
            return ProvisioningRefusal(
                "operator-contract-missing",
                "The recorded apply evidence carries no operator-contract endpoint and admin-key secret reference.",
                [
                    "Re-run the governed apply against a root that projects honua.operator-contract/v2.",
                    "Provisioning evidence produced before contract consumption cannot back a handoff."
                ],
                ["A handoff built from caller-supplied identity is not evidence about the deployed stack."]);
        }

        string callerBaseUrl = baseUrl.Trim();
        string callerSecretRef = adminKeySecretRef.Trim();
        bool endpointOverridden = callerBaseUrl.Length > 0
            && !string.Equals(callerBaseUrl.TrimEnd('/'), contractEndpoint.TrimEnd('/'), StringComparison.Ordinal);
        bool secretRefOverridden = callerSecretRef.Length > 0
            && !string.Equals(callerSecretRef, contractSecretRef, StringComparison.Ordinal);

        if (endpointOverridden || secretRefOverridden)
            return ProvisioningRefusal("runtime-handoff-evidence-mismatch", "Handoff endpoint and secret locator must exactly match the retained applied operator contract.", [], []);
        OperationResponse? handoffPolicy = AuthorizeRetainedHandoff("install-handoff", provisioningState.Environment);
        if (handoffPolicy is not null) return handoffPolicy;

        string normalizedBaseUrl = contractEndpoint;
        string normalizedSecretRef = contractSecretRef;

        if (!TryValidateBaseUrl(normalizedBaseUrl, out Uri? parsedBaseUrl, out string urlError))
        {
            return ProvisioningRefusal(
                "base-url-invalid",
                urlError,
                ["Use an absolute HTTPS URL, or HTTP only for a loopback development endpoint."],
                ["An untrusted proxy endpoint could receive the resolved admin credential at launch time."]);
        }

        if (!IsSecretReference(normalizedSecretRef))
        {
            return ProvisioningRefusal(
                "secret-ref-invalid",
                "adminKeySecretRef must be an AWS Secrets Manager ARN/URI, Azure Key Vault URI, or secret:// reference. Secret material is not accepted.",
                ["Pass the cloud secret identifier, never the admin-key value."],
                ["A literal admin key must not be persisted in the handoff files or audit journal."]);
        }

        if (runtime.RuntimeKind != "aws-ecs")
        {
            if (provisioningState.RuntimeFacts is null ||
                string.IsNullOrWhiteSpace(provisioningState.RuntimeImageDigest))
                return ProvisioningRefusal("runtime-handoff-evidence-mismatch", "Target-aware handoff requires exact applied operator endpoint/secret reference and runtime facts; overrides cannot establish installation identity.", [], []);
            try { _ = await gateway.AuthorizeRuntimeHandoffAsync(runtime, provisioningState.RuntimeFacts, "install_handoff", cancellationToken); }
            catch (Exception exception) when (exception is InvalidDataException or HttpRequestException or JsonException)
            { return ProvisioningRefusal("registered-runtime-unverified", "The current server cannot authorize the exact applied runtime resource identity.", [], []); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return ProvisioningRefusal("registered-runtime-unverified", "Current runtime authorization did not finish within its timeout; no handoff was written.", [], []); }
        }

        string proxyPackage = runtime.McpProxyPackage?.Trim() ?? string.Empty;
        string proxyIntegrity = runtime.McpProxyIntegrity?.Trim() ?? string.Empty;
        string candidateReference = runtime.CandidateReference?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(proxyPackage, "^@honua/mcp-server@[0-9]+\\.[0-9]+\\.[0-9]+(?:[-+][A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(proxyIntegrity, "^sha(256|384|512)-[A-Za-z0-9+/=]+$", RegexOptions.CultureInvariant)
            || string.IsNullOrWhiteSpace(candidateReference))
        {
            return ProvisioningRefusal(
                "proxy-pin-required",
                "The proxy package, integrity, and candidate reference must be pinned by operator configuration before handoff emission.",
                ["Set HONUA_DEVOPS_MCP_PROXY_PACKAGE, HONUA_DEVOPS_MCP_PROXY_INTEGRITY, and HONUA_DEVOPS_CANDIDATE_REFERENCE from the release manifest."],
                ["An unversioned proxy cannot produce release-grade handoff evidence."]);
        }

        string handoffDirectory;
        try
        {
            handoffDirectory = ResolveHandoffDirectory(outputDirectory, canonicalStack);
        }
        catch (InvalidOperationException exception)
        {
            return ProvisioningRefusal("handoff-path-invalid", exception.Message, [], []);
        }

        string configPath = Path.Combine(handoffDirectory, "honua-mcp-proxy.handoff.json");
        string envPath = Path.Combine(handoffDirectory, "honua.env.example");
        if (!overwrite && provisioningState.Lineage.HandoffReceiptSha256 is null && (File.Exists(configPath) || File.Exists(envPath)))
        {
            return ProvisioningRefusal(
                "handoff-exists",
                $"Handoff files already exist in `{handoffDirectory}`; nothing was overwritten.",
                ["Review the existing files, then repeat with overwrite=true if replacement is intended."],
                ["Overwriting client configuration can disconnect an existing environment."]);
        }

        Directory.CreateDirectory(handoffDirectory);
        Uri mcpUri = new(parsedBaseUrl!, "mcp");
        object contract = new
        {
            schemaVersion = "honua.mcp-proxy.handoff/v1",
            rootProvisioningOperationId,
            provisioningLineage = provisioningState.Lineage,
            candidateReference,
            // Provenance of the two identities that decide where a resolved admin
            // credential is sent. `operator-contract` means the stack said so;
            // `caller-override` means someone told us instead.
            endpointSource = endpointOverridden ? "caller-override" : "operator-contract",
            adminKeySecretRefSource = secretRefOverridden ? "caller-override" : "operator-contract",
            operatorContract = new
            {
                digest = provisioningState.OperatorContractDigest,
                status = provisioningState.OperatorContractStatus,
                endpoint = contractEndpoint,
                adminKeySecretRef = contractSecretRef
            },
            proxyArtifact = new { package = proxyPackage, integrity = proxyIntegrity },
            command = "npx",
            args = new[] { "-y", "--package", proxyPackage, "honua-mcp-proxy" },
            env = new Dictionary<string, string>
            {
                ["HONUA_BASE_URL"] = parsedBaseUrl!.AbsoluteUri.TrimEnd('/'),
                ["HONUA_MCP_REMOTE_URL"] = mcpUri.AbsoluteUri
            },
            secretRefs = new Dictionary<string, string>
            {
                ["HONUA_ADMIN_KEY"] = normalizedSecretRef
            },
            capabilityContract = new
            {
                verification = new
                {
                    method = "MCP tools/list",
                    failClosed = true
                },
                // The server has no Mcp:Profiles switch, so those environment lines
                // are not part of this contract. view=full is a tools/list parameter,
                // not server configuration: one paged call sees the configure members
                // and the analyze members. A bare tools/list would not.
                required = new object[]
                {
                    new
                    {
                        name = "operator",
                        activation = $"MCP tools/list view={SystemInstallHandoffVerifier.FullCatalogView}",
                        serverConfiguration = Array.Empty<string>(),
                        requiredToolPrefixes = Array.Empty<string>(),
                        requiredTools = OperatorHandoffRoster
                    }
                }
            }
        };
        string configBytes = JsonSerializer.Serialize(contract, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
        if (provisioningState.Lineage.HandoffReceiptSha256 is not null)
        {
            // A repeated handoff reuses its original evidence, including the pre-handoff
            // lineage embedded in it. Never recursively hash a handoff containing itself.
            try
            {
                configBytes = Encoding.UTF8.GetString(GetEvidenceStore().Read(
                    provisioningState.Lineage.EvidenceRefs!.Single(r => r.Kind == "handoff")));
                using JsonDocument retained = JsonDocument.Parse(configBytes);
                JsonElement prior = retained.RootElement;
                if (prior.GetProperty("env").GetProperty("HONUA_BASE_URL").GetString() != parsedBaseUrl!.AbsoluteUri.TrimEnd('/')
                    || prior.GetProperty("secretRefs").GetProperty("HONUA_ADMIN_KEY").GetString() != normalizedSecretRef
                    || prior.GetProperty("candidateReference").GetString() != candidateReference
                    || prior.GetProperty("proxyArtifact").GetProperty("package").GetString() != proxyPackage
                    || prior.GetProperty("proxyArtifact").GetProperty("integrity").GetString() != proxyIntegrity)
                    return ProvisioningRefusal("handoff-lineage-conflict", "This provisioning operation already has a different immutable handoff.", [], []);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or InvalidOperationException or ArgumentNullException or JsonException)
            {
                return ProvisioningRefusal("handoff-evidence-invalid", "The original handoff evidence is unavailable or corrupt.", [], []);
            }
        }
        ProvisioningEvidenceReference handoffReference = GetEvidenceStore().Put("handoff", Encoding.UTF8.GetBytes(configBytes));
        ProvisioningLineage handoffLineage = provisioningState.Lineage with
        {
            HandoffReceiptSha256 = handoffReference.Sha256,
            RootProvisioningOperationId = rootProvisioningOperationId,
            EvidenceRefs = [.. (provisioningState.Lineage.EvidenceRefs ?? []).Where(r => r.Kind != "handoff"), handoffReference]
        };

        // Validated before it is written. The handoff is the document a client will
        // resolve a live admin credential against, so it must satisfy its published
        // contract or not exist at all.
        IReadOnlyList<string> handoffErrors = ProvisioningContracts.ValidateProxyHandoff(configBytes);
        if (handoffErrors.Count > 0)
        {
            return ProvisioningRefusal(
                "handoff-contract-invalid",
                "The generated handoff does not satisfy honua-mcp-proxy-handoff.v1.schema.json: "
                    + string.Join("; ", handoffErrors.Take(8)),
                ["This is a defect in honua-devops, not in the operator's environment; report it with this status."],
                ["No handoff files were written."]);
        }

        SaveProvisioningState(provisioningState with { Lineage = handoffLineage });
        await File.WriteAllTextAsync(
            configPath,
            configBytes,
            cancellationToken);
        await File.WriteAllTextAsync(
            envPath,
            $"HONUA_BASE_URL={parsedBaseUrl.AbsoluteUri.TrimEnd('/')}" + Environment.NewLine
                + $"HONUA_DEVOPS_HONUA_API_BASE_URL={parsedBaseUrl.AbsoluteUri.TrimEnd('/')}" + Environment.NewLine
                + $"HONUA_DEVOPS_ROOT_PROVISIONING_OPERATION_ID={rootProvisioningOperationId}" + Environment.NewLine
                + $"HONUA_MCP_REMOTE_URL={mcpUri.AbsoluteUri}" + Environment.NewLine
                + $"# Resolve HONUA_ADMIN_KEY at launch from: {normalizedSecretRef}" + Environment.NewLine
                + "# HONUA_ADMIN_KEY is intentionally absent; never paste it into this file." + Environment.NewLine
                + $"# Required server capabilities: the closed operator MCP roster, probed with tools/list view={SystemInstallHandoffVerifier.FullCatalogView}." + Environment.NewLine
                + "# A bare tools/list uses the server default view \"default\" (12 tools) and would miss this roster." + Environment.NewLine
                + "# The server has no Mcp:Profiles switch, so no profile environment lines are required." + Environment.NewLine
                + "# Fail closed unless that tools/list exposes the required tools recorded in honua-mcp-proxy.handoff.json." + Environment.NewLine,
            cancellationToken);
        steps.Add(new OperationBackendStep(
            "write-install-handoff",
            configPath,
            true,
            "Wrote a secretless versioned CLI/MCP handoff.",
            "HONUA_ADMIN_KEY=<secret-reference-only>",
            MutatesState: true));

        return new OperationResponse(
            Status: "install-handoff-written",
            Summary: $"Secretless Honua CLI/MCP handoff written but not yet verified for `{canonicalStack}` at `{handoffDirectory}`.",
            Findings:
            [
                $"HONUA_BASE_URL={parsedBaseUrl.AbsoluteUri.TrimEnd('/')} (source: {(endpointOverridden ? "caller-override" : "operator-contract")}).",
                $"HONUA_ADMIN_KEY secret reference={normalizedSecretRef} (source: {(secretRefOverridden ? "caller-override" : "operator-contract")}).",
                $"Operator contract {provisioningState.OperatorContractStatus} digest {provisioningState.OperatorContractDigest}; it reports endpoint {contractEndpoint}.",
                endpointOverridden || secretRefOverridden
                    ? "WARNING: a caller argument overrode what the stack reported. The override is recorded in the handoff and the binding."
                    : "Endpoint and admin-key locator were taken from the stack's operator contract, not from caller arguments.",
                $"HONUA_MCP_REMOTE_URL={mcpUri.AbsoluteUri}",
                $"Proxy handoff: {configPath}",
                $"Proxy artifact: {proxyPackage} ({proxyIntegrity}).",
                $"Root provisioning operation: {rootProvisioningOperationId}.",
                $"Required MCP roster: the closed operator tools, verified with tools/list view={SystemInstallHandoffVerifier.FullCatalogView}.",
                "No admin-key material was read, returned, or written."
            ],
            Actions:
            [
                "Resolve the secret reference into HONUA_ADMIN_KEY only in the client process environment.",
                $"Register honua-mcp-proxy with the command/args/env contract and run a readiness plus MCP tools/list view={SystemInstallHandoffVerifier.FullCatalogView} probe.",
                "Fail the installation check if any closed operator roster tool in capabilityContract is absent.",
                "Keep the secret-store access policy scoped to the operator identity and this one secret."
            ],
            ValidationChecks:
            [
                "base URL is HTTPS or loopback HTTP",
                "admin key input is a reference rather than material",
                "proxy configuration contains HONUA_MCP_REMOTE_URL",
                $"proxy configuration names the closed operator roster and tools/list view={SystemInstallHandoffVerifier.FullCatalogView}",
                "handoff files contain no HONUA_ADMIN_KEY value"
            ],
            Risks:
            [
                "The handoff is not a health certificate; verify the deployed server and proxy after resolving the secret.",
                "A broad secret-store identity could expose unrelated credentials even though this file is secretless."
            ],
            BackendSteps: steps,
            ProvisioningLineage: handoffLineage);
    }

    [Description("Run the exact emitted proxy handoff, resolve its secret reference only into the child process, and produce a content-addressed verified provision binding.")]
    public async Task<OperationResponse> VerifyInstallHandoffAsync(
        string handoffConfigPath,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(handoffConfigPath.Trim());
        if (!File.Exists(fullPath))
        {
            return ProvisioningRefusal("handoff-config-missing", "The emitted handoff configuration does not exist.", [], []);
        }

        InstallHandoffVerificationRequest request;
        OperationResponse? entryPolicy = AuthorizeTerraformMutation("verify-install-handoff", DefaultProvisioningEnvironment);
        if (entryPolicy is not null) return entryPolicy;

        string configBytes;
        try
        {
            configBytes = await File.ReadAllTextAsync(fullPath, cancellationToken);
            using JsonDocument document = JsonDocument.Parse(configBytes);
            JsonElement root = document.RootElement;
            string ReadRequired(string name) => root.GetProperty(name).GetString()
                ?? throw new InvalidOperationException($"Handoff field `{name}` is empty.");
            string command = ReadRequired("command");
            string[] arguments = root.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Dictionary<string, string> environment = root.GetProperty("env").EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.GetString()!, StringComparer.Ordinal);
            string secretReference = root.GetProperty("secretRefs").GetProperty("HONUA_ADMIN_KEY").GetString()!;
            JsonElement proxy = root.GetProperty("proxyArtifact");
            string proxyPackage = proxy.GetProperty("package").GetString()!;
            string proxyIntegrity = proxy.GetProperty("integrity").GetString()!;
            List<string> requiredTools = [];
            foreach (JsonElement family in root.GetProperty("capabilityContract").GetProperty("required").EnumerateArray())
            {
                requiredTools.AddRange(family.GetProperty("requiredTools").EnumerateArray().Select(value => value.GetString()!));
            }
            request = new InstallHandoffVerificationRequest(
                command,
                arguments,
                environment,
                secretReference,
                environment["HONUA_BASE_URL"],
                ReadRequired("candidateReference"),
                proxyPackage,
                proxyIntegrity,
                ReadRequired("rootProvisioningOperationId"),
                requiredTools.Distinct(StringComparer.Ordinal).ToArray());
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return ProvisioningRefusal("handoff-config-invalid", Redaction.Scrub(exception.Message), [], []);
        }

        if (!string.Equals(request.ProxyPackage, runtime.McpProxyPackage, StringComparison.Ordinal)
            || !string.Equals(request.ProxyIntegrity, runtime.McpProxyIntegrity, StringComparison.Ordinal)
            || !string.Equals(request.CandidateReference, runtime.CandidateReference, StringComparison.Ordinal))
        {
            return ProvisioningRefusal(
                "handoff-pin-mismatch",
                "The handoff candidate/proxy pins do not match the current operator release configuration.",
                ["Regenerate the handoff from the current manifest pins."],
                []);
        }
        using FileStream lineageLock = await AcquireLineageLockAsync(request.ProvisioningOperationId, cancellationToken);
        if (!TryLoadProvisioningState(request.ProvisioningOperationId, out ProvisioningState? state))
        {
            return ProvisioningRefusal(
                "provisioning-evidence-missing",
                "The handoff cannot be joined to DevOps-produced apply evidence.",
                [], []);
        }

        if (state is null) return ProvisioningRefusal("provisioning-evidence-missing", "Retained apply evidence is unavailable.", [], []);

        if (!string.Equals(state!.OperatorContractSchemaVersion, OperatorContract.ExpectedSchemaVersion, StringComparison.Ordinal))
        {
            return ProvisioningRefusal(
                "operator-contract-version-unsupported",
                "The handoff's recorded apply predates the credential-free v2 operator contract.",
                ["Re-run governed provisioning and generate a new handoff before verification."],
                []);
        }
        if (runtime.RuntimeKind == "aws-eks")
        {
            if (state.OperatorContractStatus != "unqualified" ||
                !NativeEksExecutionSeal.Matches(GetEvidenceStore(), state.Lineage, state.Execution,
                    state.ExecReceiptSha256, state.OperatorContractDigest, state.RuntimeFacts,
                    state.RuntimeImageDigest, state.Endpoint, state.AdminKeySecretRef))
                return ProvisioningRefusal("native-eks-execution-unsealed",
                    "The configured EKS output lacks a matching exact-executor post-state seal.", [], []);
        }
        else if (state.OperatorContractStatus != "qualified")
            return ProvisioningRefusal("operator-contract-unqualified", "An unqualified applied operator contract cannot back verification.", [], []);

        OperationResponse? verificationPolicy = AuthorizeRetainedHandoff("verify-install-handoff", state.Environment);
        if (verificationPolicy is not null) return verificationPolicy;
        AppliedInstallHandoffAuthority appliedAuthority = new(state.Lineage.ProvisioningOperationId,
            state.OperatorContractDigest ?? string.Empty, state.Endpoint ?? string.Empty, state.AdminKeySecretRef ?? string.Empty);
        if (!appliedAuthority.Matches(request))
            return ProvisioningRefusal("runtime-handoff-evidence-mismatch", "Verification requires the exact retained applied endpoint and allowed secret locator.", [], []);

        RegisteredRuntimeAuthority? registeredAuthority = null;
        if (state.Stack != ProvisioningRuntimeProfile.Resolve(runtime.RuntimeKind).StackId)
            return ProvisioningRefusal("runtime-stack-mismatch", "Retained handoff belongs to a different runtime profile.", [], []);
        if (runtime.RuntimeKind != "aws-ecs")
        {
            if (state.RuntimeFacts is null || state.RuntimeImageDigest is null || request.BaseUrl.TrimEnd('/') != state.Endpoint?.TrimEnd('/') ||
                request.AdminKeySecretReference != state.AdminKeySecretRef)
                return ProvisioningRefusal("runtime-handoff-evidence-mismatch", "Target-aware handoff requires exact retained applied runtime and endpoint identity.", [], []);
            try { registeredAuthority = await gateway.AuthorizeRuntimeHandoffAsync(runtime, state.RuntimeFacts, "verify_install_handoff", cancellationToken); }
            catch (Exception exception) when (exception is InvalidDataException or HttpRequestException or JsonException)
            { return ProvisioningRefusal("registered-runtime-unverified", "The current server cannot authorize the exact applied runtime resource identity.", [], []); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return ProvisioningRefusal("registered-runtime-unverified", "Current runtime authorization did not finish within its timeout; no verified binding was emitted.", [], []); }
        }

        if (!_spine.TryAuthorizeLocalMutation(
                action: "verify-install-handoff",
                target: fullPath,
                idempotencyKey: $"honua-devops:verify-install-handoff:{request.ProvisioningOperationId}",
                desiredState: request.ProvisioningOperationId,
                out string auditRefusal))
        {
            return ProvisioningRefusal(
                "audit-sink-unavailable",
                $"Durable audit evidence is unavailable: {auditRefusal}. The verifier process was not started.",
                [],
                ["Repair the configured audit sink before retrying verification."]);
        }
        if (state!.Lineage.HandoffReceiptSha256 != ComputeSha256(Encoding.UTF8.GetBytes(configBytes)))
            return ProvisioningRefusal("handoff-evidence-mismatch", "The supplied handoff is not the exact DevOps-recorded handoff bytes.", [], []);
        try
        {
            GetEvidenceStore().ValidateAppliedLineage(state.Lineage);
            if (state.VerificationReceipt is not null && state.ProvisionBinding is not null)
            {
                if (runtime.RuntimeKind == "aws-eks")
                {
                    // A retry may restore an export after a lost response, but it
                    // must not hand out yesterday's binding for a replaced workload.
                    try
                    {
                        var recoveredObservation = await ObserveRuntimeAsync(state.RuntimeFacts!, registeredAuthority!,
                            request.BaseUrl, state.RuntimeImageDigest!, cancellationToken);
                        if (!MatchesRetainedEksObservation(GetEvidenceStore().Read(state.ProvisionBinding), recoveredObservation))
                            return ProvisioningRefusal("runtime-observation-changed", "The EKS workload changed after verification; the stored binding cannot be restored.", [], []);
                        var currentAuthority = await gateway.AuthorizeRuntimeHandoffAsync(runtime, state.RuntimeFacts!,
                            "verify_install_handoff", cancellationToken);
                        if (!currentAuthority.HasSameAuthorityAs(registeredAuthority))
                            return ProvisioningRefusal("registered-runtime-changed", "The registered EKS target changed before recovery; no binding was restored.", [], []);
                    }
                    catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException)
                    { return ProvisioningRefusal("runtime-observation-failed", "The native EKS workload or route changed before recovery; no binding was restored.", [], []); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    { return ProvisioningRefusal("runtime-observation-timeout", "The native EKS recovery observation timed out; no binding was restored.", [], []); }
                }
                if (!await RestoreVerificationAsync(state, Path.GetDirectoryName(fullPath)!, overwrite, cancellationToken))
                    return ProvisioningRefusal("verification-evidence-exists", "Verification evidence already exists; nothing was overwritten.", [], []);
                return VerifiedLineageResponse(state.Lineage, []);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return ProvisioningRefusal("lineage-evidence-invalid", "Retained lineage evidence is missing, substituted, or duplicated; no readiness claim is made.", [], []);
        }

        RuntimeProviderObservation? runtimeObservation = null;
        if (registeredAuthority is not null)
        {
            try
            {
                runtimeObservation = await ObserveRuntimeAsync(state.RuntimeFacts!, registeredAuthority,
                    request.BaseUrl, state.RuntimeImageDigest!, cancellationToken);
                // Recheck credential/grants/registry AFTER waiting for provider reads.
                var currentAuthority = await gateway.AuthorizeRuntimeHandoffAsync(runtime, state.RuntimeFacts!, "verify_install_handoff", cancellationToken);
                if (!currentAuthority.HasSameAuthorityAs(registeredAuthority))
                    return ProvisioningRefusal("registered-runtime-changed", "The registered runtime authority changed while installation was observed.", [], []);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException)
            { return ProvisioningRefusal("runtime-observation-failed", "The actual provider runtime, route, alias or immutable image did not match the approved target; no binding was emitted.", [], []); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return ProvisioningRefusal("runtime-observation-timeout", "The bounded provider observation did not finish; no binding was emitted.", [], []); }
        }

        request = request with
        {
            AppliedAuthority = appliedAuthority
        };
        IInstallHandoffVerifier verifier = installHandoffVerifier ?? SystemInstallHandoffVerifier.Instance;
        InstallHandoffVerificationResult verification = await verifier.VerifyAsync(request, cancellationToken);
        if (!verification.Succeeded)
        {
            return new OperationResponse(
                verification.Status,
                verification.Detail,
                ["No verified handoff receipt or provision binding was emitted."],
                ["Correct the reported health/auth/proxy/roster failure and rerun verification."],
                ["verification failed closed"],
                ["Partial verification is not installation readiness."],
                BackendSteps: verification.Steps,
                ProvisioningLineage: state!.Lineage);
        }

        if (registeredAuthority is not null)
        {
            try
            {
                // Public probes can outlive an alias or route change without any
                // registry change. Persist a fresh provider observation, not the
                // one captured before those probes started.
                runtimeObservation = await ObserveRuntimeAsync(state.RuntimeFacts!, registeredAuthority,
                    request.BaseUrl, state.RuntimeImageDigest!, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or FormatException)
            { return ProvisioningRefusal("runtime-observation-failed", "The provider runtime, route, alias or immutable image changed during public installation probes; no verified binding was emitted.", [], []); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return ProvisioningRefusal("runtime-observation-timeout", "The final provider observation did not finish within its timeout; no verified binding was emitted.", [], []); }
            try
            {
                // Public readiness/auth/MCP probes may wait or perform network retries.
                // Current principal, tenant and registered identity must still authorize
                // the exact observation immediately before a verified binding is persisted.
                var currentAuthority = await gateway.AuthorizeRuntimeHandoffAsync(runtime, state.RuntimeFacts!, "verify_install_handoff", cancellationToken);
                if (!currentAuthority.HasSameAuthorityAs(registeredAuthority))
                    return ProvisioningRefusal("registered-runtime-changed", "Current registry authority changed during public installation probes; no verified binding was emitted.", [], []);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or HttpRequestException or JsonException or InvalidOperationException)
            { return ProvisioningRefusal("registered-runtime-unverified", "Current registry authority is unavailable after public installation probes; no verified binding was emitted.", [], []); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return ProvisioningRefusal("registered-runtime-unverified", "Current registry authority could not be confirmed within its timeout after public installation probes; no verified binding was emitted.", [], []); }
        }

        string directory = Path.GetDirectoryName(fullPath)!;
        string receiptPath = Path.Combine(directory, "honua-install-verification.receipt.json");
        string bindingPath = Path.Combine(directory, ProvisionBindingFileName(state.Stack));
        if (!overwrite && (File.Exists(receiptPath) || File.Exists(bindingPath)))
        {
            return ProvisioningRefusal("verification-evidence-exists", "Verification evidence already exists; nothing was overwritten.", [], []);
        }

        string handoffSha = ComputeSha256(Encoding.UTF8.GetBytes(configBytes));
        string verificationCore = JsonSerializer.Serialize(new
        {
            schemaVersion = "honua.devops.install-handoff-verification/v1",
            provisioningOperationId = request.ProvisioningOperationId,
            handoffSha256 = handoffSha,
            candidateReference = request.CandidateReference,
            proxyPackage = request.ProxyPackage,
            proxyIntegrity = request.ProxyIntegrity,
            secretReferenceSha256 = ComputeSha256(Encoding.UTF8.GetBytes(request.AdminKeySecretReference)),
            serverIdentity = verification.ServerIdentity,
            serverEndpointIdentity = verification.ServerEndpointIdentity,
            observedTools = verification.ObservedTools,
            observedRosterSha256 = verification.ObservedRosterSha256,
            verifierOutcome = verification.Status,
            childExitCode = verification.ChildExitCode,
            childReaped = verification.ChildReaped,
            secretScanPassed = verification.SecretScanPassed,
            verifiedAtUtc = DateTimeOffset.UtcNow
        });
        string verificationSha = ComputeSha256(Encoding.UTF8.GetBytes(verificationCore));
        string verificationId = $"urn:sha256:{verificationSha}";
        string receiptBytes = JsonSerializer.Serialize(new
        {
            receiptId = verificationId,
            receiptSha256 = verificationSha,
            evidence = JsonSerializer.Deserialize<JsonElement>(verificationCore)
        }, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;

        ProvisioningEvidenceReference? runtimeObservationReference = null;
        if (runtimeObservation is not null && registeredAuthority is not null)
        {
            var combinedEvidence = JsonSerializer.Serialize(new
            {
                schemaVersion = "honua.devops.registered-runtime-observation/v1",
                registeredAuthority, provider = JsonSerializer.Deserialize<JsonElement>(runtimeObservation.EvidenceJson)
            });
            runtimeObservationReference = GetEvidenceStore().Put("runtime-observation", Encoding.UTF8.GetBytes(combinedEvidence));
        }

        ProvisioningLineage completedLineage = state!.Lineage with
        {
            HandoffReceiptSha256 = handoffSha,
            HandoffVerificationReceiptId = verificationId,
            HandoffVerificationReceiptSha256 = verificationSha,
            RootProvisioningOperationId = request.ProvisioningOperationId,
            EvidenceRefs = [.. (state.Lineage.EvidenceRefs ?? []),
                GetEvidenceStore().Put("verification-evidence", Encoding.UTF8.GetBytes(verificationCore)),
                .. (runtimeObservationReference is null ? Array.Empty<ProvisioningEvidenceReference>() : [runtimeObservationReference])]
        };
        if (state.Execution is null)
        {
            return ProvisioningRefusal(
                "iac-execution-evidence-missing",
                "The recorded apply evidence carries no honua-iac execution facts, so a binding could not name the "
                    + "state, backend and identity that produced the claim.",
                ["Re-run the governed plan and apply through the exact-plan substrate."],
                ["A binding that cannot name its state lineage is not evidence."]);
        }

        // Provenance carried forward from the handoff: a reader of the binding must be
        // able to tell whether the endpoint it names is what the stack reported.
        (string endpointSource, string secretRefSource) = ReadHandoffSources(configBytes);

        string bindingBytes = JsonSerializer.Serialize(new
        {
            schemaVersion = "honua.devops.aws-ecs-provision-binding/v1",
            lineage = completedLineage,
            endpoint = request.BaseUrl,
            endpointSource,
            adminKeySecretRefSource = secretRefSource,
            candidateReference = request.CandidateReference,
            proxyArtifact = new { package = request.ProxyPackage, integrity = request.ProxyIntegrity },
            secretReferenceSha256 = ComputeSha256(Encoding.UTF8.GetBytes(request.AdminKeySecretReference)),
            handoffSha256 = handoffSha,
            verificationReceiptId = verificationId,
            verificationReceiptSha256 = verificationSha,
            operatorContract = new
            {
                digest = state.OperatorContractDigest,
                status = state.OperatorContractStatus,
                endpoint = state.Endpoint
            },
            // Which state, under which identity, produced this claim.
            iacExecution = state.Execution,
            execReceiptSha256 = state.ExecReceiptSha256,
            execReceipt = state.ExecReceipt,
            teardownHandle = state.TeardownHandle
        }, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;

        if (runtimeObservation is not null && registeredAuthority is not null)
        {
            var binding = System.Text.Json.Nodes.JsonNode.Parse(bindingBytes)!;
            binding["schemaVersion"] = "honua.devops.provision-binding/v2";
            binding["runtime"] = JsonSerializer.SerializeToNode(new
            {
                kind = registeredAuthority.RuntimeKind, targetKind = state.RuntimeFacts!.TargetKind, backend = registeredAuthority.Backend,
                resourceIdentity = runtimeObservation.ResourceIdentity,
                observation = new { evidenceMode = "live-provider-read", observedAt = runtimeObservation.ObservedAtUtc, receiptSha256 = runtimeObservationReference!.Sha256 }
            });
            binding["serverTarget"] = JsonSerializer.SerializeToNode(new
            {
                serverTargetId = registeredAuthority.ServerTargetId, deployTargetId = registeredAuthority.DeployTargetId,
                environment = registeredAuthority.Environment, tenantId = registeredAuthority.TenantId,
                runtimeKind = registeredAuthority.RuntimeKind, backend = registeredAuthority.Backend,
                targetName = registeredAuthority.TargetName, resourceParameters = registeredAuthority.ResourceParameters,
                usesCustomProviderEndpoint = registeredAuthority.UsesCustomProviderEndpoint
            });
            if (registeredAuthority.RuntimeKind == "aws-eks")
            {
                var seal = state.Lineage.EvidenceRefs!.Single(reference => reference.Kind == "eks-execution-seal");
                binding["nativeEksExecutionSeal"] = JsonSerializer.SerializeToNode(new
                {
                    receiptSha256 = seal.Sha256,
                    stateLineageAfter = state.Execution!.State.LineageAfter,
                    stateSerialAfter = state.Execution.State.SerialAfter,
                    evidenceMode = "exact-executor-post-state"
                });
            }
            bindingBytes = binding.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
        }

        // Validated against the published contract BEFORE it is written: an evidence
        // artifact that does not satisfy its own schema must never reach the disk,
        // because everything downstream treats its presence as the claim.
        IReadOnlyList<string> bindingErrors = runtimeObservation is null
            ? ProvisioningContracts.ValidateProvisionBinding(bindingBytes)
            : ProvisioningContracts.ValidateTargetAwareProvisionBinding(bindingBytes);
        if (bindingErrors.Count > 0)
        {
            return ProvisioningRefusal(
                "provision-binding-invalid",
                "The provision binding does not satisfy honua-devops-aws-ecs-provision-binding.schema.json: "
                    + string.Join("; ", bindingErrors.Take(8)),
                ["This is a defect in honua-devops, not in the operator's environment; report it with this status."],
                ["No binding was written."]);
        }

        IReadOnlyList<string> receiptErrors = ProvisioningContracts.ValidateVerificationReceipt(receiptBytes);
        if (receiptErrors.Count > 0)
        {
            return ProvisioningRefusal(
                "verification-receipt-invalid",
                "The verification receipt does not satisfy honua-devops-install-handoff-verification.v1.schema.json: "
                    + string.Join("; ", receiptErrors.Take(8)),
                ["This is a defect in honua-devops, not in the operator's environment; report it with this status."],
                ["No verification evidence was written."]);
        }

        ProvisioningState completedState = state with
        {
            Lineage = completedLineage,
            VerificationReceipt = GetEvidenceStore().Put("verification-receipt", Encoding.UTF8.GetBytes(receiptBytes)),
            ProvisionBinding = GetEvidenceStore().Put("provision-binding", Encoding.UTF8.GetBytes(bindingBytes))
        };
        // Persist the authoritative references before writing export copies. A restart
        // after either export fails recovers the same receipt, without rerunning probes.
        SaveProvisioningState(completedState);
        if (!await RestoreVerificationAsync(completedState, directory, overwrite, cancellationToken))
            return ProvisioningRefusal("verification-evidence-exists", "Verification evidence already exists; nothing was overwritten.", [], []);

        List<OperationBackendStep> steps = [.. verification.Steps,
            new("write-handoff-verification-receipt", receiptPath, true, "content-addressed receipt written", verificationId, true),
            new("write-provision-binding", bindingPath, true, "DevOps-produced binding written", verificationSha, true)];
        return new OperationResponse(
            "install-handoff-verified",
            "The exact pinned proxy handoff passed health, auth, MCP roster, and Admin status verification.",
            [$"Verification receipt: {receiptPath}", $"Provision binding: {bindingPath}", $"Receipt id: {verificationId}"],
            ["Join this binding into the release-owned candidate receipt."],
            ["health ready", "Admin authentication", "MCP initialize", "paged required roster", "Admin status call"],
            ["This local verification is not a substitute for the disposable AWS live-cell acceptance run."],
            BackendSteps: steps,
            ProvisioningLineage: completedLineage);
    }

    /// <summary>
    /// Saved-plan lifetime. Passed to the substrate as <c>--expires-in</c> so the
    /// wrapper's <c>plan-expired</c> refusal and this process's own age check agree
    /// on one number instead of drifting apart.
    /// </summary>
    private const int SavedPlanLifetimeSeconds = 1800;

    private bool TryResolveSubstrate(out TerraformExactSubstrate? substrate, out OperationResponse? refusal)
    {
        refusal = null;
        if (TerraformExactSubstrate.TryResolve(runtime.TerraformLocalPath, out substrate, out string error))
        {
            return true;
        }

        refusal = ProvisioningRefusal(
            "iac-substrate-unavailable",
            Redaction.Scrub(error),
            [
                "Set HONUA_DEVOPS_TERRAFORM_LOCAL_PATH to a honua-iac checkout at or after honua-iac#158.",
                "The checkout must ship `scripts/terraform-exact-*.sh` and `infrastructure/terraform/contracts`."
            ],
            ["honua-devops does not execute Terraform outside the governed substrate."]);
        return false;
    }

    /// <summary>
    /// The environment contract honua-devops imposes on the wrappers. Approval
    /// enforcement is set here rather than inherited so it cannot be switched off by
    /// how the host process happened to be launched.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? SubstrateEnvironment(bool requireApproval)
        => requireApproval
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TerraformExactSubstrate.RequireApprovalVariable] = "1"
            }
            : null;

    private string ResolveTargetId(string stack, string environment)
        => string.IsNullOrWhiteSpace(runtime.DeployTargetId)
            ? $"{stack}:{environment}"
            : runtime.DeployTargetId!.Trim();

    /// <summary>
    /// Surfaces a wrapper refusal as its own typed status rather than as free text
    /// inside a generic Terraform failure.
    /// </summary>
    private static OperationResponse SubstrateRefusal(
        TerraformExactRefusal refusal,
        string action,
        IReadOnlyList<OperationBackendStep> steps)
    {
        return new OperationResponse(
            Status: refusal.Status,
            Summary: $"The honua-iac execution substrate refused the {action} before any mutation: "
                + $"REFUSED[{refusal.Reason}]. {refusal.Message}",
            Findings:
            [
                $"Refusal reason: {refusal.Reason}.",
                refusal.IsKnown
                    ? "This is a documented row of the fail-closed matrix in honua-iac `docs/devops/terraform-exact-plan-contract.md`."
                    : "This reason is not in the roster honua-devops knows; the honua-iac substrate may be newer than this build.",
                refusal.Message
            ],
            Actions:
            [
                "Correct the specific cause named by the refusal reason; do not retry unchanged.",
                "After an apply or destroy attempt, DevOps has spent its local plan claim. Create and approve a fresh plan once the cause is fixed."
            ],
            ValidationChecks: ["the substrate refused before any process mutated state"],
            Risks: ["Nothing was mutated by this call."],
            BackendSteps: steps);
    }

    private OperationResponse? AuthorizeRetainedHandoff(string action, string environment)
    {
        OperationResponse? refusal = AuthorizeTerraformMutation(action, environment);
        if (refusal is not null) return refusal;
        return runtime.AllowedEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase)
            ? null
            : ProvisioningRefusal("environment-not-allowed", "The retained apply environment is not in this operator session's environment allowlist.", [], []);
    }

    private OperationResponse? AuthorizeTerraformMutation(string action, string environment)
    {
        if (runtime.ExecutionMode != ExecutionMode.Execute)
        {
            return ProvisioningRefusal(
                "execution-mode-gated",
                $"Terraform {action} requires HONUA_DEVOPS_EXECUTION_MODE=execute.",
                ["Review a plan, then re-register the operator in execute mode if mutation is intended."],
                ["Plan mode is intentionally incapable of cloud mutation."]);
        }

        if (runtime.IsProductionEnvironment(environment))
        {
            return ProvisioningRefusal(
                "production-automation-disabled",
                "2026.1 provision_infrastructure does not automate production applies or destroys.",
                ["Use the reviewed promotion/control-repo path for production."],
                ["The cloud provisioning slice is deliberately lower-environment only."]);
        }

        if (action == "destroy")
        {
            if (runtime.ExecutionTier != ExecutionTier.BreakGlass)
            {
                return ProvisioningRefusal(
                    "break-glass-required",
                    "Terraform destroy requires execution tier break-glass.",
                    ["Escalate deliberately and retain the required post-action review evidence."],
                    ["Destroy irreversibly removes cloud resources and may remove data."]);
            }
        }
        else if (runtime.ExecutionTier is not (ExecutionTier.ExecuteLowerEnv or ExecutionTier.BreakGlass))
        {
            return ProvisioningRefusal(
                "execution-tier-gated",
                "Terraform apply requires execution tier execute-lower-env or break-glass.",
                ["Review the plan, then use execute-lower-env for a non-production cell."],
                ["Planning and proposal tiers are intentionally non-mutating."]);
        }

        if (EffectivePolicy.ApprovalMode != ApprovalMode.DirectAllowed)
        {
            return ProvisioningRefusal(
                "approval-mode-gated",
                "Terraform mutation requires HONUA_DEVOPS_APPROVAL_MODE=direct-allowed in addition to the execution tier.",
                ["Keep pr-first for ordinary sessions; create a deliberately scoped direct-allowed session for the reviewed lower-environment apply."],
                ["Changing approval mode broadens the operator's mutation authority for that process."]);
        }

        return null;
    }

    private const string DefaultProvisioningEnvironment = "dev";

    private static string DefaultNamePrefixFor(string environment) => $"honua-{environment}";

    internal static bool MatchesRetainedEksObservation(byte[] bindingBytes, RuntimeProviderObservation observed)
    {
        using var binding = JsonDocument.Parse(bindingBytes);
        return binding.RootElement.TryGetProperty("runtime", out var runtime) &&
            runtime.TryGetProperty("resourceIdentity", out var identity) &&
            JsonElement.DeepEquals(identity, observed.ResourceIdentity);
    }

    private Task<RuntimeProviderObservation> ObserveRuntimeAsync(ProvisionedRuntimeFacts facts,
        RegisteredRuntimeAuthority authority, string endpoint, string imageDigest, CancellationToken cancellationToken)
    {
        var runner = provisioningProcessRunner ?? SystemProvisioningProcessRunner.Instance;
        return facts.RuntimeKind switch
        {
            "aws-lambda" => new AwsLambdaRuntimeObservation(runner)
                .ObserveAsync(facts, endpoint, imageDigest, cancellationToken),
            "aws-eks" => new AwsEksRuntimeObservation(runner)
                .ObserveAsync(facts, authority, endpoint, imageDigest, cancellationToken),
            _ => throw new InvalidDataException("No live provider observation exists for this runtime.")
        };
    }

    private static Dictionary<string, object?> ParseProvisioningVariables(string stack, string variablesJson)
    {
        if (stack == "aws-ecs") return ParseAwsEcsSmallVariables(variablesJson);
        if (stack == "aws-eks") return ParseAwsEksVariables(variablesJson);
        if (stack != "aws-lambda") throw new InvalidOperationException("No qualified variable contract is available for this runtime.");
        if (variablesJson.Length > 16384) throw new InvalidOperationException("variablesJson exceeds the bounded Lambda plan scope.");
        using var document = ParseLambdaVariableDocument(variablesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("variablesJson must be an object.");
        var variables = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["environment"] = DefaultProvisioningEnvironment, ["lambda_alias_name"] = "live", ["redis_enabled"] = false,
            ["db_publicly_accessible"] = false, ["skip_migrations"] = true, ["image_repository_policy_mode"] = "reuse"
        };
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new InvalidOperationException("Duplicate Lambda variables are not accepted.");
            variables[property.Name] = property.Name switch
            {
                "region" or "environment" or "name_prefix" or "tags" or AwsManagedKeyCustody.InputName => ValidateVariable(property.Name, property.Value),
                "honua_image_uri" => ValidateLambdaImage(property.Value),
                "migration_image" => ValidateLambdaImage(property.Value),
                "migration_packaged_manifest_sha256" or "migration_target_locator_sha256" =>
                    ValidateString(property.Name, property.Value, new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)),
                "lambda_alias_name" => ValidateString(property.Name, property.Value, new Regex("^[A-Za-z_][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)),
                "image_repository_policy_mode" => ValidateChoice(property.Name, property.Value, "reuse"),
                "redis_enabled" or "db_publicly_accessible" => ValidateExactBoolean(property.Name, property.Value, false),
                "skip_migrations" => ValidateExactBoolean(property.Name, property.Value, true),
                "lambda_architectures" => ValidateLambdaArchitecture(property.Value),
                _ => throw new InvalidOperationException("The variable is outside the non-secret Lambda small-plan allowlist.")
            };
        }
        if (!variables.ContainsKey("region") || !variables.ContainsKey("honua_image_uri"))
            throw new InvalidOperationException("Lambda planning requires an explicit region and immutable published image URI.");
        var migrationEnabled = variables.ContainsKey("migration_image");
        if (migrationEnabled != variables.ContainsKey("migration_packaged_manifest_sha256") ||
            (!migrationEnabled && variables.ContainsKey("migration_target_locator_sha256")))
            throw new InvalidOperationException("The preview migration profile requires both an immutable image and its packaged manifest hash; a locator hash requires that profile.");
        if (migrationEnabled && !string.Equals(
                ((string)variables["migration_image"]!).Split('@')[0],
                ((string)variables["honua_image_uri"]!).Split('@')[0],
                StringComparison.Ordinal))
            throw new InvalidOperationException("The migration image must use the serving image's repository managed by the selected Lambda root.");
        if (!variables.ContainsKey("name_prefix")) variables["name_prefix"] = DefaultNamePrefixFor((string)variables["environment"]!);
        return variables;
    }

    private static Dictionary<string, object?> ParseAwsEksVariables(string variablesJson)
    {
        if (variablesJson.Length > 16384) throw new InvalidOperationException("variablesJson exceeds the bounded native EKS plan scope.");
        using var document = ParseLambdaVariableDocument(variablesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("EKS variablesJson must be an object.");
        var variables = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["environment"] = DefaultProvisioningEnvironment,
            ["workload_identity_mode"] = "pod_identity",
            ["namespace"] = "honua",
            ["deployment_name"] = "honua-server",
            ["container_name"] = "server",
            ["server_service_account_name"] = "honua-server",
            ["gp_job_service_account_name"] = "honua-gp"
        };
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new InvalidOperationException("Duplicate EKS variables are not accepted.");
            variables[property.Name] = property.Name switch
            {
                "region" => ValidateString(property.Name, property.Value,
                    new Regex("^[a-z]{2}(-gov)?-[a-z]+-[0-9]$", RegexOptions.CultureInvariant)),
                "environment" or "target_id" or "tenant_id" or "cluster_name" or "namespace" or
                    "deployment_name" or "container_name" or "server_service_account_name" or
                    "gp_job_service_account_name" => ValidateString(property.Name, property.Value,
                    new Regex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)),
                "image_reference" or "gp_job_image_reference" => ValidateLambdaImage(property.Value),
                "server_role_arn" or "gp_job_role_arn" => ValidateString(property.Name, property.Value,
                    new Regex("^arn:aws(-us-gov|-cn)?:iam::[0-9]{12}:role/[A-Za-z0-9+=,.@_/-]+$", RegexOptions.CultureInvariant)),
                "server_pod_identity_association_id" or "gp_job_pod_identity_association_id" =>
                    ValidateString(property.Name, property.Value,
                        new Regex("^a-[a-z0-9]+$", RegexOptions.CultureInvariant)),
                "workload_identity_mode" => ValidateChoice(property.Name, property.Value, "pod_identity"),
                "public_hostname" => ValidateString(property.Name, property.Value,
                    new Regex("^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$", RegexOptions.CultureInvariant)),
                "certificate_arn" => ValidateString(property.Name, property.Value,
                    new Regex("^arn:aws(-us-gov|-cn)?:acm:[a-z0-9-]+:[0-9]{12}:certificate/[0-9a-f-]+$", RegexOptions.CultureInvariant)),
                "db_connection_secret_arn" or "admin_password_secret_arn" or "master_key_secret_arn" =>
                    ValidateString(property.Name, property.Value,
                        new Regex("^arn:aws(-us-gov|-cn)?:secretsmanager:[a-z0-9-]+:[0-9]{12}:secret:[A-Za-z0-9/_+=.@-]+$",
                            RegexOptions.CultureInvariant)),
                "route53_zone_id" => ValidateString(property.Name, property.Value,
                    new Regex("^Z[A-Z0-9]+$", RegexOptions.CultureInvariant)),
                "load_balancer_controller" => ValidateChoice(property.Name, property.Value,
                    "legacy-service-controller", "aws-load-balancer-controller"),
                "artifact_capabilities" => ValidateEksArtifactCapabilities(property.Value),
                _ => throw new InvalidOperationException("The variable is outside the secretless native EKS allowlist.")
            };
        }
        foreach (var required in new[] { "region", "cluster_name", "target_id", "tenant_id", "image_reference",
                     "gp_job_image_reference", "server_role_arn", "gp_job_role_arn", "public_hostname",
                     "certificate_arn", "load_balancer_controller", "artifact_capabilities",
                     "server_pod_identity_association_id", "gp_job_pod_identity_association_id" })
            if (!variables.ContainsKey(required)) throw new InvalidOperationException("A required native EKS identity or public route variable is missing.");
        string serverRole = (string)variables["server_role_arn"]!;
        string secretAuthority = serverRole[..serverRole.IndexOf(":iam::", StringComparison.Ordinal)];
        string secretAccount = serverRole.Split(':')[4];
        string gpRole = (string)variables["gp_job_role_arn"]!;
        if (!gpRole.StartsWith($"{secretAuthority}:iam::{secretAccount}:role/", StringComparison.Ordinal))
            throw new InvalidOperationException("Native EKS server and GP workload roles must belong to the same AWS partition and account.");
        foreach (string name in new[] { "db_connection_secret_arn", "admin_password_secret_arn", "master_key_secret_arn" })
        {
            if (!variables.TryGetValue(name, out object? value)) continue;
            string expectedPrefix = $"{secretAuthority}:secretsmanager:{variables["region"]}:{secretAccount}:secret:";
            if (!((string)value!).StartsWith(expectedPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException($"The native EKS `{name}` reference must match the selected region and workload account.");
        }
        var capabilities = (Dictionary<string, object>)variables["artifact_capabilities"]!;
        if (!((string)variables["image_reference"]!).EndsWith("@" + capabilities["server_image_digest"], StringComparison.Ordinal) ||
            !((string)variables["gp_job_image_reference"]!).EndsWith("@" + capabilities["gp_job_image_digest"], StringComparison.Ordinal))
            throw new InvalidOperationException("The native EKS artifact capability digests must match the immutable image references.");
        if (string.Equals((string)variables["server_role_arn"]!, (string)variables["gp_job_role_arn"]!, StringComparison.Ordinal) ||
            string.Equals((string)variables["server_service_account_name"]!, (string)variables["gp_job_service_account_name"]!, StringComparison.Ordinal) ||
            string.Equals((string)variables["server_pod_identity_association_id"]!,
                (string)variables["gp_job_pod_identity_association_id"]!, StringComparison.Ordinal))
            throw new InvalidOperationException("The server and GP job require separate workload identities.");
        return variables;
    }

    private static Dictionary<string, object> ValidateEksArtifactCapabilities(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("EKS artifact capabilities must be an object.");
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != 3 || names.Distinct(StringComparer.Ordinal).Count() != 3 ||
            names.Any(name => name is not ("server_image_digest" or "gp_job_image_digest" or "supported_workload_identities")))
            throw new InvalidOperationException("EKS artifact capabilities must contain only the two image digests and supported workload identities.");
        string Digest(string name)
        {
            var field = value.GetProperty(name);
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } digest ||
                !Regex.IsMatch(digest, "^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant))
                throw new InvalidOperationException("EKS artifact capability digest is invalid.");
            return digest;
        }
        var supported = value.GetProperty("supported_workload_identities");
        if (supported.ValueKind != JsonValueKind.Array || supported.GetArrayLength() is < 1 or > 2 ||
            supported.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String ||
                item.GetString() is not ("pod_identity" or "irsa")) ||
            supported.EnumerateArray().Select(item => item.GetString()).Distinct(StringComparer.Ordinal).Count() != supported.GetArrayLength() ||
            !supported.EnumerateArray().Any(item => item.GetString() == "pod_identity"))
            throw new InvalidOperationException("The native EKS qualification path requires an artifact that supports EKS Pod Identity.");
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["server_image_digest"] = Digest("server_image_digest"),
            ["gp_job_image_digest"] = Digest("gp_job_image_digest"),
            ["supported_workload_identities"] = supported.EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal).ToArray()
        };
    }

    private static JsonDocument ParseLambdaVariableDocument(string variablesJson)
    {
        try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(variablesJson) ? "{}" : variablesJson, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException) { throw new InvalidOperationException("Lambda variablesJson must be a bounded valid JSON object."); }
    }

    private static string ComputeVariablesDigest(Dictionary<string, object?> variables)
        => ComputeSha256(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new SortedDictionary<string, object?>(variables, StringComparer.Ordinal))));

    private static string ValidateLambdaImage(JsonElement value)
    {
        var image = ValidateImage(value);
        if (!Regex.IsMatch(image, "^[A-Za-z0-9][A-Za-z0-9._:/-]*@sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Lambda requires a digest-pinned published image, not a tag.");
        return image;
    }

    private static string[] ValidateLambdaArchitecture(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 1 || value[0].ValueKind != JsonValueKind.String ||
            value[0].GetString() is not ("x86_64" or "arm64"))
            throw new InvalidOperationException("Lambda requires exactly one explicitly supported architecture.");
        return [value[0].GetString()!];
    }

    private static Dictionary<string, object?> ParseAwsEcsSmallVariables(string variablesJson)
    {
        Dictionary<string, object?> variables = new(StringComparer.Ordinal)
        {
            ["environment"] = DefaultProvisioningEnvironment,
            ["name_prefix"] = DefaultNamePrefixFor(DefaultProvisioningEnvironment),
            ["deployment_mode"] = "SingleInstance",
            ["desired_count"] = 1,
            ["max_capacity"] = 1,
            ["canary_enabled"] = false,
            ["alb_deletion_protection"] = false,
            ["alb_access_logs_enabled"] = false,
            ["alb_access_logs_force_destroy"] = true
        };

        string payload = string.IsNullOrWhiteSpace(variablesJson) ? "{}" : variablesJson;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"variablesJson must be a JSON object: {exception.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("variablesJson must be a JSON object.");
            }

            var seenVariables = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!seenVariables.Add(property.Name)) throw new InvalidOperationException("Duplicate ECS variables are not accepted.");
                if (SecretVariableNames.Contains(property.Name))
                {
                    throw new InvalidOperationException($"Variable `{property.Name}` is secret-shaped and must be supplied out-of-band.");
                }
                if (!AllowedAwsEcsVariables.Contains(property.Name))
                {
                    throw new InvalidOperationException($"Variable `{property.Name}` is not in the aws-ecs/small allowlist.");
                }

                variables[property.Name] = ValidateVariable(property.Name, property.Value);
            }

            // The default name prefix is derived from the SELECTED environment, not from the
            // default one. Otherwise `environment=staging` without an explicit name_prefix
            // plans staging infrastructure under the `honua-dev` names, which collides with
            // or reconciles the existing development cell — including under a break-glass
            // destroy, where it would target the wrong cell's resources.
            bool environmentSupplied = document.RootElement.TryGetProperty("environment", out _);
            bool namePrefixSupplied = document.RootElement.TryGetProperty("name_prefix", out _);
            if (environmentSupplied && !namePrefixSupplied)
            {
                variables["name_prefix"] = DefaultNamePrefixFor((string)variables["environment"]!);
            }
        }

        string domain = variables.GetValueOrDefault("domain_name") as string ?? "";
        string zone = variables.GetValueOrDefault("route53_zone_id") as string ?? "";
        string certificate = variables.GetValueOrDefault("alb_certificate_arn") as string ?? "";
        if (domain.Length > 0 && zone.Length == 0 && certificate.Length == 0)
            throw new InvalidOperationException("domain_name requires route53_zone_id for managed TLS or alb_certificate_arn for externally managed TLS and DNS.");
        if (zone.Length > 0 && domain.Length == 0)
            throw new InvalidOperationException("route53_zone_id requires domain_name.");
        if (variables.TryGetValue("subject_alternative_names", out object? names) &&
            ((string[])names!).Length > 0 && (domain.Length == 0 || zone.Length == 0))
            throw new InvalidOperationException("subject_alternative_names requires domain_name and route53_zone_id for managed TLS.");
        if (certificate.Length > 0 && variables.TryGetValue("region", out object? region) &&
            certificate.Split(':')[3] != (string)region!)
            throw new InvalidOperationException("alb_certificate_arn must be in the selected region.");
        return variables;
    }

    private static string ValidateDomain(string name, JsonElement value, bool wildcard = false)
    {
        string domain = ReadString(name, value);
        string hostname = wildcard && domain.StartsWith("*.", StringComparison.Ordinal) ? domain[2..] : domain;
        if (domain.Length > 253 || Uri.CheckHostName(hostname) != UriHostNameType.Dns ||
            !hostname.Contains('.') || hostname.EndsWith('.') ||
            hostname.Split('.').Any(label => label.Length is < 1 or > 63 ||
                label.StartsWith('-') || label.EndsWith('-') ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new InvalidOperationException($"Variable `{name}` must be a DNS hostname without a scheme, port, path or wildcard.");
        return domain.ToLowerInvariant();
    }

    private static string[] ValidateCertificateNames(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 10)
            throw new InvalidOperationException("subject_alternative_names must be an array of at most ten DNS names.");
        return value.EnumerateArray().Select(name => ValidateDomain("subject_alternative_names", name, wildcard: true)).ToArray();
    }

    private static object ValidateVariable(string name, JsonElement value)
    {
        return name switch
        {
            AwsManagedKeyCustody.InputName => AwsManagedKeyCustody.ReadInput(value),
            "region" => ValidateString(name, value, RegionPattern),
            "environment" => ValidateEnvironment(value),
            "name_prefix" => ValidateString(name, value, NamePrefixPattern),
            "honua_image" => ValidateImage(value),
            "console_image" => ValidateConsoleImage(value),
            "task_cpu_architecture" => ValidateChoice(name, value, "X86_64", "ARM64"),
            "deployment_mode" => ValidateChoice(name, value, "SingleInstance"),
            "desired_count" or "max_capacity" => ValidateExactInteger(name, value, 1),
            "domain_alias_record_enabled" or "alb_enable_http_redirect" => ValidateBoolean(name, value),
            "domain_name" => ValidateDomain(name, value),
            "route53_zone_id" => ValidateString(name, value, new Regex("^Z[A-Z0-9]{1,31}$", RegexOptions.CultureInvariant)),
            "alb_certificate_arn" => ValidateString(name, value,
                new Regex("^arn:aws(-us-gov|-cn)?:acm:[a-z0-9-]+:[0-9]{12}:certificate/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)),
            "subject_alternative_names" => ValidateCertificateNames(value),
            "db_publicly_accessible" or "canary_enabled" => ValidateExactBoolean(name, value, false),
            "enable_postgis" or "alb_deletion_protection" or "alb_access_logs_enabled" or "alb_access_logs_force_destroy" => ValidateBoolean(name, value),
            "tags" => ValidateTags(value),
            _ => throw new InvalidOperationException($"Variable `{name}` is not supported.")
        };
    }

    private static string ValidateEnvironment(JsonElement value)
    {
        string environment = ReadString("environment", value).ToLowerInvariant();
        // `it` is the release harness's disposable integration-test cell environment
        // (honua-release e2e/targets/terraform_target.py passes -var=environment=it), so the
        // governed lane can provision exactly the cell the release gate certifies.
        if (environment is not ("dev" or "staging" or "it"))
        {
            throw new InvalidOperationException("Variable `environment` must be `dev`, `staging`, or `it` for the small provisioning lane.");
        }
        return environment;
    }

    private static string ValidateConsoleImage(JsonElement value)
    {
        string image = ReadString("console_image", value);
        if (image.Length > 512 || !Regex.IsMatch(image, @"^[^\s@]+@sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Variable `console_image` must be pinned by sha256 digest.");
        return image;
    }

    private static string ValidateImage(JsonElement value)
    {
        string image = ReadString("honua_image", value);
        if (image.Length > 512 || image.Any(char.IsWhiteSpace) || image.EndsWith(":latest", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Variable `honua_image` must be a bounded immutable tag or digest and must not use `latest`.");
        }
        if (!image.Contains('@', StringComparison.Ordinal) && !image.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Variable `honua_image` must include an immutable tag or digest.");
        }
        return image;
    }

    private static string ValidateString(string name, JsonElement value, Regex pattern)
    {
        string text = ReadString(name, value);
        if (!pattern.IsMatch(text))
        {
            throw new InvalidOperationException($"Variable `{name}` has an invalid value.");
        }
        return text;
    }

    private static string ValidateChoice(string name, JsonElement value, params string[] choices)
    {
        string text = ReadString(name, value);
        string? choice = choices.FirstOrDefault(candidate => string.Equals(candidate, text, StringComparison.OrdinalIgnoreCase));
        return choice ?? throw new InvalidOperationException($"Variable `{name}` must be one of: {string.Join(", ", choices)}.");
    }

    private static int ValidateExactInteger(string name, JsonElement value, int expected)
    {
        if (!value.TryGetInt32(out int actual) || actual != expected)
        {
            throw new InvalidOperationException($"Variable `{name}` must be {expected} for size=small.");
        }
        return actual;
    }

    private static bool ValidateExactBoolean(string name, JsonElement value, bool expected)
    {
        bool actual = ValidateBoolean(name, value);
        if (actual != expected)
        {
            throw new InvalidOperationException($"Variable `{name}` must be {expected.ToString().ToLowerInvariant()} for size=small.");
        }
        return actual;
    }

    private static bool ValidateBoolean(string name, JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException($"Variable `{name}` must be a boolean.")
        };
    }

    private static Dictionary<string, string> ValidateTags(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Variable `tags` must be an object of string values.");
        }

        Dictionary<string, string> tags = new(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (tags.Count >= 32 || property.Name.Length is < 1 or > 128 || property.Value.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Variable `tags` is limited to 32 bounded string entries.");
            }
            string tagValue = property.Value.GetString() ?? string.Empty;
            if (tagValue.Length > 256 || tagValue.Any(character => char.IsControl(character)))
            {
                throw new InvalidOperationException("Variable `tags` contains an invalid value.");
            }
            tags[property.Name] = tagValue;
        }
        return tags;
    }

    private static string ReadString(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidOperationException($"Variable `{name}` must be a non-empty string.");
        }
        return value.GetString()!.Trim();
    }

    /// <summary>
    /// Recovers the endpoint/secret-reference provenance recorded in an emitted
    /// handoff. Absent fields read as <c>caller-override</c>: a handoff that does not
    /// state where its endpoint came from has not proved the stack reported it.
    /// </summary>
    private static (string EndpointSource, string SecretRefSource) ReadHandoffSources(string handoffJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(handoffJson);
            string Read(string name)
                => document.RootElement.TryGetProperty(name, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is "operator-contract" or "caller-override"
                        ? value.GetString()!
                        : "caller-override";
            return (Read("endpointSource"), Read("adminKeySecretRefSource"));
        }
        catch (JsonException)
        {
            return ("caller-override", "caller-override");
        }
    }

    private static bool HasSecretInput(string terraformRoot, string stack, IReadOnlyDictionary<string, object?> variables)
    {
        if (stack == "aws-eks" && new[] { "db_connection_secret_arn", "admin_password_secret_arn",
                "master_key_secret_arn" }.All(name => variables.ContainsKey(name)))
            return true;
        if (File.Exists(Path.Combine(terraformRoot, "terraform.tfvars")))
        {
            return true;
        }

        if (stack == "aws-eks")
            return new[] { "TF_VAR_db_connection_secret_arn", "TF_VAR_admin_password_secret_arn",
                "TF_VAR_master_key_secret_arn" }.All(name =>
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)));
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TF_VAR_honua_admin_password"));
    }

    private async Task<OperationResponse> ApplySavedPlanAsync(
        TerraformExactSubstrate substrate,
        ProvisioningStack provisioningStack,
        SavedTerraformPlan savedPlan,
        ProvisionApprovalReceipt approvalReceipt,
        string approvalReceiptJson,
        (string Action, AwsManagedKeyCustody? Custody) admission,
        CancellationToken cancellationToken)
    {
        string action = admission.Action;
        IProvisioningProcessRunner runner = provisioningProcessRunner ?? SystemProvisioningProcessRunner.Instance;
        if (savedPlan.Manifest.Stack == "aws-ecs")
        {
            try
            {
                var contract = DeployIdentityContract.Load(runtime.DeployIdentityContractPath);
                using JsonDocument reviewedVariables = JsonDocument.Parse(await File.ReadAllTextAsync(
                    Path.Combine(savedPlan.Directory, "small.auto.tfvars.json"), cancellationToken));
                if (reviewedVariables.RootElement.GetProperty("tags").GetProperty(DeployIdentityContract.DigestTag).GetString() != contract.Digest ||
                    ComputeSha256(Path.Combine(savedPlan.Directory, "deploy-identity-contract.json")) != contract.Digest ||
                    !contract.MatchesAssumedRole(savedPlan.Manifest.Metadata.AssumedRoleArn, savedPlan.Manifest.Metadata.AccountId))
                    return ProvisioningRefusal("deploy-identity-contract-mismatch", "The deployment identity contract differs from the reviewed plan; obtain a new plan and approval.", [], []);
                OperationResponse? callerRefusal = await CheckDeployCallerAsync(contract, runner, substrate.IacRoot, cancellationToken);
                if (callerRefusal is not null) return callerRefusal;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                return ProvisioningRefusal("deploy-identity-contract-required", "The reviewed deployment identity contract is unavailable or invalid; no apply was started.", [], []);
            }
        }
        List<OperationBackendStep> steps = [];
        string receiptPath = Path.Combine(savedPlan.Directory, "exec-receipt.json");
        // Retain exact approved inputs before the substrate can consume/delete its plan.
        ProvisioningEvidenceStore evidenceStore = GetEvidenceStore();
        ProvisioningEvidenceReference planReference = evidenceStore.Put("plan", await File.ReadAllBytesAsync(savedPlan.PlanFile, cancellationToken));
        ProvisioningEvidenceReference metadataReference = evidenceStore.Put("plan-metadata", await File.ReadAllBytesAsync(savedPlan.Manifest.PlanMetadataFile, cancellationToken));
        ProvisioningEvidenceReference approvalReference = evidenceStore.Put("approval", Encoding.UTF8.GetBytes(approvalReceiptJson));
        ProvisioningEvidenceReference[] deployIdentityReferences = savedPlan.Manifest.Stack == "aws-ecs"
            ? [evidenceStore.Put("deploy-identity-contract", await File.ReadAllBytesAsync(
                Path.Combine(savedPlan.Directory, "deploy-identity-contract.json"), cancellationToken))] : [];
        try
        {
            // Terraform is a process-based external mutation and has no BackendGateway
            // method to force through the reflection catalog. Bind it to the same durable
            // audit preflight before the exact wrapper is started.
            if (!_spine.TryAuthorizeLocalMutation(
                    action: action == "destroy" ? "terraform-exact-destroy" : "terraform-exact-apply",
                    target: savedPlan.Manifest.TerraformRoot,
                    idempotencyKey: TerraformRecoveryKey(savedPlan.Manifest, action),
                    desiredState: savedPlan.Manifest.PlanMetadataDigest,
                    out string auditRefusal))
            {
                return ProvisioningRefusal(
                    "audit-sink-unavailable",
                    $"Durable audit evidence is unavailable: {auditRefusal}. Terraform was not started.",
                    [],
                    ["Repair the configured audit sink before retrying the exact plan."]);
            }

            ProvisioningCleanupObligation cleanupOrigin = CreateCleanupObligation(substrate, savedPlan,
                [planReference, metadataReference, approvalReference, .. deployIdentityReferences]);

            // The apply wrapper re-derives every bound fact from the live context and
            // refuses before any mutation. It never regenerates a plan and never
            // accepts variables, so the approved artifact is the only thing consumed.
            ProvisioningProcessResult applyResult;
            try
            {
                applyResult = await runner.RunAsync(
                "bash",
                [
                    substrate.ApplyScript,
                    "--plan", savedPlan.PlanFile,
                    "--metadata", savedPlan.Manifest.PlanMetadataFile,
                    "--approved-digest", savedPlan.Manifest.PlanMetadataDigest,
                    "--action", action == "destroy" ? "destroy" : "apply",
                    "--claim-dir", cleanupOrigin.ClaimDirectory,
                    "--receipt-out", receiptPath
                ],
                substrate.IacRoot,
                TimeSpan.FromMinutes(45),
                SubstrateEnvironment(requireApproval: true),
                cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { await CaptureCleanupTerminalAsync(cleanupOrigin, receiptPath, null, false); }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                    or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception) { /* Immutable obligation remains indeterminate. */ }
                throw;
            }
            try { await CaptureCleanupTerminalAsync(cleanupOrigin, receiptPath, applyResult.ExitCode, !applyResult.TimedOut); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception) { /* Inspection refuses missing or invalid originals. */ }
            steps.Add(ToBackendStep(
                action == "destroy" ? "terraform-exact-destroy" : "terraform-exact-apply",
                savedPlan.Manifest.Stack,
                applyResult,
                mutatesState: true));

            if (!applyResult.Succeeded)
            {
                // A refusal happens BEFORE any mutation. Reporting it as an apply
                // failure would tell the operator to inspect state for partial
                // changes that cannot exist.
                if (TerraformExactRefusal.TryParse(applyResult, out TerraformExactRefusal? refusal))
                {
                    return SubstrateRefusal(refusal!, action, steps);
                }

                return TerraformFailure(
                    action == "destroy" ? "terraform-destroy-failed" : "terraform-apply-failed",
                    action == "destroy"
                        ? "The previously reviewed destroy plan failed during apply."
                        : "The previously reviewed Terraform plan failed during apply.",
                    applyResult,
                    steps);
            }

            if (!File.Exists(receiptPath))
            {
                return TerraformFailure(
                    "exec-receipt-missing",
                    "The apply wrapper exited zero but wrote no execution receipt; no provisioning evidence was recorded.",
                    new ProvisioningProcessResult(1, string.Empty, "execution receipt missing", false),
                    steps);
            }

            string receiptDocument = await File.ReadAllTextAsync(receiptPath, cancellationToken);
            if (!TerraformExecReceipt.TryRead(
                    receiptDocument,
                    await File.ReadAllTextAsync(substrate.ExecReceiptSchemaPath, cancellationToken),
                    out TerraformExecReceipt? receipt,
                    out string receiptError))
            {
                return ProvisioningRefusal(
                    "exec-receipt-invalid",
                    Redaction.Scrub(receiptError),
                    ["Update the honua-iac checkout so its wrapper and published schema agree."],
                    ["The mutation may have run; inspect Terraform state before retrying."]);
            }

            if (!receipt!.Succeeded)
            {
                return TerraformFailure(
                    action == "destroy" ? "terraform-destroy-failed" : "terraform-apply-failed",
                    $"The apply wrapper recorded a failed execution (exit {receipt.ExitStatus}). "
                        + $"Resulting state lineage {receipt.StateLineageAfter} serial {receipt.StateSerialAfter}. "
                        + "The plan is spent; produce and approve a fresh plan.",
                    new ProvisioningProcessResult(receipt.ExitStatus, applyResult.StandardOutput, applyResult.StandardError, false),
                    steps);
            }

            IReadOnlyList<string> receiptMismatches = receipt.FindPlanMismatches(savedPlan.Manifest.Metadata);
            if (receiptMismatches.Count > 0)
            {
                return new OperationResponse(
                    Status: "exec-receipt-mismatch",
                    Summary: "The execution receipt does not match the approved plan: " + string.Join(", ", receiptMismatches) + ".",
                    Findings: ["No provisioning state or install-handoff authority was recorded."],
                    Actions: ["Inspect the execution receipt and remote state before planning another mutation."],
                    ValidationChecks: ["execution receipt failed its approved-plan binding checks"],
                    Risks: ["The mutation may have run; this is an evidence failure, not a pre-execution refusal."],
                    BackendSteps: steps);
            }

            OperatorContract? operatorContract = null;
            if (action != "destroy" && provisioningStack.ProjectsOperatorContract)
            {
                (operatorContract, OperationResponse? contractRefusal) = await ReadOperatorContractAsync(
                    runner,
                    substrate,
                    savedPlan.Manifest.TerraformRoot,
                    steps,
                    savedPlan.Manifest.Environment,
                    cancellationToken);
                if (contractRefusal is not null)
                {
                    return contractRefusal;
                }
                OperationResponse? bindingRefusal = ValidateAppliedOperatorContract(operatorContract!,
                    (admission.Custody, receipt.OutputContractDigest), steps);
                if (bindingRefusal is not null)
                {
                    return bindingRefusal;
                }
            }

            string receiptSha = ComputeSha256(Encoding.UTF8.GetBytes(receiptDocument));
            IacExecutionEvidence execution = new(
                PlanMetadataDigest: receipt.PlanMetadataDigest,
                SavedPlanSha256: receipt.SavedPlanSha256,
                TerraformRoot: savedPlan.Manifest.TerraformRootName,
                IacRevision: savedPlan.Manifest.Metadata.IacRevision,
                IacTreeDigest: savedPlan.Manifest.Metadata.IacTreeDigest,
                TerraformVersion: savedPlan.Manifest.Metadata.TerraformVersion,
                ProviderLockDigest: savedPlan.Manifest.Metadata.ProviderLockDigest,
                InputDigest: savedPlan.Manifest.Metadata.InputDigest,
                Backend: new IacBackendIdentity(
                    receipt.BackendConfigDigest,
                    receipt.BackendKind,
                    savedPlan.Manifest.Metadata.BackendIsRemote,
                    receipt.Workspace,
                    receipt.ObjectKey,
                    savedPlan.Manifest.Metadata.BackendRegion),
                ExecutionIdentity: new IacExecutionIdentity(
                    receipt.AssumedRoleArn,
                    receipt.RoleId,
                    receipt.AccountId,
                    receipt.Partition ?? savedPlan.Manifest.Metadata.Partition,
                    savedPlan.Manifest.Metadata.Issuer,
                    receipt.CredentialKind),
                State: new IacStateLineage(
                    receipt.StateLineageBefore,
                    receipt.StateSerialBefore,
                    receipt.StateLineageAfter,
                    receipt.StateSerialAfter),
                OperatorContractDigest: operatorContract?.ContractDigest ?? receipt.OutputContractDigest,
                EvidenceMode: savedPlan.Manifest.Metadata.EvidenceMode,
                ReleaseQualified: savedPlan.Manifest.Metadata.ReleaseQualified);

            ProvisioningLineage lineage = new(
                savedPlan.Manifest.ProvisioningOperationId,
                PlanSha256: savedPlan.Manifest.PlanSha256,
                PlanMetadataDigest: receipt.PlanMetadataDigest,
                ApprovalReceiptId: approvalReceipt.ApprovalReceiptId,
                ApprovalReceiptSha256: approvalReference.Sha256,
                ApplyAuditEventId: Guid.NewGuid().ToString("n"),
                // Content-addresses the execution-receipt bytes carried verbatim in the
                // provisioning state and echoed into the binding, so a holder can
                // actually resolve and re-hash what this reference names.
                ActuatorReceiptReference: $"urn:sha256:{receiptSha}",
                EvidenceRefs: [planReference, metadataReference, approvalReference, .. deployIdentityReferences,
                    evidenceStore.Put("apply", Encoding.UTF8.GetBytes(receiptDocument)),
                    .. (savedPlan.Manifest.Recovery is null ? Array.Empty<ProvisioningEvidenceReference>() : new[] { savedPlan.Manifest.Recovery })]);

            if (runtime.RuntimeKind == "aws-eks" && operatorContract is { RuntimeFacts: not null, ImageDigest: not null })
            {
                // The configured Terraform projection cannot know its own final
                // state serial. Only the exact executor's post-apply receipt can
                // seal it. This evidence still needs live provider/public probes.
                var seal = NativeEksExecutionSeal.Build(lineage, execution, receiptSha,
                    operatorContract.ContractDigest, operatorContract.RuntimeFacts,
                    operatorContract.ImageDigest, operatorContract.Endpoint, operatorContract.AdminKeySecretRef);
                if (seal is not null)
                    lineage = lineage with { EvidenceRefs = [.. lineage.EvidenceRefs!,
                        evidenceStore.Put("eks-execution-seal", Encoding.UTF8.GetBytes(seal))] };
            }

            SaveProvisioningState(new ProvisioningState(
                lineage,
                savedPlan.Manifest.Stack,
                savedPlan.Manifest.Environment,
                action,
                DateTimeOffset.UtcNow,
                TeardownHandle: TeardownHandle.FromReceipt(receipt, savedPlan.Manifest.Metadata.BackendRegion),
                Execution: execution,
                ExecReceiptSha256: receiptSha,
                ExecReceipt: JsonSerializer.Deserialize<JsonElement>(receiptDocument),
                Endpoint: operatorContract?.Endpoint,
                AdminKeySecretRef: operatorContract?.AdminKeySecretRef,
                OperatorContractDigest: operatorContract?.ContractDigest,
                OperatorContractStatus: operatorContract?.Status,
                OperatorContractSchemaVersion: operatorContract?.SchemaVersion,
                RuntimeFacts: operatorContract?.RuntimeFacts,
                RuntimeImageDigest: operatorContract?.ImageDigest,
                VariablesDigest: savedPlan.Manifest.VariablesDigest, Recovery: savedPlan.Manifest.Recovery));

            return new OperationResponse(
                Status: action == "destroy" ? "infrastructure-destroyed" : "infrastructure-provisioned",
                Summary: action == "destroy"
                    ? $"Break-glass destroy completed for `{savedPlan.Manifest.Stack}` in `{savedPlan.Manifest.Environment}` using reviewed plan `{savedPlan.Manifest.Token}`: {savedPlan.Manifest.PlanSummary}"
                    : $"Infrastructure apply completed for `{savedPlan.Manifest.Stack}` size `{savedPlan.Manifest.Size}` in `{savedPlan.Manifest.Environment}` using reviewed plan `{savedPlan.Manifest.Token}`: {savedPlan.Manifest.PlanSummary}",
                Findings:
                [
                    "The exact approved saved plan was consumed by `scripts/terraform-exact-apply.sh`; no plan was regenerated after approval.",
                    $"Trusted issuer `{approvalReceipt.Issuer}` approved receipt `{approvalReceipt.ApprovalReceiptId}` for plan_metadata_digest {receipt.PlanMetadataDigest}.",
                    ApprovalSigningModes.IsEvidentiary(approvalReceipt.SigningMode)
                        ? $"Approval signing mode `{approvalReceipt.SigningMode}`: the verifying principal holds kms:VerifyMac only and could not have produced this receipt, so it is admissible as approval evidence."
                        : $"NON-EVIDENTIARY approval: signing mode `{approvalReceipt.SigningMode}` keeps the symmetric key in this verifier, so this receipt could have been produced by the party that accepted it. Do not cite it as approval evidence; certification requires `{ApprovalSigningModes.KmsMac}`.",
                    "The substrate re-derived the backend, account, role, inputs, source and state before the mutation and did not refuse.",
                    $"Backend {receipt.BackendKind} workspace `{receipt.Workspace}` object key {receipt.ObjectKey ?? "(none)"} backend_config_digest {receipt.BackendConfigDigest}.",
                    $"State moved from lineage {receipt.StateLineageBefore} serial {receipt.StateSerialBefore} to lineage {receipt.StateLineageAfter} serial {receipt.StateSerialAfter}.",
                    $"Execution identity: {receipt.AssumedRoleArn} in account {receipt.AccountId} ({receipt.CredentialKind}).",
                    $"Execution receipt: urn:sha256:{receiptSha}.",
                    operatorContract is null
                        ? "No operator contract was read for this action."
                        : $"Operator contract {operatorContract.Status}, digest {operatorContract.ContractDigest}, endpoint {operatorContract.Endpoint}.",
                    runtime.RuntimeKind == "aws-eks"
                        ? lineage.EvidenceRefs!.Any(reference => reference.Kind == "eks-execution-seal")
                            ? "The configured EKS contract was joined to the exact executor's observed post-state receipt; live provider and public probes remain required."
                            : "The native workload apply has no release-qualified post-state seal and cannot authorize install_handoff."
                        : "Operator contract qualification gate evaluated.",
                    action == "destroy"
                        ? "Destroy ran only at break-glass tier after its exact elicitation challenge."
                        : "Apply ran only in a non-production environment after its exact elicitation challenge."
                ],
                Actions: action == "destroy"
                    ? ["Complete the required break-glass post-action review and retain the audit operation id."]
                    :
                    [
                        "Run readiness and smoke checks before install_handoff.",
                        runtime.RuntimeKind == "aws-eks"
                            ? $"Call install_handoff with provisioningOperationId={savedPlan.Manifest.ProvisioningOperationId} only if this apply emitted an EKS execution seal; endpoint and secret reference come from the configured contract."
                            : $"Call install_handoff with provisioningOperationId={savedPlan.Manifest.ProvisioningOperationId}; the endpoint and admin-key secret reference come from the operator contract and need not be supplied.",
                        "Retain the state lineage/serial, backend config digest and execution role identity as deployment evidence."
                    ],
                ValidationChecks:
                [
                    "reviewed saved plan was unexpired and hash-valid",
                    "saved-plan token was atomically claimed exactly once",
                    "the exact-plan substrate accepted the approval digest and executed the saved plan",
                    "execution receipt validated against terraform-exec-receipt.v1.schema.json",
                    operatorContract is null
                        ? "operator contract not applicable to this action"
                        : "operator contract validated against operator-contract.v2.schema.json"
                ],
                Risks:
                [
                    "Cloud readiness is not implied by a successful Terraform apply; run the service smoke contract.",
                    savedPlan.Manifest.Metadata.ReleaseQualified
                        ? "Losing or exposing Terraform state can prevent safe reconciliation and disclose sensitive metadata."
                        : "This execution was not release-qualified and must not be presented as release evidence."
                ],
                BackendSteps: steps,
                ProvisioningLineage: lineage) { AuditEventId = lineage.ApplyAuditEventId!,
                    ProvisioningRecovery = savedPlan.Manifest.Recovery is null ? null : RecoveryProjection(savedPlan.Manifest.Recovery) };
        }
        finally
        {
            // Keep the claimed plan and its execution receipt through the audit
            // acknowledgement window. If the host loses the audit sink after Terraform
            // acknowledges the mutation, a restarted host must still be able to identify
            // the original plan and refuse a second apply. The hourly cleanup sweep removes
            // expired protected plans.
        }
    }

    private static OperationResponse? ValidateAppliedOperatorContract(
        OperatorContract contract,
        (AwsManagedKeyCustody? Custody, string? OutputDigest) expected,
        List<OperationBackendStep> steps)
    {
        if (contract.KeyCustody != expected.Custody)
        {
            return new OperationResponse(
                Status: "operator-contract-custody-mismatch",
                Summary: "Terraform outputs do not report the exact managed key custody from the reviewed plan.",
                Findings: ["No provisioning state or install-handoff authority was recorded."],
                Actions: ["Inspect the current Terraform outputs and the approved plan."],
                ValidationChecks: ["operator contract failed managed key custody binding"],
                Risks: ["The mutation ran, but the subsequently read outputs cannot establish its handoff identity."],
                BackendSteps: steps);
        }
        if (!string.Equals(contract.ContractDigest, expected.OutputDigest, StringComparison.Ordinal))
        {
            return new OperationResponse(
                Status: "operator-contract-receipt-mismatch",
                Summary: "The current operator contract does not match the contract recorded by the approved execution.",
                Findings: ["No provisioning state or install-handoff authority was recorded."],
                Actions: ["Inspect remote state for an intervening deployment before producing a new plan."],
                ValidationChecks: ["operator contract failed its execution-receipt digest check"],
                Risks: ["The mutation ran, but the subsequently read outputs cannot establish its handoff identity."],
                BackendSteps: steps);
        }

        return null;
    }

    /// <summary>
    /// Reads the <c>honua.operator-contract/v2</c> projection from the applied stack.
    /// </summary>
    /// <remarks>
    /// <c>terraform output</c> is a read-only projection of state and has no wrapper
    /// in the substrate, so it is invoked directly. Nothing is scraped: the three
    /// structured outputs are parsed and validated against honua-iac's own schema.
    /// </remarks>
    private async Task<(OperatorContract? Contract, OperationResponse? Refusal)> ReadOperatorContractAsync(
        IProvisioningProcessRunner runner,
        TerraformExactSubstrate substrate,
        string terraformRoot,
        List<OperationBackendStep> steps,
        string expectedEnvironment,
        CancellationToken cancellationToken)
    {
        ProvisioningProcessResult outputResult = await runner.RunAsync(
            "terraform",
            ["output", "-json"],
            terraformRoot,
            TimeSpan.FromMinutes(2),
            environment: null,
            cancellationToken);
        steps.Add(ToBackendStep("terraform-output", "operator-contract", outputResult, mutatesState: false));
        if (!outputResult.Succeeded)
        {
            return (null, TerraformFailure(
                "operator-contract-unavailable",
                "The stack outputs could not be read, so no operator contract could be consumed.",
                outputResult,
                steps));
        }

        string schemaJson;
        try
        {
            schemaJson = await File.ReadAllTextAsync(substrate.OperatorContractSchemaPath, cancellationToken);
        }
        catch (IOException exception)
        {
            return (null, ProvisioningRefusal(
                "operator-contract-schema-missing",
                Redaction.Scrub(exception.Message),
                ["Use a honua-iac checkout that ships `infrastructure/terraform/contracts/operator-contract.v2.schema.json`."],
                ["An unvalidated contract is not a contract."]));
        }

        if (!OperatorContract.TryRead(outputResult.StandardOutput, schemaJson, out OperatorContract? contract, out string contractError))
        {
            return (null, ProvisioningRefusal(
                "operator-contract-invalid",
                Redaction.Scrub(contractError),
                ["Update honua-iac so the stack projects a valid honua.operator-contract/v2."],
                ["The endpoint and admin-key locator must come from the stack, not from a caller."]));
        }

        if (runtime.RuntimeKind != "aws-ecs")
        {
            var profile = ProvisioningRuntimeProfile.Resolve(runtime.RuntimeKind);
            if (!OperatorContract.TryReadForRuntime(outputResult.StandardOutput, schemaJson, profile,
                    runtime.DeployTargetId!, expectedEnvironment, out contract, out _) ||
                !ProvisionedRuntimeFacts.TryReadOutputs(outputResult.StandardOutput, profile, runtime.DeployTargetId!,
                    expectedEnvironment, out var runtimeFacts, out _) ||
                runtimeFacts!.AccountId != contract!.AccountId || runtimeFacts.Region != contract.Region || runtimeFacts.Partition != contract.Partition ||
                profile.RuntimeKind == "aws-eks" && (runtimeFacts.ResourceIdentity.GetProperty("adminPasswordSecretArn").GetString() != contract.AdminKeySecretRef ||
                    contract.ImageDigest is null || !contract.ImageDigest.StartsWith("sha256:", StringComparison.Ordinal)))
                return (null, ProvisioningRefusal("runtime-contract-invalid", "The same applied output must carry matching target-specific operator and runtime identities for the host-authorized target.", [], []));
            contract = contract with { RuntimeFacts = runtimeFacts };
        }

        // The contract itself states that certified consumers must reject an
        // unqualified contract, so this is a gate rather than an annotation.
        if (!contract!.IsQualified && runtime.RuntimeKind != "aws-eks")
        {
            return (null, ProvisioningRefusal(
                "operator-contract-unqualified",
                $"The stack reports operator contract status `{contract.Status}`; it is missing immutable pins required for release use.",
                ["Deploy a digest-pinned image and supply the release candidate/manifest identity, then re-apply."],
                ["An unqualified contract describes a disposable development plan and cannot back a release claim."]));
        }

        return (contract, null);
    }

    private static string CreatePlanDirectory(out string token, string? reservedToken = null)
    {
        token = reservedToken ?? Guid.NewGuid().ToString("n");
        string root = GetSavedPlanRoot();
        Directory.CreateDirectory(root);
        ProtectDirectory(root);
        string directory = Path.Combine(root, token);
        Directory.CreateDirectory(directory);
        ProtectDirectory(directory);
        return directory;
    }

    private static string GetSavedPlanRoot()
        => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "honua-devops-terraform-plans"));

    internal static string SavedPlanRootForHostEvidence() => GetSavedPlanRoot();

    private static string GetProvisioningStateRoot()
        => Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "honua-devops",
            "provisioning"));

    private static ProvisioningEvidenceStore GetEvidenceStore()
        => new(Path.Combine(GetProvisioningStateRoot(), "evidence"));

    private static string GetProvisioningStatePath(string provisioningOperationId)
        => Path.Combine(
            GetProvisioningStateRoot(),
            ComputeSha256(Encoding.UTF8.GetBytes(provisioningOperationId)) + ".json");

    private static void SaveProvisioningState(ProvisioningState state)
    {
        string root = GetProvisioningStateRoot();
        Directory.CreateDirectory(root);
        ProtectDirectory(root);
        string destination = GetProvisioningStatePath(state.Lineage.ProvisioningOperationId);
        WriteEvidenceCopyAsync(destination, JsonSerializer.SerializeToUtf8Bytes(state), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    private static bool TryLoadProvisioningState(string provisioningOperationId, out ProvisioningState? state)
    {
        state = null;
        try
        {
            string path = GetProvisioningStatePath(provisioningOperationId);
            if (!File.Exists(path)) return false;
            state = JsonSerializer.Deserialize<ProvisioningState>(File.ReadAllText(path));
            return state is not null
                && string.Equals(state.Lineage.ProvisioningOperationId, provisioningOperationId, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void SavePlanManifest(string directory, SavedTerraformPlanManifest manifest)
    {
        string path = Path.Combine(directory, "manifest.json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        ProtectSavedPlan(path);
    }

    private bool TryLoadSavedPlan(
        string confirmation,
        string action,
        string stack,
        string size,
        string environment,
        string terraformRoot,
        string approvalReceiptJson,
        out SavedTerraformPlan? savedPlan,
        out ProvisionApprovalReceipt? approvalReceipt,
        out string error)
    {
        savedPlan = null;
        approvalReceipt = null;
        string prefix = $"{action}:{stack}:{environment}:";
        error = $"A reviewed saved plan is required. Expected confirmation prefix `{prefix}` followed by the token returned by the planning call.";
        string normalized = confirmation.Trim();
        if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string token = normalized[prefix.Length..];
        if (!IsPlanToken(token))
        {
            error = "The saved-plan token is malformed.";
            return false;
        }

        string directory = Path.Combine(GetSavedPlanRoot(), token);
        string manifestPath = Path.Combine(directory, "manifest.json");
        string planFile = Path.Combine(directory, "honua.tfplan");
        if (!File.Exists(manifestPath) || !File.Exists(planFile))
        {
            error = "The saved plan does not exist or has already been consumed.";
            return false;
        }

        SavedTerraformPlanManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<SavedTerraformPlanManifest>(File.ReadAllText(manifestPath));
        }
        catch (JsonException)
        {
            error = "The saved-plan manifest is invalid.";
            return false;
        }

        if (manifest is null
            || !string.Equals(manifest.Token, token, StringComparison.Ordinal)
            || !string.Equals(manifest.Stack, stack, StringComparison.Ordinal)
            || !string.Equals(manifest.Size, size, StringComparison.Ordinal)
            || !string.Equals(manifest.Environment, environment, StringComparison.Ordinal)
            || !string.Equals(Path.GetFullPath(manifest.TerraformRoot), Path.GetFullPath(terraformRoot), StringComparison.OrdinalIgnoreCase)
            || manifest.DestroyPlan != (action == "destroy"))
        {
            error = "The saved plan does not match the requested stack, size, environment, root, or action.";
            return false;
        }

        if (_spine.RecoveryStore.HasPending(TerraformRecoveryKey(manifest, action)))
        {
            error = "The original Terraform mutation is indeterminate/reconciliation-required; recover the recorded operation before retrying. No second mutation will be started.";
            return false;
        }

        TimeSpan age = DateTimeOffset.UtcNow - manifest.CreatedAtUtc;
        if (age < TimeSpan.FromMinutes(-5) || age > TimeSpan.FromMinutes(30))
        {
            DeletePlanDirectory(directory);
            error = "The saved plan expired; create and review a new plan.";
            return false;
        }

        string actualHash;
        try
        {
            actualHash = ComputeSha256(planFile);
        }
        catch (IOException)
        {
            error = "The saved plan could not be read for integrity verification.";
            return false;
        }
        if (!string.Equals(actualHash, manifest.PlanSha256, StringComparison.OrdinalIgnoreCase))
        {
            DeletePlanDirectory(directory);
            error = "The saved plan failed integrity verification and was deleted.";
            return false;
        }

        if (!TryValidateApprovalReceipt(
                approvalReceiptJson,
                manifest,
                action,
                out approvalReceipt,
                out error))
        {
            return false;
        }

        if (!_spine.TryAuthorizeLocalMutation(
                action: action == "destroy" ? "terraform-exact-destroy" : "terraform-exact-apply",
                target: manifest.TerraformRoot,
                idempotencyKey: TerraformRecoveryKey(manifest, action),
                desiredState: manifest.PlanMetadataDigest,
                out string auditRefusal))
        {
            error = $"audit-sink-unavailable: Durable audit evidence is unavailable: {auditRefusal}. Terraform was not started.";
            return false;
        }

        string claimPath = Path.Combine(directory, "apply.claim");
        try
        {
            using FileStream claim = new(
                claimPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
            ProtectSavedPlan(claimPath);
        }
        catch (IOException)
        {
            error = "The saved plan has already been claimed for apply or is currently being consumed. Create and review a new plan.";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            error = "The saved plan could not be claimed safely; apply is blocked.";
            return false;
        }

        savedPlan = new SavedTerraformPlan(manifest, planFile, directory);
        return true;
    }

    private bool TryValidateApprovalReceipt(
        string receiptJson,
        SavedTerraformPlanManifest manifest,
        string action,
        out ProvisionApprovalReceipt? receipt,
        out string error)
    {
        receipt = null;
        error = "A signed honua.devops.provision-approval/v1 receipt from a trusted issuer is required.";
        if (string.IsNullOrWhiteSpace(receiptJson))
        {
            return false;
        }
        // Check the receipt against the published schema before anything else, the same
        // way every other contract document in this agent is validated. The hand-rolled
        // checks below still run; this closes the gap where a receipt could satisfy them
        // while violating the contract honua-release issues against.
        IReadOnlyList<string> schemaFindings = ProvisioningContracts.ValidateProvisionApproval(receiptJson);
        if (schemaFindings.Count > 0)
        {
            error = $"The provision approval receipt does not satisfy honua.devops.provision-approval/v1: {string.Join("; ", schemaFindings)}";
            return false;
        }
        try
        {
            receipt = JsonSerializer.Deserialize<ProvisionApprovalReceipt>(receiptJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            error = "The provision approval receipt is malformed.";
            return false;
        }
        if (receipt is null
            || receipt.SchemaVersion != "honua.devops.provision-approval/v1"
            || string.IsNullOrWhiteSpace(receipt.ApprovalReceiptId)
            || receipt.ApprovalReceiptId.Length > 200
            || receipt.Decision != "approved"
            || receipt.ProvisioningOperationId != manifest.ProvisioningOperationId
            || !string.Equals(receipt.PlanSha256, manifest.PlanSha256, StringComparison.OrdinalIgnoreCase)
            // The substrate gates on the plan metadata digest, so the approval must
            // bind it. Approving only the .tfplan hash would leave the backend,
            // account, role, inputs and prior state unapproved.
            || !string.Equals(receipt.PlanMetadataDigest, manifest.PlanMetadataDigest, StringComparison.OrdinalIgnoreCase)
            || receipt.Action != action
            || receipt.Stack != manifest.Stack
            || receipt.Environment != manifest.Environment
            || receipt.RecoveryContextSha256 != manifest.Recovery?.Sha256)
        {
            error = "The approval receipt does not approve this exact operation, plan metadata digest, plan, action, stack, and environment.";
            return false;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (receipt.IssuedAtUtc > now.AddMinutes(5) || receipt.ExpiresAtUtc <= now || receipt.ExpiresAtUtc > receipt.IssuedAtUtc.AddHours(1))
        {
            error = "The approval receipt is expired, not yet valid, or exceeds the one-hour validity ceiling.";
            return false;
        }
        // The signing mode has to be declared, known, and the one this verifier is
        // configured for. Accepting a receipt whose mode we did not expect would let an
        // issuer choose the weaker primitive on the verifier's behalf.
        IApprovalSignatureProvider signatureProvider = ApprovalSignatureProvider;
        if (string.IsNullOrWhiteSpace(receipt.SigningMode) || !ApprovalSigningModes.IsKnown(receipt.SigningMode))
        {
            error = "The approval receipt does not declare a known signing mode.";
            return false;
        }
        if (!string.Equals(receipt.SigningMode, signatureProvider.SigningMode, StringComparison.Ordinal))
        {
            error = $"The approval receipt was signed in `{receipt.SigningMode}` mode but this verifier is configured for `{signatureProvider.SigningMode}`.";
            return false;
        }
        // The issuer refuses to mint this, and the verifier refuses to accept it: a
        // receipt its own verifier could have forged authorizes nothing outside dev.
        if (string.Equals(receipt.SigningMode, ApprovalSigningModes.LocalHmacDev, StringComparison.Ordinal)
            && !string.Equals(manifest.Environment, ApprovalReceiptIssuer.LocalHmacDevEnvironment, StringComparison.Ordinal))
        {
            error = $"`{ApprovalSigningModes.LocalHmacDev}` approval receipts are refused outside environment `{ApprovalReceiptIssuer.LocalHmacDevEnvironment}` (plan environment `{manifest.Environment}`); configure `{ApprovalSigningModes.KmsMac}`.";
            return false;
        }
        string? expectedKeyId = signatureProvider.ResolveKeyId(receipt.Issuer);
        if (expectedKeyId is null)
        {
            error = $"Approval issuer `{receipt.Issuer}` is not in the configured trusted-issuer allowlist.";
            return false;
        }
        if (!string.Equals(receipt.KeyId, expectedKeyId, StringComparison.Ordinal))
        {
            error = "The approval receipt key id does not match the trusted issuer key.";
            return false;
        }
        string canonical = CanonicalApprovalPayload(receipt);

        // Sync-over-async at exactly one boundary. This host has no SynchronizationContext
        // (console + MCP stdio), so there is no deadlock hazard, and this runs once per
        // apply immediately before a multi-minute terraform run. The provider stays async
        // because the KMS adapter is.
        ApprovalVerificationResult verification = signatureProvider
            .VerifyAsync(receipt.Issuer, canonical, receipt.Signature)
            .GetAwaiter()
            .GetResult();
        if (!verification.Verified)
        {
            error = verification.Detail;
            return false;
        }
        return true;
    }

    /// <summary>
    /// The exact bytes an issuer signs. Every field that changes what the receipt
    /// authorizes is covered, including the signing mode itself.
    /// </summary>
    private static string CanonicalApprovalPayload(ProvisionApprovalReceipt receipt)
        => ApprovalReceiptCanonicalization.Payload(
            receipt.SchemaVersion,
            receipt.ApprovalReceiptId,
            receipt.Issuer,
            receipt.KeyId,
            receipt.ProvisioningOperationId,
            receipt.PlanSha256,
            receipt.PlanMetadataDigest,
            receipt.Action,
            receipt.Stack,
            receipt.Environment,
            receipt.Decision,
            receipt.IssuedAtUtc,
            receipt.ExpiresAtUtc,
            receipt.SigningMode,
            receipt.RecoveryContextSha256);

    private static void CleanupExpiredSavedPlans()
    {
        string root = GetSavedPlanRoot();
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            string token = Path.GetFileName(directory);
            if (!IsPlanToken(token))
            {
                continue;
            }

            try
            {
                if (DateTimeOffset.UtcNow - Directory.GetCreationTimeUtc(directory) > TimeSpan.FromHours(1))
                {
                    DeletePlanDirectory(directory);
                }
            }
            catch (IOException)
            {
                // Another process may be consuming the saved plan.
            }
            catch (UnauthorizedAccessException)
            {
                // Fail closed later if this plan token is requested.
            }
        }
    }

    private static void DeletePlanDirectory(string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(directory);
            string rootPrefix = GetSavedPlanRoot().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && IsPlanToken(Path.GetFileName(fullPath)))
            {
                Directory.Delete(fullPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup; the one-hour expiry sweep retries later.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup; the one-hour expiry sweep retries later.
        }
    }

    private static bool IsPlanToken(string token)
        => token.Length == 32 && token.All(character => char.IsAsciiHexDigit(character));

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string ComputeSha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void ProtectDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void ProtectSavedPlan(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private sealed record SavedTerraformPlanManifest(
        string Token,
        string ProvisioningOperationId,
        string Stack,
        string Size,
        string Environment,
        string TerraformRoot,
        DateTimeOffset CreatedAtUtc,
        bool DestroyPlan,
        string PlanSummary,
        string PlanSha256,
        string TerraformRootName,
        string PlanMetadataFile,
        /// <summary>
        /// The substrate's own plan-binding document, carried whole so the apply path
        /// re-reads exactly what the plan path validated rather than a re-derivation
        /// of it.
        /// </summary>
        ExactPlanMetadata Metadata,
        string? VariablesDigest = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ProvisioningEvidenceReference? Recovery = null)
    {
        internal string PlanMetadataDigest => Metadata.PlanMetadataDigest;
    }

    private sealed record ProvisionApprovalReceipt(
        string SchemaVersion,
        string ApprovalReceiptId,
        string Issuer,
        string KeyId,
        string ProvisioningOperationId,
        string PlanSha256,
        /// <summary>
        /// The honua-iac exact-plan metadata digest this approval authorizes. It is
        /// what <c>terraform-exact-apply.sh</c> checks, so an approval that omitted it
        /// could not gate the mutation the substrate actually performs.
        /// </summary>
        string PlanMetadataDigest,
        string Action,
        string Stack,
        string Environment,
        string Decision,
        /// <summary>
        /// How the signature was produced (honua-devops#175). It is covered by the
        /// signature itself, so an attacker cannot downgrade a <c>kms-mac</c> receipt to
        /// <c>local-hmac-dev</c> without invalidating it. A receipt that omits this field
        /// is refused: the verifier will not guess how a signature was made.
        /// </summary>
        string SigningMode,
        DateTimeOffset IssuedAtUtc,
        DateTimeOffset ExpiresAtUtc,
        string Signature,
        string? RecoveryContextSha256 = null);

    private sealed record SavedTerraformPlan(
        SavedTerraformPlanManifest Manifest,
        string PlanFile,
        string Directory);

    private sealed record ProvisioningState(
        ProvisioningLineage Lineage,
        string Stack,
        string Environment,
        string Action,
        DateTimeOffset AppliedAtUtc,
        TeardownHandle TeardownHandle,
        IacExecutionEvidence? Execution = null,
        string? ExecReceiptSha256 = null,
        JsonElement ExecReceipt = default,
        string? Endpoint = null,
        string? AdminKeySecretRef = null,
        string? OperatorContractDigest = null,
        string? OperatorContractStatus = null,
        string? OperatorContractSchemaVersion = null,
        ProvisioningEvidenceReference? VerificationReceipt = null,
        ProvisioningEvidenceReference? ProvisionBinding = null,
        ProvisionedRuntimeFacts? RuntimeFacts = null,
        string? RuntimeImageDigest = null,
        string? VariablesDigest = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ProvisioningEvidenceReference? Recovery = null);

    private static OperationBackendStep ToBackendStep(
        string name,
        string stack,
        ProvisioningProcessResult result,
        bool mutatesState)
    {
        return new OperationBackendStep(
            name,
            $"terraform://{stack}/{name}",
            result.Succeeded,
            result.TimedOut ? "process timed out" : $"process exited {result.ExitCode}",
            result.Succeeded ? ReadPlanSummary(result.StandardOutput) : BuildDiagnostic(result),
            mutatesState);
    }

    // A bounded, redacted projection of `terraform show` over the saved plan: the per-resource
    // change roster plus an explicit destructive-change list, so the confirmation challenge is
    // never the first time a caller learns something is being replaced or destroyed.
    private sealed record TerraformPlanReview(
        IReadOnlyList<string> ResourceChanges,
        IReadOnlyList<string> DestructiveChanges,
        int ChangeCount,
        bool Truncated,
        string ReviewDigest);

    private const int MaxReviewedResourceChanges = 200;

    private static TerraformPlanReview BuildPlanReview(ProvisioningProcessResult showResult)
    {
        if (!showResult.Succeeded)
        {
            return new TerraformPlanReview(
                ["Plan review unavailable: `terraform show` did not succeed for the saved plan."],
                [],
                0,
                false,
                "unavailable");
        }

        string output = Redaction.Scrub(showResult.StandardOutput ?? string.Empty);
        List<string> changes = [];
        List<string> destructive = [];

        foreach (string rawLine in output.Split('\n'))
        {
            Match match = PlanResourceChangePattern.Match(rawLine);
            if (!match.Success)
            {
                continue;
            }

            string address = match.Groups["address"].Value.Trim();
            string verb = match.Groups["verb"].Value.Trim();
            string entry = $"  {verb}: {address}";
            changes.Add(entry);

            if (verb.Contains("destroy", StringComparison.OrdinalIgnoreCase)
                || verb.Contains("replace", StringComparison.OrdinalIgnoreCase))
            {
                destructive.Add($"{verb} {address}");
            }
        }

        bool truncated = changes.Count > MaxReviewedResourceChanges;
        if (truncated)
        {
            changes = [.. changes.Take(MaxReviewedResourceChanges)];
            changes.Add($"  ...({MaxReviewedResourceChanges}+ changes; review the full plan in the operator session)");
        }

        if (changes.Count == 0)
        {
            changes.Add("  (no resource-level changes were parsed from the plan output)");
        }

        return new TerraformPlanReview(
            changes,
            destructive,
            truncated ? MaxReviewedResourceChanges : changes.Count,
            truncated,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(output))));
    }

    private static string ReadPlanSummary(string output)
    {
        Match match = PlanSummaryPattern.Match(output ?? string.Empty);
        return match.Success
            ? $"{match.Groups["add"].Value} to add, {match.Groups["change"].Value} to change, {match.Groups["destroy"].Value} to destroy"
            : "plan summary unavailable (review the operator-local Terraform output)";
    }

    private static string BuildDiagnostic(ProvisioningProcessResult result)
    {
        string diagnostic = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;
        string scrubbed = Redaction.Scrub(diagnostic).ReplaceLineEndings(" ").Trim();
        return scrubbed.Length <= 2048 ? scrubbed : scrubbed[..2048] + "<truncated>";
    }

    private static OperationResponse TerraformFailure(
        string status,
        string summary,
        ProvisioningProcessResult result,
        IReadOnlyList<OperationBackendStep> steps)
    {
        return new OperationResponse(
            Status: status,
            Summary: summary,
            Findings: [BuildDiagnostic(result)],
            Actions:
            [
                "Correct the local honua-iac, Terraform, credentials, variables, or remote-state configuration, then request a new plan.",
                "Do not bypass the saved-plan gate or move secret values into variablesJson."
            ],
            ValidationChecks: ["failed process produced a bounded redacted diagnostic"],
            Risks: ["A failed apply can leave partially-created resources; inspect Terraform state before retrying."],
            BackendSteps: steps);
    }

    private static OperationResponse ProvisioningRefusal(
        string status,
        string summary,
        IReadOnlyList<string> actions,
        IReadOnlyList<string> risks)
    {
        return new OperationResponse(
            Status: status,
            Summary: summary,
            Findings: [],
            Actions: actions,
            ValidationChecks: ["no Terraform process started"],
            Risks: risks);
    }

    private static string TerraformRecoveryKey(SavedTerraformPlanManifest manifest, string action)
        => $"honua-devops:terraform:{manifest.ProvisioningOperationId}:{(action == "destroy" ? "destroy" : "apply")}";

    private static string NormalizeToken(string value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();

    private static bool TryValidateBaseUrl(string value, out Uri? uri, out string error)
    {
        uri = null;
        error = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "baseUrl must be an absolute URL without credentials, query, or fragment.";
            return false;
        }

        bool loopbackHttp = parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback;
        if (parsed.Scheme != Uri.UriSchemeHttps && !loopbackHttp)
        {
            error = "baseUrl must use HTTPS; HTTP is allowed only for loopback development endpoints.";
            return false;
        }

        uri = new Uri(parsed.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return true;
    }

    private static bool IsSecretReference(string value) => AppliedInstallHandoffAuthority.IsAllowedSecretReference(value);

    private static string ResolveHandoffDirectory(string configured, string stack)
    {
        string directory = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.CurrentDirectory, ".honua", "handoffs", stack)
            : configured.Trim();
        string fullPath = Path.GetFullPath(directory);
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The handoff directory cannot be a filesystem root.");
        }
        return fullPath;
    }
}
