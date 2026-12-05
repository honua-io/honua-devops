# Quickstart: honua-devops as an MCP server

This page covers direct registration of the operator process. The
[unified agent workspace](unified-agent-workspace.md) keeps one public
`honua-agent-mcp` registration across bootstrap, optional provisioning and the
installed server. In that setup, the host configures this private adapter and
performs the authenticated target handoff through the gateway. Use the unified
workspace path for the end-to-end conversational GIS experience.

`honua-devops --mcp` runs the operator's full tool surface as a **Model Context
Protocol stdio server**, so MCP clients (Claude Code, Codex CLI, or any other
MCP-capable host) can call the same 28 operator tools the interactive agent
uses — same handlers, same schemas, same gates, same audit trail.

**2026.1 scope: honua-devops is the provisioning executor.** It provisions
Honua into your cloud through `install_honua`, the single entry tool for
discovery, planning, approved provisioning, and verified install handoff, and offers
read-only planners and explainers. Day-2 observe/diagnose/propose is **not**
served here: once the handoff is verified, point your MCP client at the
installed honua-server's own `/mcp` endpoint and use its `honua_ops_health`,
`honua_ops_findings`, `honua_alert_events`, `honua_operate_events` and
`honua_propose_*` tools. A server proposal executes only after a separate
principal approves it via REST `POST /api/v1/admin/proposals/{id}/approve`.

In MCP mode the client LLM does the reasoning, so **no model provider
configuration is needed** (`HONUA_DEVOPS_PROVIDER`, `*_MODEL`, `*_API_KEY` for
codex/claude/local-llama are all ignored). Only the backend and runtime-control
variables matter.

## Install without a .NET SDK

Pushing a `v*` tag runs [`.github/workflows/release-mcp.yml`](../.github/workflows/release-mcp.yml),
which publishes, for that tag:

- self-contained single-file archives for `linux-x64`, `osx-x64`, `osx-arm64`,
  and `win-x64` as GitHub Release assets, each with an adjacent
  `.sha256` file in `sha256sum -c` format;
- a container image pushed to `ghcr.io/honua-io/honua-devops`, tagged with the
  release version and its commit SHA. The release also carries a
  `container-image.txt` asset recording the image digest to pin.

The archives contain the executable and `skills/honua-deploy-aws/SKILL.md` from
the same source revision, with no .NET runtime dependency of any kind;
the container's final layer is `runtime-deps` (native dependencies only, no SDK
and no shared framework) running as a non-root user. Nothing below needs
`dotnet` on `PATH`.

> Use honua-devops `v2026.1.3` for the AWS operator path. It includes
> `install_honua`, Redis-off and TLS inputs, and the topology-bound deploy
> identity. Later releases drop the ECS Redis input: aws-ecs keeps shared
> state in PostgreSQL only. Pair it with an immutable honua-iac `v0.6.1` checkout: this is
> the first release with exact deploy-identity actions and operator-contract v2.
> The deploy-identity loader refuses wildcard actions.

### Deployment skill

Releases built with the deployment skill include it under
`skills/honua-deploy-aws/` in each binary archive. Verify and extract the archive
before copying that directory to your project's `.claude/skills/` (Claude Code)
or `.agents/skills/` (Codex). Use the binary from the same archive. Older
releases without the skill require the manual MCP setup below.

### Binary

Download with the GitHub CLI (the repository and its releases are public;
`gh auth login` is only needed to avoid anonymous API rate limits):

```bash
VERSION=v2026.1.3
ASSET=honua-devops-linux-x64.tar.gz   # or osx-arm64 / osx-x64 / win-x64 (.zip)

gh release download "$VERSION" \
  --repo honua-io/honua-devops \
  --pattern "$ASSET" \
  --pattern "$ASSET.sha256"

sha256sum -c "$ASSET.sha256"          # macOS: shasum -a 256 -c

mkdir -p ~/.local/share/honua-devops
tar -xzf "$ASSET" -C ~/.local/share/honua-devops

claude mcp add honua-devops -- ~/.local/share/honua-devops/Honua.DevOps.Agent --mcp

# Codex alternative (stdio):
codex mcp add honua-devops -- ~/.local/share/honua-devops/Honua.DevOps.Agent --mcp
codex mcp list
```

