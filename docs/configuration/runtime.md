# Runtime Configuration

Configure runtime behavior, output paths, and push policies.

---

## `runtime.dryRun`

Controls dry-run mode for the current run.

```jsonc
"runtime": {
  "dryRun": true
}
```

- `dryRun` (default: `false`): when `true`, Rexo plans or simulates actions instead of performing side effects where supported.
- `--dry-run` / `--no-dry-run` on the CLI override the config value for a given invocation.
- Commands can read the resolved flag through `{{options.dry-run}}`.
- For broader config mutation at invocation time, use [CLI Overrides](./overrides.md).

`runtime.push.dryRun` can be used to force push-related commands into dry-run mode even when the global runtime flag is off.

Dry-run is not a sandbox for arbitrary configured commands: `run` steps still execute unless the command
uses `{{options.dry-run}}` to guard them. Built-in artifact pushes, policy-lock updates, artifact
promotion, CI scaffolding, and config materialization honor dry-run by avoiding their respective
external or persistent writes; read-only checks and planning continue normally.

## Interactive and color output

- `--non-interactive` disables prompts and prevents `rx ui` from opening.
- `NO_COLOR` disables ANSI colors by default when set to a non-empty value.
- `--no-color` and `--color` override the environment preference for one invocation.

## `runtime.environment`

By default Rexo loads `.env` and `.rexo/.env`, and native run steps inherit the
host environment. Container run steps do not forward arbitrary host variables.
These defaults are unchanged when `runtime.environment` is omitted.

Disable automatic loading of both repository dotenv files independently of
ambient inheritance:

```yaml
runtime:
  environment:
    loadFiles: false
```

Opt in to a restricted native and container run-step environment with:

```yaml
runtime:
  environment:
    inherit: false
    allow: [APP_REGION]
```

`loadFiles` (default: `true`) controls Rexo's automatic loading of both
repository files. `inherit` (default: `true`) controls inherited ambient
variables for native run steps. `allow` selects ambient names to materialise
when `inherit: false`; an absent allowed name remains absent. `allow` requires
`inherit: false`. These controls are independent: setting `loadFiles: false`
does not disable inheritance, and setting `inherit: false` does not disable
dotenv overlays.

The run-step overlay precedence is:

1. Inherited ambient variables, or explicitly allowed ambient variables when
   inheritance is disabled. Containers never receive arbitrary ambient values.
2. Essential native variables (`PATH`, and on Windows `SystemRoot`, `COMSPEC`,
   `TEMP` and `TMP`), without replacing an explicitly selected value.
3. Repository dotenv values, with `.rexo/.env` taking precedence over `.env`,
   when `loadFiles` is enabled.
4. Mapped secrets.
5. Rexo-managed runtime variables.
6. Explicit `container.env` values for containers only.

Later listed overlays replace earlier values with the same effective name. In
particular, a loaded dotenv value overrides an inherited or allowlisted ambient
value when both define the same variable.

Native variable names follow host semantics: case-insensitive on Windows and
case-sensitive on Linux/macOS. Container environment keys remain
case-sensitive on every host. An explicitly empty `allow: []` clears inherited
allowlist entries. Runtime settings merge field-by-field: omitted child fields
inherit, explicit `false` is retained, and a child allowlist replaces its
parent. A child setting `inherit: true` without an `allow` field clears an
inherited allowlist because allowlists only apply with inheritance disabled.
Explicitly setting both `inherit: true` and `allow` is invalid.

On Windows, native dotenv overlays are merged by file layer using
case-insensitive name matching, so `.rexo/.env` wins over `.env` even when the
two files spell the same variable with different casing. Container keys remain
case-sensitive, but Windows process environments are case-insensitive: Rexo
rejects container environment names that differ only by case and have different
values because the Docker client cannot reliably transport both. Use distinct
names or the same value for both spellings. Docker authentication and other
client environment values remain in the Docker process environment.

The same configuration is available in reusable policies. For example:

```yaml
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json
schemaVersion: "1.0"
name: restricted-run-steps
runtime:
  environment:
    loadFiles: false
    inherit: false
    allow: [APP_REGION]
```

Reference the policy from the repository's `policySources`. Policy values are
defaults; repository values override them field-by-field using the same merge
rules.

Secret providers still run in Rexo's environment and can read their bootstrap
credentials and approved env-backed collection members, independently of the
run-step environment. Explicitly allowed or mapped values can still be exposed
to a run step. Templates retain their existing environment access contract.
These settings are not a sandbox: trusted commands can read accessible files,
applications can load dotenv files themselves, container image variables and
mounted files remain accessible, and Rexo-managed tools retain their own
environment access. Secret masking does not guarantee against disclosure. Only
authorize trusted commands and images, and avoid passing credentials through
command text.

## `runtime.commands`

Controls command delegation depth, fallback merge behavior for same-name command collisions,
and the default execution detail level.

