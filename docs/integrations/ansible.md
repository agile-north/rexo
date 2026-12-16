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

The marker is an externally supplied process value, not authentication, authorization, proof of
platform identity, or approval to deploy or publish.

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
or query parameters; a UI fragment is allowed. Do not include tokens, credentials, or other
sensitive data in it. Rexo does not derive a URL or make a network request.

Metadata is deliberately not copied to the repository name, branch, tag, pull-request state,
commit SHA, or run attempt. Rexo's Git detector remains authoritative for the repository being
executed. In particular, AWX project SCM metadata may describe a different checkout.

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

Optional AWX variables are defaulted because scheduled, callback, and independently launched jobs
may not provide the same metadata. The marker alone is sufficient to identify the requested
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

When `rx` runs on a managed host rather than on AWX's execution environment, install Rexo and
provide the repository and required tools on that host. Explicitly pass only the needed metadata
to the task environment. Controller-side files, tools, and credentials are not automatically
available remotely. Privilege escalation and connection settings may change which environment
variables the process sees; do not preserve or forward the full environment across privilege
boundaries.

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
command.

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

An unrestricted environment collection is invalid. Existing process-variable precedence,
file-backed environment behavior, collection ownership, atomic fallback, mappings, template
exposure, and masking are unchanged. A source value is not proof that it came from AWX; the
orchestrator must explicitly supply it.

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

Use Rexo's existing `--json-file` option instead of parsing human-readable output:

```bash
rx --json-file /tmp/rexo-result.json verify
```

The file contains the existing `CommandResult`; Rexo also writes a neighboring run-manifest
sidecar. See the [output contract](../configuration/output-contract.md) for field names,
serialization, and sidecar naming. Do not publish the complete result or manifest to an AWX
workflow.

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

This fixture is supported on POSIX shells (Linux, macOS, or WSL) and requires Git, `rx` on `PATH`,
`jq`, and a POSIX `sh`. It uses only synthetic values and requires neither AWX nor Ansible.
`rx secrets doctor` loads and validates the fixture against the installed CLI's schema before
resolving the synthetic values.

```bash
set -eu

test_root="$(mktemp -d)"
trap 'rm -rf "$test_root"' EXIT
repository="$test_root/repository"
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
git -C "$repository" commit -q -m "Add synthetic Rexo fixture"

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
      "$rx_bin" secrets doctor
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
      "$rx_bin" secrets preflight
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
      "$rx_bin" --json-file "artifacts/$context-result.json" test-automation
  )

  jq '{Command, Success, ExitCode}' "$repository/artifacts/$context-result.json"
  jq '{CiProvider, IsCi, CiBuildId, CiRunNumber, CiWorkflowName, CiActor, Branch, CommitSha, Success, ExitCode}' \
    "$repository/artifacts/$context-result-manifest.json"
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
removes the entire temporary fixture and its outputs.

This synthetic local simulation checks Rexo's process-environment contract, schema/config loading,
route selection, secret mapping, child execution, structured results, and manifests. It does not
prove that an AWX controller or Ansible installation supplies the same variables.

### Run the fixture under Ansible or AWX

Keep the same checkout and fixture. For standalone Ansible, execute the command on the host that
has the checkout and `rx`; pass the Ansible-specific synthetic values in task `environment`:

```yaml
- name: Verify the fixture through standalone Ansible
  ansible.builtin.command:
    argv:
      - rx
      - --json-file
      - artifacts/ansible-result.json
      - test-automation
    chdir: "{{ rexo_repository }}"
  environment:
    REXO_AUTOMATION_CONTEXT: ansible
    REXO_AUTOMATION_JOB_ID: "{{ ansible_run_id | default('standalone-test') }}"
    REXO_AUTOMATION_JOB_NAME: Rexo Integration Test
    REXO_TEST_ANSIBLE_INDIVIDUAL_KEY: "{{ synthetic_ansible_individual_key }}"
    APP_ANSIBLE_API_KEY: "{{ synthetic_ansible_api_key }}"
    APP_ANSIBLE_COLLECTION_KEY: "{{ synthetic_ansible_collection_key }}"
  register: rexo_result
  changed_when: false
  when: not ansible_check_mode
```

In AWX, use the same task and checkout inside the configured execution environment, set
`REXO_AUTOMATION_CONTEXT: awx`, and provide the AWX-specific synthetic source variables through a
dedicated test credential or other explicitly approved task environment. For execution on a
remote managed host, install `rx` and the fixture there and deliberately pass only the values the
task needs; a controller-side credential is not automatically forwarded to the remote host. For
an AWX workflow, publish only allowlisted non-sensitive fields with `ansible.builtin.set_stats`;
the JSON files and Rexo's generic CI stdout are not workflow artifacts.

The command remains a normal Ansible command task: a nonzero Rexo result fails the task, and the
check-mode guard skips execution. Use `--json-file` and inspect only the documented
`CommandResult` and run-manifest fields. In playbooks that read and parse the full result file,
`no_log: true` is applied to the `slurp` and parsing tasks so their registered content is not
echoed into task logs. `no_log` reduces accidental log exposure but is not a security boundary;
privileged local processes and external tools may still access environment values.

For live verification, use a dedicated non-production AWX job template and a dedicated synthetic
credential. Record the AWX/Ansible version, operating system or execution-environment image, Rexo
revision, execution location, provider identity, CI classification, selected route, result
fields, and outcome. Report standalone Ansible, AWX execution-environment/local execution, remote
managed-host execution, credential injection, and two-job workflow artifact propagation
separately. Do not dump the process environment or extra variables, use production credentials,
or claim unperformed tests succeeded.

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