On Windows the archive is a `.zip` and the executable is
`Honua.DevOps.Agent.exe`.

Verify the registration reached `tools/list`:

```bash
claude mcp list                       # honua-devops should report 28 tools
~/.local/share/honua-devops/Honua.DevOps.Agent --list-tools | head -1
# honua-devops exposes 28 operator tools:
```

Upgrade by repeating the download/verify/extract over the same directory with a
new `VERSION`; the registration keeps pointing at the same path. Uninstall with
`claude mcp remove honua-devops && rm -rf ~/.local/share/honua-devops`.

### Container

Pin the digest recorded in the release's `container-image.txt` rather than a
tag:

```bash
IMAGE=ghcr.io/honua-io/honua-devops@sha256:<digest>
docker pull "$IMAGE"

claude mcp add honua-devops -- \
  docker run --rm -i --env-file /abs/path/honua-devops.env "$IMAGE"
```

The entry point already includes `--mcp`, so pass no extra arguments; `-i` is
required because stdin/stdout carry the MCP protocol. Mount a writable
directory when `HONUA_DEVOPS_AUDIT_HOOK_TARGET` uses a `file://` target.
Uninstall with `claude mcp remove honua-devops && docker image rm "$IMAGE"`.

## Register with Claude Code

Source-development path (runs from source; requires the .NET 10 SDK):

```bash
claude mcp add honua-devops -- dotnet run --project /abs/path/to/honua-devops/src/Honua.DevOps.Agent -- --mcp
```

Recommended for daily use — publish once so startup is fast and stdout is never
polluted by restore/build output:

```bash
dotnet publish src/Honua.DevOps.Agent -c Release -o artifacts/mcp
claude mcp add honua-devops -- /abs/path/to/honua-devops/artifacts/mcp/Honua.DevOps.Agent --mcp
```

(On Windows the published binary is `Honua.DevOps.Agent.exe`.)

Pass backend and execution configuration through the trusted MCP launcher `--env`.
Working-directory `.env` / `.env.local` accept only exact model keys, not backend,
audit, issuer, execution or tool settings. See [migration guidance](execution-configuration-migration.md):

```bash
claude mcp add honua-devops \
  --env HONUA_DEVOPS_HONUA_API_BASE_URL=http://localhost:8080 \
  --env HONUA_DEVOPS_HONUA_API_KEY=<admin-api-key> \
  --env HONUA_DEVOPS_OTEL_BASE_URL=http://localhost:4318 \
  --env HONUA_DEVOPS_AUDIT_HOOK_TARGET=file:///abs/path/honua-devops-audit.jsonl \
  -- /abs/path/to/honua-devops/artifacts/mcp/Honua.DevOps.Agent --mcp
```

Verify with `claude mcp list` (the server should report 28 tools), or run the
server directly and check the stderr banner:

```bash
dotnet run --project src/Honua.DevOps.Agent -- --mcp
# stderr: honua-devops MCP stdio server ready (tools=28, mode=plan, tier=plan, approval=pr-first, ...)
```

## Register with Codex CLI

```bash
codex mcp add honua-devops -- dotnet run --project /abs/path/to/honua-devops/src/Honua.DevOps.Agent -- --mcp
```

or in `~/.codex/config.toml`:

```toml
[mcp_servers.honua-devops]
command = "dotnet"
args = ["run", "--project", "/abs/path/to/honua-devops/src/Honua.DevOps.Agent", "--", "--mcp"]

[mcp_servers.honua-devops.env]
HONUA_DEVOPS_HONUA_API_BASE_URL = "http://localhost:8080"
HONUA_DEVOPS_HONUA_API_KEY = "<admin-api-key>"
HONUA_DEVOPS_OTEL_BASE_URL = "http://localhost:4318"
HONUA_DEVOPS_AUDIT_HOOK_TARGET = "file:///abs/path/honua-devops-audit.jsonl"
```

## Required / useful environment

Backends (same variables as every other `honua-devops` mode — see README
"Backend Integration" for the full list):