```jsonc
"runtime": {
  "commands": {
    "defaultMergeMode": "append",
    "maxDepth": 5,
    "echo": "summary"
  }
}
```

- `defaultMergeMode` (optional): fallback merge mode used when a child command does not specify `merge.mode` or legacy `merge`. Accepts the same values as command-level merge modes: `layer`, `replace`, `append`, `prepend`, `wrap`.
- `maxDepth` (default: `5`): maximum delegated command call depth.
- `echo` (default: `summary`): controls Rexo-generated execution descriptions. `none` hides step metadata and command lines, `summary` shows step metadata without command bodies, and `full` also shows the rendered command body. Known secret values are masked in displayed commands and process output.
- `--echo none|summary|full` overrides configuration for one invocation. Precedence is CLI flag, step `echo`, command `echo`, `runtime.commands.echo`, then `summary`. If a configured command declares its own `echo` option, the corresponding `--echo <value>` is preserved as that command option rather than consumed as the global flag.
- Echo controls descriptions, not process output: stdout, stderr, and failures remain visible.
- The runtime default is useful for multi-stack repositories that want same-name commands to fan out without repeating merge metadata on every child command.
- Keep replace-style behavior when you want explicit collisions to stay single-owner, especially for side-effect-heavy commands.

---

## `outputs`

Controls filesystem artifact emission, the root output folder, and per-category output paths.
This is a top-level config section, separate from `runtime`.

```jsonc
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
  "packages": "~/packages",
  "manifests": {
    "emit": false,
    "path": "~/manifests",
    "commandMode": "aggregate",
    "commandDetail": "summary"
  },
  "logs": "~/logs",
  "temp": "~/tmp"
}
```

- `emit` (default: `true`): master permission for automatic runtime output files. Explicit `--json-file` results and their run-manifest sidecars are unaffected.
- `precreateDirectories` (default: `false`): when `true` and `emit` is enabled, prepare the full configured output directory tree before steps run, then clean up newly created directories that remain empty. Otherwise file-producing operations create only the parents they need. Custom shell commands must prepare their own directories when required.
- `root` (default: `artifacts`): root folder used by runtime artifact outputs.
- `tests` — overrides where test results, coverage data, and coverage reports are written. The policy overlay (e.g. `embedded:dotnet`) reads these paths when constructing test commands.
- `analysis` — overrides where analysis reports and SARIF files are written. The policy overlay reads these paths when constructing analysis commands.
- `packages` (default: `~/packages` under `outputs.root`): NuGet and other package output directory.
- `manifests.path` (default: `~/manifests`): manifest directory. `~/...` resolves under `outputs.root`.
- `manifests.emit` (default: `false`): opt in to both automatic command and artifact manifests. Both require `outputs.emit` to be enabled. Artifact manifests remain at `outputs.root/manifest.json`; `manifests.path` controls only command manifests.
- `manifests.commandMode` (default: `aggregate`): command-manifest file strategy.
  - `single`: alias for aggregate; write one aggregated manifest file (`commands.json`) containing every command run.
  - `perCommand`: write one manifest file per command (`<command>.json`).
  - `aggregate`: write a single aggregated manifest file (`commands.json`) containing every command run.
- `manifests.commandDetail` (default: `summary`): command-manifest detail level.
  - `summary`: concise command/step/file-output summary.
  - `verbose`: includes full command result payload.
- `logs` (default: `~/logs` under `outputs.root`): log output directory.

Path behavior under `outputs`:

- Omitted path values default under `outputs.root`.
- `~/sub/path` means "under root" explicitly.
- Plain relative paths (for example `tests/results`) are repo-relative.
- Absolute paths remain absolute.

> **Note**: test and analysis *execution* (toolchain, arguments, triggers) is not configured here. It is provided by the active policy overlay — see [Embedded policies](../embedded/README.md).

---

## `runtime.push`

Push policy and eligibility rules enforced by `builtin:push-artifacts`.

```jsonc
"runtime": {
  "push": {
    "enabled": true,
    "noPushInPullRequest": true,
    "requireCleanWorkingTree": true,
    "branches": ["main", "release/*"]
  }
}
```

`builtin:push-artifacts` enforces these rules globally, then merges per-artifact
overrides from `artifacts[].settings.push.*`.

When dry-run is enabled, `builtin:push-artifacts` does not call artifact providers. It
simulates a successful push, records the planned references in the runtime manifest with
`Pushed=false`, and keeps the run side-effect free. Dry runs do not count toward the
[publication summary CI variables](ci-output-emission.md#counts-and-publication-outcomes).

| Rule | Effect |
| --- | --- |
| `enabled` | Enables/disables push globally |
| `noPushInPullRequest` | Rejects push when the CI environment reports a PR build |
| `requireCleanWorkingTree` | Rejects push when the git working tree has uncommitted changes |
| `branches` | Allows push only when branch matches listed patterns |
| `dryRun` | Forces push into simulation mode without provider calls |
