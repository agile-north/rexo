---
applyTo: "rexo.yaml,rexo.yml,rexo.json,.rexo/**,policy.yaml,policy.yml,policy.json"
---

# Rexo configuration context

This repository uses [Rexo](https://github.com/agile-north/rexo) (`rx`) — a config-driven
repository automation CLI. Build, versioning, artifact, and release workflows are defined in a
single config file and run identically locally and in CI.

## Key files

| File | Purpose |
| ---- | ------- |
| `.rexo/rexo.yaml` (or `.rexo/rexo.json`, root `rexo.yaml`/`rexo.json`) | Main repo config: commands, versioning, artifacts, and output paths. YAML is the default; JSON is equally supported |
| `.rexo/policy.yaml` (or `.rexo/policy.json`, root `policy.*`) | Policy overlay: org-level commands and defaults |

## Documentation

- **CLI reference and command resolution**: https://github.com/agile-north/rexo/blob/release/next/docs/cli.md
- **Full configuration reference**: https://github.com/agile-north/rexo/blob/release/next/docs/configuration/README.md
- **Secret collections**: https://github.com/agile-north/rexo/blob/main/docs/configuration/secret-collections.md
- **Runtime environment controls**: https://github.com/agile-north/rexo/blob/main/docs/configuration/runtime.md#runtimeenvironment
- **Individual secrets and automatic routing**: https://github.com/agile-north/rexo/blob/release/next/docs/configuration/secrets.md
- **AWX and Ansible integration**: https://github.com/agile-north/rexo/blob/main/docs/integrations/ansible.md
- **Rexo schema** (all valid config fields with types): https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
- **Policy schema** (all valid policy fields with types): https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json
- **Architecture overview**: https://github.com/agile-north/rexo/blob/release/next/docs/ARCHITECTURE.md
- **CI/CD emission reference** (complete safe/full variables and gates): https://github.com/agile-north/rexo/blob/release/next/docs/configuration/ci-output-emission.md
- **GitHub release policy** (vars, guards, local/container use, Actions example): https://github.com/agile-north/rexo/blob/release/next/docs/embedded/github-release.md

## Quick reference

### Config file structure

YAML files start with a `# yaml-language-server: $schema=...` modeline for editor intellisense; the structure is identical to JSON (shown below).

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
  "schemaVersion": "1.0",
  "name": "my-repo",
  "extends": ["./base/rexo.json"],       // optional: inherit from other configs
  "policySources": ["nuget:MyOrg.Policies@1.0.0#policies/base.json"], // optional: remote policy sources (opt-in)
  "commands": { ... },
  "aliases": { ... },
  "versioning": { ... },
  "artifacts": [ ... ],
  "outputs": { ... }
}
```

### Commands and steps

```jsonc
"commands": {
  "build": {
    "description": "Build the project",
    "documentation": "Builds the configured project using the selected configuration.",
    "examples": ["rx build", "rx build --configuration Debug"],
    "options": { "configuration": { "type": "string", "default": "Release", "description": "Build configuration" } },
    "args":    { "target":        { "required": false } },
    "steps": [
      { "run": "dotnet build -c {{options.configuration}}" },
      { "uses": "builtin:resolve-version" },
      { "command": "test" }
    ]
  }
}
```

Use `description` for the short `rx list` summary; optional `documentation` and `examples`
are static text for `rx explain`, not executable templates. Add option and argument descriptions.
Generated usage is derived from the declaration; do not maintain a second usage grammar.
Documentation follows the command merge rules; do not assume an empty child field overrides
base metadata in every mode. See the commands reference for precedence.

Each step uses exactly one of:
- `"run"` — shell command (supports `{{variable}}` templates)
- `"uses"` — built-in primitive (see below)
- `"command"` — delegate to another configured command

### Built-ins and policy commands

| Primitive | Purpose |
| --- | --- |
| `builtin:validate` | Validate the loaded config |
| `builtin:resolve-version` | Run the version provider; populate `context.Version` |
| `builtin:build-artifacts` | Build all configured artifacts |
| `builtin:tag-artifacts` | Tag artifacts with version tags |
| `builtin:push-artifacts` | Push artifacts; write `<outputs.root>/manifest.json` only when `outputs.emit` and `outputs.manifests.emit` are enabled |
| `builtin:config-resolved` | Print the merged config as JSON |
| `builtin:config-materialize` | Write provider config files (e.g. `GitVersion.yml`) |

`test`, `analyze`, and `verify` are policy-provided commands delegated through
`"command": "..."` steps, not `uses` builtins.

### Template variables in `run` steps

| Variable | Value |
| --- | --- |
| `{{args.<name>}}` | CLI positional argument mapped to its declared name |
| `{{options.<name>}}` | CLI option flag |
| `{{env.<VAR>}}` | Environment variable |
| `{{secrets.<name>}}` | Template-exposed individual secret or collection member |
| `{{version.semVer}}` | Resolved semantic version |
| `{{steps.<id>.outputs.<key>}}` | Output from a completed step |

Filters: `| slug`, `| upper`, `| lower`, `| default(fallback)`, `| coalesce(a, b, 'fallback')`; coalescing operator: `??`

### Versioning

```jsonc
"versioning": {
  "provider": "auto",         // auto | fixed | env | git | gitversion | minver | nbgv
  "fallback": "0.1.0"
}
```

### Artifacts

```jsonc
"artifacts": [
  { "type": "docker", "name": "my-image",   "settings": { "dockerfile": "Dockerfile", "registry": "ghcr.io/org" } },
  { "type": "nuget",  "name": "MyPackage",  "settings": { "project": "src/MyLib/MyLib.csproj" } }
]
```

### Policy files

Policy files use `policy.schema.json`, a distinct contract with shared command and defaults structures; do not assume every repository-level field is valid in a policy. They provide org-level default commands
(e.g. `ci`, `release`) that are merged with the repository config. Create one with:

```bash
rx init --with-policy --policy dotnet
```

### GitHub test and coverage reports

For GitHub test/coverage display, import `embedded:github-tests` and
`embedded:github-coverage` **after** the test toolchain (`embedded:dotnet` or another producer).
They append `alwaysRun` steps to `test`, so normal test failures still get reported.
Inputs are stack-neutral: TRX/JUnit/NUnit/xUnit for tests, and
Cobertura/OpenCover/LCOV/JaCoCo/Clover for coverage. Configure `vars.githubTests` and
`vars.githubCoverage`, not custom workflow report scripts. Coverage uses pinned
containerized ReportGenerator (Docker required); test Checks use built-in parsing/API calls.

Publishing defaults to automatic in Actions, explicit opt-in (`--publish-reports` or
`publish: always`) locally. `rx reports tests` / `rx reports coverage` process existing
reports. Checks require an explicit GitHub App/GITHUB_TOKEN with `checks: write`;
fork/Dependabot contexts may skip. Set unique scopes for matrix jobs. Artifact uploads
require Actions runtime credentials, not merely GITHUB_TOKEN; never claim local workflow
artifact uploads work. See the complete configuration, output and permission contract:
https://github.com/agile-north/rexo/blob/release/next/docs/embedded/github-reports.md

For ordinary `run: rx verify` workflows needing downloadable reports, set
`vars.githubTests.uploadArtifact: false` and `vars.githubCoverage.uploadArtifact: false`,
then add one `actions/upload-artifact@v4` step with `if: always()`,
`path: artifacts/tests/`, `if-no-files-found: warn`, and `retention-days: 14`.
This uploads local outputs only; keep parsing, Checks, summaries and thresholds in Rexo.
Adjust paths for configured output locations and use unique artifact names for matrix
axes/shards and run attempts. See the shared reporting reference's shell-workflow example.

Use `rx reports tests --report-preview` / `rx reports coverage --report-preview` to inspect
resolved discovery without writes or publishing. `artifactUpload: auto` skips unavailable
runtime upload credentials informationally; `required` makes their absence fail reporting.
Inspect `checkStatus` / `checkSkipReason` / `artifactStatus`, not just command success.
Configured coverage thresholds fail when reports or metrics are missing. GitHub policy
vars have typed schema completion and typo checking; keep new settings synchronized with
the policy schema, runtime validation, documentation and tests.

### GitHub releases without workflow scripts

When the user wants GitHub releases, include the shipped policy alongside standard/toolchain policies:

```yaml
extends:
  - embedded:standard
  - embedded:github-release
