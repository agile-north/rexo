# AWX and Ansible integration

Rexo can run as a child process of AWX, Ansible Automation Controller, or standalone Ansible. The
playbook supplies an explicit process-environment marker and any optional metadata; Rexo then
uses its existing execution context, secret providers, structured results, and output mechanisms.
This is an integration contract, not an AWX client or an Ansible execution engine.

## What this integration does

- Identifies `awx` or `ansible` only when `REXO_AUTOMATION_CONTEXT` is explicitly supplied.
- Maps a small allowlist of process environment variables into the existing `ci.*` template
  namespace and run-manifest fields.
- Adds explicit environment-backed secret provider aliases named `awx` and `ansible`.
- Allows secret provider routes to match the `awx` and `ansible` runtime selectors.
- Uses the existing command result JSON, run-manifest sidecar, and generic CI output.

It does not call AWX or Automation Controller APIs, enumerate credentials, decrypt Ansible Vault,
discover inventory or variables, start playbooks, or choose a deployment environment. It adds no
packages and does not require AWX or Ansible to be installed on a Rexo user's workstation.

## Quickstart

Rexo must already be installed on the host or execution-environment image that runs the task.
Use a Rexo build containing this integration. No additional Rexo plugin, Ansible collection or
controller API credential is required.

For a quick context-only check in a Git repository, run the following in a POSIX shell with
`jq` installed. This invokes the existing version command, not a deployment:

```bash
(
  unset GITHUB_ACTIONS TF_BUILD GITLAB_CI BITBUCKET_BUILD_NUMBER CI
  result_dir="$(mktemp -d)"
  trap 'rm -rf "$result_dir"' EXIT
  REXO_AUTOMATION_CONTEXT=awx REXO_AUTOMATION_JOB_ID=1234 \
    rx --json-file "$result_dir/result.json" version
  jq -e '.CiProvider == "awx" and .IsCi == true and .CiBuildId == "1234"' \
    "$result_dir/result-manifest.json"
)
```

