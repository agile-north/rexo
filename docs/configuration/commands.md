# Commands, Options, and Steps

Comprehensive reference for defining commands, command options, step definitions, and merge behavior.

---

## `commands`

Each key is a command name (spaces allowed for multi-word commands).

```jsonc
"commands": {
  "build": {
    "description": "Build the project",
    "documentation": "Builds the configured solution using the selected configuration.",
    "examples": ["rx build", "rx build --configuration Debug"],
    "echo": "summary",            // optional: none | summary | full
    "hidden": false,              // optional: omit from default discovery when true
    "requiresEnvironment": true,  // optional: require a selected execution environment
    "usesEnvironment": true,       // optional: apply selected environment vars/settings/secrets
    "requiredSecrets": ["apiKey"], // optional: preflight logical secrets before any step
    "before": "gh",                // optional hook: string command alias
    "options": {
      "configuration": {
        "type": "string",
        "default": "Release",
        "description": "Build configuration to use"
      }
    },
    "args": {
      "target": { "required": false, "description": "Build target" }
    },
    "maxDepth": 5,                  // optional per-command delegation cap
    "steps": [ ... ]
  },
  "branch feature": {          // invoked as: rx branch feature <name>
    "steps": [ ... ]
  }
}
```

### Command documentation and discovery

`description` remains the concise summary used by `rx list`. Optional `documentation`
and `examples` provide extended, static guidance for `rx explain`; documentation is
displayed as-authored and is not template-rendered. Option `description` explains the
option's purpose. `rx explain <command>` generates usage syntax from the declared
arguments and options and includes their descriptions, types, defaults, allowed values,
examples, and the existing step details. Explaining an alias shows its resolved
command's documentation. Use `rx explain <command> --json` for the same information
as structured JSON. Omitting these fields preserves the concise, backward-compatible
inspection output.

Documentation metadata follows command composition:

| Merge behavior | Documentation / examples precedence |
| --- | --- |
| Ordinary replacement or `replace` | Child definition only. |
| `layer` | Base definition only. |
| `append` | Base, falling back to child when absent. |
| `prepend` | Child, falling back to base when absent. |
| `wrap` | Wrapper, falling back to wrapped command when absent. |
| Step operations | Explicit child metadata, otherwise base. |
| Implicit policy composition | Self-referential continuation determines wrapper; otherwise base wins unless a default merge mode applies. |

Option objects continue to use their existing replacement behavior. A replacement option does not inherit individual metadata fields from the old option.

Omitted `documentation` or `examples` means “no value supplied” and allows the applicable
merge rule to inherit metadata. Set `documentation: ""` or `examples: []` to explicitly
clear inherited content **when that layer has metadata precedence**. For example, a child using
`append` cannot clear non-null base metadata just by supplying an empty value; `append` prefers
the base metadata. Step-operation merges prefer explicitly supplied child metadata. These empty
values are retained by serialization and effective configuration materialization. Examples are display-only invocation strings; they are not validated or executed. Most configured commands that share a CLI root name must use
`rx run <command>`; `rx restore` continues to verify policy sources against the lockfile.
`rx version` is the compatibility exception: it runs a configured or inherited `version`
command when one exists, otherwise it prints the Rexo tool version. `rx run version`
remains available to invoke the configured command explicitly.

Use `rx explain <command>` before execution, `rx list` for summaries, `rx graph <command>`
for step topology and `rx ui` for interactive browsing. Inspection renders documentation as
static text; it does not run examples or resolve their templates. Configuration loading may
still resolve policy sources and validate the effective configuration. Do not put credentials
or sensitive values in descriptions, examples or literal step bodies.

