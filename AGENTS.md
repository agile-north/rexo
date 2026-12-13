# Rexo — Agent Context

This file provides structured context for AI coding agents (GitHub Copilot, Claude Code,
Codex, etc.) to continue work on this repository without re-reading conversation history.

---

## Project Identity

| Property | Value |
| ---------- | ------- |
| Product name | **Rexo** |
| CLI command | **`rx`** |
| Repository | `agile-north/rexo` |
| Language / SDK | C# / .NET 10 (`net10.0`) |
| Solution file | `solution.slnx` (slnx format) |

Rexo is a **config-driven repository runtime CLI**. A single config file (`.rexo/rexo.yaml` by default; JSON and the
repository root are also supported) drives build, versioning, artifact production, verification, analysis,
and release orchestration. The CLI is identical whether run locally or in CI.

---

## Quick Commands

```bash
# Build
dotnet build solution.slnx -c Release

# Test
dotnet test solution.slnx -c Release

# Build + test (no rebuild)
dotnet test solution.slnx -c Release --no-build
```

Build must produce **0 errors, 0 warnings** (`TreatWarningsAsErrors=true`).
Run the current full test suite before handoff; do not treat an old test count as current.

---

## Repository Layout

```text
solution.slnx               # Solution file (slnx format)
Directory.Build.props       # Central build conventions + branding
Directory.Build.targets     # Shared MSBuild targets
Directory.Packages.props    # Central NuGet version management
.rexo/rexo.yaml             # Example / self-describing config (YAML)
rexo.schema.json           # JSON Schema for rexo config (YAML or JSON) v1.0
policy.schema.json         # JSON Schema for policy config (YAML or JSON) v1.0
src/
  Artifacts/                # IArtifactProvider abstraction + registry
  Artifacts.Docker/         # Docker build/tag/push provider
  Artifacts.Helm/           # Helm OCI chart build/tag/push provider
  Artifacts.NuGet/          # dotnet pack/push provider
  Ci/                       # CI environment detector (GHA/AzDO/GitLab/Bitbucket)
  Cli/                      # CLI entry point (Program.cs) — packs as `rx` tool
  Configuration/            # rexo config loader (YAML/JSON) + NJsonSchema validation
  Core/                     # Domain models, interfaces (no external deps)
  Execution/                # Step executor, command registry, built-in primitives
  Git/                      # Git info detector (branch/SHA/remote/clean)
  Policies/                 # Policy loading and embedded templates
  Templating/               # {{variable.path}} template engine with filters
  Tui/                      # Blazor/RazorConsole interactive TUI (`rx ui`)
  Ui/                       # ConsoleRenderer (Spectre.Console rich output)
  Versioning/               # VersionProviderRegistry + built-in providers
tests/
  Configuration.Tests/      # RepoConfigurationLoader tests
  Core.Tests/               # Domain model tests
  Execution.Tests/          # Executor, TemplateRenderer, BuiltinCommandRegistration
  Integration.Tests/        # Smoke: `rx version` exits 0
docs/
  scope.md                  # Product scope and design decisions
  todo.md                   # Implementation checklist with ✅/⬜ status
  ARCHITECTURE.md           # Architecture narrative
  configuration/README.md   # Config system reference
  DEVELOPMENT.md            # Developer guide
.github/
  workflows/                # release.yml, workflow-validation.yml, dependabot-auto-merge.yml
  copilot-instructions.md   # GitHub Copilot workspace instructions
```

---

## Naming Conventions

### Branding (centralized in `Directory.Build.props`)

```xml
<ProductRootName>Rexo</ProductRootName>
<CliToolCommandName>rx</CliToolCommandName>
```

### Assembly and namespace derivation

- Project folders are **plain names**: `Cli/`, `Core/`, `Configuration/`, etc.
- `AssemblyName` auto-derives as `Rexo.<FolderName>` (e.g. `Rexo.Cli`)
- `RootNamespace` auto-derives as `Rexo.<FolderName>` (e.g. `Rexo.Cli`)
- **IMPORTANT**: Source file namespaces use the `Rexo.*` prefix
  (e.g. `namespace Rexo.Cli;`), matching the `Rexo.<FolderName>` assembly names
  derived by `Directory.Build.props`. New files should match the namespace already
  used in the target project.

### Test projects

- Condition: project path contains `\tests\`
- `IsTestProject=true`, `IsPackable=false`, `GenerateDocumentationFile=false`

### CLI tool pack

- Condition: project path contains `\src\Cli`
- `PackAsTool=true`, `ToolCommandName=rx`

---

## Configuration System

### Config file location and format

Discovery order (first match wins, warning if several exist): `.rexo/rexo.yaml`,
`.rexo/rexo.yml`, `.rexo/rexo.json`, root `rexo.yaml|yml|json`, then legacy `.repo/repo.*`/`repo.*`
(`ConfigFileLocator`). YAML is converted to JSON by `YamlJsonConverter` (YAML 1.2 core schema,
modeline `# yaml-language-server: $schema=...` accepted in place of a `$schema` key) and then
validated exactly like JSON. `rx init` writes YAML by default (`--format json` for JSON).

