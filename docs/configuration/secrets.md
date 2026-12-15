# Secrets

Rexo supports first-class secret resolution through a top-level `secrets` section.

Use `secrets.items` to define named secrets, then consume them through:

- template values: `{{secrets.<name>}}`
- mapped runtime environment variables via `mapToEnv`
- Windows host logon credentials via command/run-step `passwordSecret`, a named secret reference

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
and does not put it in command arguments or config/run-manifest output. Existing inherited
environment variables are not sanitized: an env-backed password source remains in that
environment. Choose a non-env provider if the child must not inherit the password source.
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

Rexo resolves each secret item using the first matching branch below.

### 1. Inline provider or provider reference

If `secrets.items.<name>.provider` or `secrets.items.<name>.providerRef` is set, Rexo resolves that route first.
If the provider fails, it only falls back to environment lookup when `fallbackToEnvironment` is enabled.

### 2. Provider chain

If no inline provider is set, Rexo evaluates these chains in order:

1. `secrets.items.<name>.providerChain`
2. `secrets.defaults.providerChain`
3. `secrets.defaults.provider`

If a provider chain is configured, Rexo evaluates candidates in order and skips candidates whose `runtime` does not match the current process:

- `local` matches non-CI execution
- `ci` matches any detected CI
- a CI provider name such as `github-actions`, `azure-devops`, `gitlab-ci`, or `bitbucket-pipelines` matches that runtime only

Routes can also override `selector` and `env`, so the same secret item name can keep one logical identity while pointing at different backing names in different runtimes or providers.

The built-in `github-actions`, `azure-devops`, and `gitlab-ci` secret providers are env-backed aliases: they resolve from the current job environment, which lets you keep CI-specific selection explicit without introducing provider API calls into the runtime.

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

When no provider succeeds, Rexo falls back to `env` by default.
Set `fallbackToEnvironment: false` to disable that fallback.

If an environment value begins with `op://`, Rexo treats it as a 1Password selector and resolves it through the 1Password provider automatically.
That lets you keep the item configured as `env` while storing a 1Password reference in the environment on developer machines.

Set `stopOnFirstError: true` when you want the first provider failure to stop resolution instead of falling through to the next candidate.

Both `fallbackToEnvironment` and `stopOnFirstError` can be set at `secrets.defaults` or on an individual secret item. Item values override defaults.

## Secret collections

Collections retrieve multiple named secrets through an existing provider. Members share the same logical namespace as `secrets.items`; they do not require collection-name prefixes in templates or environment mappings.

```yaml
secrets:
  collections:
    application:
      provider: 1password
      selector: "<environment-id>"
      mapToEnv: true
```

Choose one of `provider`, `providerRef`, or `providerChain`. If none is set, Rexo uses the applicable `secrets.defaults.providerChain`, then `secrets.defaults.provider`, and finally `env`. Collection routes inherit provider selection and runtime applicability from the default chain, but do not inherit its individual-secret selectors; set a collection-appropriate `selector` when the selected provider requires one.

Collection exposure is opt-in. `mapToEnv: true` maps every imported member to its same-name runtime variable. `exposeInTemplates: true` makes the member available as `{{secrets.NAME}}`. Neither setting enables the other.

Environment collections require a prefix or explicit include list, preventing accidental import of the entire process environment:

```yaml
secrets:
  collections:
    application:
      prefix: APP_
      stripPrefix: true
      mapToEnv: true
    publishing:
      include: [NUGET_API_KEY, DOCKER_LOGIN_USERNAME, DOCKER_LOGIN_PASSWORD]
      mapToEnv: true
```

Use `exclude` to remove names and `stripPrefix: true` to remove a matching prefix after filtering. A route-level `stripPrefix` overrides the collection setting, including when set to `false`. Includes are intersected with the prefix and exclusions; every selected include must exist in a complete candidate. Omit an unused filter; explicitly empty `include` or `exclude` lists are invalid, as are duplicate filter entries. Prefixes and filter entries must be non-empty and contain no control characters. Source names use provider-appropriate comparison, while transformed logical names share the case-insensitive Rexo namespace.

Collections follow `secrets.defaults.required`, defaulting to `true`; set `required: false` for an optional source. Command `requiredSecrets` names participate in candidate completeness when the collection filters could supply them. If a candidate is incomplete, Rexo tries the next applicable route and never merges values from different candidates. Optional collections are discovered when a required consumer requests a logical member.

Explicit `secrets.items.<name>` entries take precedence over collection members, but do not satisfy a collection's own include requirements. Selected execution-environment collections override repository collections; same-priority collections cannot provide the same logical name. Runtime mapping collisions involving a collection fail rather than silently replacing another value. Candidate values and mappings are published only after the complete candidate passes filtering, required-member and collision checks.

### Provider chains

Collections use the same runtime-aware provider routes as individual secrets:

```yaml
secrets:
  collections:
    publishing:
      providerChain:
        - provider: 1password
          selector: "<publishing-environment-id>"
          runtime: local
        - provider: env
          runtime: ci
      include: [NUGET_API_KEY, DOCKER_LOGIN_USERNAME, DOCKER_LOGIN_PASSWORD]
      mapToEnv: true
```

Fallback is collection-level and atomic: Rexo filters, transforms, dereferences supported environment-backed `op://` values, and validates membership before accepting a candidate. An incomplete candidate is discarded rather than combined with another provider. Cancellation, invalid configuration, unsupported capabilities, and unsafe mappings do not trigger fallback. A collection never implicitly falls back to unrelated ambient environment variables.

### Environment-backed providers

`env`, `github-actions`, `azure-devops`, `gitlab-ci`, and `gitlab` env mode implement environment-backed collection resolution. Resolution uses process environment values first, then non-empty file-backed environment values. `prefix` or `include` is mandatory for these providers.

### 1Password Developer Environments

1Password collection resolution requires 1Password CLI 2.43.0 or later and uses:

```text
op environment secret list <environment-id-or-name> --reveal --format=json
```

Environment IDs are recommended because names are not unique. Rexo inherits the CLI's ambient authentication and can pass `auth.serviceAccountToken` as `OP_SERVICE_ACCOUNT_TOKEN`. Native local authenticated retrieval was live-verified on 15 December 2026 with 1Password CLI 2.43.0 against a dedicated synthetic Developer Environment. The observed array-of-objects response matches Rexo's existing parser contract with string `name` and `value` fields and a boolean `concealed` field; concealed synthetic values were imported and mapped into a native child process successfully. Service-account and Connect authentication, non-concealed values, actual multiline values, actual leading/trailing whitespace, and direct template rendering remain separately unverified. The [command reference](https://www.1password.dev/cli/reference/management-commands/environment#environment-secret-list) lists this command as available from 2.42.0 and documents the returned name, value, and concealed status; the [Environment management guide](https://www.1password.dev/cli/manage-environments) recommends CLI 2.43.0 or later, so Rexo uses the more conservative minimum.

Maintainers can verify the parser with a dedicated test Environment and synthetic values:

1. Run `op --version` and update to a supported stable CLI 2.43.0 or newer if necessary.
2. Create a dedicated non-production test Environment with `API_KEY` set to `synthetic-api-key-123`, `MULTILINE` set to `line-one\nline-two`, and `WHITESPACE` set to `  synthetic value  `. Mark at least one test value concealed.
3. Run `op environment secret list <environment-id> --reveal --format=json`. Confirm the actual JSON structure contains each member name and revealed value, preserves whitespace and newlines, and reports concealed status. Live local-authenticated testing has confirmed the array-of-objects form with `name` and `value` for the 2.43.0 tested response; separately test other value formats and authentication modes rather than assuming additional coverage.
4. Save this complete minimal Rexo configuration as `.rexo/rexo.yaml`, replacing only `<environment-id>`:

```yaml
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
schemaVersion: "1.0"

secrets:
  providers:
    op:
      type: 1password
  collections:
    application:
      providerRef: op
      selector: "<environment-id>"
      mapToEnv: true
```

5. Run `rx secrets doctor` for active provider/authentication diagnostics, then `rx secrets preflight` for execution readiness.
6. In a temporary test command, compare the imported values byte-for-byte; never use production values or paste real output into logs or review comments.
7. Record the CLI version, exact output shape, concealed-value behavior, and authentication mode tested. Repeat separately for service-account or Connect mode before documenting either mode as supported.

Do not treat existing `op read` service-account or Connect support as evidence that Developer Environments support those authentication modes.

```yaml
secrets:
  providers:
    op:
      type: 1password
      auth:
        serviceAccountTokenEnv: OP_SERVICE_ACCOUNT_TOKEN
  collections:
    application:
      providerRef: op
      selector: "<environment-id>"
      mapToEnv: true
```

The CLI is captured privately, every member is masked, and provider output is never printed.

### Exec collections

The `exec` provider can return a flat JSON object of string members:

```jsonc
{
  "secrets": {
    "collections": {
      "application": {
        "provider": "exec",
        "selector": "secret/my-application",
        "settings": {
          "command": "vault",
          "args": ["kv", "get", "-format=json", "{selector}"],
          "valuePath": "data.data"
        },
        "mapToEnv": true
      }
    }
  }
}
```

Nested JSON is supported through `valuePath`. Root objects and selected nested objects must contain only string-valued, uniquely named members. Invalid JSON, non-string values, duplicate names, non-zero exits and malformed paths fail closed.

If you want one secret name to use 1Password locally and env in CI, prefer a runtime-aware provider chain rather than a single global 1Password default.

## Required and optional behavior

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
- Never prints secret values.
- Returns non-zero when structural configuration is invalid or required secrets are unresolved.

Common 1Password failures the diagnostics can help surface:

- `op` CLI not installed or not on `PATH`
- CLI not signed in locally
- missing service account or Connect auth environment
- bad selector path such as an invalid `op://...` reference