vars:
  githubRelease:
    draft: false
```

`rx release --push` runs the lifecycle and then creates an exact-commit tag/GitHub release.
The policy defaults to a pinned `gh` container (Docker required; no host `gh`) with an explicit
`GH_TOKEN`/`GITHUB_TOKEN`. GitHub Actions needs `contents: write` and token mapping.
All selected artifacts must have published; source-only repositories are allowed. Dry runs,
failed lifecycle work, and global push restrictions prevent publication. Group releases use
`<group>/v<version>` tags; default/all-group releases use `v<version>`. Do not also add
`embedded:git-tag`: this policy owns its tags. Configure behavior through `vars.githubRelease`;
read the policy reference above rather than inventing options or copying shell gates.

For external downstream CI steps, use `REXO_SUCCESS` plus `REXO_ARTIFACTS_ALL_PUSHED`;
`REXO_ARTIFACTS_ANY_PUSHED` / `REXO_ARTIFACTS_PUSHED_COUNT` describe partial publication.
For GitHub step outputs set `outputs.ci.github-actions.scope: output` (default is `env`).
The embedded GitHub release policy uses internal context and does not depend on CI emission.

## Useful CLI commands

```bash
rx list                      # list all available commands (config + policy + built-ins)
rx explain <command>         # show usage, documentation, args, options, examples and steps
rx explain <command> --json  # structured inspection; does not execute the command
rx list --include-hidden     # include hidden helper commands
rx ui                        # interactive command browser and execution
rx capabilities --json       # inspect supported capability contract
rx graph <command>           # inspect effective steps as text, JSON, or Mermaid
rx completion <shell>        # generate bash, zsh, fish, or PowerShell command completions
rx config sources            # show which config files were loaded
rx config resolved           # show the final merged config as JSON
rx doctor                    # check tool and provider availability
rx check [--strict]          # inspect config/tool readiness; warnings fail only with --strict
rx secrets doctor            # diagnose active secret resolution and provider availability
rx secrets preflight         # validate required secret availability and execution readiness
rx policies list             # list importable embedded policies
rx policies show github-release # inspect the shipped GitHub release policy
```

Direct invocation is preferred. Use `rx run <command>` for configured names reserved by the CLI.
`rx restore` verifies policy locks; `rx run restore` restores dependencies when a toolchain policy
defines it. `rx version` executes a configured/inherited version command if present, otherwise
prints the tool version. Use `rx config explain versioning.provider` for provider configuration.

For verified artifact handoffs, use `builtin:seal-artifact-handoff`, `builtin:verify-artifact-handoff`
and `builtin:push-artifact-handoff` only with supported providers. NuGet and generic support
verified publication; Docker OCI archive mode is verification-only and cannot publish.
Resolve the current version before sealing, verifying or publishing a handoff. Do not rebuild or rediscover outputs during verified publication; retain the original evidence,
receipt and files, and apply all publication gates. See the [provider capability matrix](https://github.com/agile-north/rexo/blob/release/next/docs/artifacts/README.md) and [handoff guide](https://github.com/agile-north/rexo/blob/release/next/docs/guides/verified-handoffs.md).

`rx check` does not build, publish, deploy, or resolve secret values. Use `rx secrets preflight`
when you need to verify that required secret providers can currently resolve their values.

## Secrets and automatic routing

Use `secrets.items` for per-item selectors, aliases and cache policies; use
`secrets.collections` for bulk imports. Both share a flat logical namespace.
Selectors may use strict environment expressions such as
`"{{env.APP_SECRET_SOURCE ?? env.DEFAULT_SECRET_SOURCE}}"`; see
the [dynamic selector reference](https://github.com/agile-north/rexo/blob/release/next/docs/configuration/secrets.md#dynamic-secret-selectors).
Do not use secret, settings, or execution namespaces in selectors. Provider
authentication and execution-environment selection remain separate.
`auto` is an opt-in routing directive for items, collections and their explicit or
inherited provider chains; the default remains `env`.

```yaml
secrets:
  defaults:
    provider: auto
  items:
    publishingKey:
      env: NUGET_API_KEY
      mapToEnv: NUGET_API_KEY
  collections:
    application:
      prefix: APP_
      stripPrefix: true
      mapToEnv: true
