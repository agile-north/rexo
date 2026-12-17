# Configuration Reference

Start with [Getting started](../getting-started.md) for a complete runnable configuration, or the [CLI reference](../cli.md) for invocation and inspection. This reference covers the configuration contract.

For GitHub test and coverage display, see [reporting policies](../embedded/github-reports.md):
import `embedded:github-tests` / `embedded:github-coverage` after the test toolchain and
configure their documented vars instead of duplicating reporting in workflow steps.

For embedded templates, built-in lifecycle defaults, options, and usage examples,
see [Embedded Policies Reference](../embedded/README.md).

For runtime builtin contracts (inputs, calls, outputs, exit behavior),
see [Builtins Reference](../builtins/README.md).

For machine-readable CLI output and sidecar run-manifest fields,
see [Output Contract](./output-contract.md).

For the complete safe/full variable catalogs, provider destinations, run-step environment, and
release-gating recipes, see [CI/CD Emission Reference](./ci-output-emission.md).

For GitHub tags and releases without workflow scripting, opt into
[embedded:github-release](../embedded/github-release.md); it includes configurable vars,
container/native execution, local usage, and a minimal GitHub Actions workflow.

For detailed run-step container wrapping behavior (scope, defaults, env precedence,
fallback, and validation), see [Containerized Run Steps](./containerized-run.md).

