# Runtime Configuration

Selector inputs remain available to Rexo even when child-process inheritance is disabled;
see [dynamic secret selectors](secrets.md#dynamic-secret-selectors). Configuration

Configure runtime behavior, run-step environments, output paths, and push policies.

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

Control which environment values Rexo loads and forwards to native and container
run steps. Existing behavior is unchanged when this section is omitted. These
settings are independent of [logical execution-environment selection](environments.md).

### Properties and defaults

| Property | Type | Default | Effect |
| --- | --- | --- | --- |
| `loadFiles` | boolean | `true` | Automatically load repository `.env` and `.rexo/.env` files. |
| `inherit` | boolean | `true` | Inherit ambient host variables in native run steps. Containers never receive arbitrary ambient host variables. |
| `allow` | array of strings | Omitted | Ambient host variable names to forward to native and container run steps when `inherit: false`. |

`allow` requires `inherit: false`, even for an empty list. Names must be unique
under host name-comparison rules and match `[A-Za-z_][A-Za-z0-9_]*`.
Missing allowed names are not materialized by the allowlist; another source
may still supply that name.

The controls are independent: disabling file loading does not disable ambient
inheritance, and disabling ambient inheritance does not disable file overlays.

### Common configurations

Disable Rexo's automatic dotenv loading while preserving native ambient inheritance:

```yaml
runtime:
  environment:
    loadFiles: false
```

Restrict ambient inheritance while retaining repository dotenv overlays:

```yaml
runtime:
  environment:
    inherit: false
    allow: [APP_REGION]
```

Disable both automatic file loading and general ambient inheritance:

```yaml
runtime:
  environment:
    loadFiles: false
    inherit: false
    allow: [APP_REGION]
```

These are configuration fragments. Omit `allow` or set `allow: []` if no
additional ambient names are needed. Native essential variables, mapped secrets
and Rexo-managed variables remain available. For an application example combining
these settings with mapped secrets and optional collection members, see
[isolated run steps with provider-backed mappings](secret-collections.md#isolated-run-steps-with-provider-backed-mappings).

### Environment sources and precedence

Here, restricted means `inherit: false`; file loading is controlled separately.

| Source | Native default | Native restricted | Container default | Container restricted |
| --- | --- | --- | --- | --- |
| Arbitrary ambient host variables | Inherited | No | No | No |
| Explicitly allowed ambient names | Not applicable | Yes | Not applicable | Yes |
| Essential native variables | Inherited if present | Retained if present | No automatic forwarding | No automatic forwarding |
| Repository dotenv values | If enabled | If enabled | If enabled | If enabled |
| Mapped secrets | Yes | Yes | Yes | Yes |
| Rexo-managed runtime variables | Yes | Yes | Yes | Yes |
| Explicit `container.env` | Not applicable | Not applicable | Yes | Yes |
| Container image-defined variables | Not applicable | Not applicable | Yes | Yes |

For run-step overlays, apply the following order from lowest to highest precedence:

1. Inherited ambient variables (native only), or explicitly allowed ambient
   variables when inheritance is disabled.
2. Essential native variables when inheritance is disabled: `PATH`, plus
   `SystemRoot`, `COMSPEC`, `TEMP` and `TMP` on Windows. These do not
   replace explicitly selected values.
3. Repository dotenv values when enabled: `.env`, then `.rexo/.env`.
4. Mapped secrets.
5. Rexo-managed runtime variables (see [CI output emission](ci-output-emission.md)).
6. Explicit `container.env` values (containers only).

Later overlays replace earlier values with the same effective name. In particular,
dotenv values override inherited or allowlisted ambient values in run steps.
Container image defaults can be overridden by the environment Rexo forwards.

This is a run-step contract, not a universal lookup order. Templates, secret
providers and artifact credential resolution retain their respective lookup
rules. For example, [template environment lookups](templates.md#template-variable-source)
prefer process values over file fallback, and environment-backed secret
collections prefer usable process values over usable file values.

### Configuration inheritance and policies

Runtime environment properties merge field-by-field across configuration layers.
Omitted child fields inherit; explicit booleans are retained. A child allowlist
replaces the inherited list, and `allow: []` clears it. A child setting
`inherit: true` without an `allow` field clears an inherited allowlist.
Explicitly setting both `inherit: true` and `allow` is invalid.

The same configuration is available in reusable policies:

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

Reference the policy through the repository's `policySources`. Policy values are
defaults; repository values override them using the same merge rules. Inspect
the effective configuration with `rx config explain runtime.environment`.
Do not place secret values in configuration or inspection output.

### Platform-specific behavior

Native variable names are case-insensitive on Windows and case-sensitive on
Linux/macOS. On Windows, native dotenv overlays merge by file layer with
case-insensitive name matching, so `.rexo/.env` wins over `.env` across
case variants.

Container environment names are case-sensitive. Windows host process
environments are not: Rexo rejects case-colliding container names carrying
different values because the Docker client cannot reliably transport both.
Use distinct names or the same value for both spellings. See
[container environment handling](containerized-run.md#environment-inheritance)
for details. When explicit host fallback occurs, the native run-step rules
apply.

### Secret providers, templates and managed tools

Secret providers still execute in Rexo's environment and can access their
bootstrap credentials. Those credentials are not automatically forwarded to
restricted run steps; explicitly allowed, mapped or otherwise exposed values
can still reach a step. Use [secret mappings](secrets.md#secret-resolution-and-run-step-environments)
rather than broad ambient inheritance when a command needs specific credentials.

`loadFiles: false` disables Rexo's automatic repository dotenv loading, including
file-backed lookups used by templates, secret resolution, version resolution,
artifact credential checks and active diagnostics. It does not disable other
ways that Rexo-managed tools or applications may access those files.
`inherit: false` restricts run-step materialization, not Rexo's own environment.
Templates retain access to process values under their existing contract.
Docker authentication and other client settings remain available to Docker.

### Security considerations

Environment controls are not a sandbox. Trusted commands can read accessible
files, applications can load dotenv files themselves, and container image
variables and mounted files remain accessible. Secret masking is defense in
depth, not a guarantee against disclosure. Authorize only trusted commands and
images, and avoid placing credentials in command text or diagnostics.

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