commands:
  deploy:
    requiredSecrets: [API_KEY]
    steps:
      - run: ./deploy.sh
```

This fragment maps source `APP_API_KEY` to logical/runtime `API_KEY`. Automatic
routing prefers the matching provider for GitHub Actions, Azure DevOps and GitLab
CI; `awx` for AWX; and `ansible` for standalone Ansible. Local, Bitbucket and
unknown CI use `env`. CI and automation jobs must explicitly supply the selected
environment variables. Runtime detection is not authorization and does not select
deployment environments. Individual automatic routes use route `env`, route
`selector`, item `env`, item `selector`, then logical name, in that order.

An `optional` list may name included source members allowed to be absent; `include`
alone remains all-required. Optional values are imported when present but are not
synthesized when absent, and a required command consumer still fails if its
logical secret is unresolved. A successful empty collection is accepted only
when all effective included members are optional and terminates that provider
chain; provider failures are never treated as empty success. A route's explicit
`optional: []` clears collection-level optional members.

For environment-backed collections, non-optional unusable values retain legacy
missing-value handling; explicitly optional present blank values are invalid
unless a usable dotenv fallback exists. Use source names in `optional`, not
prefix-stripped logical names.

For 1Password use `provider: 1password` and `selector: "<environment-id>"` with CLI 2.43.0 or later. Local authenticated retrieval and the response shape were live-verified. Service-account and Connect modes, non-concealed values, actual multiline/leading/trailing whitespace, and direct template rendering remain separately unverified.

See the [canonical collection reference](https://github.com/agile-north/rexo/blob/main/docs/configuration/secret-collections.md) for supported providers, complete configuration options, consumer examples, execution scope and security. Do not invent collection fields or assume single-secret provider support implies collection support.

### Runtime environment controls

Use `runtime.environment` in repository configs or policies. Defaults are
`loadFiles: true`, `inherit: true`, with `allow` omitted.

```yaml
runtime:
  environment:
    loadFiles: false
    inherit: false
    allow: [APP_REGION]