### Required fields

Every config must start with (JSON shown; YAML is equivalent):

```json
{
  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
  "schemaVersion": "1.0",
  ...
}
```

Alternative `$schema` values accepted:

- Canonical remote URL
- `https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json`
- `rexo.schema.json`
- `./rexo.schema.json`

### Validation flow (`RepoConfigurationLoader`)

1. For YAML files, convert to JSON (`YamlJsonConverter.ToJson`; modeline fills a missing `$schema`)
2. Check `$schema` is present and matches an allowed URI
3. Check `schemaVersion` is present and equals `"1.0"`
4. Validate full JSON against `rexo.schema.json` (embedded in assembly) via NJsonSchema
5. Deserialize to `RepoConfig`

The schema file is embedded in `Rexo.Configuration.dll`; a local `rexo.schema.json` at the repo root
can override it for development.

---

## Execution Model

```text
CLI args
  → Program.cs / CliCommandRouting (global flags, reserved routes, multi-word resolution)
  → CliBootstrapper (effective config, policy defaults, environment, registry)
  → DefaultCommandExecutor.ExecuteAsync(commandName, invocation)
  → CommandRegistry lookup
  → registered handler delegate (invocation, cancellationToken)
     → For config commands: StepExecutor runs each StepDefinition
        → ShellRunner for `run` steps
        → BuiltinRegistry dispatch for `uses` steps
        → Sub-command dispatch for `command` steps
     → ExecutionContext accumulates step results + version
  → CommandResult (exit code, outputs, step results, version)
  → ConsoleRenderer (rich output or JSON)
```

### Command routing and documentation

Use `CliCommandRouting` and the actual registry to reason about command resolution. CLI-only routes are not necessarily registered handlers. `rx version` prefers a registered configured version command; `rx restore` verifies policy locks and `rx run restore` invokes a configured toolchain restore. Preserve those contracts. `rx explain` and TUI usage derive from declared arguments/options using `CommandDocumentationFormatter`. Command `documentation`, `examples` and option descriptions are optional static metadata, not executable templates. Preserve them through converters, merge and normalization paths.

See [CLI reference](docs/cli.md) and [command configuration](docs/configuration/commands.md).

### Multi-word command resolution

Given args `branch feature my-change`, the CLI tries the complete command text first,
then progressively shorter prefixes:

1. Try `branch feature my-change` as the command name
2. Try `branch feature` as the command name → if found, `my-change` is the argument
3. Try `branch` as the command name if the longer candidates are not registered

### Built-in primitives (`uses:` step type)

| Core builtin | Purpose |
| ----------- | --------- |
| `builtin:validate` | Config validation |
| `builtin:resolve-version` | Run version provider, set `context.Version` |
| `builtin:build-artifacts` | Build all configured artifacts |
| `builtin:tag-artifacts` | Tag artifacts with version tags |
| `builtin:push-artifacts` | Push artifacts to registries |
| `builtin:dotnet-sarif-targets` | Write MSBuild targets for per-project SARIF 2.1 `ErrorLog` |
| `builtin:sarif-merge` | Merge SARIF 2.1.0 logs into one GitHub-compatible file |

`command:test`, `command:analyze`, and `command:verify` are policy-composed command
dispatch steps, not core builtins.

### Template engine (`TemplateRenderer`)

Variables in step `run` strings: `{{context.path}}`

Available context paths:

- `args.<name>` — positional/named args from CLI
- `options.<name>` — option flags from CLI
- `env.<VARIABLE>` — environment variables
- `repo.<field>` — repo config fields
- `version.<field>` — resolved version (after `builtin:resolve-version`)
- `steps.<stepId>.outputs.<key>` — output from an earlier step

Filters (pipe syntax): `{{value | slug}}`, `{{value | upper}}`, `{{value | lower}}`,
`{{value | default(fallback)}}`

---

## Version Providers

| Provider key | Class | Notes |
| --- | --- | --- |
| `auto` | `AutoVersionProvider` | Detects provider from repository versioning files and Git metadata |
| `fixed` | `FixedVersionProvider` | Returns static version string from config |
| `env` | `EnvVersionProvider` | Reads env var, falls back to config fallback |
| `git` | `GitTagVersionProvider` | Resolves from the most recent reachable SemVer tag |
| `gitversion` | `GitVersionVersionProvider` | Runs `gitversion /output json`, parses SemVer 2.0 |
| `minver` | `MinVerVersionProvider` | Runs MinVer |
| `nbgv` | `NbgvVersionProvider` | Runs Nerdbank.GitVersioning |

---

## Artifact Providers