Use a repository without required external credentials for this smoke test. For a complete
credential and execution test, see the [maintainer fixture](#reproducible-local-synthetic-fixture).
Without the marker, ordinary Ansible command tasks can already invoke Rexo and pass environment
variables; the new contract adds runtime identity and metadata, not a different execution engine.

## Explicit execution context

Set the marker in the actual process environment of the `rx` task:

```text
REXO_AUTOMATION_CONTEXT=awx
```

or, for standalone Ansible:

```text
REXO_AUTOMATION_CONTEXT=ansible
```

The value is case-insensitive and surrounding whitespace is ignored. Blank or unrecognized values
do not change existing detection. AWX and Ansible-related variables alone do not enable this
integration. Existing named CI providers retain precedence; an AWX marker refines generic `CI=true`,
while an Ansible marker does not downgrade generic CI.

| Context | `ci.provider` | `ci.isCi` |
| --- | --- | --- |
| AWX / Automation Controller | `awx` | `true` |
| Standalone Ansible | `ansible` | `false` |

Detection order is GitHub Actions, Azure DevOps, GitLab CI, Bitbucket Pipelines, explicit AWX,
generic `CI=true`, explicit standalone Ansible, then local. The marker must reach the invoking
process; repository `.env` files and secret mappings do not activate the parent context.
A child process launched with its own explicit marker is a separate invocation.

The marker is an externally supplied process value, not authentication, authorization, proof of
platform identity, or approval to deploy or publish. Opting into AWX enables existing CI-aware
behavior (including automatic output and CI runtime routes); it does not override publication gates.

### Optional metadata contract

Only these process variables are read when a supported marker is selected:

| Variable | Existing `CiInfo` field | Behavior |
| --- | --- | --- |
| `REXO_AUTOMATION_JOB_ID` | `BuildId` | Optional job/run ID. AWX also uses it as `RunNumber` when no run number is supplied. |
| `REXO_AUTOMATION_RUN_NUMBER` | `RunNumber` | Optional human-readable run number. |
| `REXO_AUTOMATION_JOB_NAME` | `JobName` | Optional job name; fallback for `WorkflowName`. |
| `REXO_AUTOMATION_WORKFLOW_NAME` | `WorkflowName` | Optional workflow name. |
| `REXO_AUTOMATION_ACTOR` | `Actor` | Optional initiating user or service identity. |
| `REXO_AUTOMATION_JOB_URL` | `BuildUrl` | Optional explicit absolute HTTP(S) job URL. |

Empty values are omitted. Metadata longer than 4,096 characters or containing control or
multiline characters is omitted without failing execution. A job URL must not contain credentials
or a literal `?` (including in a fragment); an ordinary UI fragment is allowed. Do not include tokens, credentials, or other
sensitive data in it. Rexo does not derive a URL or make a network request.

Metadata is deliberately not copied to the repository name, branch, tag, pull-request state,
commit SHA, or run attempt. Rexo's Git detector remains authoritative for the repository being
executed. In particular, AWX project SCM metadata may describe a different checkout.

The existing public surfaces are `{{ci.provider}}`, `{{ci.isCi}}`, `{{ci.buildId}}`,
`{{ci.runNumber}}`, `{{ci.workflowName}}`, `{{ci.actor}}` and `{{ci.buildUrl}}`, and their
corresponding PascalCase manifest properties (for example `CiProvider` and `CiBuildId`).
`JobName` is part of the internal context and is used as the workflow-name fallback; it is not
a separate public manifest or template property. AWX and Ansible supply no branch, tag or
pull-request metadata through this bridge. See [template variables](../configuration/templates.md)
and [structured output](../configuration/output-contract.md).

### Source branch and deployment environment

Automation context, source branch, and Rexo environment are independent:

```text
REXO_AUTOMATION_CONTEXT=awx
REXO_SOURCE_BRANCH=main
REXO_ENVIRONMENT=production
```

AWX is CI, so the existing CI source-branch rules apply: Rexo does not trust a local Git branch as
an automatic AWX source branch. Supply the intended branch through the existing `--source-branch`
option or configured source-branch environment variable when automatic environment selection
needs it. Standalone Ansible remains non-CI and retains the existing local Git fallback.

Select an execution environment explicitly with the existing CLI option or `REXO_ENVIRONMENT`.
Rexo does not infer one from an AWX inventory, organization, job template, workflow, or Ansible
group. Use the existing environment-selection rules and validation; an environment name is not
authorization.

## Playbook examples

The examples assume `rx` and the target repository are available on the task execution host. Use
the `command` module with `argv`; do not interpolate secrets into a shell command.

### Standalone Ansible

```yaml
---
- name: Execute Rexo verification
  hosts: localhost
  connection: local
  gather_facts: false

  vars:
    rexo_repository: /workspace/application

  tasks:
    - name: Verify the application
      ansible.builtin.command:
        argv:
          - rx
          - verify
        chdir: "{{ rexo_repository }}"
      environment:
        REXO_AUTOMATION_CONTEXT: ansible
        REXO_AUTOMATION_JOB_NAME: Application verification
      register: rexo_result
      changed_when: false
      when: not ansible_check_mode
```

`changed_when: false` is suitable for a verification command, not automatically for deployment or
other mutating commands. The task is skipped in check mode. Replace `verify` with a command
declared by the consuming repository.

### AWX local execution

```yaml
---
- name: Execute Rexo within AWX
  hosts: localhost
  connection: local
  gather_facts: false

  vars:
    rexo_repository: /workspace/application

  tasks:
    - name: Confirm AWX job context
      ansible.builtin.assert:
        that:
          - awx_job_id is defined
        fail_msg: This playbook requires AWX job context.

    - name: Verify the application
      ansible.builtin.command:
        argv:
          - rx
          - verify
        chdir: "{{ rexo_repository }}"
      environment:
        REXO_AUTOMATION_CONTEXT: awx
        REXO_AUTOMATION_JOB_ID: "{{ awx_job_id | string }}"
        REXO_AUTOMATION_JOB_NAME: "{{ awx_job_template_name | default('') }}"
        REXO_AUTOMATION_WORKFLOW_NAME: "{{ awx_workflow_job_name | default('') }}"
        REXO_AUTOMATION_ACTOR: "{{ awx_user_name | default('') }}"
      register: rexo_result
      changed_when: false
      when: not ansible_check_mode
```

The AWX job variables in this example are supplied to the playbook by the controller, not inferred
from the process environment. Optional AWX variables are defaulted because scheduled, callback,
and independently launched jobs may not provide the same metadata. The marker alone is sufficient to identify the requested
context; missing optional metadata does not fail detection.

To pass an explicit deployment environment, use the existing CLI contract and an operator-owned
value:

```yaml
- name: Deploy to the selected Rexo environment
  ansible.builtin.command:
    argv:
      - rx
      - --environment
      - "{{ rexo_target_environment }}"
      - deploy
    chdir: "{{ rexo_repository }}"
  environment:
    REXO_AUTOMATION_CONTEXT: awx
    REXO_AUTOMATION_JOB_ID: "{{ awx_job_id | string }}"
  when: not ansible_check_mode
```

The consuming repository defines the `deploy` command and its environment configuration. Do not
derive the target from an inventory or job template name.

### Rexo on a remote managed host

When `rx` runs on a managed host rather than in the AWX execution environment, install Rexo and
provide the repository and required tools on that host. Explicitly pass only the needed metadata
to the task environment. Controller-side files, tools, and credentials are not automatically
available remotely. Privilege escalation and connection settings may change which environment
variables the process sees; do not preserve or forward the full environment across privilege
boundaries.

The same `command` task works in a remote-targeted play (for example `hosts: managed_hosts`),
provided its `chdir` names the checkout on that remote host. Retain the explicit AWX marker and
job metadata in the task's `environment`. To run on the execution-environment host instead, use
the localhost play shown above. These are different execution locations, not different Rexo providers.

## Secrets

The `awx` and `ansible` secret providers read values explicitly made available to the `rx` process.
They support individual secrets and collections and share Rexo's existing environment-backed
resolution behavior. They do not require the matching context marker and do not query remote
credential stores.

An individual secret can select a source variable and an explicit runtime mapping:

```yaml
secrets:
  items:
    databasePassword:
      provider: awx
      selector: DB_PASSWORD
      mapToEnv: DATABASE_PASSWORD
```

Use `provider: ansible` for the standalone Ansible alias. The selector is the exact source
environment-variable name; the configured `mapToEnv` remains the runtime name consumed by the
command. These two aliases perform an exact-name process-environment lookup for individual
secrets (with the operating system's case rules); they do not themselves read repository
environment files or dereference `op://` strings. The existing individual-secret
`fallbackToEnvironment` setting may allow the ordinary `env` resolver to do so on failure.
Set `fallbackToEnvironment: false` when the explicitly configured provider or chain must be
authoritative. See [individual secret resolution](../configuration/secrets.md#provider-resolution).

### Collections

Collections must filter the ambient environment with a prefix or explicit include list:

```yaml
secrets:
  collections:
    application:
      provider: awx
      prefix: APP_
      stripPrefix: true
      mapToEnv: true
```

This imports `APP_API_KEY` as logical/runtime `API_KEY`. An explicit allowlist is also supported:

```yaml
secrets:
  collections:
    publishing:
      provider: ansible
      include:
        - NUGET_API_KEY
        - DOCKER_LOGIN_USERNAME
        - DOCKER_LOGIN_PASSWORD
      mapToEnv: true
```

An unrestricted environment collection is invalid. Both aliases reuse the environment collection
resolver: non-empty process values take precedence over repository environment-file values, and
environment-backed `op://` references follow existing Rexo resolution rules. Collection fallback
is atomic; mappings and template exposure are independent opt-ins. Neither alias establishes
credential provenance. A source value may originate from an injected credential or a file.

### Runtime-aware provider chains

A provider name chooses the secret source; a runtime selector decides whether a route applies.
For example, configure one logical collection across AWX, standalone Ansible and ordinary CI:

```yaml
secrets:
  collections:
    application:
      providerChain:
        - provider: awx
          runtime: awx
        - provider: ansible
          runtime: ansible
        - provider: env
          runtime: ci
        - provider: env
          runtime: local
      include: [API_KEY, DATABASE_PASSWORD]
      mapToEnv: true
```

Every route uses the same allowlist. `ci` also matches AWX, and `local` also matches standalone
Ansible; the declared order is authoritative. A complete candidate wins without merging
partial results from other candidates. Omit broad fallback routes if the source must be
restricted to the two automation contexts. Use the ordinary `env` provider for deployments
that need no runtime-specific source or diagnostics. See the [collection reference](../configuration/secret-collections.md)
for requiredness, filtering, fallback and collision behavior.

### AWX credential injection

AWX custom credentials can inject process environment values. For example, an illustrative custom
credential type may declare:

```yaml
fields:
  - id: application_api_key
    type: string
    label: Application API Key
    secret: true
required:
  - application_api_key
```

with an environment injector:

```yaml
env:
  APP_API_KEY: "{{ application_api_key }}"
```

Attach the credential to the intended AWX job template, then configure the Rexo collection to
consume `APP_API_KEY`. Confirm the exact credential-type syntax against the installed AWX /
Automation Controller version. Rexo does not authenticate to AWX or decrypt its stored
credentials.

An injected credential in the AWX execution environment is not automatically forwarded to a
remote managed host. Deliberately pass only approved values when remote execution requires them.
`no_log: true` can reduce task-log exposure but is not a complete security boundary; environment
values can still be visible to privileged local processes and external tools.

## Structured results and AWX workflows

Use Rexo's existing `--json-file` option instead of parsing human-readable output. For example,
write to a private temporary directory:

```bash
(
  result_dir="$(mktemp -d)"
  trap 'rm -rf "$result_dir"' EXIT
  rx --json-file "$result_dir/result.json" verify
)
```

Inspect or transfer only the necessary result fields before removing the directory. The complete
result may contain command output or other sensitive details.

The file contains the existing `CommandResult`; Rexo also writes a neighboring run-manifest
sidecar (for `result.json`, the sidecar is `result-manifest.json`). See the [output contract](../configuration/output-contract.md) for field names,
serialization, and sidecar naming. Do not publish the complete result or manifest to an AWX
workflow. Keep result files private and clean them up.

AWX workflow artifacts are playbook-owned. Use `ansible.builtin.set_stats` to publish an explicit
allowlist of non-sensitive fields:

```yaml
- name: Publish selected successful verification metadata
  ansible.builtin.set_stats:
    data:
      rexo_verification_succeeded: "{{ rexo_result.rc == 0 }}"
      rexo_automation_job_id: "{{ awx_job_id | string }}"
    per_host: false
    aggregate: false
  when:
    - not ansible_check_mode
    - rexo_result is defined
    - rexo_result.rc is defined
```

This task runs only after a successful Rexo command under normal Ansible failure handling. If
failure-path artifact publication is needed, use an explicit `block`/`rescue`/`always` flow and
preserve the failed exit status; do not make a failed Rexo run appear successful with
`ignore_errors`.

The following localhost example uses an isolated temporary directory, validates the documented
result fields, publishes only success and exit code, and keeps Rexo's failure as an Ansible task
failure. It assumes a POSIX execution environment:

```yaml
---
- name: Run Rexo and publish selected workflow data
  hosts: localhost
  connection: local
  gather_facts: false

  vars:
    rexo_repository: /workspace/application

  tasks:
    - name: Create isolated result directory
      ansible.builtin.tempfile:
        state: directory
        prefix: rexo-result-
      register: rexo_temp
      when: not ansible_check_mode

    - name: Run and inspect Rexo result
      when: not ansible_check_mode
      block:
        - name: Execute verification and retain its exit status
          ansible.builtin.command:
            argv:
              - rx
              - --json-file
              - "{{ rexo_temp.path }}/result.json"
              - verify
            chdir: "{{ rexo_repository }}"
          environment:
            REXO_AUTOMATION_CONTEXT: awx
            REXO_AUTOMATION_JOB_ID: "{{ awx_job_id | string }}"
          register: rexo_command
          changed_when: false
          failed_when: false
          no_log: true

        - name: Check that the structured result was written
          ansible.builtin.stat:
            path: "{{ rexo_temp.path }}/result.json"
          register: rexo_result_file

        - name: Require the structured result file
          ansible.builtin.assert:
            that:
              - rexo_result_file.stat.exists
            fail_msg: Rexo did not create its structured result file.

        - name: Read and parse the structured result
          ansible.builtin.slurp:
            src: "{{ rexo_temp.path }}/result.json"
          register: rexo_result_content
          no_log: true

        - name: Parse the result JSON
          ansible.builtin.set_fact:
            rexo_payload: "{{ rexo_result_content.content | b64decode | from_json }}"
          no_log: true

        - name: Validate the existing CommandResult contract
          ansible.builtin.assert:
            that:
              - rexo_payload.Command is defined
              - rexo_payload.Success is defined
              - rexo_payload.ExitCode is defined
              - rexo_payload.ExitCode | int == rexo_command.rc | int
            fail_msg: Rexo's structured result is missing expected command status fields.

        - name: Publish selected non-sensitive workflow data
          ansible.builtin.set_stats:
            data:
              rexo_verification_succeeded: "{{ rexo_payload.Success | bool }}"
              rexo_verification_exit_code: "{{ rexo_payload.ExitCode | int }}"
            per_host: false
            aggregate: false

        - name: Preserve Rexo's non-zero exit status
          ansible.builtin.assert:
            that:
              - rexo_command.rc | int == 0
              - rexo_payload.Success | bool
            fail_msg: "Rexo verification failed with exit code {{ rexo_command.rc }}."

      always:
        - name: Remove the temporary result directory
          ansible.builtin.file:
            path: "{{ rexo_temp.path }}"
            state: absent
          when: rexo_temp.path is defined
```

`failed_when: false` is used only long enough to inspect a failed command's result; the final
assertion restores failure status. Missing or malformed JSON also fails the block. The example
does not publish the manifest, arbitrary command output, or secret values. For multiple managed
hosts, aggregate only intentionally selected job-level values and avoid colliding workflow
variable names.

Rexo's generic CI `KEY=VALUE` stdout emission is not an AWX workflow artifact and does not create
variables for later Ansible tasks. AWX does not get a new output dialect. Automatic CI output is
skipped for standalone Ansible because it is non-CI; configure existing `outputs.ci.emit: false`
if a workflow that consumes structured JSON wants to suppress otherwise applicable output.

## Diagnostics and verification

Use existing commands:

```bash
rx doctor
rx capabilities --json
rx environment resolve --json
rx secrets doctor
rx secrets preflight
```

`rx secrets doctor` and `rx secrets preflight` actively resolve configured providers and may
contact providers already present in the configuration. Do not run them against production
credentials merely to identify the runtime.

### Reproducible local synthetic fixture

This fixture uses Bash on Linux, macOS or WSL, Git, `rx` on `PATH`, `jq` and POSIX `sh`.
It uses only synthetic values and requires neither AWX nor Ansible. Save the block below as
`verify-rexo-automation.sh` and execute `bash verify-rexo-automation.sh`. To retain the checkout
and result files for the subsequent live tests, run `KEEP_FIXTURE=1 bash verify-rexo-automation.sh`
instead. Do not source the script into your interactive shell.

`rx secrets doctor` and `rx secrets preflight` exercise the installed CLI's configuration
loading and provider resolution. The JSON assertions below fail the script if the expected
context or result does not match.

```bash
set -eu

umask 077
test_root="$(mktemp -d)"
repository="$test_root/repository"
cleanup() {
  if [ "${KEEP_FIXTURE:-0}" = 1 ]; then
    printf 'Retained fixture: %s\n' "$repository"
  else
    rm -rf "$test_root"
  fi
}
trap cleanup EXIT
rx_bin="$(command -v rx)"
mkdir -p "$repository/.rexo"

cat > "$repository/.rexo/rexo.yaml" <<'YAML'
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
schemaVersion: "1.0"
name: rexo-automation-fixture

outputs:
  ci:
    emit: false

secrets:
  items:
    individualKey:
      providerChain:
        - provider: awx
          runtime: awx
          selector: REXO_TEST_AWX_INDIVIDUAL_KEY
        - provider: ansible
          runtime: ansible
          selector: REXO_TEST_ANSIBLE_INDIVIDUAL_KEY
      mapToEnv: INDIVIDUAL_KEY

  collections:
    application:
      required: true
      mapToEnv: true
      providerChain:
        - provider: awx
          runtime: awx
          prefix: APP_AWX_
          stripPrefix: true
          include:
            - APP_AWX_API_KEY
            - APP_AWX_COLLECTION_KEY
        - provider: ansible
          runtime: ansible
          prefix: APP_ANSIBLE_
          stripPrefix: true
          include:
            - APP_ANSIBLE_API_KEY
            - APP_ANSIBLE_COLLECTION_KEY

commands:
  test-automation:
    description: Verify automation context and synthetic credentials.
    requiredSecrets:
      - individualKey
      - API_KEY
      - COLLECTION_KEY
    steps:
      - run: sh verify.sh
YAML

cat > "$repository/verify.sh" <<'SH'
#!/bin/sh
set -eu

case "${REXO_AUTOMATION_CONTEXT:-}" in
  awx)
    expected_individual='synthetic-awx-individual-value'
    expected_api='synthetic-awx-api-value'
    expected_collection='synthetic-awx-collection-value'
    ;;
  ansible)
    expected_individual='synthetic-ansible-individual-value'
    expected_api='synthetic-ansible-api-value'
    expected_collection='synthetic-ansible-collection-value'
    ;;
  *)
    printf '%s\n' 'FAIL: Unsupported automation context.'
    exit 1
    ;;
esac

if [ "${INDIVIDUAL_KEY:-}" != "$expected_individual" ] ||
   [ "${API_KEY:-}" != "$expected_api" ] ||
   [ "${COLLECTION_KEY:-}" != "$expected_collection" ]; then
  printf '%s\n' 'FAIL: A synthetic credential did not match.'
  exit 1
fi

printf '%s\n' 'PASS: Context and synthetic credentials verified.'
SH

chmod +x "$repository/verify.sh"
git -C "$repository" init -q
git -C "$repository" config user.name "Rexo Integration Test"
git -C "$repository" config user.email "rexo-integration@example.invalid"
git -C "$repository" add .
git -C "$repository" -c commit.gpgsign=false commit -q -m "Add synthetic Rexo fixture"

run_local_simulation() {
  context="$1"
  (
    cd "$repository"
    env -i \
      PATH="$PATH" \
      HOME="${HOME:-/tmp}" \
      REXO_AUTOMATION_CONTEXT="$context" \
      REXO_AUTOMATION_JOB_ID=1234 \
      REXO_AUTOMATION_RUN_NUMBER=7 \
      REXO_AUTOMATION_JOB_NAME="Rexo Integration Test" \
      REXO_AUTOMATION_WORKFLOW_NAME="Rexo Integration Workflow" \
      REXO_AUTOMATION_ACTOR=integration-test-user \
      REXO_TEST_AWX_INDIVIDUAL_KEY=synthetic-awx-individual-value \
      REXO_TEST_ANSIBLE_INDIVIDUAL_KEY=synthetic-ansible-individual-value \
      APP_AWX_API_KEY=synthetic-awx-api-value \
      APP_AWX_COLLECTION_KEY=synthetic-awx-collection-value \
      APP_ANSIBLE_API_KEY=synthetic-ansible-api-value \
      APP_ANSIBLE_COLLECTION_KEY=synthetic-ansible-collection-value \
      sh -eu -c '
        "$1" secrets doctor
        "$1" secrets preflight
        "$1" --json-file "artifacts/$2-result.json" test-automation
      ' sh "$rx_bin" "$context"
  )

  result="$repository/artifacts/$context-result.json"
  manifest="$repository/artifacts/$context-result-manifest.json"
  expected_ci=false
  [ "$context" != awx ] || expected_ci=true
  jq -e '.Command == "test-automation" and .Success == true and .ExitCode == 0' "$result"
  jq -e --arg provider "$context" --argjson is_ci "$expected_ci" \
    --arg commit "$(git -C "$repository" rev-parse HEAD)" \
    '.CiProvider == $provider and .IsCi == $is_ci and .CiBuildId == "1234"
     and .CiRunNumber == "7" and .CiWorkflowName == "Rexo Integration Workflow"
     and .CiActor == "integration-test-user" and .CommitSha == $commit and .Success == true' \
    "$manifest"
  jq '{Command, Success, ExitCode}' "$result"
  jq '{CiProvider, IsCi, CiBuildId, CiRunNumber, CiWorkflowName, CiActor, Branch, CommitSha, Success, ExitCode}' "$manifest"
  if grep -qE 'synthetic-(awx|ansible)-(individual|api|collection)-value' "$result" "$manifest"; then
    printf '%s\n' 'FAIL: A synthetic credential appeared in the structured output.' >&2
    return 1
  fi
}

run_local_simulation awx
run_local_simulation ansible
```

Expected outcomes: both `CommandResult` files have `Command: "test-automation"`, `Success: true`,
and `ExitCode: 0`; the run manifests report `CiProvider: "awx"` / `IsCi: true` and
`CiProvider: "ansible"` / `IsCi: false`, respectively. Both manifests also contain the supplied
run metadata and the Git branch/commit from the temporary repository. The shell script prints
only its pass/fail message, never a credential. The JSON files are
`artifacts/awx-result.json` and `artifacts/ansible-result.json`; their sidecars are
`artifacts/awx-result-manifest.json` and `artifacts/ansible-result-manifest.json`. The trap
removes the entire temporary fixture and its outputs unless `KEEP_FIXTURE=1` was supplied.
If retained, copy only `.rexo/rexo.yaml` and `verify.sh` into a dedicated test project/checkout
for live verification (do not commit result files). Remove the retained temporary directory
when finished. The clean `env -i` simulation assumes `rx` and its runtime are reachable using
the retained `PATH` and `HOME`; if your installation requires an additional non-sensitive runtime
setting such as `DOTNET_ROOT`, explicitly allowlist it rather than inheriting the whole environment.

This synthetic local simulation checks Rexo's process-environment contract, schema/config loading,
route selection, secret mapping, child execution, structured results, and manifests. It does not
prove that an AWX controller or Ansible installation supplies the same variables.

### Live standalone Ansible test

Retain the local fixture as described above, or recreate its two files in a dedicated Git
checkout on the host that runs `rx`. Use the absolute checkout path as `rexo_repository`.
Save the following playbook as `verify-ansible.yml` (the values are deliberately synthetic):

```yaml
---
- name: Verify Rexo through standalone Ansible
  hosts: localhost
  connection: local
  gather_facts: false
  tasks:
    - name: Execute synthetic verification
      ansible.builtin.command:
        argv: [rx, --json-file, artifacts/ansible-live.json, test-automation]
        chdir: "{{ rexo_repository }}"
      environment:
        REXO_AUTOMATION_CONTEXT: ansible
        REXO_AUTOMATION_JOB_ID: standalone-test
        REXO_AUTOMATION_JOB_NAME: Rexo Integration Test
        REXO_TEST_ANSIBLE_INDIVIDUAL_KEY: synthetic-ansible-individual-value
        APP_ANSIBLE_API_KEY: synthetic-ansible-api-value
        APP_ANSIBLE_COLLECTION_KEY: synthetic-ansible-collection-value
      register: rexo_result
      changed_when: false
      when: not ansible_check_mode
```

From a shell without named or generic CI markers, run:

```bash
ansible-playbook -i localhost, verify-ansible.yml -e "rexo_repository=/absolute/path/to/fixture"
```

Inspect `artifacts/ansible-live.json` and `artifacts/ansible-live-manifest.json` in the fixture.
Expect success, exit code zero, provider `ansible`, `IsCi: false`, job ID `standalone-test`, and
the fixture Git commit. The verification script checks all three mapped synthetic credentials.

### Live AWX credential and execution test

1. Create a dedicated non-production AWX project containing the fixture configuration and
   verification script. Install the Rexo build in the job's execution-environment image.
2. Create a custom test credential type with three secret string fields named `individual_key`,
   `api_key` and `collection_key` (see the earlier [credential example](#awx-credential-injection)).
   Use the following Injector Configuration:

   ```yaml
   env:
     REXO_TEST_AWX_INDIVIDUAL_KEY: "{{ individual_key }}"
     APP_AWX_API_KEY: "{{ api_key }}"
     APP_AWX_COLLECTION_KEY: "{{ collection_key }}"
   ```

   Create a credential of that type with values `synthetic-awx-individual-value`,
   `synthetic-awx-api-value` and `synthetic-awx-collection-value`, respectively.
3. Add the following playbook to the test project. Set `rexo_repository` to the checkout
   directory inside the execution environment; if the playbook is at the fixture root,
   `playbook_dir` is suitable.

```yaml
---
- name: Verify Rexo through AWX
  hosts: localhost
  connection: local
  gather_facts: false
  vars:
    rexo_repository: "{{ playbook_dir }}"
  tasks:
    - name: Execute synthetic verification
      ansible.builtin.command:
        argv: [rx, --json-file, artifacts/awx-live.json, test-automation]
        chdir: "{{ rexo_repository }}"
      environment:
        REXO_AUTOMATION_CONTEXT: awx
        REXO_AUTOMATION_JOB_ID: "{{ awx_job_id | string }}"
        REXO_AUTOMATION_JOB_NAME: "{{ awx_job_template_name | default('') }}"
        REXO_AUTOMATION_WORKFLOW_NAME: "{{ awx_workflow_job_name | default('') }}"
        REXO_AUTOMATION_ACTOR: "{{ awx_user_name | default('') }}"
      register: rexo_result
      changed_when: false
      no_log: true
      when: not ansible_check_mode

    - name: Read the run manifest
      ansible.builtin.slurp:
        src: "{{ rexo_repository }}/artifacts/awx-live-manifest.json"
      register: rexo_manifest_file
      no_log: true
      when: not ansible_check_mode

    - name: Parse the manifest privately
      ansible.builtin.set_fact:
        rexo_manifest: "{{ rexo_manifest_file.content | b64decode | from_json }}"
      no_log: true
      when: not ansible_check_mode

    - name: Verify actual AWX metadata
      ansible.builtin.assert:
        that:
          - rexo_manifest.CiProvider == 'awx'
          - rexo_manifest.IsCi | bool
          - rexo_manifest.CiBuildId | string == awx_job_id | string
          - rexo_manifest.Success | bool
          - rexo_result.rc == 0
      when: not ansible_check_mode

    - name: Publish selected synthetic test results
      ansible.builtin.set_stats:
        data:
          rexo_verification_succeeded: true
          rexo_automation_job_id: "{{ awx_job_id | string }}"
        per_host: false
        aggregate: false
      when: not ansible_check_mode
```

4. Create a test job template using the project, playbook, execution environment and synthetic
   credential. Launch it and verify that the command and metadata assertions succeed. This
   demonstrates actual credential injection as well as the context bridge. The result files
   are local to the execution environment and may disappear after job cleanup; use the safe
   test assertions, not the availability of a local file after job completion, as evidence.

For a negative test, attach a separate test credential with an incorrect synthetic value.
The command must fail and the successful `set_stats` task must not run. Do not modify a production
credential. For remote-host execution, use a remote-targeted play with the fixture and Rexo installed
on that host; deliberately supply the three synthetic values to the task environment instead of
assuming the controller's injected credential is automatically forwarded.

### Live AWX workflow test

Create a second test job template with the following playbook and connect it to the first job's
success edge in an AWX workflow. The first job publishes only the two allowlisted fields above.

```yaml
---
- name: Verify Rexo workflow artifact propagation
  hosts: localhost
  connection: local
  gather_facts: false
  tasks:
    - name: Require the upstream verification result
      ansible.builtin.assert:
        that:
          - rexo_verification_succeeded is defined
          - rexo_verification_succeeded | bool
          - rexo_automation_job_id is defined
          - rexo_automation_job_id | string | length > 0
```

Launch the workflow and verify both jobs succeed. Do not pass the original credentials or full
result files through workflow artifacts. For real operations, keep credential access attached to
each authorized job independently.

### Verification status and evidence

The local synthetic AWX and Ansible simulations were performed using a Windows source-built CLI
at revision `5084e7b` with an equivalent native Windows verification script. The POSIX fixture
above and actual standalone Ansible, AWX execution-environment, remote-host, credential-injection
and workflow tests have not been independently run. These examples describe the documented
integration contract, not certified compatibility across all controller versions.

For each live test, record the Rexo revision/version, AWX or Ansible version, OS or execution
environment image, execution location, observed provider and CI classification, non-sensitive
metadata, and outcome. Record the scenarios separately. Do not dump the process environment,
extra variables, or real credentials. Keep or transfer only necessary non-sensitive test evidence.

| Symptom | Check |
| --- | --- |
| Context is local or generic CI | Confirm the `REXO_AUTOMATION_CONTEXT` marker reaches the actual `rx` process and has value `awx` or `ansible`. |
| Job fields are missing | Pass the documented `REXO_AUTOMATION_*` variables explicitly; optional metadata is not inferred. |
| AWX branch/environment is unresolved | Supply the existing source branch or environment explicitly; project and inventory metadata are not used for inference. |
| Secret route is not selected | Check exact runtime identity, provider-chain order, and whether the marker is present; provider identity and runtime selector are independent. |
| Collection is rejected | Add a meaningful `prefix` or explicit `include` list; unrestricted process-environment imports are prohibited. |
| Later workflow job has no result | Publish selected values with `set_stats`; Rexo stdout and JSON files are not AWX workflow artifacts. |

## References

- [AWX job templates and job variables](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/job_templates.html)
- [AWX custom credential types](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/credential_types.html)
- [Ansible task environment](https://docs.ansible.com/projects/ansible/latest/playbook_guide/playbooks_environment.html)
- [Ansible `set_stats`](https://docs.ansible.com/projects/ansible/latest/collections/ansible/builtin/set_stats_module.html)
- [AWX workflows](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/workflows.html)
- [Secret collections](../configuration/secret-collections.md)
- [Execution environments](../configuration/environments.md)
- [Structured output contract](../configuration/output-contract.md)