For dotenv loading, ambient inheritance, allowlists and run-step environment precedence, see
[Runtime environment controls](runtime.md#runtimeenvironment). These controls are separate from
logical execution-environment selection and do not isolate Rexo-managed tools or secret providers.

For CLI config overrides, see [CLI Overrides](./overrides.md).

For credential configuration, see [Secrets](./secrets.md) for individual items and shared concepts, and [Secret Collections](./secret-collections.md) for bulk provider imports, property defaults, provider capabilities and examples.
For portable provider source identifiers, see [dynamic secret selectors](secrets.md#dynamic-secret-selectors).

For AWX and standalone Ansible execution context, secret providers, and structured workflow results,
see the [AWX and Ansible integration guide](../integrations/ansible.md).

For branch-based environment selection, the `usesEnvironment`/`requiresEnvironment` command
opt-ins, cross-CI examples, and promotion, see [Execution Environments](./environments.md).

Default repository configuration file: **`.rexo/rexo.yaml`**

YAML and JSON are equally supported: both formats are validated against the same JSON Schema
and deserialized identically. `rx init` writes YAML by default (`--format json` for JSON).

Supported config locations (first match wins; YAML before JSON in each location):

1. `.rexo/rexo.yaml`, `.rexo/rexo.yml`, `.rexo/rexo.json` (default location)
2. `rexo.yaml`, `rexo.yml`, `rexo.json` (repo root)
3. Backward-compatible fallback: `.repo/repo.yaml|yml|json`, then `repo.yaml|yml|json` in root

Policy files use the same order: `.rexo/policy.*`, root `policy.*`, then `.repo/policy.*`.

If more than one candidate exists, Rexo uses the first match and prints a warning naming the
ignored files (also reported by `rx doctor` as `config-duplicates`).

Use `rx config explain <property.path>` to inspect a value from the effective merged
configuration; with `--environment <name>`, the selected environment overlay is included.
Sensitive property names and nested credentials are redacted. Its JSON output
identifies applicable merged policy, repository config files that declare the property (including
resolved local `extends` and overlays), selected environment overlays that change the value, and
CLI `--set` layers in precedence order. Policy source files remain grouped; the repository file
list identifies declarations rather than resolving field-level merge behavior.

Use `rx config resolved --provenance` to emit the effective configuration with sensitive values
redacted alongside repository config files, the merged policy group, and CLI `--set` property paths
(override values are omitted). Repository file paths indicate declarations rather than exact
field-level merge ownership.

With `--environment <name>`, `rx config resolved` reports the selected environment's effective
configuration and its base configuration separately. This inspection shows the overlay regardless
of whether an individual command opts in with `usesEnvironment: true`.

## Remote policy lockfile

Policy sources declared in `policySources` or `REXO_POLICY_SOURCES` can be content-locked in
`.rexo/rexo.lock.yaml`:

```bash
rx update   # resolve configured sources and write source SHA-256 entries
rx restore  # require and verify a lock entry for each configured source
```

The lockfile records source references and content hashes only; URLs containing embedded
user information are rejected. When a lockfile exists, matching sources must retain their locked
content. Unlocked sources remain allowed for ordinary commands in existing repositories unless
strict locking is enabled with `REXO_POLICY_REQUIRE_LOCKED=true`; `rx restore` always requires
complete lock coverage. It never updates the lockfile; `rx update` deliberately refreshes it.
A source-resolution or hash error fails loading rather
than silently dropping that policy. Network cache fallback is reported and locked HTTP content is
still hash-checked.

`rx check` reports whether a policy lockfile is present and warns when configured sources are not
locked (or fails in strict-lock mode). `rx doctor` reports the CLI/config schema identity and
whether a local policy and policy lockfile are present.
`rx check` validates configured artifact source paths and provider availability, including automatic
version-provider detection and direct environment-backed version inputs, without printing values.
It also validates automatic collection configuration without retrieving secret values.
It does not resolve configured secret providers or contact artifact registries. Credential preflight
reports direct process/environment-file presence only; warnings may not account for provider-backed
secrets. Use `rx secrets doctor` or `rx secrets preflight` for active provider resolution. Use `rx plan --push` when the configured lifecycle provides it to inspect policy and
credential eligibility without publishing.

## CLI workflow and safety

- `rx list [--include-hidden]` discovers effective commands and aliases. `rx explain <command> [--json]` shows generated usage, static documentation, arguments, options, examples and execution details without executing the inspected command. `rx ui` provides an interactive command browser and execution view. See [Command documentation](commands.md#command-documentation-and-discovery) and the [CLI reference](../cli.md).
- `rx doctor` performs lightweight runtime/tool availability checks. `rx check [--strict]` inspects
  the effective repository configuration without building, publishing, deploying, resolving configured
  secret providers, or contacting artifact registries. It reports direct credential presence only,
  never values. Errors fail the check; warnings fail only in strict mode.
- `rx graph <command> [--format text|json|mermaid]` displays the effective configured steps without
  printing shell command bodies. `rx completion bash|zsh|fish|powershell` prints a basic completion
  script for the selected shell.
- `rx config explain <property.path>` displays an effective value with sensitive values redacted and
  reports applicable policy, repository files declaring the property (including local `extends`
  and overlays), and CLI `--set` source layers. Policy source files remain grouped.
- `NO_COLOR` disables color by default; `--no-color` and `--color` override it. `--non-interactive`
  disables prompts and prevents opening `rx ui`.
- `rx update` refreshes `.rexo/rexo.lock.yaml`; `rx restore` verifies every configured remote policy
  source against it without updating the lock. `REXO_POLICY_REQUIRE_LOCKED=true` requires lock
  coverage during ordinary commands.
- `rx environment resolve --json` explains explicit and automatic environment selection.
- `rx --environment <name> promote <run-manifest.json>` copies exactly one local file artifact
  after verifying its recorded SHA-256. See [Execution Environments](./environments.md).

---

## Schema Contract (required)

Every config file must declare its schema and version. In YAML:

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
schemaVersion: "1.0"
name: my-repo
```

In JSON:

```json
{
  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
  "schemaVersion": "1.0",
  ...
}
```

- `$schema`: the canonical URL `https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json` (recommended), or the relative `rexo.schema.json` / `../rexo.schema.json` for local-only use
- `schemaVersion`: must be `"1.0"` (in YAML, an unquoted `1.0` is also accepted)

### YAML specifics

- The `# yaml-language-server: $schema=...` modeline gives editors intellisense (completion, hover,
  validation). Rexo also accepts the modeline **instead of** a `$schema` key; if both are present
  they must match.
- Scalars follow the YAML 1.2 core schema: `true`/`false`, integers, floats, and `null`/`~` are typed;
  everything else (including `yes`/`no`/`on`/`off`) is a string. Quote values to force a string
  (for example `"true"` or `"1.0"`), or use an explicit `!!str` tag.
- Anchors, aliases, and `<<` merge keys are supported. Duplicate keys and multi-document files are errors,
  and parse errors report the file, line, and column.

### Editor intellisense

- **VS Code**: install the Red Hat *YAML* extension (`redhat.vscode-yaml`). The modeline is picked up
  automatically. Relative modeline paths resolve against the YAML file's directory, so
  `rx init --schema-source local` writes the schemas next to the config in `.rexo/`.
- **JetBrains IDEs**: the modeline is honoured natively; alternatively map `.rexo/rexo.yaml` to the schema under
  *Settings → Languages & Frameworks → Schemas and DTDs → JSON Schema Mappings*.
- Without a modeline you can map files in VS Code settings:

  ```json
  "yaml.schemas": {
    "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json": [".rexo/rexo.yaml", ".rexo/rexo.yml", "rexo.yaml", "rexo.yml"],
    "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json": [".rexo/policy.yaml", ".rexo/policy.yml", "policy.yaml", "policy.yml"]
  }
  ```

The schema annotations now include both `description` and `markdownDescription` on the main config sections. Editors that understand JSON Schema Markdown will show richer hover text and defaults; simpler tools can keep using the plain `description` text.

The loader validates against the embedded schema (or a local `rexo.schema.json`) via NJsonSchema before
deserializing. Missing/unsupported metadata or schema violations cause a hard failure.

To temporarily bypass rexo schema validation during local experimentation, set
`REXO_DISABLE_SCHEMA_VALIDATION=true` before running Rexo. When enabled, metadata
checks (`$schema`, `schemaVersion`) and NJsonSchema validation are skipped for rexo
configuration loading.

Policy files (`policy.yaml`/`policy.yml`/`policy.json`) follow the same contract, using:

- `$schema`: `https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json` (recommended), or `policy.schema.json` / `../policy.schema.json`
- `schemaVersion`: must be `"1.0"`

When `rx init --schema-source local --with-policy` is used, both schema files are written to `.rexo/`:

- `.rexo/rexo.schema.json`
- `.rexo/policy.schema.json`

---

## Top-level Structure

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
  "schemaVersion": "1.0",
  "name": "my-repo",
  "description": "Optional description",

  // Inherit from one or more base configs (local paths, resolved relative to this file)
  "extends": ["./base/rexo.json"],

  // Opt-in remote policy sources (version-controlled, lower priority than REXO_POLICY_SOURCES)
  "policySources": [
    "nuget:MyOrg.Policies@1.2.0#policies/standard.json"
  ],

  "commands": { ... },
  "aliases": { ... },
  "vars": { ... },        // template vars ({{vars.*}}), deep-merged across layers
  "containers": { ... },  // reusable container definitions (see containerized-run.md)
  "versioning": { ... },
  "artifacts": [ ... ],
  "secrets": { ... },
  "settings": { ... },
  "environments": { ... },
  "environmentSelection": { ... },
  "capabilities": { ... },
  "runtime": { ... },
  "outputs": { ... }
}
```

## Artifact lifecycle groups

NuGet declarations may use top-level `discover.include` / `discover.exclude` to
expand project globs into individual package artifacts. Discovery inherits the
declaration's group and settings, and runs only after group selection. See
[NuGet project discovery](../artifacts/nuget.md#discover-projects-with-globs) for
syntax, SDK evaluation requirements and failure behavior.

Assign an optional top-level `group` to put an artifact in an exclusive lifecycle lane.
Artifacts without a group remain in the implicit `default` lane:

```yaml
artifacts:
  - type: generic
    name: runtime-package
  - type: generic
    name: contract-package
    group: contracts
```

Artifact operations select the default lane unless a selector is supplied:

```powershell
rx plan
rx release --artifact-group contracts --push
rx release --all-artifact-groups --push
```

For example, a repository that ships runtime packages alongside public API/abstractions packages
can put the contracts in `group: contracts`. A contracts-only release lets downstream integrators
consume interface changes without republishing unchanged runtime packages; a runtime-only fix
likewise avoids republishing unchanged contracts. Use `--all-artifact-groups` when coordinating a
release of every configured artifact.

Group matching is case-insensitive. Names may contain ASCII letters, digits, `.`, `_`, and `-`;
`default` is reserved and should be represented by omitting `group`. Selecting an unknown group
or a missing default lane fails safely and lists the configured groups. A repository with no
artifacts keeps its existing empty-artifact behavior.

`--artifact-group <name>` selects one named group; `--all-artifact-groups` selects every artifact,
both grouped and ungrouped. These options cannot be combined. Groups filter artifact planning,
build, tag, push, manifests, and verified artifact handoff inventories. They do not change the
repository version, source builds, tests, verification, credentials, hooks, or arbitrary repository
commands. Every selection uses the same resolved repository version, so groups are artifact
selection lanes, not independent version tracks. See [Artifact lifecycle builtins](../builtins/artifacts.md)
for a complete package example.

## Fully Emitted Effective Defaults

When optional fields are omitted, runtime behavior applies defaults. The example below
shows the effective values used by built-ins (not a requirement to persist every field in your file).

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
  "schemaVersion": "1.0",
  "name": "my-repo",

  "commands": {},
  "aliases": {},
  "artifacts": [],

  "versioning": {
    "provider": "auto",
    "fallback": "0.1.0-local",
    "settings": {}
  },

  "outputs": {
    "emit": true,
    "precreateDirectories": false,
    "root": "artifacts",
    "tests": {
      "results": "~/tests",
      "coverage": "~/tests/coverage",
      "reports": "~/tests/reports"
    },
    "analysis": {
      "reports": "~/analysis",
      "sarif": "~/analysis/sarif"
    },
    "security": {
      "audit": "~/security/audit.json",
      "reports": "~/security",
      "sarif": "~/security/sarif"
    },
    "packages": "~/packages",
    "manifests": {
      "emit": false,
      "path": "~/manifests",
      "commandMode": "aggregate",
      "commandDetail": "summary"
    },
    "logs": "~/logs",
    "temp": "~/tmp"
  },

  "runtime": {
    "dryRun": false,
    "environment": {
      "loadFiles": true,
      "inherit": true
    },
    "push": {
      "enabled": true,
      "noPushInPullRequest": false,
      "requireCleanWorkingTree": false,
      "branches": []
    },
    "commands": {
      "maxDepth": 5,
      "echo": "summary"
    }
  }
}
```

Notes:

- These are defaults for supported `outputs` and `runtime` fields, not fields that must be written to a config file.
- `outputs.tests`, `outputs.analysis`, and `outputs.security` configure output locations only; test and analysis commands are provided by policy overlays.
- Paths beginning with `~/` resolve under `outputs.root`.
- `commands`, `aliases`, and `artifacts` are shown as empty here for completeness; they are optional in config files.

---

## `extends` — Config Merge Pipeline

`extends` accepts an array containing either local file paths or embedded policy
template references.

Supported entry types:

- Local path: `./base/rexo.json`
- Embedded template: `embedded:standard`, `embedded:dotnet`, `embedded:none`, …

Merge behavior:

- Circular references are detected and rejected.
- Configs are merged breadth-first.
- Child properties generally win over base properties. Command definitions have their own composition rules, including policy continuation steps and explicit merge modes; see [Commands](commands.md#command-merge-and-step-operations).
- Alias maps merge by name; child entries take priority.
- `vars` and `settings` are **deep-merged**: nested objects merge key by key, so a child can change
  `vars.dotnet.analyze.sarif.enabled` without restating the rest of `vars.dotnet`. Scalars and arrays
  are replaced.
- `containers` registries merge by name, field by field (child wins).

### Configuration layer precedence

| Layer (lower to higher) | Contribution |
| --- | --- |
| Config-declared `policySources` | Remote policy defaults and commands. |
| `REXO_POLICY_SOURCES` | Environment-declared policy sources merged over config-declared sources. |
| Discovered local `policy.*` | Local policy merged over remote sources. |
| Repository configuration | Effective repo config including its `extends` graph; repository defaults/commands/aliases win over the separate policy layer. |
| CLI `--set` | Overrides effective base configuration for the invocation. |
| Selected environment | Additional overlay for commands opting in with `usesEnvironment: true`. |
| Reapplied CLI `--set` | Highest precedence in the selected environment view. |

This describes runtime layer ordering, not a universal deep merge for every property. Command composition within `extends` and policy merges has its own rules; option objects are replaced by key, and scalars/arrays generally replace rather than concatenate. See [commands](commands.md#command-merge-and-step-operations), [environment overlays](environments.md), and [CLI overrides](overrides.md). Use `rx config resolved --provenance` or `rx config explain <path>` for declared source information; these are not exact field-ownership reports.

### Policy parity: policies supply defaults

Policies (embedded, local policy files, or `policySources`) may declare shared sections of the
repository contract: `vars`, `settings`, `containers`, `outputs`, `runtime`, `versioning`,
`secrets`, and their own `extends`. Policy values are **only defaults** — they are layered underneath
the repository config, and the repository always wins. This is how stack policies such as
`embedded:dotnet` ship opt-in switches (e.g. `vars.dotnet.analyze.sarif.enabled: false`) that you
flip in your own config without overriding the policy's commands. Policies use their own [schema](../../policy.schema.json), not every repository property is valid in a policy.

### Minimal-by-default lifecycle

Rexo now uses an explicit lifecycle model. If you do not set `extends`, no embedded policy
commands are added automatically. An artifacts-only config remains minimal until you opt in
to a policy template.

This is intentional so Rexo can be used as a lightweight command/alias runtime without becoming a build/release tool unless a policy is selected.

To keep a config explicitly minimal, include `embedded:none` in `extends`:

```json
{ "extends": ["embedded:none"] }
```

`embedded:none` is an empty policy that carries no commands or aliases. It is useful for
making minimal intent explicit in shared templates.

### Policy template stacking

When a toolchain policy such as `embedded:dotnet` is selected, stack it after
`embedded:standard` so the shared lifecycle commands (`verify`, `release`, and artifact
operations) compose with toolchain commands such as `restore`, `format`, and `security`:

```json
{ "extends": ["embedded:standard", "embedded:dotnet"] }
```
If you want generic git tag creation on push, stack `embedded:git-tag` alongside `embedded:standard`:

```json
{ "extends": ["embedded:standard", "embedded:git-tag"] }
```

The shared embedded policies compose by command name. The order in `extends` controls
the final command sequence and any merged option metadata.

This is what `rx init` generates automatically when `--with-policy` is used with a
recognized policy template that is not `standard`.

### Command naming convention

Lifecycle commands provided by policy templates (`build`, `test`, `verify`, `release`,
etc.) are designed to be the primary entry points. Project-specific developer convenience
commands should use a `local` prefix to avoid name collisions:

- **Policy lifecycle**: `build`, `test`, `verify`, `release` (from `embedded:standard`)
- **Project-specific**: `local build`, `local test` (scaffolded by `rx init`)

This allows both sets of commands to coexist cleanly. `rx local build` runs your
project's custom build step; `rx build` runs the full policy-driven lifecycle.

Examples:

```json
{ "extends": ["embedded:standard"] }
```

```json
{ "extends": ["embedded:standard", "embedded:dotnet"] }
```

```json
{ "extends": ["embedded:none"] }
```

```json
{ "extends": ["embedded:dotnet", "../../shared/rexo.json"] }
```

```json
{
  "name": "orders-api",
  "artifacts": [
    {
      "type": "docker",
      "name": "api",
      "settings": { "image": "ghcr.io/acme/orders-api" }
    }
  ]
}
```

The last example remains minimal until you explicitly add an `extends` entry.

---

## Runtime capability requirements

Use `rx capabilities --json` to inspect the active runtime's capability contract. Configurations and policies can require supported capabilities explicitly:

```yaml
capabilities:
  contractVersion: "1.0"
  required:
    - commands.step-ops.v1
    - outputs.contract.v1
```

An unsupported required capability or incompatible declared contract version fails configuration loading. Use the actual catalog returned by the runtime rather than inventing capability names. This contract is separate from the configuration schema version; it does not load plugins or grant privileges.

## Configuration Sections

Detailed reference for each config section:

- [Commands](commands.md) — Define command workflows with options, args, and steps
- [Versioning](versioning.md) — Configure version providers and auto-detection
- [Artifacts](../artifacts/README.md) — Configure artifact build/tag/push workflows
- [Secrets](secrets.md) — Individual secrets, provider chains, and automatic runtime-backed routing
- [Secret collections](secret-collections.md) — Bulk imports, required and optional members, filtering, atomic fallback, provider capabilities and chains
- [Runtime](runtime.md) — Run-step environment controls, output paths, push policy and command defaults
- [Template Variables](templates.md) — Use dynamic variables in step commands
- [Execution environments](environments.md) — Selection, overlays and local promotion
- [Containerized steps](containerized-run.md) — Host/container execution
- [CLI overrides](overrides.md) — Invocation-specific settings
- [Output contract](output-contract.md) — Structured results and manifests
- [CI/CD emission](ci-output-emission.md) — CI variables, outputs and publication gates
