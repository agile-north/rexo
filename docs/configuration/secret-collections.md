# Secret collections

Use `secrets.collections` to import multiple named secrets with one provider operation and one configuration entry. Collections are useful for application configuration, publishing credentials and deployment environments. Use [individual secrets](secrets.md) when each value needs its own selector, provider, mapping alias or cache policy.

Both mechanisms can coexist. Collection members are registered in the existing flat logical secret namespace: a collection named `application` containing `API_KEY` exposes the logical name `API_KEY`, not `application.API_KEY`. Exposure to templates and runtime environment variables is independently opt-in.

## Quickstart: import application environment variables

In a Git repository, save the following as `.rexo/rexo.yaml` (or merge the relevant sections into an existing configuration).

```yaml
$schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
schemaVersion: "1.0"
name: secret-collections-demo
secrets:
  collections:
    application:
      provider: env
      prefix: REXO_DEMO_SOURCE_
      stripPrefix: true
      mapToEnv: true
commands:
  check-application:
    requiredSecrets: [APP_API_KEY]
    steps:
      - run: pwsh -NoProfile -File verify.ps1
```

Create `verify.ps1` at the repository root. This example uses PowerShell 7 (install `pwsh` first); the script reports success without printing the value.

```powershell
if ($env:APP_API_KEY -cne 'synthetic-demo-value') {
    throw 'Application secret is missing or does not match the test value.'
}
Write-Host 'Application secret verified.'
```

From PowerShell in the repository root:

```powershell
$env:REXO_DEMO_SOURCE_APP_API_KEY = 'synthetic-demo-value'
rx secrets doctor
rx secrets preflight
rx check-application
Remove-Item Env:REXO_DEMO_SOURCE_APP_API_KEY
```

The source name `REXO_DEMO_SOURCE_APP_API_KEY` becomes `APP_API_KEY` after prefix removal. Only the logical name is used by the command. This is a synthetic example; do not commit credentials to repository configuration.

For existing 1Password users, the same command and script can consume a Developer Environment containing `APP_API_KEY` instead. Change only the collection provider and selector (remove the source prefix and prefix stripping).

## Configuration reference

Collections can be declared under repository or policy `secrets.collections`, or in `environments.<name>.secrets.collections`. YAML and JSON use the same schema. A collection name identifies the configuration and diagnostic origin, not a namespace for its members.

| Property | Type | Default | Purpose |
| --- | --- | --- | --- |
| `provider` | string | Inherited provider selection | Inline provider type. |
| `providerRef` | string | Unset | Reference to `secrets.providers.<name>`; reuse named provider settings and authentication. |
| `providerChain` | array of routes | Inherited default chain, if any | Ordered runtime-aware candidates. |
| `selector` | string | Unset | Provider-specific collection identifier; required for 1Password. |
| `prefix` | string | Unset | Select source names beginning with this prefix. |
| `stripPrefix` | boolean | `false` | Remove the matching prefix from selected logical names; requires a prefix. |
| `include` | array of strings | Unset | Select explicit source names; all effective included members must exist. |
| `exclude` | array of strings | Unset | Remove source names from the selection. |
| `required` | boolean | `secrets.defaults.required`, otherwise `true` | Require a successfully resolved, non-empty collection. |
| `mapToEnv` | boolean | `false` | Map imported values to same-name runtime environment variables. |
| `exposeInTemplates` | boolean | `false` | Make imported members available as `{{secrets.NAME}}`. |
| `stopOnFirstError` | boolean | `secrets.defaults.stopOnFirstError`, otherwise `false` | Stop after the first applicable candidate failure instead of trying another candidate. |
| `settings` | object | Unset | Shared collection settings; override named provider settings for explicit providers. |

Specify at most one of `provider`, `providerRef` and `providerChain`. If none is specified, Rexo uses the applicable `secrets.defaults.providerChain`, then `secrets.defaults.provider`, then `env`. The collection does not inherit individual-secret selectors from the default chain. Individual-secret `cache`, `mapToEnvs`, `env` and `fallbackToEnvironment` are not collection properties. Collection results are execution-scoped snapshots, not individual cache entries.

