# Secrets

Rexo supports first-class secret resolution through a top-level `secrets` section.

Choose `secrets.items` for individually configured named secrets, or [secret collections](secret-collections.md) (`secrets.collections`) to import multiple named values through one provider. Both share the same logical namespace. Consume secrets through:

- template values: `{{secrets.<name>}}`
- mapped runtime environment variables via `mapToEnv` (a variable name for an individual item, a boolean opt-in for a collection)
- supported named-secret consumers, such as Windows host logon credentials via command/run-step `passwordSecret` and container secret mounts

## Dynamic secret selectors

Selectors can separate the secrets a repository needs from the external source selected
by its caller. The `selector` on an item, collection, or provider-chain route can be a
literal provider-specific identifier or contain environment-only expressions:

```yaml
secrets:
  items:
    githubToken:
      provider: 1password
      selector: "op://{{env.APP_VAULT}}/GitHub/token"
      fallbackToEnvironment: false
      mapToEnv: GITHUB_TOKEN
  collections:
    application:
      provider: 1password
      selector: "{{env.APP_SECRET_SOURCE ?? env.DEFAULT_SECRET_SOURCE}}"
      include: [API_KEY, DATABASE_PASSWORD, TELEMETRY_KEY]
      optional: [TELEMETRY_KEY]
      mapToEnv: true
```

For 1Password collections the selector is a Developer Environment ID or name; an ID
avoids ambiguity. Individual 1Password selectors remain `op://` references. A developer,
customer, CI job, or AWX/Ansible job supplies its own source identifier through the
process environment. Provider authentication is separate: setting a selector neither
authenticates nor selects a Rexo execution environment. Provider permissions, not
masking, are the authorization boundary.

Expressions may appear as the entire selector or within literal text, and multiple
expressions may appear in one selector. Allowed operands are portable `env.NAME`
references and quoted fallback literals. `??` chooses the first non-empty,
non-whitespace candidate; `default(...)` and `coalesce(...)` apply the same ordering:

For example:

- `"secret/{{env.CUSTOMER_ID}}/{{env.APPLICATION}}"`
- `"{{env.APP_SECRET_SOURCE | default(env.DEFAULT_SECRET_SOURCE, 'development')}}"`
- `"{{env.APP_SECRET_SOURCE | coalesce(env.ORG_SOURCE, env.DEFAULT_SECRET_SOURCE)}}"`

Only the selected candidate is read. An explicit constant fallback such as
`'development'` can unintentionally select a different source; avoid it when production
or customer isolation requires explicit selection. Fallback handles missing inputs,
not provider retrieval errors. Provider failures follow the configured provider chain;
they do not retry alternate expression candidates.

Unlike ordinary command templates, selector expressions are strict. Unsupported
namespaces (including `secrets`, `vars`, `settings`, `args`, `repo`, and `environment`),
transformations, conditions, and arbitrary functions are rejected. Only `??` or a
single `default`/`coalesce` filter is supported in an expression; do not combine them.
Every expression must resolve, and unsafe option-like selectors, control characters,
and empty results are rejected before invoking the provider. Values are not recursively
rendered or transformed. Selector inputs are locators, not application secret values.

Inputs use the same lookup as `{{env.NAME}}`: process environment first, then
`.rexo/.env`, then root `.env`. A present empty or whitespace-only process value does
not fall through to the same name in a file, but permits an explicitly declared
fallback candidate. `runtime.environment.loadFiles: false` disables both files.
The Rexo process can read its environment even with child inheritance disabled;
reading a selector does not itself put it in a child process. Configure platform
environment inputs appropriately and map only required application values.

Resolution happens only for an applicable attempted route, after configuration merge
and environment activation. An unresolved selector terminates that logical entry's
provider chain, without an implicit environment fallback. Required entries fail
preflight; optional entries do not publish values. An `env` item selector identifies
the variable to look up, rather than the application secret itself. Environment-backed
collections continue to use `prefix` and `include`, not selectors. Collection default
chains do not inherit individual-secret selectors.

For local 1Password and CI automatic routing:

```yaml
secrets:
  collections:
    application:
      providerChain:
        - provider: 1password
          runtime: local
          selector: "{{env.APP_SECRET_SOURCE}}"
        - provider: auto
          runtime: ci
      include: [API_KEY, DATABASE_PASSWORD]
      mapToEnv: true
```

