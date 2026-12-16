# Rexo documentation

Rexo is a configuration-driven repository command runtime. Start with the workflow you need, then use the reference pages to look up the exact contract.

## Start here

| Resource | Use it to |
| --- | --- |
| [Getting started](getting-started.md) | Install, create a configuration, write a command and opt into lifecycle automation |
| [CLI reference](cli.md) | Discover commands, understand routing, global options and diagnostics |
| [Configuration reference](configuration/README.md) | Understand schemas, discovery, inheritance and defaults |
| [Commands, options and steps](configuration/commands.md) | Author and document executable commands |

## Configuration and execution

- [Versioning](configuration/versioning.md)
- [Runtime and output settings](configuration/runtime.md) — run-step environment controls, output paths and push policy
- [Templates and expressions](configuration/templates.md)
- [Containers](configuration/containerized-run.md)
- [Secrets](configuration/secrets.md) — individual secrets and shared provider concepts
- [Secret collections](configuration/secret-collections.md) — bulk imports, required and optional members, provider capabilities and filtering
- [Environment selection and local promotion](configuration/environments.md)
- [CLI overrides](configuration/overrides.md)
- [Structured output and manifests](configuration/output-contract.md)
- [CI/CD output and release gates](configuration/ci-output-emission.md)

## Lifecycle and publishing

- [Embedded policies](embedded/README.md) — shipped lifecycle, toolchain and GitHub policies
- [Artifact providers](artifacts/README.md) — capabilities, settings and authentication
- [Step-level builtins](builtins/README.md) — reusable execution primitives
- [Verified artifact handoffs](guides/verified-handoffs.md) — prepare and verify exact outputs; publish only when supported
- [GitHub releases](embedded/github-release.md) and [test/coverage reporting](embedded/github-reports.md)

## Integrations

- [AWX and Ansible](integrations/ansible.md) — explicit execution context, environment-backed secrets, and structured workflow results
  - [Maintainer verification](integrations/ansible-verification.md) — synthetic fixture and live Ansible/AWX tests

## Troubleshooting

Use [CLI diagnostics](cli.md#troubleshooting) to distinguish configuration, environment, policy, provider and publication problems.

## Development and AI

- [Architecture](ARCHITECTURE.md), [development guide](DEVELOPMENT.md), [code style](CODE_STYLE.md)
- [Extension architecture decision](architecture/extensions.md)
- [Current limitations and roadmap](ROADMAP.md)
- [Consumer AI instructions](rexo.instructions.md) — distributed by `rx init --with-instructions`
- [Repository agent context](../AGENTS.md) — for contributors working on Rexo itself

The original [scope](scope.md) and [implementation checklist](todo.md) are historical records, not current runtime contracts. Prefer the current references, schemas, implementation and tests.

## Contract ownership

The root [repository schema](../rexo.schema.json) and [policy schema](../policy.schema.json) define valid configuration. The CLI and runtime implementations define execution semantics. Embedded policies define their shipped command metadata and defaults. The provider implementations define provider capabilities. The references explain these contracts; they do not override them. Consult the documentation matching your installed release when using an older version.