Each `providerChain` route requires exactly one of `provider` and `providerRef`. Routes support `selector`, `runtime`, `prefix`, `stripPrefix`, `include`, `exclude` and `settings` overrides. Runtime values are `any` (default), `local`, `ci`, `unknown`, `github-actions`, `azure-devops`, `gitlab-ci` and `bitbucket-pipelines`. Runtime selectors do not imply the existence of a matching secret provider. Settings merge from named provider to collection to route; route filters replace their collection counterparts, including an explicit `stripPrefix: false`.

## Provider capabilities

| Provider | Individual secrets | Collections | Collection source / requirements |
| --- | --- | --- | --- |
| `auto` (routing) | Yes | Yes | Selects an eligible runtime-backed provider; filter required. |
| `env` | Yes | Yes | Process and repository environment files; `prefix` or `include` required. |
| `1password` | Yes | Yes | Developer Environment ID or name; `op` CLI 2.43.0 or newer. |
| `exec` | Yes | Yes | Command returning a JSON object of strings; `settings.command` required. |
| `github-actions` | Yes | Yes | Variables explicitly provided to the process or environment files; filter required. |
| `azure-devops` | Yes | Yes | Variables explicitly provided to the process or environment files; filter required. |
| `gitlab-ci` | Yes | Yes | Variables explicitly provided to the process or environment files; filter required. |
| `gitlab` (env mode) | Yes | Yes | Same environment-backed behavior; filter required. |
| `gitlab` (variables API) | Yes | No | Use individual secrets or an explicit supported collection provider. |
| `gitlab` (vault mode) | Yes | No | Use individual secrets or an explicit supported collection provider. |

CI aliases do not enumerate a CI service's remote secret store. The workflow must explicitly expose the needed variables to the Rexo process. A provider that supports single-secret resolution does not necessarily support collection resolution.

### Automatic routing

Use the following fragment to inherit automatic selection for both items and collections:

```yaml
secrets:
  defaults:
    provider: auto
  collections:
    application:
      prefix: APP_
      stripPrefix: true
      mapToEnv: true
```

`auto` is opt-in; the unchanged default is `env`. It is a routing directive rather than
a provider definition, and must not be used as `secrets.providers.<name>.type`. It can
also appear on a collection or in an explicit or inherited provider chain. Each automatic
collection route needs an effective `prefix` or non-empty `include`; `exclude` alone is
not a sufficient import boundary.

| Runtime | Preferred provider |
| --- | --- |
| GitHub Actions | `github-actions` |
| Azure DevOps | `azure-devops` |
| GitLab CI | `gitlab-ci` |
| Local, Bitbucket Pipelines, other or unknown CI | `env` |

If the preferred provider is unavailable or cannot resolve collections, `auto` selects
`env`. The CI collection providers and `env` use the existing environment collection
implementation, including repository environment files; they are not remote store
discovery. Automatic routing never infers 1Password, GitLab API/Vault, or `exec`
configuration. Runtime identity is not authorization and does not select a deployment
environment. Environment-specific collections still require normal activation.

For example, this fragment tries a local Developer Environment before the automatic
route. It does not import any partial result from the first route:

```yaml
secrets:
  collections:
    application:
      providerChain:
        - provider: 1password
          selector: "<environment-id>"
          runtime: local
        - provider: auto
          prefix: APP_
          stripPrefix: true
          include: [APP_API_KEY, APP_DATABASE_PASSWORD]
      mapToEnv: true
```

Route-specific filters replace collection filters, including `stripPrefix: false`;
the automatic route uses those filters rather than any external collection selector.
For heterogeneous chains, configure external-provider authentication and settings on the
named provider or on that explicit route. Collection-level settings are shared with
explicit providers, but automatic routing does not forward unrelated external-provider
settings or authentication to its environment-backed provider. Automatic routes accept
`mode: env`; a route explicitly requesting GitLab API or Vault mode is invalid. If shared
settings are intended for an external provider in the chain, keep the automatic route
free of those settings.

Fallback remains atomic and `stopOnFirstError` applies to authored routes. Explicit
providers without collection support still fail validation. Command-required member
ownership, exclusions, and active-environment precedence follow the same rules as other
collection routes. For predictable atomic fallback, make both candidates independently
produce the same required logical members. An unrestricted external collection does not
guarantee equivalent membership to a filtered environment-backed fallback. For example,
this fragment imports `API_KEY` and `DATABASE_PASSWORD` from either candidate:

```yaml
secrets:
  collections:
    application:
      providerChain:
        - provider: 1password
          selector: "<environment-id>"
          runtime: local
          include:
            - API_KEY
            - DATABASE_PASSWORD

        - provider: auto
          prefix: APP_
          stripPrefix: true
          include:
            - APP_API_KEY
            - APP_DATABASE_PASSWORD

      mapToEnv: true
```

The 1Password route's members already have the logical names `API_KEY` and
`DATABASE_PASSWORD`; stripping `APP_` from the automatic route's source names produces
those same logical names.

Use `rx config explain secrets.collections.application` to inspect authored configuration,
and `rx secrets doctor` or `rx secrets preflight` for active resolution. Diagnostics show
the automatic route, runtime and preferred concrete provider; a successful result also
identifies its actual provider and source. If validation reports missing filters, add a
prefix or include list. If members are missing, check source names, exclusions and
runtime-specific exposure. Filters limit imported logical secrets; they do not sanitize
the ambient environment inherited by child processes.

## Provider examples

These are configuration fragments to merge into a valid repository or policy file; only the quickstart above is a complete repository configuration.

### Environment-backed providers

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

This example assumes the default provider is `env`. If you change the global provider default, specify `provider: env` explicitly. Process values take precedence over non-empty file-backed values (see [template environment sources](templates.md#template-variable-source)). Prefix or include is mandatory for environment-backed providers; importing the entire ambient process environment as a collection is not supported.

A selected environment-backed value beginning with `op://` is resolved through the existing implicit 1Password single-secret mechanism; a non-environment provider's returned string is not recursively interpreted as an `op://` reference.

### 1Password Developer Environments

1. Install 1Password CLI 2.43.0 or later and verify with `op --version`.
2. Sign in using a supported local CLI session (for desktop integration, enable CLI integration and unlock the app).
3. Create or select a Developer Environment that contains the desired named variables. Use a dedicated synthetic Environment for testing.
4. Configure the collection using the Environment ID (recommended because names may not be unique).

```yaml
secrets:
  collections:
    application:
      provider: 1password
      selector: "<environment-id>"
      mapToEnv: true
```

Use `rx secrets doctor` and `rx secrets preflight` to diagnose resolution without printing values. Rexo invokes:

```text
op environment secret list <environment-id-or-name> --reveal --format=json
```

This is different from individual `op read` selectors. A named provider can supply settings (including an alternative `command` executable) and authentication; Rexo inherits ambient CLI authentication. Do not assume that authentication modes supported for individual `op read` operations also work for Developer Environments. Local authenticated retrieval of concealed values was live-verified with CLI 2.43.0 on 15 December 2026. Service account, Connect, non-concealed values, actual multiline and surrounding whitespace values, and direct template rendering were not part of that live verification. See [maintainer verification](#maintainer-verification-of-1password) for the reproducible test and upstream references.

### Exec

Use a trusted executable that returns a flat JSON object of string-valued members. For a nested response, `valuePath` selects the object.

```yaml
secrets:
  collections:
    application:
      provider: exec
      selector: secret/my-application
      settings:
        command: vault
        args: [kv, get, "-format=json", "{selector}"]
        valuePath: data.data
      mapToEnv: true
```

This example assumes the Vault CLI is installed and authenticated and that the selected KV response contains only string values. `args` (or `arguments`, not both) supports `{selector}` and `{name}` substitution; `appendSelector` defaults to true and appends a non-empty selector if it is not already referenced. Set it to false when the executable does not accept that argument. Collection output is always JSON, unlike individual exec resolution which supports raw values. Non-string members, duplicate names, malformed paths and invalid JSON fail closed. Never write secrets or debug output to stdout in addition to the expected JSON.

### CI and local provider chains

Use one logical collection for local development and CI without duplicating consumers:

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

For GitHub Actions, explicitly map the repository or environment secrets into the step that runs Rexo (workflow fragment; install Rexo and configure the command first):

```yaml
- name: Run configured publish command
  env:
    NUGET_API_KEY: ${{ secrets.NUGET_API_KEY }}
    DOCKER_LOGIN_USERNAME: ${{ secrets.DOCKER_LOGIN_USERNAME }}
    DOCKER_LOGIN_PASSWORD: ${{ secrets.DOCKER_LOGIN_PASSWORD }}
  run: rx publish
```

For Azure Pipelines and GitLab CI, likewise expose the selected variables to the process. The `env` route above works across CI providers. Do not pass secret values as command-line arguments.

## Filtering and logical names

Rexo applies source-name filters before transforming names:

1. Select source names matching `prefix`, if present.
2. Intersect with `include`, if present.
3. Remove names in `exclude`.
4. Remove the prefix when `stripPrefix: true`.
5. Validate the resulting names and values; reject duplicates and unsafe mappings.

For example, `prefix: APP_`, `include: [APP_API_KEY, APP_DATABASE_PASSWORD, APP_UNUSED]`, `exclude: [APP_UNUSED]` and `stripPrefix: true` require the source members `APP_API_KEY` and `APP_DATABASE_PASSWORD` and import `API_KEY` and `DATABASE_PASSWORD`.

Filters are literal names or prefixes, not glob patterns. Omit unused lists; empty lists, duplicates, blank names and control characters are invalid. Source matching is case-sensitive except for environment-backed sources on Windows. Logical names are case-insensitive across the entire Rexo secret namespace. Empty/whitespace-only selected values are rejected; valid values are not intentionally trimmed. A candidate with no usable members is incomplete.

For runtime mappings, use portable names beginning with a letter or underscore and containing only ASCII letters, digits and underscores. Template-exposed names cannot contain dots, braces or pipes. Rexo rejects reserved runtime mappings (including `REXO`/`REXO_*`, the configured CI output prefix and configured source-branch variable).

## Requiredness, fallback and precedence

A required collection is resolved in preflight; an optional collection may be activated by required consumers, runtime mapping, template exposure, active diagnostics or on-demand resolution. A required consumer still fails if its logical secret cannot be resolved. Every effective included member must be present for a candidate to be complete, even if the final logical member is overridden by an individual item.

Candidates are tried in declared order, skipping routes that do not match the current runtime. An incomplete candidate may fall back to the next applicable route unless `stopOnFirstError` is enabled. Rexo never merges members from multiple candidates of the same collection. Invalid configuration, unsupported capabilities, unsafe mappings and cancellation are not recoverable fallback cases. There is no implicit ambient environment fallback for collections; declare the appropriate env route.

Command-required members participate in candidate completeness when ownership is established. Explicit inclusion and unstripped prefix rules establish claims; prefix-stripped collections can be potential owners. Applicable routes and exclusions are considered in the active collection scope. A uniquely established owner, or a sole potential owner when no known owner exists, must satisfy its outstanding command-required members. Independent or ambiguous collections can collectively satisfy required names through discovery; final logical registry validation is authoritative. An unrestricted remote collection does not automatically own every required name. Use explicit includes for predictable completeness.

Logical registry precedence, highest first:

1. Explicit `secrets.items` definitions.
2. Active selected execution-environment collections.
3. Repository/policy collections.

A same-name environment collection replaces the repository collection definition. Same-priority collections cannot supply the same logical member; different collection names do not isolate their members. Runtime mapping collisions involving a collection fail instead of silently overwriting another mapping. Late discovery cannot replace an already-published repository member with an environment value; declare required names before execution so precedence is settled.

## Consume collection members

Consumers refer to the logical member name, just like individual secrets.

| Consumer | Configuration |
| --- | --- |
| Command preflight | `requiredSecrets: [API_KEY]` |
| Native or container-wrapped run step | `mapToEnv: true`; read `API_KEY` from the runtime environment. |
| Template | `exposeInTemplates: true`; refer to `{{secrets.API_KEY}}` in supported template fields. |
| Artifact authentication | `mapToEnv: true`; use the provider's existing env-backed authentication setting, e.g. `apiKeyEnv: NUGET_API_KEY` for NuGet. |
| Container secret file | Refer to a logical member via `container.mounts[].secret`; see [container secret mounts](containerized-run.md). |

Neither exposure option enables the other. Prefer runtime variables or secret mounts rather than interpolating credentials into shell commands, where they may be visible to child processes or process listings. A hidden logical member can be used by a supported named-secret consumer without exposing it to templates or mapping it into the environment.

Example NuGet artifact authentication (fragment):

```yaml
secrets:
  collections:
    publishing:
      provider: env
      include: [NUGET_API_KEY]
      mapToEnv: true
artifacts:
  - type: nuget
    name: My.Package
    settings:
      project: src/My.Package/My.Package.csproj
      target:
        source: https://api.nuget.org/v3/index.json
        apiKeyEnv: NUGET_API_KEY
```

See [artifact providers](../artifacts/README.md) for provider-specific authentication and [templates](templates.md) for supported expressions.

## Execution environments

Use the same logical names in each deployment environment. Example configuration fragment:

```yaml
environments:
  development:
    secrets:
      collections:
        application:
          provider: 1password
          selector: "<development-environment-id>"
          mapToEnv: true
  production:
    secrets:
      collections:
        application:
          provider: env
          prefix: PROD_
          stripPrefix: true
          mapToEnv: true
commands:
  deploy:
    usesEnvironment: true
    requiresEnvironment: true
    requiredSecrets: [API_KEY, DATABASE_PASSWORD]
    steps:
      - run: ./deploy.sh
```

Assumes `deploy.sh` exists and the chosen environment supplies the logical names. Invoke `rx --environment development deploy` or `rx --environment production deploy`. Only commands opting in with `usesEnvironment: true` activate execution-environment collections. Repository required collections still preflight normally. Environment selection is not authorization; enforce actual access with provider permissions. See [execution environments](environments.md#environment-specific-secret-collections).

## Security and diagnostics

Collection snapshots are held in memory for execution; they do not alter individual-secret caching. Rexo captures collection provider output privately and masks imported values. Masking is defense in depth, not a guarantee against disclosure by scripts, external tools or encoded/transformed values. Environment filters do not sanitize the ambient environment inherited by child processes. Limit provider permissions, avoid secret literals in configuration, and enable exposure only when needed.

```bash
rx check
rx config explain secrets.collections.application
rx secrets doctor
rx secrets preflight
```

`rx check` and passive config inspection do not resolve secret values. `rx secrets doctor` actively diagnoses configured secrets and applicable collections, including authentication; `rx secrets preflight` checks availability and readiness. These active commands may contact providers. Collection diagnostics include provider/ref, route, origin, scope, registration state, selected/imported/overridden counts and logical names, not values. Do not share real credentials or raw revealed provider responses.

| Symptom | Check |
| --- | --- |
| Provider unavailable or authentication failed | CLI installation and PATH, authenticated session, provider access and effective route. |
| Missing or invalid selector | Use a Developer Environment ID/name for 1Password collections, not an individual `op://` path. |
| Missing included or required member | Source names, case, prefix stripping, exclusions, current runtime and active environment; use logical names in `requiredSecrets`. |
| No usable members | Confirm that the source is non-empty and at least one member survives filtering. |
| Unsupported collection provider | Use a supported provider/mode from the capability table. |
| Duplicate logical name or reserved mapping | Change filters, source names or explicit mapping; collections do not create namespaces. |
| Member resolved but not accessible | Enable `mapToEnv` or `exposeInTemplates` for the intended consumer; check overrides and active scope. |
| Local works, CI fails | Confirm the CI route and explicitly supplied process variables; local 1Password authentication is not inherited by a CI runner. |
| Exec response rejected | Confirm exit status, valid JSON, `valuePath` and string-only unique member names. |

## Maintainer verification of 1Password

The [command reference](https://www.1password.dev/cli/reference/management-commands/environment#environment-secret-list) lists the command from 2.42.0; the [Environment management guide](https://www.1password.dev/cli/manage-environments) recommends 2.43.0 or later. Rexo uses the conservative 2.43.0 minimum.

To repeat the authenticated test, use a dedicated non-production Environment with synthetic values, not production credentials. Set `APP_API_KEY` to `synthetic-demo-value` and mark it concealed. Run `op --version` and the native list command above to inspect only that synthetic response. Replace the quickstart collection with the 1Password fragment, run doctor, preflight and the verification command. Compare exact returned strings inside the child process without printing values.

The maintainer's Windows/PowerShell live test on 15 December 2026 confirmed the array-of-objects JSON response (string `name`, string `value`, boolean `concealed`), five concealed members, doctor/preflight and exact runtime comparisons including an embedded quote. The observed synthetic response is covered by the parser regression test. Actual newline and surrounding-space values were not present in the upstream response; parser-level tests cover those formats, not live upstream compatibility. To extend live coverage, enter actual newlines/spaces and confirm they exist in the direct synthetic CLI response before comparing child-process values. Test other authentication modes separately. Record CLI version, response shape, value formats and auth mode; never record real credentials.

