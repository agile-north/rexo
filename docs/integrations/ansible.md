# AWX and Ansible integration

AWX and Ansible can inject environment inputs for
[dynamic secret selectors](../configuration/secrets.md#dynamic-secret-selectors);
this does not authenticate a provider or change Rexo environment selection.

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
credential and execution test, see the [maintainer fixture](ansible-verification.md#reproducible-local-synthetic-fixture).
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

Empty values are omitted. Metadata longer than 4,096 characters or containing control or multiline
characters is omitted without failing execution. A conservative filter also omits common shell
syntax characters from descriptive fields; this currently excludes some otherwise valid job names
containing parentheses or quotes. Actor identities may contain `@`. Validated job URLs may contain
percent-encoded path characters and an ordinary `#` fragment, but not credentials or a literal `?`
(including in a fragment). Malformed percent escapes and non-HTTP(S) URLs are omitted. Do not
include encoded control characters, tokens, credentials, or other sensitive data in a URL. Rexo
does not derive a URL or make a network request.

These values remain untrusted descriptive metadata. Rexo exposes them through `CiInfo`, supported
`{{ci.*}}` templates, structured outputs and run manifests; detected context is also reported by
diagnostics. Native commands use the platform shell, and container commands use the configured
entrypoint or `/bin/sh -c`. The metadata character filter is defense in depth, not shell escaping or
a complete injection defense. Rexo does not make metadata safe for executable command text. Do not
interpolate it into a shell command without validation or quoting appropriate to the target
execution context. Metadata does not establish identity, authorization, publication permission,
source branch or deployment environment.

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
When `provider: auto` is used, AWX selects the `awx` alias and standalone Ansible selects
`ansible`; automatic routing remains environment-backed and does not query credential stores.
See the [automatic-routing reference](../configuration/secrets.md#automatic-runtime-backed-routing).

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

For a complete test repository, assertions, cleanup/retention instructions, and step-by-step live
Ansible, AWX credential, remote-host and workflow verification, see the companion
[maintainer verification guide](ansible-verification.md). The local Windows synthetic contract
was tested; real AWX and standalone Ansible interoperability is not yet established.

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