| Variable | Purpose |
| --- | --- |
| `HONUA_DEVOPS_HONUA_API_BASE_URL` | Honua API (readiness, admin, metrics, manifest, deploy-control). Default `http://localhost:8080`. |
| `HONUA_DEVOPS_HONUA_API_KEY` | Sent as `X-API-Key` for Honua admin/metrics contracts. |
| `HONUA_DEVOPS_HONUA_WORKSPACE_ID`, `HONUA_DEVOPS_HONUA_TURN_ID` | Optional paired current-turn binding for an external agent child. Both use 1–128 ASCII letters, digits, `_` or `-`; when set, only Honua Server requests carry `X-Honua-Workspace` and `X-Honua-Turn`. Restart the child for a different turn. |
| `HONUA_DEVOPS_OTEL_BASE_URL` | OTEL collector health probe (preflight). Default `http://localhost:4318`. |
| `HONUA_DEVOPS_OTEL_API_KEY` | Optional OTEL bearer token. |
| `HONUA_DEVOPS_SUPPORT_API_BASE_URL` | Optional; enables `process_pending_tickets`. |
| `HONUA_DEVOPS_DEPLOY_TARGET_ID` | Optional; without it `create_gitops_proposal` returns a blocked `target-unconfigured` projection. |

When the pair is valid and present, MCP initialization advertises
`capabilities.experimental["honua.io/devops-turn-binding"] = {"version":1}`.
An external adapter must require this marker for bound calls so an older child
that ignores the pair cannot silently run unbound.

Runtime controls (defaults shown are the safe defaults):

| Variable | Default |
| --- | --- |
| `HONUA_DEVOPS_EXECUTION_MODE` | `plan` |
| `HONUA_DEVOPS_EXECUTION_TIER` | `plan` |
| `HONUA_DEVOPS_APPROVAL_MODE` | `pr-first` |
| `HONUA_DEVOPS_AUDIT_HOOK_TARGET` | `stdout-evidence` (re-routed to stderr in MCP mode; see below) |

## Worked example (Claude Code)

```text
> install Honua for a small AWS GIS portal

[honua-devops:install_honua]
Claude asks the returned next question, then resumes the same installationId.
The tool runs discovery, requirement analysis and topology recommendation,
presents the exact ECS plan for review, waits for the separately signed approval,
and advances through apply, secretless handoff and verification on later calls.

> describe my environment

[honua-devops:describe_environment]
Claude calls describe_environment, which probes readiness, edition,
capabilities, and manifest scope of the connected Honua API, then summarizes:
edition, available services, deploy targets, allowed environments.

> plan a deployment of honua to aws lambda

[honua-devops:analyze_customer_requirements → recommend_deployment_topology → deploy_service_gitops]
Claude maps the requirement to the validated `lambda` Terraform target,
recommends a topology (WAF/ingress/rate-limit posture), and produces a GitOps
deployment plan across dev/staging/prod. In the default plan mode nothing is
applied: the response is a plan with evidence, policy gates, and the approval
path (pr-first) called out.

> what's unhealthy right now?

Not an honua-devops question in 2026.1: use the installed honua-server `/mcp`
(`honua_ops_health`, `honua_ops_findings`) named in the verified handoff.
```

## Exposed tools (1:1 with the interactive agent)

All 28 operator tools registered by `CapabilityToolset` (the
`ListTools_ExposesEveryOperatorToolOneToOne` test asserts this list matches the
live MCP surface 1:1; the experimental rollback tool is added only when
`HONUA_DEVOPS_EXPERIMENTAL_ROLLBACK=true`, see "Release posture" below):

`install_honua`, `describe_environment`, `find_recent_operations`, `plan_gitops_engine`,
`generate_metadata_release_changeset`,
`explain_metadata_release_changeset`, `plan_metadata_release_gitops`,
`deploy_service_gitops`, `inspect_metadata_release`,
`analyze_customer_requirements`, `recommend_deployment_topology`,
`triage_support_ticket`, `process_pending_tickets`,
`get_support_ticket_console_view`, `plan_deliverable_lifecycle`,
`create_gitops_proposal`, `plan_gp_substrate`, `plan_gp_job_sizing`,
`plan_azure_gp_substrate`, `plan_azure_gp_job_sizing`,
`get_gitops_proposal`, `record_gitops_proposal_decision`,
`get_devops_operation_status`, `build_ai_devops_brief`,
`provision_infrastructure`, `install_handoff`, `verify_install_handoff`,
`explain_release_package`.