| Provider key | Class | Notes |
| --- | --- | --- |
| `docker` | `DockerArtifactProvider` | `docker build`, `docker tag`, `docker push` |
| `docker-compose` | `DockerComposeArtifactProvider` | `docker compose build`, `docker compose push` |
| `nuget` | `NuGetArtifactProvider` | `dotnet pack`, `dotnet nuget push` |
| `helm-oci` | `HelmOciArtifactProvider` | `helm package` + OCI push/login, Docker fallback supported |
| `helm` | `HelmArtifactProvider` | classic chart package/push to HTTP chart repos |
| `npm` | `NpmArtifactProvider` | `npm pack`, `npm publish`, Docker fallback supported |
| `pypi` | `PyPiArtifactProvider` | `python -m build`, `twine upload`, Docker fallback supported |
| `maven` | `MavenArtifactProvider` | `mvn package/deploy`, Docker fallback supported |
| `gradle` | `GradleArtifactProvider` | `gradle build/publish`, wrapper-aware, Docker fallback supported |
| `rubygems` | `RubyGemsArtifactProvider` | `gem build`, `gem push`, Docker fallback supported |
| `terraform` | `TerraformArtifactProvider` | module/package workflow with Docker fallback |
| `generic` | `GenericArtifactProvider` | zip/file packaging and copy/publish flow |

---

## Key Interfaces (all in `src/Core/Abstractions/`)

```csharp
ICommandExecutor          // ExecuteAsync(commandName, invocation, ct)
IStepExecutor             // ExecuteAsync(step, context, ct)
ITemplateRenderer         // Render(templateText, context)
IVersionProvider          // ResolveAsync(config, context, ct)
IArtifactProvider         // BuildAsync / TagAsync / PushAsync
IPreparedArtifactProvider // PrepareAsync / ValidatePreparedAsync (optional)
IPreparedArtifactPublisher // PushPreparedAsync (optional, no rebuild)
IPolicySource             // LoadAsync(reference, ct)
```

---

## Current Roadmap Status

[docs/README.md](docs/README.md) indexes the current references; [docs/ROADMAP.md](docs/ROADMAP.md) records outstanding work. `docs/scope.md` and the historical checklist in `docs/todo.md` describe the broad product scope,
not a claim that every production-hardening item is finished. Current behavior and limits are
documented in the relevant configuration, artifact, and output-contract pages. In particular,
`rx promote` currently supports only one SHA-256-verified local file artifact; it does not deploy
remotely or promote registry tags, and run manifests do not yet generate SBOMs or signed
attestations. `rx config explain` lists repository config files declaring a property, but policy
source files remain grouped and repository attribution does not resolve field-level merge behavior.
NuGet push masks API keys in Rexo output,
but `dotnet nuget push` still receives the key as a process argument.

Do not infer completion from older counts or checklist entries. Keep schemas, runtime contracts, relevant user documentation, distributed AI instructions (`docs/rexo.instructions.md`), CLI discovery text and tests aligned when changing behavior. Prefer existing provider/builtin abstractions; see [extension decision](docs/architecture/extensions.md) and [verified provider contracts](docs/artifacts/verified-handoff-providers.md). Run the current Release build and
all tests before handing off changes:

```powershell
dotnet build solution.slnx -c Release
dotnet test solution.slnx -c Release --no-build
```

---

## Coding Standards

- `TreatWarningsAsErrors=true` — zero warnings policy
- `AnalysisLevel=latest-recommended` — Roslyn analyzers enforced
- Always pass `CancellationToken` through async call chains
- Use `CultureInfo.InvariantCulture` for `int.ToString()` and similar
- Avoid `new[] { ... }` literal arrays in hot paths — use `static readonly`
- `IReadOnlyList<T>` → use `.Count` not `.Length`
- No circular dependencies between projects — `Core` has zero project references
- See [docs/CODE_STYLE.md](docs/CODE_STYLE.md) for path safety, cleanup exception, LINQ, and condition-flow guidance

---

## Where to Look First

| Question | File |
| --- | --- |
| Full product scope & design decisions | `docs/scope.md` |
| What's done vs what's pending | `docs/todo.md` |
| Config model structure | `src/Configuration/Models/` |
| CI/CD workflow variables, emission profiles, and release gates | `docs/configuration/ci-output-emission.md` |
| GitHub releases/tags locally or in Actions (opt-in embedded policy) | `docs/embedded/github-release.md` |
| GitHub test/coverage Checks, summaries, report formats, permissions and uploads | `docs/embedded/github-reports.md`, `docs/embedded/github-tests.md`, `docs/embedded/github-coverage.md` |
| CLI routing | `src/Cli/Program.cs` |
| Built-in command registration | `src/Execution/BuiltinCommandRegistration.cs` |
| Config command loading | `src/Execution/ConfigCommandLoader.cs` |
| Step execution | `src/Execution/StepExecutor.cs` |
| Template rendering | `src/Templating/TemplateRenderer.cs` |
| Version resolution | `src/Versioning/` |
| Artifact build/push | `src/Artifacts.Docker/`, `src/Artifacts.NuGet/` |
