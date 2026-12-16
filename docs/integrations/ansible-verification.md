# AWX and Ansible — maintainer verification

This companion to the [integration guide](ansible.md) provides a synthetic, repeatable test of the
Rexo execution contract and separate procedures for live Ansible and AWX verification. Use a
non-production controller, test project and test credentials. Never substitute production secrets.

## Reproducible local synthetic fixture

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

## Live standalone Ansible test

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

## Live AWX credential and execution test

1. Create a dedicated non-production AWX project containing the fixture configuration and
   verification script. Install the Rexo build in the job's execution-environment image.
2. Create a custom test credential type (see the [credential example](ansible.md#awx-credential-injection)).
   Use the following Input Configuration:

   ```yaml
   fields:
     - id: individual_key
       type: string
       label: Synthetic individual key
       secret: true
     - id: api_key
       type: string
       label: Synthetic API key
       secret: true
     - id: collection_key
       type: string
       label: Synthetic collection key
       secret: true
   required: [individual_key, api_key, collection_key]
   ```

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
   `playbook_dir` is suitable. The fixture must be a real Git checkout accessible to Rexo, and
   the result location must be writable by the task user. If the controller mounts its project
   read-only or without Git metadata, prepare a separate writable test checkout first.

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
credential. For remote-host execution, change the AWX play's `hosts` to the intended test inventory group,
remove `connection: local`, and set `rexo_repository` to the absolute path of the fixture checkout
on the managed host. Add the three AWX source variables with the synthetic values above to the
command task's `environment`; do not assume the controller's injected credential is forwarded.
The `slurp` task will then read the remote result. Use a single test host for the job-level
`set_stats` output. Verify the manifest describes that remote checkout, not the AWX project.

## Live AWX workflow test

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

## Verification status and evidence

The local synthetic AWX and Ansible simulations were performed using a Windows source-built CLI
at revision `5084e7b` with an equivalent native Windows verification script. The POSIX fixture
above and actual standalone Ansible, AWX execution-environment, remote-host, credential-injection
and workflow tests have not been independently run. These examples describe the documented
integration contract, not certified compatibility across all controller versions.

For each live test, record the Rexo revision/version, AWX or Ansible version, OS or execution
environment image, execution location, observed provider and CI classification, non-sensitive
metadata, and outcome. Record the scenarios separately. Do not dump the process environment,
extra variables, or real credentials. Keep or transfer only necessary non-sensitive test evidence.

## References

- [AWX and Ansible integration](ansible.md)
- [Structured output contract](../configuration/output-contract.md)
- [AWX job variables](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/job_templates.html)
- [AWX credential types](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/credential_types.html)
- [AWX workflows](https://docs.ansible.com/projects/awx/en/24.6.1/userguide/workflows.html)