## Retired tools (2026.1)

Deleted, not flag-gated (owner ruling 2026-10-08): `honua_observe_diagnose_propose`,
`honua_auto_remediation_plan`, `honua_runbook_execute`, `plan_server_upgrade`,
`plan_forward_fix`, `honua_diagnose`, `honua_explain_slow_queries`,
`analyze_logs`, `analyze_metrics`, `tune_performance`, `troubleshoot_incident`.
Their day-2 role belongs to honua-server `/mcp` (see the top of this page).

## Start with install_honua

Call `install_honua` with `customerRequirements` (no credentials). Every response
includes `installation`: `installationId`, `stage`, `nextQuestion` (when input is
missing), and `nextStep`. Resume with that ID. Intake collects the explicit
`stack` and non-secret `variablesJson` with `environment`, `region`, and
`honua_image`; incomplete inputs return the next question without running Terraform.
Intake merges new variable answers with earlier answers for the same installation.
`outputDirectory` is optional; by default handoff files live under the protected
local provisioning directory for this installation.

The first-install entry currently qualifies **aws-ecs/small only**. Lambda is
refused because its `skip_migrations=true` contract leaves first-install database
initialization dependent on a qualified workflow. Native EKS live install
qualification is also outstanding. Neither recommendation strings nor a caller's
claim of qualification bypass this refusal; see
[qualification limits](unified-agent-workspace.md#ecs-lambda-and-native-eks-provisioning-and-authenticated-handoff).
For local Docker use the published local Docker quickstart.

The coordinator calls the existing handlers in order:
`describe_environment` → `analyze_customer_requirements` →
`recommend_deployment_topology` → `provision_infrastructure action=plan`.
A first install may have no reachable Honua API yet; discovery/recommendation
failures are retained as advisory warnings, not treated as installed health or
custom topology approval. Only the existing small provisioning lane is planned.
The returned plan shows the actual account/execution identity, region, resource
changes (including replacements/deletions), cost drivers, and exact
`planMetadataDigest`. Cost drivers are not a price quote. Present these to the
customer **before** any apply. This call always stops for plan review, even if
confirmation or a receipt was supplied prematurely.

Save this plan response and use the approval issuer described below; it accepts
this response's unchanged `approvalRequest`. A separate approver signs the exact
digest. Resume with `installationId`, `confirmed=true`, `confirmation` set to
the retained plan response's `confirmationChallenge`, and `approvalReceiptJson`.
A different installation's challenge is refused before apply, even when its
variables match; receipt and digest validation remains in the existing handler. The existing provisioning handler validates the
receipt and all execution gates; the coordinator cannot approve, sign or bypass
them. It never creates IAM users or long-lived keys; use short-lived SSO/OIDC or
assumed-role credentials supplied only to the operator process.

After apply, resume with just `installationId` to write the secretless handoff,
then again to verify it. Only `install-handoff-verified` with stage `complete`
means the handoff passed verification. The final next step names the installed
server's `/mcp` for day-2 operations. A failed probe never yields completion.
Progress persists across process restarts, calls for one installation serialize,
and all post-plan inputs are immutable. To change inputs or replace a spent or
expired plan, start a new installation and obtain fresh approval. Existing
provisioning lineage, one-time claims, exact-plan gates and handoff validation
remain authoritative on every resumed call. The lower-level tools remain
available for inspecting and reconciling uncertain execution.

## Governed provisioning and verified handoff

Every plan and apply runs through the
honua-iac governed execution substrate — `scripts/terraform-exact-plan.sh` and
`scripts/terraform-exact-apply.sh` in the checkout named by
`HONUA_DEVOPS_TERRAFORM_LOCAL_PATH` — which owns backend resolution, the
short-lived-identity check, the saved-plan binding, the one-time claim, and the
fail-closed refusal matrix. A checkout without those wrappers is refused with
`iac-substrate-unavailable`; honua-devops does not fall back to hand-rolled
Terraform argv.

When the substrate refuses, its reason code is the tool status:
`iac-refused-state-serial-drift`, `iac-refused-account-mismatch`,
`iac-refused-backend-substituted`, and so on. A refusal happens **before any
mutation**. DevOps nevertheless spends its local plan claim once the wrapper is
invoked, including on refusal: fix the cause, then create and approve a fresh plan.
Read-only `terraform show` and `terraform output` calls consume saved artifacts
and stack outputs directly. See
`docs/devops/terraform-exact-plan-contract.md` in honua-iac for the full matrix.

`provision_infrastructure` returns a stable `provisioningOperationId`, the exact
saved-plan SHA-256, the **`plan_metadata_digest` an approval must bind**, the
backend config digest, the prior state lineage/serial, and the execution role
identity, plus a one-time challenge.

Apply/destroy additionally requires `approvalReceiptJson` using schema
`honua.devops.provision-approval/v1` (`contracts/honua-devops-provision-approval.v1.schema.json`).
The certified path sets `HONUA_DEVOPS_PROVISION_APPROVAL_SIGNING_MODE=kms-mac`
and allowlists issuers in `HONUA_DEVOPS_PROVISION_APPROVAL_ISSUER_KEY_ARNS`
(`issuer=kms-key-arn`, semicolon-separated). The signer principal needs
`kms:GenerateMac`; the verifier principal needs only `kms:VerifyMac` on the
allowlisted key. The key id is the first 16 hex characters of SHA-256 over the
UTF-8 KMS key ARN. No key material is exported.

The explicitly non-evidentiary development mode `local-hmac-dev` instead uses
`HONUA_DEVOPS_PROVISION_APPROVAL_ISSUER_KEYS` (`issuer=base64-hmac-key`), with
the key id derived from the decoded key bytes. Its verifier can sign receipts,
so it cannot qualify the release approval boundary. It is confined to the
`dev` environment: the agent refuses to start with issuer keys in this mode
unless `HONUA_DEVOPS_ALLOWED_ENVIRONMENTS=dev`, and both the issuer and the
verifier refuse a `local-hmac-dev` receipt naming any other environment.
A one-person shop puts their own provisioning key on that issuer allowlist so the same human signs the plan they reviewed.

### Approving a provisioning plan

Receipts are issued by `honua-devops --issue-provision-approval`, run as the
**approving principal** — never as the agent process that applies. It reads the
saved `provision_infrastructure action=plan` response, binds the receipt to that
response's `approvalRequest` (the `provisioningOperationId`, `planSha256`,
`planMetadataDigest`, action, stack and environment), signs it, validates it
against `contracts/honua-devops-provision-approval.v1.schema.json`, and prints
the receipt JSON — and nothing else — on stdout. Diagnostics go to stderr; exit
`0` = issued, `1` = refused, `2` = the plan file could not be read.