For a complete, runnable YAML example, see [Getting started](../getting-started.md#write-a-self-documenting-command).
For invocation precedence and reserved names, see [CLI reference](../cli.md#command-resolution).

### Hidden commands (`hidden`)

Use `hidden: true` for helper commands that should stay callable but not appear in default discovery output.

- Hidden commands are omitted from `rx list`.
- `rx list --include-hidden` shows them on demand.
- Hidden commands are still executable by name.
- Hidden commands can still be called from other commands.
- `rx explain <command>` still works when the hidden command name is explicitly requested.
- Aliases may target hidden commands.

Example:

```jsonc
"commands": {
  "_preflight": {
    "hidden": true,
    "steps": [
      { "uses": "builtin:validate" },
      { "uses": "builtin:resolve-version" }
    ]
  },
  "release": {
    "steps": [
      { "command": "_preflight" },
      { "uses": "builtin:push-artifacts", "with": { "confirm": "true" } }
    ]
  }
}
```

`hidden` is a discovery-only feature, not an access-control boundary.

### Environment and secret requirements

Commands are environment-optional by default. Set `requiresEnvironment: true` for a
command that must have a resolved environment selection; it fails before secret resolution
or step execution when none is selected. Independently, set `usesEnvironment: true` to apply
the selected environment's `vars`, `settings`, and secrets to that command. Keep
environment-independent build and release commands unmarked. `requiredSecrets` names logical
secrets that must resolve before any command step runs, even if those secret definitions are
optional. Secrets referenced by container file mounts are also preflighted before any step
runs. See [Execution Environments](environments.md) for selection and overlay behavior.

### Command hooks (`before` / `after`)

Use hooks to wrap a command with reusable pre/post behavior without repeating step blocks.

Each hook supports either:

- a command name string (`"gh"`)
- an explicit step array (`[{ "uses": "builtin:validate" }]`)

Execution order is always:

1. `before`
2. `steps`
3. `after`

Example:

```jsonc
"commands": {
  "release": {
    "before": "gh",
    "steps": [
      { "id": "publish", "uses": "builtin:push-artifacts" }
    ],
    "after": [
      { "id": "announce", "command": "notify-release" }
    ]
  }
}
```

Forwarding remains explicit: use `with` on hook steps/commands when mapping args/options.

### Host execution user (`user`)

Set `user` on a command to run its own shell steps and shell hooks under an existing host
account. A run step can override it. These settings do not change Rexo's own identity,
in-process builtins, artifact providers, or delegated commands.

```yaml
commands:
  build:
    user: builder
    steps:
      - run: dotnet build
      - run: ./scripts/package.sh
        user: packager
```

On Linux/macOS, Rexo uses native process credentials. Switching to another account requires
appropriate OS permissions (typically root); Rexo does not invoke `sudo`, prompt for a password,
or elevate itself. Use an account name, not Docker's UID/group syntax.

On Windows, provide `passwordSecret`, the name of a [secret](secrets.md) containing the
account's logon password. `domain` is optional; `.` selects the local computer. For a UPN
such as `builder@example.com`, omit `domain`.

```yaml
secrets:
  items:
    buildLogin:
      provider: env
      env: BUILD_ACCOUNT_PASSWORD
      required: false
      exposeInTemplates: false

commands:
  build:
    user: builder
    domain: "."
    passwordSecret: buildLogin
    steps:
      - run: dotnet build
```

The secret can use any existing Rexo provider or provider chain, including 1Password or a
CI-backed provider. Optional, non-template-visible secrets are resolved when needed for host
execution. Existing required-secret preflight behavior still applies.

`user`, `domain`, and the `passwordSecret` **name** support templates. Passwords themselves
are not config fields and must not be embedded in templates. Rexo passes the resolved password
directly to Windows process creation, not as an argument or automatic environment mapping;
it masks it in captured output and errors. Config snapshots and manifests retain references,
not the resolved logon password. Do not expose login secrets through `mapToEnv`, `mapToEnvs`,
or templates. By default, an env-backed source remains in the inherited host environment.
Use [runtime environment controls](runtime.md#runtimeenvironment) to restrict ambient
inheritance and automatic dotenv loading, or choose a non-env provider. Do not explicitly
allow or map the logon credential to the run step.

Command defaults stay attached to their originating steps through policy/config composition.
An explicit step `user` differing from the command's user expression clears inherited
`domain` and `passwordSecret`: supply that account's own credentials. If the user expression
is unchanged, a step can override only `passwordSecret`, for example for password rotation.
Use the same user expression to inherit credentials; distinct expressions are treated
conservatively as account overrides even if they happen to render to the same name.

Windows requires a resolvable, non-empty password and OS permission to log on as the account.
Logon restrictions and unsupported service-host contexts fail explicitly. Windows-only
`domain`/`passwordSecret` settings are rejected for actual Unix host execution. Missing accounts,
denied switches, invalid/empty values, and credential failures never retry under the current
account.

User switching does not start a login shell, load a user profile, change the working
directory/home, or independently sanitize the inherited environment. Native run-step
[runtime environment controls](runtime.md#runtimeenvironment) still apply, including
when switching accounts. Output capture and cancellation semantics remain in effect.

Host `user` is separate from [`container.user`](containerized-run.md#execution-user).
Container execution ignores host credentials. Explicit `fallback: host` uses the host settings,
never the container identity. Omitting all user settings preserves existing behavior.

### Command merge and step operations

When commands are merged through `extends` (or policy overlays), you can control
how a child command composes with a base command.

Recommended syntax (unified merge envelope):

```jsonc
"commands": {
  "build": {
    "merge": {
      "mode": "append", // layer | replace | append | prepend | wrap
      "steps": {
        "remove": ["test"],
        "replace": [
          { "id": "compile", "step": { "run": "dotnet build --no-restore" } }
        ],
        "prepend": [
          { "id": "setup", "run": "echo setup" }
        ],
        "append": [
          { "id": "notify", "run": "echo notify" }
        ]
      }
    },
    "steps": []
  }
}
```

`merge.mode` values:

- `layer`: base command wins, child layer does not auto-continue.
- `replace`: child command replaces base command.
- `append`: child steps are appended after base steps.
- `prepend`: child steps are placed before base steps.
- `wrap`: child steps wrap base steps at continuation marker (self-reference step).

`merge.steps` operation order is deterministic:

1. `remove`
2. `replace`
3. `prepend`
4. `append`

Legacy compatibility:

- Legacy scalar `merge` remains supported:

```json
{ "merge": "append" }
```

- Legacy `stepOps` remains supported:

```json
{ "stepOps": { "remove": ["old-step"] } }
```

Precedence rules (highest to lowest):

1. `merge.steps`
2. `stepOps` (legacy)
3. `merge.mode`
4. implicit policy self-reference continuation, when applicable
5. `runtime.commands.defaultMergeMode` when configured on the merged repo config
6. default behavior: ordinary repository inheritance replaces the base; implicit policy composition can instead keep the base

If both `merge.steps` and legacy `stepOps` are provided, `merge.steps` is used.

Notes:

- `runtime.commands.defaultMergeMode` gives you a repo-level fallback for same-name command collisions.
- Use it when you want additive stacks like `embedded:dotnet` + `embedded:node` to fan out by default.
- Same-name embedded policy continuation steps still work when present; they remain the most specific composition signal.
- The runtime default is inherited across `extends`; a child can override the base default without repeating merge metadata on every command.

---

## Command Option Typing

For `commands.<name>.options.<option>.type`, allowed values are:

- `string`
- `bool`
- `boolean`
- `int`
- `integer`
- `number`

Schema default:

- `type` defaults to `string` when omitted

`default` may be a string, boolean, integer, or number value.

The `embedded:standard` artifact lifecycle commands (`plan`, `build`, `tag`, `push`, and
`release`) accept `--artifact-group <name>` or `--all-artifact-groups`. Use one selector at a
time. These options scope artifact operations only; they do not filter repository verification,
source builds, tests, or command hooks. Selectors propagate through delegated commands, and
custom steps may inspect `{{options.artifact-group}}` or
`{{options.all-artifact-groups}}`.

---

## Steps

Each step has one of `run`, `uses`, or `command`:

```jsonc
{
  "id": "my-step",             // optional; enables output referencing
  "run": "echo {{args.name}}", // shell command (template-expanded)
  "echo": "full",              // optional: override the command's echo setting
  "when": "{{options.flag}}",  // skip step if value is falsey after rendering
  "with": {                     // optional; per-step option overrides
    "push": "{{options.push}}"
  },
  "continueOnError": true,     // don't fail the command if this step fails
  "alwaysRun": true,           // still run after an earlier hard failure
  "parallel": true,            // run concurrently with adjacent parallel steps
  "outputPattern": "v(?P<version>[\\d.]+)", // regex: named groups → step outputs
  "outputFile": "build/{{version.semver}}.txt" // template-expanded stdout destination
}
```

`outputFile` is rendered as a template before stdout is written, so it can use step,
version, args, options, and outputs values.

Echo levels are `none`, `summary`, and `full`. The effective setting is resolved in this order:
CLI `--echo`, step `echo`, command `echo`, `runtime.commands.echo`, then `summary`.
`summary` prints step/execution metadata without the command body; `full` includes the rendered
body; `none` suppresses those Rexo-generated descriptions but does not suppress process stdout,
stderr, or errors. Known secret values are masked in displayed command bodies and process output.
If a configured command declares an `echo` option, `--echo <value>` is passed through to that
command instead of being treated as the global setting.

Use `alwaysRun` for post steps that must run even if an earlier step failed hard. It only
changes scheduling; `when` still decides whether the step is eligible to run at all.

### Shell Command Steps

```jsonc
{
  "id": "compile",
  "run": "dotnet build"
}
```

Variables in `run` strings are template-expanded. See [Template Variables](templates.md).

Container-wrapped run steps:

```jsonc
{
  "id": "lint-in-container",
  "run": "dotnet --info",
  "container": {
    "image": "mcr.microsoft.com/dotnet/sdk:10.0",
    "workingDirectory": "/work",
    "entrypoint": "dotnet",
    "dockerfile": "Dockerfile",
    "context": ".",
    "build": {
      "target": "publish",
      "args": {
        "APP_VERSION": "1.2.3"
      }
    },
    "env": {
      "DOTNET_CLI_TELEMETRY_OPTOUT": "1"
    }
  }
}
```

Container defaults and behavior:

- Repository root is mounted to `/work`.
- The command runs in `/work` unless `container.workingDirectory` is provided.
- `container.entrypoint` overrides image entrypoint via `docker run --entrypoint`.
- If `container.dockerfile` is provided, Rexo builds `container.image` when missing or stale (hash label drift).
- `container.context` controls docker build context (defaults to repository root).
- `container.build.target` sets docker build stage (`--target`).
- `container.build.args` provides docker build args (`--build-arg key=value`).
- Containers receive selected environment overlays, mapped secrets, Rexo-managed values and explicit `container.env` overrides; arbitrary host variables are not automatically forwarded. See [runtime environment controls](runtime.md#runtimeenvironment).
- If Docker is unavailable, the step fails by default. Explicit `fallback: host` permits native execution where supported, using the native environment rules; configured explicit mounts prohibit fallback.
- `container` is only supported for `run` steps in v1; `uses` and `command` steps keep their own execution model.

See [Containerized Run Steps](containerized-run.md) for detailed semantics,
validation rules, and extended examples.

### Builtin Steps

```jsonc
{
  "uses": "builtin:resolve-version"  // built-in primitive
}
```

`with` is most useful when invoking reusable built-ins. It lets a command map its
own option names into step-local option names consumed by that builtin.

Resolution precedence for values consumed by built-ins is:

1. `step.with`
2. command options/args
3. execution context defaults
4. provider-specific defaults

Example:

```json
{
  "id": "push",
  "uses": "builtin:push-artifacts",
  "with": {
    "confirm": "{{options.push}}"
  }
}
```

This makes intent explicit without forcing the builtin to understand every command-specific
option name.

### Command Delegation Steps

```jsonc
{
  "command": "build"                 // delegate to another configured command
}
```

---

## Command-level Concurrency

```jsonc
"commands": {
  "build": {
    "maxParallel": 4,
    "steps": [ ... ]
  }
}
```

### Parallel Execution

Consecutive steps marked `parallel: true` are batched and run concurrently via
`Task.WhenAll`. Each parallel step receives a snapshot of the context at the start of
the group (they cannot see each other's outputs within the same group).

### Output Capture

- **`outputPattern`**: a .NET regex with named groups. Matched groups are stored in
  `steps.<id>.outputs.<groupName>` and available to subsequent template steps.
- **`outputFile`**: stdout is written to this path (relative to the repo root).

---

## Command Delegation Depth

Rexo enforces a maximum depth for delegated command chains to prevent runaway recursion.

- Global default: `runtime.commands.maxDepth` (defaults to `5` when omitted)
- Per-command override: `commands.<name>.maxDepth`
- Effective limit in nested calls uses the stricter active limit in the invocation chain

When exceeded, execution fails hard with the existing cycle error code (`CMD-004`).

```jsonc
"runtime": {
  "commands": {
    "maxDepth": 5
  }
},
"commands": {
  "release": {
    "maxDepth": 3,
    "steps": [
      { "command": "publish" }
    ]
  }
}
```

---

## `aliases`

Short command names or multi-word command mappings:

```jsonc
"aliases": {
  "r": "release",
  "b": "build",
  "t": "test"
}
```
