---
type: reference
description: Private provisioning integration behind the unified public MCP connection and canonical server approval workflow.
---

# Unified agent workspace integration

Contract: `honua.agent-devops-integration/v1`, version `2026-10-17.1`.
The public `honua-agent-mcp` gateway optionally connects the existing private
`honua-devops --mcp` process. The host fixes the executable, arguments, environment
and current authorization binding. These are never model-selectable tool inputs.
The gateway prefixes the canonical tool names with `honua_agent_devops_` and
forwards their discovered schemas unchanged. Every discovery/action rechecks the
bound credential, target and caller permissions; every canonical handler retains
its own policy, audit, approval and exact-plan checks. There is one public MCP
registration and no replacement executor.

The permitted private surface is provisioning (`describe_environment`,
`provision_infrastructure`, `install_handoff`, `verify_install_handoff`), evidence
(`find_recent_operations`, `get_gitops_proposal`, `get_devops_operation_status`),
and scoped Git/deploy planning (`plan_gitops_engine`,
`generate_metadata_release_changeset`, `explain_metadata_release_changeset`,
`plan_metadata_release_gitops`, `create_gitops_proposal`, `deploy_service_gitops`),
plus optional `create_scoped_gitops_pull_request` and
`revert_scoped_gitops_pull_request`.
The caller cannot invoke `record_gitops_proposal_decision`, private experimental
rollback, arbitrary process execution, or any unlisted tool through this bridge.

## AWS provisioning and authenticated handoff