```bash
# 1. Agent (cell role, kms:VerifyMac only): plan, and save the tool result.
#    provision_infrastructure stack=aws-ecs size=small action=plan \
#      variablesJson='{"environment":"staging"}'            -> plan.json

# 2. Approver (approver role, kms:GenerateMac only), after reviewing plan.json:
export HONUA_DEVOPS_PROVISION_APPROVAL_ISSUER_KEY_ARNS="honua-release-approver=arn:aws:kms:us-east-1:<acct>:key/<id>"
honua-devops --issue-provision-approval \
  --from-plan-response plan.json \
  --action apply \
  --signing-mode kms-mac \
  --issuer honua-release-approver \
  --ttl-minutes 15 > approval.json

# 3. Agent: apply the SAME saved plan with the receipt.
#    provision_infrastructure action=apply confirmed=true \
#      confirmation=<challenge from plan.json> approvalReceiptJson="$(cat approval.json)"
```

Flags: `--action apply|destroy` must match the plan; `--ttl-minutes` defaults to
15 and is refused above 60 (the verifier's one-hour ceiling);
`--decision approved|rejected` defaults to `approved` (a rejected receipt is a
signed record and authorizes nothing). `--stack`/`--environment` exist only for
plan responses saved before `approvalRequest` was emitted; they may fill a
missing value but are refused if they contradict the plan. The file may be the
bare tool result or a recorded MCP `tools/call` result.

KMS prerequisites (`kms-mac`):

- An HMAC_256 / `GENERATE_VERIFY_MAC` KMS key from honua-iac
  `bootstrap/aws-exec-identity` with `enable_approval_mac_key=true`,
  `approval_signer_role_names=["honua-release-approver"]` and
  `approval_verifier_role_names=[<the role the agent runs as>]`. For the release
  lane the approver and cell roles come from `bootstrap/aws-release-cells`; see
  honua-iac `docs/devops/provision-approval-two-principal.md`.
- The issuer process runs with credentials for the signer role (it needs only
  `kms:GenerateMac`; it holds no key material and makes no other AWS call).
- Both sides set `HONUA_DEVOPS_PROVISION_APPROVAL_ISSUER_KEY_ARNS` to the same
  `issuer=key-arn` entry (honua-iac output `approval_mac_issuer_key_arns`); the
  agent additionally sets `HONUA_DEVOPS_PROVISION_APPROVAL_SIGNING_MODE=kms-mac`.

`it` is accepted alongside `dev` and `staging` as the small lane's environment:
it is the disposable integration-test cell environment the honua-release cloud
harness provisions (`-var=environment=it`). Add it to
`HONUA_DEVOPS_ALLOWED_ENVIRONMENTS` where that lane runs.

The base64 HMAC-SHA256 signature covers these newline-separated
UTF-8 fields in order:

`schemaVersion`, `approvalReceiptId`, `issuer`, `keyId`, `provisioningOperationId`, lowercase
`planSha256`, lowercase `planMetadataDigest`, `action`, `stack`, `environment`,
`decision`, UTC `issuedAtUtc` and UTC `expiresAtUtc` in round-trip (`O`) format,
and `signingMode`. The declared mode must match the configured verifier.

`planMetadataDigest` is the value the apply wrapper checks against
`--approved-digest`. It transitively binds the backend, target account and role,
inputs, source revision and prior state — not just the plan bytes — so an
approval that omits it cannot gate the mutation the substrate performs.
honua-devops also sets `HONUA_IAC_REQUIRE_APPROVAL=1` on the wrapper itself, so
a missing approval fails closed inside the substrate as well.

Receipts must say `approved`, expire within one hour, and match the exact saved
plan. Missing, expired, substituted, untrusted, malformed, or replayed receipts
start no Terraform apply process.

After execution, DevOps compares the receipt's approval and plan hashes, action,
actor/target/candidate identities, backend, execution identity, prior state, and
teardown root against the reviewed plan metadata. The operator-contract digest
read from Terraform output must also match the execution receipt. A mismatch
returns `exec-receipt-mismatch` or `operator-contract-receipt-mismatch`, records
the attempted mutation in backend evidence, and creates no successful
provisioning state or handoff authority. Inspect remote state before replanning:
these are post-execution evidence failures.

Handoff emission also requires immutable release inputs:

```dotenv
HONUA_DEVOPS_MCP_PROXY_PACKAGE=@honua/mcp-server@<exact-version>
HONUA_DEVOPS_MCP_PROXY_INTEGRITY=sha512-<registry-integrity>
HONUA_DEVOPS_CANDIDATE_REFERENCE=<exact-server-revision>
```

`install_handoff` consumes the exact `provisioningOperationId` and locally
persisted DevOps apply evidence. Leave `baseUrl` and `adminKeySecretRef` empty:
both come from the stack's own `honua.operator-contract/v2` projection, captured
and schema-validated at apply time. Nonempty values must exactly match that
retained contract; endpoint and secret overrides, including tunnel substitutions,
are refused. Both handoff generation and verification require execute mode, an
authorized write tier, direct-allowed policy, and a retained non-production
environment still allowed by the current operator session. The only
environment-backed secret locator is `secret://HONUA_ADMIN_KEY`; cloud secret
references must match the retained contract. Readiness and authenticated identity
probes do not follow redirects.
A root that projects no operator contract is refused rather than falling back to
a scalar URL output, and an `unqualified` contract is refused outright.

It returns `install-handoff-written`, never ready.
`verify_install_handoff` then resolves the secret reference only into
the child proxy environment, checks npm integrity, HTTPS readiness,
authenticated candidate identity, MCP initialize, paged `tools/list` with
`view` `full` (a bare list uses the 12-tool default view), the closed operator
roster recorded in the handoff, and `honua_admin_server_status`. Only complete
success writes `honua-install-verification.receipt.json` and the DevOps-owned
`honua-devops-aws-ecs-provision-binding.json`; partial verification writes no
ready binding. `secret://NAME`, AWS Secrets Manager references, and Azure Key
Vault references resolve through the process environment, `aws`, or `az`
respectively without placing credential material in arguments, handoff files,
receipts, or audit records.

The binding names which state, under which identity, produced the claim: the
backend config digest, workspace and object key; the state lineage and serial
before and after; and the short-lived assumed-role ARN, account and partition.
It carries the honua-iac execution receipt verbatim, and
`lineage.actuatorReceiptReference` is the SHA-256 of exactly those bytes, so a
holder can re-hash and confirm the reference resolves. `teardownHandle` names
the root, workspace, backend object and state lineage a destroy would act on,
rather than an opaque string. All three emitted artifacts are validated against
their published `contracts/` schemas **before** they are written; a document
that fails its own contract is never created.

> The mutating/decision tools `deploy_service_gitops` and
> `record_gitops_proposal_decision` stay behind the same execution-mode/tier and
> approval gates as the interactive agent (see "Safety model over MCP" below); in
> the default `plan` + `pr-first` posture they return an approval-required
> projection rather than acting. Recovery is a forward change (a corrected
> revision through `deploy_service_gitops`, or a server-side `honua_propose_*`
> proposal), not rollback (see "Release posture" under the safety model).

## Safety model over MCP

The MCP layer is a thin adapter over `CapabilityToolset`; **no gate is
re-implemented and none can be bypassed by the client**:

- Execution-mode/tier, approval-mode, and edition gates live inside the tool
  handlers and read the `HONUA_DEVOPS_*` environment of the server process.
  An MCP client cannot escalate them; gate posture is fixed at registration
  time by whoever configures the server.
- Defaults stay `plan` + `pr-first`: planning tools emit evidence bundles and
  never apply manifests, submit, or roll back deploy operations.
- `create_gitops_proposal` still records proposals with
  `submitImmediately=false` and stays blocked (`target-unconfigured`) until
  `HONUA_DEVOPS_DEPLOY_TARGET_ID` is set.
- Every MCP tool call emits exactly one JSONL audit record (same schema as the
  interactive host; `Provider` is `mcp`). Because stdout carries the MCP wire
  protocol, the default `stdout-evidence` target is automatically re-routed to
  stderr (`stderr-evidence`); set
  `HONUA_DEVOPS_AUDIT_HOOK_TARGET=file:///path/audit.jsonl` to keep a journal
  that `--list-operations` / `--show-operation` and `find_recent_operations`
  can read.
- Argument redaction is unchanged: audited arguments and summaries pass
  through the same `Redaction` scrubbing.

### Release posture: single-environment deploy + fix-forward

The MVP operate model is a **single-environment deploy** verified against health,
where an unhealthy outcome is recovered by rolling **forward** — never back:

- **Rollback is experimental and OFF by default.** The `rollback_gitops_operation`
  tool is *not advertised* (removed from the catalog), and the handler self-refuses
  with `experimental-disabled`. The code is retained but gated behind
  `HONUA_DEVOPS_EXPERIMENTAL_ROLLBACK=true`. With it enabled the catalog exposes 29
  tools.
- **Cross-environment promotion is experimental and OFF by default.**
  `deploy_service_gitops` refuses a `promote` action or any multi-environment
  request with `experimental-disabled`; single-environment `sync`/`apply` is
  unaffected. Retained behind `HONUA_DEVOPS_EXPERIMENTAL_CROSS_ENV_PROMOTION=true`.
- **Recovery is a forward change**: propose a corrected revision and re-deploy
  through the governed create path (`deploy_service_gitops`, or a server-side
  `honua_propose_deploy_operation` proposal approved by a separate principal),
  then re-verify health on the installed server's `/mcp`. Never a rollback.

This server is part of the operator surface (FCL-1.0-ALv2). It
is not the public geospatial-mcp data-access surface — see
`docs/contract-boundaries.md`.

### Operator-contract v2 migration

Provisioning requires honua-iac `v0.6.1`, the coordinated checkout that emits
`honua.operator-contract/v2` and ships `operator-contract.v2.schema.json`.
All three authoritative Terraform contract outputs must declare v2; missing,
legacy and mixed versions are refused. Custom-code GP extensions must declare
Fargate with no task role, no workload credentials, and job-scoped broker artifact
transport. Built-in GP workloads retain their separate execution contract.

Previously persisted apply evidence without an explicit v2 contract version
cannot generate or verify a new handoff. Run the governed plan/apply flow with
the current producer, then create and verify a fresh handoff. The consumer never
relabels old evidence or silently falls back to the v1 schema. This version
change does not authorize an infrastructure apply; normal approval controls
remain in force.

### ECS-small domain inputs

The `aws-ecs` / `small` preset keeps shared state in PostgreSQL only; the
honua-iac `examples/aws` root has no Redis variables, so `redis_enabled` is
refused as outside the allowlist and the derived topology always has
`redis=false`. It forwards `domain_name`, `route53_zone_id`, `alb_certificate_arn`,
`domain_alias_record_enabled`, `alb_enable_http_redirect`, and
`subject_alternative_names` to the honua-iac `examples/aws` root and `aws-ecs`
module using those exact variable names. For managed TLS and DNS, supply a DNS
hostname plus its Route53 hosted zone ID. For externally managed TLS and DNS,
supply the hostname plus an existing ACM certificate ARN in the ALB region.
Certificate private keys and other secrets must stay outside tool arguments.

These inputs are validated before any process starts and included in the saved
plan's variable binding. Changing the domain or certificate
requires a fresh plan and approval. The preset still requires one instance,
private database access, no canary, and all existing approval and identity gates.

### Topology-bound AWS deploy identity (rc.2)

An administrator bootstraps `honua-iac/bootstrap/aws-exec-identity` with the
requested `topology={compute,redis,custom_domain,waf,gp_batch}` and exports its
`deploy_identity_contract` output value (for example, `terraform output -json
deploy_identity_contract > /secure/deploy-identity-contract.json`). The launcher
sets `HONUA_DEVOPS_DEPLOY_IDENTITY_CONTRACT_PATH` to that absolute path and
supplies a short-lived assumed-role session for its `role_arn`. The operator
never creates identities or keys, and refuses root, IAM users and other roles.
Do not supply the contract or credentials as model tool arguments.

Intake and recommendation return a typed `topology` tuple with `redis=false`
for fresh deployments. Omit `enableRedis` or set it to `false`. An explicit
`true` returns `unsupported-redis-topology`. The optional `customDomain` and
`enableGpBatch` describe advisory intent. `enableWaf` remains the recommendation's
WAF input. Fresh Lambda plans set `redis_enabled=false` and reject other values.
Provisioning derives the ECS tuple from validated variables, with WAF and GP
Batch disabled in this preset, and requires an exact match with the
administrator's contract. The launcher must also configure the root's workload
permissions boundary from the bootstrap's `workload_permissions_boundary_arn`,
using trusted out-of-band Terraform inputs. It does not give the operator
permission to bootstrap IAM.

The plan returns `topology` and `deployIdentity` (exact `role_arn`,
`contract_sha256`, `actions_by_service`) alongside `approvalRequest` and its plan
metadata digest. Show the complete action list to the administrator. The contract
hash is sealed into generated Terraform input tags under
`honua:deploy-identity-contract-sha256`, so the existing metadata digest and
signed approval bind it along with the saved plan. No action-list summary is
substituted for the administrator's exported contract.

Before plan and apply/destroy, read-only STS identity must match the contract's
role, partition and account. Plan metadata must name that role too. Apply refuses
if the contract bytes change, the reviewed contract is missing, or the caller is
broader; the exact-plan substrate then independently rechecks credentials,
backend, state, inputs and the approved digest before consuming the saved plan.
Refusals are typed: `deploy-identity-contract-required`,
`deploy-identity-topology-mismatch`, `deploy-identity-contract-mismatch`, or
`deploy-identity-role-required`. These checks and offline tests do not establish
live role sufficiency or qualify a deployment.