```

- `loadFiles: false` disables Rexo's automatic `.env` and `.rexo/.env` loading;
  it does not disable ambient inheritance.
- `inherit: false` restricts ambient native run-step variables and allows
  containers to receive the explicitly selected names. Containers never
  receive arbitrary ambient host variables. File loading remains independent.
- `allow` is an array of unique portable environment variable names, valid only
  with `inherit: false`. Native restricted steps retain available `PATH` and,
  on Windows, `SystemRoot`, `COMSPEC`, `TEMP` and `TMP`.
- Overlay order: applicable ambient values, essential native defaults, enabled
  dotenv files (`.rexo/.env` wins), mapped secrets, Rexo-managed variables, then
  explicit `container.env` for containers. Explicit host fallback uses native rules.
- Properties merge field-by-field; child allowlists replace, `allow: []` clears,
  and `inherit: true` without a child allowlist clears inherited allowlists.
- Native names follow host casing. Container names are case-sensitive; Windows
  rejects case-colliding container names with different values.

Prefer explicit secret mappings for application credentials. Providers and
Rexo-managed tools retain their own environment, so bootstrap credentials are
not automatically passed to restricted steps. Template lookups still see Rexo's
process environment and may differ from the run-step environment. Do not
interpolate credentials into command text. These settings are not a sandbox:
accessible files, application dotenv loading, container image variables and
mounts remain accessible.

Use the [runtime reference](https://github.com/agile-north/rexo/blob/main/docs/configuration/runtime.md#runtimeenvironment)
for complete precedence and limitations, and consult documentation matching the
installed Rexo release.

For a collection with explicit local preference and automatic fallback:

```yaml
secrets:
  collections:
    application:
      providerChain:
        - provider: 1password
          selector: "<environment-id>"
          runtime: local
          include: [API_KEY, DATABASE_PASSWORD]
        - provider: auto
          prefix: APP_
          stripPrefix: true
          include: [APP_API_KEY, APP_DATABASE_PASSWORD]
      mapToEnv: true