For the 2026.1 first-install journey, `install_honua` supports ECS-small and
returns `install-target-unqualified` for Lambda and EKS before any process.
The host-authorized Lambda adapter remains a preview. The native EKS adapter
is available for handling historical state. For ECS live release status, see the
[rc.2 evidence disposition](ws8-provisioning-acceptance.md#20261-rc2-ecs-small-disposition-2026-10-31).

The AWS provisioning adapters accept size `small` and use the
existing exact-plan Terraform substrate. The host selects the runtime through
`HONUA_DEVOPS_RUNTIME_KIND`; a prompt cannot change that authorization binding.
ECS uses the `aws` Terraform root and Lambda uses `aws-serverless`. Both require
two distinct immutable AWS KMS key ARNs for key-ring wrapping and connection
encryption. Supply these non-secret references through `variablesJson`:

```json
{
  "managed_key_custody": {
    "key_ring_key_arn": "arn:aws:kms:us-east-1:123456789012:key/11111111-2222-3333-4444-555555555555",
    "connection_key_arn": "arn:aws:kms:us-east-1:123456789012:key/66666666-7777-8888-9999-aaaaaaaaaaaa"
  }
}
```

For host-managed configuration, place the inner object in
`honua-managed-key-custody.json` in the selected Terraform root and omit the
field from the request. The provisioner binds the resolved pair to the
reviewed plan and compares both operator contract outputs with it after apply.
A changed pair requires a new plan and approval. Supply admin credentials
through the host's existing Terraform secret input independently.
Plan produces a durable provisioning operation, saved-plan
metadata digest and review challenge. A separate trusted issuer signs approval
for that exact operation, plan, action, stack and environment. Apply consumes the
saved plan; it does not regenerate a different plan after approval. The canonical
executor still gates production/break-glass actions. Cloud credentials and signing
keys remain outside the conversation. A local HMAC development receipt is
explicitly non-evidentiary; production evidence uses the separate KMS issuer.

`install_handoff` emits a secretless unverified handoff from captured operator
contract v2 output. `verify_install_handoff` resolves its secret reference only
inside the child transport and verifies health, Admin authentication, MCP
negotiation and the actual tool roster before producing a binding receipt.
Provisioning success alone never means an installed target is ready.

Lambda additionally compares the retained applied contract with the registered
runtime authority and read-only AWS observations: the account, function ARN,
serving alias and immutable version, image digest, API Gateway integration,
route and stage. The current observer accepts the default execute-api hostname;
custom-domain mappings are not qualified. After public probes, the verifier
reloads registered authority and refuses a revoked or changed target.

These are implemented checks, not a live Lambda qualification result. The Lambda
variable contract requires `skip_migrations=true`; first-install database
initialization and out-of-band migrations still need a qualified workflow before
advertising unattended setup. A generated contract or successful Terraform apply
does not close that gap.

The migration preview additionally admits the non-secret `migration_image` and
`migration_packaged_manifest_sha256` pins together, with optional
`migration_target_locator_sha256` from the canonical artifact inspector. The
migration image must be digest-pinned in the serving image's repository; hashes
must be lowercase SHA-256. These values are included in the reviewed plan's
variable digest, so changing any pin requires a new plan and approval. Connection
strings, secrets and arbitrary environment overrides remain out of band. This
requires a matching `honua-iac` root that implements the isolated migration
profile; it does not establish public artifact availability or live execution.

The historical native EKS adapter uses the `honua-kubernetes-deployment`
runtime profile and the `aws-eks-native` Terraform root. Fresh plan and apply
return `managed-key-custody-unqualified`. Use the previously reviewed checkout
for independently approved historical teardown. Handoff of a retained
installation requires the exact-plan execution seal already recorded for it.

`verify_install_handoff` compares the registered target with fresh read-only AWS
and Kubernetes observations: cluster API and CA, native Deployment identity,
generation, image and ready/updated/available replicas, serving Service and
EndpointSlice-to-Pod ownership, public TLS NLB and DNS alias, and separate server
and GP Pod Identity associations. Public health, authenticated Admin and MCP
probes must also pass. Authority is rechecked after probing; configured output or
a stored observation alone cannot establish a verified handoff. The GP association
check verifies its configured identity, not that a GP Job has executed with it.

The native EKS observer and contract tests cover retained installations.
Fresh native EKS install, upgrade and rollback remain unqualified.

## Git and Studio configuration

The existing metadata release change-set builder takes a server release package
and generates scoped PR-ready files, compatibility evidence and rollback policy.
It is read-only: it does not write Git or open a PR. Studio versions must enter
through the canonical server package/version contract; do not synthesize feature
edits or arbitrary repository files. The optional scoped adapter commits and pushes a deterministic review branch,
opens a GitHub PR, and records the actual commit/PR and canonical server operation.
It requires the current base commit, execute mode, propose tier and durable audit.
It never pushes the base branch, force-pushes, merges, approves or submits deployment.
A retry produces the same commit/branch and reconciles an existing PR. A single-parent
configuration commit may be reverted through a new reviewed branch/PR; all paths
and the resulting diff are checked against the same scope and secret guards.
Each new review commit includes a bounded, secret-checked `review-package.json`.
Before reverting, the adapter rebuilds manifests from that immutable package,
checks their committed contents and every changed path, and rejects a requested
service or environment set that differs from the package. Older or arbitrary
commits without this verifiable package require ordinary human review; they
cannot be automatically reverted by this adapter.

Host configuration is optional and contains no model-selectable paths or commands:
`HONUA_DEVOPS_SCOPED_GIT_REMOTE`, `HONUA_DEVOPS_SCOPED_GIT_REPOSITORY` (owner/repo),
`HONUA_DEVOPS_SCOPED_GIT_BASE_BRANCH` (default trunk),
`HONUA_DEVOPS_SCOPED_GIT_ALLOWED_PREFIXES` (default desired-state/releases/), and
`HONUA_DEVOPS_GITHUB_TOKEN` (transport only), plus explicit service author identity
`HONUA_DEVOPS_SCOPED_GIT_AUTHOR_NAME` / `HONUA_DEVOPS_SCOPED_GIT_AUTHOR_EMAIL`. Paths are additionally restricted to
release configuration and Studio version directories. The existing process runner
and ActuationSpine audit preflight are reused. GitHub API is fixed to api.github.com,
with redirects disabled. No additional cloud executor or approval inbox is created.
A generated diff alone remains no proof of a Git write or reconciliation.

## Version operations, approval and recovery

Day-2 health/version/recovery remains honua-server's canonical `/mcp` tools:
`honua_ops_*`, `honua_propose_*` and discovered operation contracts. The human
approval inbox and its separately authenticated principal remain authoritative.
The model can create a scoped proposal and inspect its canonical operation; it
cannot approve it. An `AwaitingApproval` result is a handoff requiring the human
inbox, not proof the deployment executed.

After approval, record the actual terminal deployment status and reread service
health/revision. Recover a lost mutation response by canonical command/operation
identity before retrying. Protected recovery consumes the existing sealed grant,
known-good/candidate revisions, observation policy and durable desired-intent
ledger. It preserves restored desired state and candidate quarantine under its
existing CAS/fence rules. Do not introduce a parallel rollback tool or a second
model decision to execute deterministic approved compensation.

ECS provisioning support does **not** qualify ECS version rollback/recovery.
Current [protected recovery qualification](protected-deployment-recovery.md)
identifies its exact installed backend; its SelfHostedRolling proof cannot be
transferred to ECS. The server has a real AWS SDK ECS/ALB deploy backend (`AwsEcsAlbDeployBackend`)
and opt-in `AwsEcsAlbRealCertificationTests` /
`AwsEcsAlbRollbackFailureRealCertificationTests`. The unified journey still needs
a separately authorized isolated live upgrade,
failure injection, compensation, restart/reconcile and actual revision/health
verification against the ECS adapter. Lambda planning and handoff checks, and
native EKS handoff checks, do not qualify their Day-2 execution or recovery. Each
runtime still needs actual install, upgrade, failed upgrade and rollback evidence
through the unified connection, using its canonical server backend and separate
human approval. Runtime adapter planning strings do not establish execution
support.

## Evidence levels

- Contract tests: allowlist, authorization, schemas, opaque failures and no replay.
- Real private-process integration: initialized artifact plus read-only planner.
- Live qualification: exact artifact/adapter/principal/target, reviewed approved
  plan, actual deployed state and recovery/Git evidence. No mock or syntactic
  validation can replace this level.

See [MCP quickstart](QUICKSTART-MCP.md), [operation lineage](operation-lineage.md),
and [protected recovery](protected-deployment-recovery.md).
