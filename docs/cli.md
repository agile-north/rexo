# CLI reference

The packaged CLI is `rx`. Invoke commands from the repository root. This page describes the current runtime; inspect repository-specific commands with `rx list` and `rx explain`.

## Command resolution

- Prefer `rx <command> [args] [options]` for configured commands and aliases. Multi-word names use longest matching registered prefixes.
- `rx run <command> [args] [options]` explicitly uses the command registry. It is also useful when a configured command shares a name with a reserved CLI route.
- Root CLI routes generally take precedence over configured names. `rx version` is a compatibility exception: it invokes a configured/inherited `version` if registered, otherwise the tool version.
- `rx restore` always verifies policy locks; `rx run restore` invokes a configured dependency restore command (when present). Internal `command: restore` steps delegate to the registry, not the CLI policy-lock route.
- Aliases resolve registered command names, not shell snippets. Chains are supported; unresolved targets and cycles fail. A configured alias to a CLI-only route with no registered handler is not executable merely because that root exists. Use the actual CLI command for policy-lock operations.
- Avoid configured names that conflict with CLI roots or global flags. `rx run` does not bypass global option parsing or turn CLI-only routes into registered commands.

| Example | Meaning |
| --- | --- |
| `rx build` / `rx run build` | Run the effective configured build |
| `rx version` | Repository version when configured; otherwise tool version |
| `rx run version` | Invoke the registered version command |
| `rx restore` | Verify remote policy lock |
| `rx run restore` | Run the configured toolchain restore |
| `rx explain restore` | Inspect the configured restore if present; otherwise the built-in |

## Discovery and inspection

| Invocation | Purpose |
| --- | --- |
| `rx help`, `rx --help`, `rx -h` | Global usage |
| `rx list [--include-hidden]` | Summaries of commands and aliases; hidden commands omitted by default |
| `rx explain <command> [--json]` | Effective command metadata, usage, arguments/options, examples and configured steps |
| `rx graph <command> --format text\|json\|mermaid` | Step graph without shell bodies |
| `rx ui` | Interactive command browser, input entry and execution |
| `rx completion bash\|zsh\|fish\|powershell` | Generate a basic shell completion script for single-token names |
| `rx capabilities [--json]` | Supported runtime capability contract |
| `rx policies list` | List embedded policy templates |
| `rx policies show <name>` | Inspect an embedded policy |

Inspection is not command execution. It can still load config and policy sources. `rx explain` shows authored step bodies and static documentation; never put sensitive literals in these fields. For a configured command called `version`, `rx explain version` describes the command; use `rx config explain versioning.provider` to inspect the provider setting.

## Configuration and diagnostics

| Invocation | Purpose |
| --- | --- |
| `rx doctor` | Runtime and tool availability diagnostics |
| `rx check [--strict]` | Effective configuration readiness; warnings fail in strict mode |
| `rx config sources` | Configuration sources |
| `rx config resolved [--provenance]` | Effective config; provenance adds redacted source information |
| `rx config explain <property.path>` | Inspect effective property and applicable source layers with redaction |
| `rx config materialize` | Materialize provider files (currently creates missing `GitVersion.yml` for the configured GitVersion provider); supports dry-run |
| `rx environment resolve --json` | Explain environment selection |
| `rx secrets doctor` | Diagnose active secret resolution, provider availability and authentication |
| `rx secrets preflight` | Validate required secret availability and execution readiness; may contact providers |
| `rx update` | Refresh remote policy content lock |
| `rx restore` | Verify locked policy sources without refreshing |
| `rx --environment <name> promote <manifest>` | Promote one verified local file artifact; not remote deployment |

See [configuration reference](configuration/README.md), [secrets](configuration/secrets.md), [secret collections](configuration/secret-collections.md), [environments](configuration/environments.md), and the [AWX and Ansible integration guide](integrations/ansible.md) for details. `rx config resolved` without provenance is not a guarantee that all sensitive configuration values are redacted; handle results as potentially sensitive.

