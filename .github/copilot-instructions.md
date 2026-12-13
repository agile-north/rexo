# Rexo — GitHub Copilot Workspace Instructions

## Project overview

Rexo (`rx`) is a config-driven repository runtime CLI written in .NET 10 / C#.
A `.rexo/rexo.yaml` file (or `.rexo/rexo.json`, or the same names in the repository root) defines commands, versioning, artifacts,
tests, and analysis. The CLI is identical locally and in CI.

Full context: read `AGENTS.md` in the repository root.

## Build and test

```bash
dotnet build solution.slnx -c Release          # must produce 0 errors, 0 warnings
dotnet test solution.slnx -c Release --no-build
```

## Key conventions

- **Zero warnings**: `TreatWarningsAsErrors=true` — every CA/CS analyzer warning is an error
- **Namespace prefix**: Source files use `Rexo.*` namespace prefix (e.g. `namespace Rexo.Cli;`).
  Keep new files consistent with the file's existing namespace prefix.
- **Central NuGet versions**: Add new packages to `Directory.Packages.props` without a version
  in the `.csproj` (central package management is enabled)
- **Core has zero deps**: `src/Core/` must never take a project reference — all abstractions
  live there
- **CancellationToken**: Always thread through to all async methods
- **`int.ToString()`**: Always pass `CultureInfo.InvariantCulture`
- **Static readonly arrays**: Do not use `new[] { ... }` inline in methods called in a loop

## Project layout

```
src/Core/              Domain models + interfaces (zero project deps)
src/Configuration/     rexo config loading (YAML/JSON) with NJsonSchema validation
src/Execution/         Step executor, command registry, built-in primitives
src/Templating/        {{var | filter}} engine
src/Cli/               Entry point — packs as `rx` dotnet tool
src/Versioning/        fixed / env / gitversion / minver / nbgv / git providers
src/Artifacts/         IArtifactProvider + registry
src/Artifacts.Docker/  Docker build/tag/push
src/Artifacts.Helm/    Classic Helm chart build/tag/push
src/Artifacts.HelmOci/ Helm OCI chart build/tag/push
src/Artifacts.NuGet/   dotnet pack/push
src/Git/               Branch/SHA/remote detector
src/Ci/                CI provider detector
src/Tui/               Blazor/RazorConsole interactive TUI (`rx ui`)
src/Ui/                Spectre.Console rich renderer
src/Policies/          Local file policy source
```

## Config model (`.rexo/rexo.yaml` / `.rexo/rexo.json`)

Every config must have `$schema` (in YAML, a `# yaml-language-server: $schema=` modeline also counts) and `schemaVersion: "1.0"`. YAML is the default format; YAML is converted to JSON by `YamlJsonConverter` and validated identically.
Schema file: `rexo.schema.json` (repo root).
Loader: `src/Configuration/RepoConfigurationLoader.cs`.

## Current status

Use `docs/README.md` to navigate current references and `docs/ROADMAP.md` for remaining work and known limits. `docs/scope.md` and `docs/todo.md` are historical, not authoritative runtime contracts. Run the current build and tests; never rely on historical test counts.

When changing CLI routing, schemas, providers, output contracts or embedded policies, update the relevant user reference, `docs/rexo.instructions.md` when consumer guidance changes, and focused tests. Preserve existing supported invocation behavior. Document commands with optional static metadata; do not evaluate documentation or examples as templates.

