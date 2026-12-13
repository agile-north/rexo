# Architecture

Rexo is a modular .NET 10 repository command runtime. It composes declarative configuration, registered command handlers, a step execution engine and explicit provider registries. This is the current implementation overview; see the [CLI contract](cli.md), [configuration reference](configuration/README.md) and [roadmap](ROADMAP.md) for user behavior and remaining limitations.

## Components

| Component | Responsibility |
| --- | --- |
| `src/Cli` | `Program` handles global options, routing, invocation and output; `CliBootstrapper` and `ConfigBuilder` compose the effective runtime and provider registrations. |
| `src/Configuration` | Config discovery, YAML conversion, schema/capability validation, inheritance, composition and typed models. `CommandDocumentationFormatter` builds usage and formats argument/option metadata. |
| `src/Execution` | `CliCommandRouting`, `CommandRegistry`, `DefaultCommandExecutor`, `ConfigCommandLoader`, `StepExecutor`, shell execution and builtin modules. |
| `src/Core` | Domain models and provider/execution abstractions; no project references. |
| `src/Policies` | Embedded policies and policy source implementations; CLI policy source/lock orchestration also lives in `src/Cli/PolicySourceLoader.cs`. |
| `src/Templating` | Rendering variables, filters and conditional expressions against execution context. |
| `src/Versioning` | Explicitly registered version providers; auto detection and tool/container fallback. |
| `src/Artifacts` / `src/Artifacts.*` | Artifact lifecycle orchestration, shared auth and provider-specific build/tag/push operations. |
| `src/Git` / `src/Ci` | Source revision, branch and CI context detection. |
| `src/Ui` / `src/Tui` | Console result rendering and interactive command browsing/execution. |

```text
CLI / interactive UI
       │
       ▼
effective configuration + registered command handlers
       │
       ▼
execution / templating / policy composition
       │
       ├── version providers
       ├── artifact providers and shared auth
       ├── secret resolution
       └── shell / container execution
       │
       ▼
results, manifests and CI emission
```

This is a conceptual flow, not a literal project-reference diagram. The project files are authoritative for dependency edges. `Core` has no project references; provider and runtime projects consume its abstractions. The CLI composes the concrete registries.

## Configuration and invocation lifecycle

1. `Program.ExecuteAsync` parses global arguments and identifies the root route using `CliCommandRouting`.
2. `CliBootstrapper.BuildServicesAsync` discovers and loads config through `ConfigBuilder` and `RepoConfigurationLoader`. YAML is converted to JSON; metadata, schemas and declared capabilities are validated before execution. Local inheritance and embedded policies compose using command merge rules.
3. Remote policy sources (config then environment) and local policy are combined. Policy defaults sit underneath repository config; repository commands and aliases win over same-name entries from the separate policy layer.
4. CLI overrides are applied. Source branch and execution environment are selected; a selected environment produces an additional configuration view. Commands explicitly opt into environment use via `usesEnvironment`; `requiresEnvironment` expresses a selection requirement. CLI overrides are reapplied over the environment view.
5. The CLI creates registered built-in handlers and configured handlers/aliases. Configured names can be resolved independently of reserved root routes.
6. The dispatcher handles CLI-only operations directly; configured invocation uses longest matching registered command prefixes and maps declared arguments and options. `rx run` is explicit registry execution. `rx version` prefers a configured version command when present; `rx restore` remains policy-lock verification.
7. `DefaultCommandExecutor` dispatches the selected handler. `ConfigCommandLoader` normalizes the command, constructs execution context, applies command defaults and coordinates steps.
8. `StepExecutor` evaluates conditions/dependencies and runs shell/container steps, built-in primitives or delegated commands; results accumulate in execution context. Configured secret resolution and provider authentication occur through their explicit runtime paths, not through documentation rendering.
9. The result is rendered as console output or JSON. Explicit JSON sidecars, opt-in automatic manifests and CI emission follow their respective [output contracts](configuration/output-contract.md).

See [configuration composition](configuration/README.md#extends--config-merge-pipeline) and [environments](configuration/environments.md) for precedence and limits. Configuration provenance reports declarations and layer information; it is not exact field-level ownership.

## Command registry and inspection

`CommandRegistry` stores delegates taking a `CommandInvocation` and cancellation token, returning a `Task<CommandResult>`. Built-in and configured handlers are tracked separately; configured aliases also record their targets. `DefaultCommandExecutor` supports registry and explicit builtin dispatch. A CLI root route is not necessarily a registered handler.

`BuiltinCommandRegistration` exposes CLI inspection; `CommandDocumentationFormatter` is shared by CLI explanation and the TUI for usage and metadata formatting. Optional `documentation`, `examples` and option descriptions survive config composition and normalization. They are static data, not templates or executable instructions. Inspection should never invoke the inspected steps. Config/policy loading can still be required for inspection.

Step-level `uses: builtin:...` primitives are distinct from CLI commands. `ConfigCommandLoader.RegisterBuiltins` composes implementations of `IConfigBuiltinModule` (artifact, Docker, versioning, configuration, reporting and other runtime primitives). Delegation through `command: ...` uses registered commands, not the CLI root router.

## Provider and trust boundaries

- `IVersionProvider` resolves a version against configuration and execution context.
- `IArtifactProvider` builds, tags and pushes; provider-specific preflight and global push gates control publication.
- `IPreparedArtifactProvider` optionally prepares and validates exact built outputs. `IPreparedArtifactPublisher` adds verified publication without rebuilding or rediscovery. Provider support is explicit; see the [capability matrix](artifacts/README.md#provider-capabilities) and [implementation contract](artifacts/verified-handoff-providers.md).
- Secret providers and artifact authentication have explicit resolution paths. Redaction is not a sandbox; process arguments and custom shell steps may expose values if configured unsafely.
- Remote policy content locks verify hashes, not signed provenance or immutable upstream retrieval. Do not treat trusted config as untrusted code isolation.
- Provider registries are statically composed. Third-party in-process plugin loading is deliberately unsupported; see the [extension architecture decision](architecture/extensions.md).

## Contracts and conventions

The repository and policy schemas live at the root (`rexo.schema.json`, `policy.schema.json`). The schema version and runtime capability contract are distinct. Keep loader validation, schema definitions, runtime, examples and tests aligned.

Branding is centralized in `Directory.Build.props`: `ProductRootName` is Rexo and `CliToolCommandName` is rx. Source namespaces use `Rexo.*`, matching the derived assembly names. Project folders use short names.

## Extension points

| To add | Implement | Register |
| --- | --- | --- |
| Version provider | `IVersionProvider` | `VersionProviderRegistry.CreateDefault()` |
| Artifact provider | `IArtifactProvider` | provider registration and `CliBootstrapper.RegisterConfigCommands` |
| Optional verified handoff/publication | `IPreparedArtifactProvider` / `IPreparedArtifactPublisher` | existing artifact provider; advertise only implemented capabilities |
| Step primitive | `IConfigBuiltinModule` or existing appropriate module | `ConfigCommandLoader.RegisterBuiltins` |
| Registered CLI handler | method/delegate in `BuiltinCommandRegistration` | `RegisterBuiltin`; root routing in `CliCommandRouting` and `Program` when needed |
| Policy sources | existing policy source resolution path | `src/Policies` / CLI policy composition; do not assume dynamic plugin support |

See the [development guide](DEVELOPMENT.md) for implementation and validation. See [AGENTS.md](../AGENTS.md) for contributor AI guidance. The original [scope](scope.md) and [checklist](todo.md) are historical records.
