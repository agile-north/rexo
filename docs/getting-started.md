# Getting started

Rexo (`rx`) runs named repository commands locally or in CI. Lifecycle automation is opt-in; a simple command and alias map is enough to use it.

## Install

Install the .NET tool with a compatible .NET SDK/runtime (the current project targets .NET 10):

```bash
dotnet tool install --global Rexo.Cli
rx --help
```

For updates use `dotnet tool update --global Rexo.Cli`. Without installing globally, use `dotnet dnx Rexo.Cli -- --help` with a compatible SDK. For repository-local installation, use a .NET tool manifest and restore the tool in CI.

## Create a configuration

Run `rx init` for the interactive wizard, or `rx init --stack blank --yes` for a minimal starter. YAML is the default; use `--format json` for JSON or `--schema-source local` to write local schemas. See [configuration discovery](configuration/README.md) before adding another config file to an existing repository.

## Write a self-documenting command

In a new repository, save this complete example as `.rexo/rexo.yaml` (or edit the existing starter rather than adding a competing file):

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
schemaVersion: "1.0"
name: hello-repo
commands:
  greet:
    description: Print a greeting
    documentation: |
      Prints a greeting for the supplied name.
      Use --style formal for a different greeting style.
    examples:
      - rx greet Sam
      - rx greet Sam --style formal
    args:
      name:
        required: true
        description: Name to greet
    options:
      style:
        type: string
        default: friendly
        allowed: [friendly, formal]
        description: Greeting style
    steps:
      - description: Print the friendly greeting
        when: "{{options.style == 'friendly'}}"
        run: echo Hello {{args.name}}
      - description: Print the formal greeting
        when: "{{options.style == 'formal'}}"
        run: echo Good day {{args.name}}
aliases:
  hi: greet
```

This illustrative shell example is intended for simple, trusted name tokens. Shell interpolation is not automatic shell escaping; do not substitute untrusted shell fragments.

```bash
rx list
rx explain greet
rx explain hi --json
rx graph greet --format mermaid
rx greet Sam
rx hi Sam --style formal
```

`description` is the short summary. `documentation`, `examples` and argument/option descriptions are optional static metadata, not executable instructions. Rexo generates usage from the actual argument and option declarations. See [command authoring](configuration/commands.md) for merge, step and option rules.

## Opt into the standard lifecycle

For a build and release workflow, initialize an appropriate stack with `rx init --stack auto --with-policy --yes`, or add `extends: [embedded:standard]` and configure your artifacts in an existing repository. Stack overlays such as `embedded:dotnet` or `embedded:node` supply toolchain-specific behavior.

```bash
rx list
rx check
rx plan
rx explain release
rx release
```

The shipped standard release does not publish unless requested with `--push` and permitted by policy. An overridden repository release can behave differently: inspect its effective definition before executing it. For dependency restoration with the .NET or Node overlay, use `rx run restore`; plain `rx restore` verifies policy locks.

## Next steps

Read the [CLI reference](cli.md), [embedded policies](embedded/README.md) and [artifact provider index](artifacts/README.md). Use [CI/CD emission](configuration/ci-output-emission.md) for machine-readable publication gates. For AI-assisted configuration, `rx init --with-instructions` can install the shipped [consumer guidance](rexo.instructions.md) during initialization.