`rx check` validates [dynamic selector](configuration/secrets.md#dynamic-secret-selectors)
syntax without provider access; active secret diagnostics also resolve their inputs.

For opt-in `provider: auto`, `rx config explain` retains the authored directive.
Secret doctor and preflight report the detected runtime and preferred provider for
an applicable automatic route; successful results identify the actual provider/source.
A preferred provider is not evidence that the automatic route was attempted (an earlier
explicit candidate may have succeeded). These commands actively resolve secrets;
`rx check` instead validates automatic collection configuration without retrieving
values. Automatic collection routes require a prefix or non-empty include. See
[automatic individual routing](configuration/secrets.md#automatic-runtime-backed-routing)
and [automatic collection routing](configuration/secret-collections.md#automatic-routing).

## Initialization

`rx init` (alias `rx new`) creates a starter; `rx init detect` previews detection and `rx init ci --provider github|azdo|both` scaffolds thin CI wrappers.

| Option | Purpose |
| --- | --- |
| `--stack auto\|dotnet\|node\|python\|go\|java\|ruby\|generic\|blank` | Select a starter stack |
| `--yes` | Non-interactive defaults |
| `--format yaml\|json` | Config format; YAML default |
| `--schema-source remote\|local` | Remote schema default; local writes schema files |
| `--with-policy --policy <name>` | Include a policy; use an embedded policy name |
| `--with-docker-artifact` / `--without-docker-artifact` | Explicit scaffold choice; mutually exclusive |
| `--with-instructions` | Include consumer AI instructions |
| `--instructions-path <path>` | Custom repo-relative instruction path |
| `--detect` / `--dry-run` | Preview initialization |
| `--force` | Overwrite existing starter config; only superseded same-slot variants are removed |
| `--location .rexo` | Compatibility option; init always writes under `.rexo/` (also accepts `rexo`) |

Use [getting started](getting-started.md) for examples. Review generated files before running release commands.

## Global options

| Option | Purpose |
| --- | --- |
| `--json` / `--json-file <path>` | Structured result / explicit result file and applicable run-manifest sidecar |
| `--echo none\|summary\|full` | Execution presentation; a declared command-specific echo option is handled specially |
| `--verbose` / `-v` | Detailed output |
| `--quiet` / `-q` | Suppress nonessential output |
| `--debug` | Diagnostic output |
| `--dry-run` / `--no-dry-run` | Override runtime dry-run; not a sandbox for shell steps |
| `--non-interactive` | Disable prompts and interactive UI |
| `--color` / `--no-color` | Override color preference |
| `--set <path=value>` | Invocation-specific config override; repeatable |
| `--environment <name>` | Select execution environment |
| `--source-branch <branch>` | Override source branch for environment selection |

Configured options support `--name value` and `--name=value`; declared boolean options can be flags or explicit boolean values. Positional arguments map to declarations in their order. The generated usage is a summary, not a complete shell quoting specification.

## Lifecycle commands

`plan`, `validate`, `test`, `analyze`, `verify`, `build`, `tag`, `push`, `release` and `clean` are supplied by the optional standard policy, not guaranteed CLI built-ins. Toolchain and reporting overlays add behavior and commands. See [embedded policies](embedded/README.md) and inspect the effective command before running it.

## Troubleshooting

| Symptom | Start with |
| --- | --- |
| Command missing or unexpected | `rx list --include-hidden`, `rx explain <command>`, `rx config sources` |
| Invalid or unexpected config | `rx check`, `rx config explain <path>`, schema validation |
| Wrong environment | `rx environment resolve --json` |
| AWX/Ansible identity or metadata missing | `rx doctor`; verify the process marker and metadata validation rules in the [metadata bridge](integrations/ansible.md#explicit-execution-context) on the actual execution host |
| Remote policy hash mismatch | Review the changed source; use `rx update` deliberately, then `rx restore` |
| Version differs from expectation | `rx config explain versioning.provider`, [versioning](configuration/versioning.md) |
| Tool or credential unavailable | `rx doctor`, `rx check`, provider-specific docs; use secret preflight only when appropriate |
| Collection member missing or provider unavailable | `rx secrets doctor`, `rx secrets preflight`, [collection diagnostics](configuration/secret-collections.md#security-and-diagnostics) (active diagnostics may contact providers) |
| Ambient variable missing from a run step | `rx config explain runtime.environment`; inspect `inherit`, `allow`, and native/container [environment rules](configuration/runtime.md#environment-sources-and-precedence) |
| Repository dotenv values missing | Inspect `runtime.environment.loadFiles` and the repository file paths; see [runtime properties](configuration/runtime.md#properties-and-defaults) |
| Secret resolves but the application cannot access it | Check `mapToEnv`/`mapToEnvs`, the logical name, and [secret exposure](configuration/secrets.md#secret-resolution-and-run-step-environments); provider bootstrap credentials are not automatically forwarded to restricted steps |
| Optional collection member fails preflight | Check for a present but unusable value, invalid effective filters, provider failure or a command-required logical name; see [optional members](configuration/secret-collections.md#optional-collection-members) |
| Windows container environment collision | Rename case-colliding variables or use the same value; see [container environment handling](configuration/containerized-run.md#environment-inheritance) |
| Push skipped or blocked | `rx plan --push` when available, inspect push gates and [CI publication outputs](configuration/ci-output-emission.md) |
| Verified output changed or missing | Recheck the original build evidence and [handoff constraints](guides/verified-handoffs.md); do not bypass verification |

Command success alone does not imply publication. Do not log secrets or indiscriminately upload verbose output. Use the [output contract](configuration/output-contract.md) for machine-readable result semantics.