```

These are configuration fragments. For complete files include the required schema
metadata and repository name. Collection rules:

- Environment-backed routes, including `auto`, require a prefix or non-empty include.
- Collection mapping and template exposure independently default to false;
  requiredness inherits `secrets.defaults.required` (otherwise true).
- Fallback is atomic: never combine incomplete candidates. Configure equivalent
  logical membership for predictable fallback.
- Explicit items override active environment collections, which override repository
  collections. A same-name environment collection replaces its repository definition.
  Use `usesEnvironment: true` for environment-specific activation. Ambiguous
  collections may collectively satisfy command requirements; a stripped prefix
  does not establish exclusive ownership.
- `stopOnFirstError` stops after a failed applicable authored route.
  `fallbackToEnvironment: false` disables only the implicit individual fallback,
  not an explicit `env` or `auto` route. Collections have no implicit env fallback.

External stores require explicit provider selection; do not use `type: auto`
in named provider definitions. Configure external authentication on the named
provider and provider-specific settings on that named provider or the explicit
collection route. Automatic retrieval does not forward unrelated settings or auth;
do not configure remote modes on automatic routes. Selected environment `op://`
references use the existing implicit 1Password mechanism, with isolated settings
for automatic individual resolution. A failed selected process reference does
not fall through to a file or get retried by an equivalent implicit fallback.

For Developer Environments use `provider: 1password`, an Environment ID as
`selector` and CLI 2.43.0 or later. Local authenticated retrieval and the response
shape were live-verified; service-account and Connect modes, non-concealed values,
actual multiline/leading/trailing whitespace and direct template rendering remain
separately unverified.

Use `rx config explain` for authored routing, `rx check` for passive validation
and `rx secrets doctor` / `rx secrets preflight` for active resolution. The
preferred automatic provider in diagnostics is not necessarily the actual
resolved provider/source. Do not print secret values or assume filters isolate
the ambient environment. See the canonical [secrets](https://github.com/agile-north/rexo/blob/release/next/docs/configuration/secrets.md)
and [collection](https://github.com/agile-north/rexo/blob/release/next/docs/configuration/secret-collections.md)
references for full configuration and capability details.

### AWX and Ansible

- Establish context explicitly in the process environment: `REXO_AUTOMATION_CONTEXT=awx` or
  `REXO_AUTOMATION_CONTEXT=ansible`. AWX is CI; standalone Ansible is non-CI. Existing named CI
  providers take precedence, and generic CI remains CI when an Ansible marker is present.
- Runtime selectors include `awx` and `ansible`; `ci` includes AWX and `local` includes standalone
  Ansible. Provider identity is independent: `provider: awx` or `provider: ansible` reads
  explicitly supplied environment values and does not require the matching context marker.
- The AWX/Ansible individual providers read process variables; their collections also use repository
  environment files and existing environment-backed `op://` handling. Individual environment fallback
  is governed by `fallbackToEnvironment`. Collections require a prefix or explicit include list.
  Never import the entire ambient environment.
- Keep Git branch metadata, `REXO_SOURCE_BRANCH`, and `REXO_ENVIRONMENT` independent. AWX project
  or inventory metadata does not select a source branch or deployment environment.
- The context marker is not authorization, and repository environment files cannot activate the
  parent invocation's context. Use the existing `--json-file` result and run-manifest sidecar. AWX workflow artifacts require
  playbook-owned `set_stats`; generic stdout emission is not workflow artifact propagation.
- Treat AWX/Ansible metadata as untrusted descriptive data, not shell syntax or authorization.
  Rexo's conservative metadata filter is defense in depth, not shell escaping; do not interpolate
  retained values into executable shell text without target-specific validation or quoting.
- Automatic routing selects only the registered environment-backed aliases based on the detected
  context; it does not enumerate AWX credentials or decrypt Ansible Vault data. There is no AWX API
  or Ansible playbook execution management. Follow the [canonical integration guide](https://github.com/agile-north/rexo/blob/main/docs/integrations/ansible.md)
  rather than inventing configuration fields.