CI, AWX and Ansible must inject their inputs explicitly; automatic routing is still
environment-backed and does not discover external stores. For an authenticated `exec`
collection, use `selector: "secret/{{env.CUSTOMER_ID}}/{{env.APPLICATION}}"` with
`settings.command: vault`, `settings.args: [kv, get, "-format=json", "{selector}"]`
and `settings.valuePath: data.data`. Arguments are passed without shell expansion.
See [exec collections](secret-collections.md#exec).

Environment-specific collections may each declare their own selector, for example
`environments.development.secrets.collections.application.selector:
"{{env.DEVELOPMENT_SECRET_SOURCE}}"` and a production equivalent. Only activated
environment credentials are retrieved; commands must opt into `usesEnvironment`.
See [environment secret collections](environments.md).

`rx check` validates syntax without fetching secrets or requiring selector inputs.
`rx secrets doctor` and `rx secrets preflight` actively resolve providers and report
missing inputs without displaying resolved selector values. If a selector fails,
check for a missing or empty variable, disabled dotenv loading, unsupported syntax,
or exhausted fallback candidates. If selection succeeds but retrieval fails, check
the provider-specific identifier, authentication, permissions, and required collection
members. Rexo suppresses resolved selector values in its diagnostics, but external
providers can receive selectors as process arguments; do not treat them as credentials
or assume masking hides them from other processes.

## Secret resolution and run-step environments

Resolving a secret is distinct from exposing it to a command. A secret provider
can use Rexo's ambient authentication environment even if native run steps do
not inherit that environment. Containers do not automatically receive arbitrary
host variables.

- Use `mapToEnv` (or `mapToEnvs` for individual items) to expose resolved values
  to run steps under the intended variable names.
- Use `exposeInTemplates` only when a supported template needs the value. Template
  access is separate from runtime environment mapping.
- Use `requiredSecrets` to require a logical secret before the command starts;
  it does not itself create an environment mapping.
- Use [runtime environment controls](runtime.md#runtimeenvironment) to disable
  automatic dotenv loading and/or general ambient inheritance. Provider bootstrap
  credentials remain available to providers, not automatically to restricted steps.

For an example combining restricted execution with mapped provider secrets,
see [isolated run steps](secret-collections.md#isolated-run-steps-with-provider-backed-mappings).
For collection-level and member-level requiredness, see
[optional collection members](secret-collections.md#optional-collection-members).
These controls do not constitute a sandbox.

## Windows Host Logon Passwords

[`user`, optional `domain`, and `passwordSecret`](commands.md#host-execution-user-user)
allow host shell commands to run as a Windows account. `passwordSecret` names a `secrets.items`
entry; it is not a password or a password template.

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

Use any existing provider/provider chain for the named secret. Rexo can retrieve it with
`exposeInTemplates: false` and `required: false` when host execution actually needs it;
a missing/empty password still fails that execution. Global required secrets continue to
participate in normal preflight.

Commands can declare `requiredSecrets: [name, ...]` to require and preflight logical
secrets even when their definitions are optional. These references are checked before any
command step runs. Environment-specific secret definitions are deferred for commands that do
not opt into `usesEnvironment`. For an environment-using command, required environment secrets
and any secrets configured with `mapToEnv`/`mapToEnvs` are resolved before the first step so
their runtime variables are available. Mapped secrets marked `required: false` are resolved
eagerly when possible but do not fail the command when unavailable; optional non-mapped secrets
can still be declared in `requiredSecrets` when needed. Secret mounts are also preflighted.
Globally required secrets retain the existing preflight behavior.

Keep login secrets out of template exposure and environment mappings. Rexo supplies the
resolved password directly to Windows process creation, masks it in captured output/errors,
and does not put it in command arguments or config/run-manifest output. By default an
env-backed password source remains in the inherited environment. Use the
[runtime environment controls](runtime.md#runtimeenvironment) or a non-env provider
when the child must not inherit the password source.
Secrets are handled in process memory; this is not a guarantee of encrypted memory storage.

Container-only execution does not consume optional host logon credentials; explicit host
fallback does. A step changing accounts must provide credentials for the new account rather
than inherit the command's credentials. Unix host switching does not use Windows passwords.

## Structure

```jsonc
{
  "secrets": {
    "defaults": {
      "provider": "env",
      "required": true,
      "cache": {
        "enabled": false,
        "ttlSeconds": 300
      }
    },
    "providers": {
      "myProvider": {
        "type": "exec",
        "auth": {
          "token": "optional-provider-auth"
        },
        "settings": {
          "command": "my-secret-cli"
        }
      }
    },
    "collections": {
      "application": {
        "provider": "env",
        "prefix": "APP_",
        "stripPrefix": true,
        "mapToEnv": true
      }
    },
    "items": {
      "mySecret": {
        "providerRef": "myProvider",
        "selector": "path/to/secret",
        "required": true,
        "exposeInTemplates": true,
        "mapToEnv": "MY_SECRET"
      }
    }
  }
}
```

## Provider resolution

Rexo selects the first configured provider source in the precedence order below.
An explicit provider or chain takes precedence over inherited defaults; `auto` is an
opt-in routing directive, not a different precedence model.

For bulk retrieval, see [automatic collection routing](secret-collections.md#automatic-routing).

### Automatic runtime-backed routing

`auto` is an opt-in routing directive, not a secret store. The existing default remains
`env`. Set it on an item, a chain route, or `secrets.defaults.provider` (or its
`providerChain`); policies and execution-environment secret configuration use the same
contract. This is a configuration fragment:

```yaml
secrets:
  defaults:
    provider: auto
  items:
    publishingKey:
      env: NUGET_API_KEY
      mapToEnv: NUGET_API_KEY
```

Automatic routing uses Rexo's existing detected execution context:

| Runtime | Preferred provider |
| --- | --- |
| GitHub Actions | `github-actions` |
| Azure DevOps | `azure-devops` |
| GitLab CI | `gitlab-ci` |
| AWX | `awx` |
| Standalone Ansible | `ansible` |
| Local, Bitbucket Pipelines, other or unknown CI | `env` |

If the preferred provider is unavailable, or lacks the requested capability, Rexo
selects `env`. The CI individual providers check the process environment, first by
the requested name and then its uppercase form. If no usable process value is found,
the automatic route uses the normal `env` lookup, including repository environment files
(`.rexo/.env` before the root `.env`). A non-empty selected process value takes
precedence over a file value. The automatic route does not fetch secrets from a
CI platform's remote secret store; the pipeline must expose the variables to Rexo.

Automatic lookup chooses the environment name in this order: route `env`, route `selector`,
item `env`, item `selector`, logical secret name. Prefer route-specific selectors and
environment names in heterogeneous chains: an external path is not automatically
converted into an environment name. A selected `op://` value uses the existing implicit
1Password resolution; if it fails, the reference is not returned as a secret and Rexo does
not fall through to a file value for that selected process variable. Automatic reference
resolution uses the existing 1Password mechanism in isolation from unrelated item-level
provider settings or authentication. Its equivalent implicit environment fallback does not
retry the same failed reference with those unrelated settings. If the implicit fallback
selects a different environment variable, that lookup remains eligible but still resolves
references in isolation. Intentionally different explicit routes remain eligible in their
authored chain order.

`auto` does not discover external stores, select deployment environments, or grant access.
Configure 1Password, GitLab API/Vault, `exec`, and other external providers explicitly.
Named provider definitions must have a concrete `type`: use `provider: auto` instead of
`type: auto`. A `providerRef` named `auto` still refers to its concrete named definition.
An automatic route does not search named provider definitions for runtime credentials.
For an explicit external provider, configure authentication and provider-specific settings
on its named definition; individual item-level settings still apply to explicit
providers according to the existing merge rules. The automatic route does not pass
those settings to the selected CI provider. An explicitly supplied `op://` value may
still use the existing implicit 1Password named-provider configuration (a named
`op` provider of type `1password`, otherwise the first configured 1Password provider).

For example, this fragment prefers an explicit local secret and uses automatic routing
only at the next chain position:

```yaml
secrets:
  items:
    publishingKey:
      providerChain:
        - provider: 1password
          selector: "op://Publishing/NuGet/API_KEY"
          runtime: local
        - provider: auto
          env: NUGET_API_KEY
      fallbackToEnvironment: false
```

`fallbackToEnvironment: false` disables the additional *implicit* individual `env`
fallback, not an explicitly authored `env` or `auto` route. `stopOnFirstError: true`
stops after the first failed applicable authored route; the runtime lookup and its
environment-file fallback are parts of one automatic route. If the local 1Password
route succeeds, the automatic route is not attempted. In CI, the local route is skipped.
Equivalent lookups within a single resolution are avoided where safe; distinct
explicit routes remain eligible. This is not an additional secret cache.

Use `rx config explain secrets.items.publishingKey.providerChain` for the authored
configuration and `rx secrets doctor` or `rx secrets preflight` for active resolution.
The preferred automatic provider is not necessarily the provider that ultimately
resolved the secret. See [diagnostics](#diagnostics) and
[automatic collections](secret-collections.md#automatic-routing).

### 1. Inline provider or provider reference

If `secrets.items.<name>.provider` or `secrets.items.<name>.providerRef` is set, Rexo resolves that route first.
If the provider fails, it only falls back to environment lookup when `fallbackToEnvironment` is enabled.

### 2. Provider chain

If no inline provider or provider reference is set, Rexo chooses the first configured
source below (it does not concatenate these chains):

1. `secrets.items.<name>.providerChain`
2. `secrets.defaults.providerChain`
3. `secrets.defaults.provider`

If none is configured, the existing environment fallback applies.

If a provider chain is configured, Rexo evaluates candidates in order and skips candidates whose `runtime` does not match the current process:

- Omitted or `any` matches any execution context.
- `local` matches non-CI execution, including standalone Ansible.
- `ci` matches any detected CI, including AWX.
- `unknown`, `github-actions`, `azure-devops`, `gitlab-ci`, `bitbucket-pipelines`,
  `awx` or `ansible` matches that detected context; `awx` and `ansible` require
  their explicitly established contexts.

Runtime filters are applied before automatic routing; an inapplicable route is not
attempted. A runtime selector does not imply that a corresponding secret provider exists.

Routes can also override `selector` and `env`, so the same secret item name can keep one logical identity while pointing at different backing names in different runtimes or providers. Exact and broad runtime routes may both apply; declared provider-chain order remains authoritative.

The built-in `github-actions`, `azure-devops`, `gitlab-ci`, `awx`, and `ansible` individual secret providers read the current process environment; they do not call provider APIs. The ordinary `env` resolver (including an enabled individual environment fallback) also supports repository environment files and implicit `op://` references. Environment-backed [collections](secret-collections.md#provider-capabilities) share the collection resolver, including file-backed sources. AWX and standalone Ansible runtime detection requires the explicit `REXO_AUTOMATION_CONTEXT` marker; explicitly using either provider does not. See the [integration guide](../integrations/ansible.md).

For advanced GitLab scenarios, use provider type `gitlab` with mode-specific settings.

### GitLab provider modes

`gitlab` supports these modes:

- `env` (default): selector is treated as an environment variable name.
- `variables` (or `api`): fetches a CI variable from GitLab API.
- `vault`: posts selector + OIDC token to a configured vault endpoint and reads value from response JSON.

Token precedence for `variables` mode is configurable via `tokenPrecedence`.
Default precedence is:

1. `token` (auth/settings)
2. `tokenEnv` (auth/settings environment variable indirection)
3. `CI_JOB_TOKEN`
4. `GITLAB_TOKEN`

OIDC precedence for `vault` mode is configurable via `oidcTokenPrecedence`.
Default precedence is:

1. `oidcToken` (auth/settings)
2. `oidcTokenEnv` (auth/settings environment variable indirection)
3. `CI_JOB_JWT_V2`
4. `CI_JOB_JWT`

#### GitLab variables API example

```jsonc
{
  "secrets": {
    "providers": {
      "gitlabApi": {
        "type": "gitlab",
        "settings": {
          "mode": "variables",
          "baseUrl": "https://gitlab.example.com",
          "projectId": "12345",
          "tokenPrecedence": "ciJobToken,gitlabToken"
        }
      }
    },
    "items": {
      "registryPassword": {
        "providerRef": "gitlabApi",
        "selector": "REGISTRY_PASSWORD",
        "mapToEnv": "REGISTRY_PASSWORD"
      }
    }
  }
}
```

Notes:

- `groupId` can be used instead of `projectId`.
- `environmentScope` can be set to pass GitLab variable environment filtering.
- `variablesEndpoint` can override URL construction when needed.

#### GitLab vault example

```jsonc
{
  "secrets": {
    "providers": {
      "gitlabVault": {
        "type": "gitlab",
        "settings": {
          "mode": "vault",
          "vaultEndpoint": "https://vault-gateway.example.com/gitlab/resolve",
          "oidcTokenEnv": "CI_JOB_JWT_V2"
        }
      }
    },
    "items": {
      "nugetApiKey": {
        "providerRef": "gitlabVault",
        "selector": "kv/data/feeds/nuget/api-key",
        "mapToEnv": "NUGET_API_KEY"
      }
    }
  }
}
```

### 3. Environment fallback

When no configured provider succeeds, Rexo tries an implicit `env` fallback by default,
unless stopped by `stopOnFirstError`. Set `fallbackToEnvironment: false` to disable only
that implicit attempt. It does not disable explicitly configured `env` or `auto` routes.
Collections have no corresponding implicit fallback.

If an environment value begins with `op://`, Rexo treats it as a 1Password selector and resolves it through the 1Password provider automatically.
That lets you keep the item configured as `env` while storing a 1Password reference in the environment on developer machines.

Set `stopOnFirstError: true` when you want the first provider failure to stop resolution instead of falling through to the next candidate.

Both `fallbackToEnvironment` and `stopOnFirstError` can be set at `secrets.defaults` or on an individual secret item. Item values override defaults.

## Secret collections

Collections supplement individual secrets with bulk provider resolution. They use the same logical namespace and support independent runtime mapping and template exposure. See the dedicated [secret collections reference](secret-collections.md) for a runnable quickstart, property and provider capability tables, filtering, atomic fallback, precedence, environment overlays, examples and troubleshooting.

### Provider chains

See [collection provider chains](secret-collections.md#ci-and-local-provider-chains).

### Environment-backed providers

See [environment-backed collections](secret-collections.md#environment-backed-providers).

### 1Password Developer Environments

See [1Password collection setup](secret-collections.md#1password-developer-environments) and [maintainer verification](secret-collections.md#maintainer-verification-of-1password).

### Exec collections

See [exec collections](secret-collections.md#exec).

## Required and optional behavior

The following describes individual secret items. Collection defaults and activation are documented in [secret collections](secret-collections.md#requiredness-fallback-and-precedence).

- Required secrets fail command execution during preflight when unresolved.
- Optional secrets are warmed for template use when `exposeInTemplates` is true.
- `mapToEnv` injects a primary runtime environment variable, and `mapToEnvs` can add more aliases.
- Those aliases flow into command steps, container-wrapped run steps, and artifact provider auth resolution.
- `providerChain` makes it easy to prefer local tooling such as 1Password on developer machines and native CI secret sources in pipelines without branching scripts.

## Exec provider example

Use `exec` when secrets come from an external command.

```jsonc
{
  "secrets": {
    "providers": {
      "vaultExec": {
        "type": "exec",
        "settings": {
          "command": "vault",
          "args": ["kv", "get", "-format=json", "{selector}"],
          "mode": "json",
          "valuePath": "data.data.value"
        }
      }
    },
    "items": {
      "nugetApiKey": {
        "providerRef": "vaultExec",
        "selector": "secret/feeds/nuget/api-key",
        "mapToEnv": "NUGET_API_KEY"
      }
    }
  }
}
```

Notes:

- `mode` supports `raw` and `json`.
- In `json` mode, `valuePath` selects the value from command output.
- `args` supports token replacement for `{selector}` and `{name}`.

## 1Password provider example

Use `1password` to resolve values via the `op` CLI.

```jsonc
{
  "secrets": {
    "providers": {
      "op": {
        "type": "1password"
      }
    },
    "items": {
      "containerRegistryPassword": {
        "providerRef": "op",
        "selector": "op://ci/docker/password",
        "mapToEnv": "DOCKER_LOGIN_PASSWORD"
      }
    }
  }
}
```

Default command behavior is equivalent to:

```text
op read <selector>
```

Optional provider settings allow custom command layout:

```jsonc
{
  "type": "1password",
  "settings": {
    "command": "op",
    "subcommand": "read",
    "args": ["{selector}"]
  }
}
```

### 1Password auth modes

These modes describe individual `op read` resolution. Developer Environment collection authentication has [separate verified coverage](secret-collections.md#1password-developer-environments).

The provider works with ambient 1Password CLI auth when `op` is already usable in the current environment.

That includes common local and CI cases such as:

- a prior `op signin`
- `OP_SERVICE_ACCOUNT_TOKEN`
- `OP_CONNECT_HOST` plus `OP_CONNECT_TOKEN`
- optional `OP_ACCOUNT`

You can also configure provider auth explicitly so Rexo injects the right environment variables for the `op` process.

Example using a service account token from an existing environment variable:

```jsonc
{
  "secrets": {
    "providers": {
      "op": {
        "type": "1password",
        "auth": {
          "serviceAccountTokenEnv": "OP_SERVICE_ACCOUNT_TOKEN"
        }
      }
    },
    "items": {
      "nugetApiKey": {
        "providerRef": "op",
        "selector": "op://feeds/nuget/api-key"
      }
    }
  }
}
```

Supported `auth` keys for `1password`:

- `serviceAccountToken` or `serviceAccountTokenEnv`
- `connectHost` or `connectHostEnv`
- `connectToken` or `connectTokenEnv`
- `account` or `accountEnv`

Recommendation:

- prefer `...Env` forms so tokens stay out of `rexo.json`
- use service-account auth for CI/non-interactive execution
- use ambient local `op signin` for developer machines unless your team standardizes on service accounts

If you see repeated auth prompts across separate `rx` runs, that is usually 1Password CLI session state, not Rexo secret caching. The durable mitigation is to use service-account or Connect auth for non-interactive flows; Rexo only resolves secrets within the current process and does not manage a long-lived 1Password session.

## Artifact auth integration example

Mapped secret env values can be consumed by existing artifact auth settings without changing artifact schema.

```jsonc
{
  "secrets": {
    "providers": {
      "op": { "type": "1password" }
    },
    "items": {
      "nugetApiKey": {
        "providerRef": "op",
        "selector": "op://feeds/nuget/api-key",
        "mapToEnv": "MY_FEED_API_KEY"
      }
    }
  },
  "artifacts": [
    {
      "type": "nuget",
      "name": "Rexo.Core",
      "settings": {
        "target": {
          "source": "https://api.nuget.org/v3/index.json",
          "apiKeyEnv": "MY_FEED_API_KEY"
        }
      }
    }
  ]
}
```

## Security notes

- Secret values are redacted in logs and output.
- Preflight errors identify missing references without printing secret values.
- Individual secret caching continues to follow the configured `secrets.defaults.cache` policy. Collection results are execution-scoped snapshots and do not enable caching for individual items.
- Masking is defense in depth, not an authorization boundary. Provider permissions are the actual access control.
- Environment collection filters restrict what Rexo imports; they do not isolate or remove ambient environment variables inherited by child processes.

## Diagnostics

Use built-in diagnostics commands to validate secret resolution safely:

```bash
rx secrets doctor
rx secrets preflight
```

Behavior:

- `rx secrets doctor` actively resolves and diagnoses configured individual secrets and applicable collections, including provider availability and authentication failures.
- `rx secrets preflight` validates required secret availability and execution readiness, including applicable collections and optional collection diagnostics.
- Reports collection provider, selected route, origin, required/optional status, registration state, member counts and safe logical names; item diagnostics include template and `mapToEnv` metadata.
- When an applicable automatic route is configured, reports `automaticRoute=auto`,
  `runtime` and `automaticProvider` (the preferred concrete provider, not evidence that
  the route was attempted). On successful resolution, `provider` and `source` describe
  the actual result, which can differ from the preferred provider. For example, an
  individual secret may prefer `github-actions` but resolve from `env` with
  `source=file-env`, or resolve through an explicit 1Password reference.
- Diagnostics are intended to report metadata rather than secret values. Keep
  configuration, legacy provider errors and external tool output private; do not
  treat masking as a guarantee that all sensitive material is removed.
- Returns non-zero when structural configuration is invalid or required secrets are unresolved.

Common 1Password failures the diagnostics can help surface:

- `op` CLI not installed or not on `PATH`
- CLI not signed in locally
- missing service account or Connect auth environment
- bad selector path such as an invalid `op://...` reference for an individual item
- invalid Developer Environment ID/name or unsupported collection authentication mode; see [collection diagnostics](secret-collections.md#security-and-diagnostics)
