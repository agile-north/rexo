# Template Variables and Filters

Use dynamic variables and filters in `run` step commands.

Secret selectors use a deliberately restricted, strict subset of this syntax; see
[dynamic secret selectors](secrets.md#dynamic-secret-selectors).

Containerized run-step fields also support the same template sources, including
`container.image`, `container.dockerfile`, `container.context`, `container.workingDirectory`,
`container.entrypoint`, `container.env.*`, and `container.build.args.*`.

---

## Template Variable Source

Environment variable source behavior:

- Rexo resolves environment values from process environment first.
- If a value is not present in process env, Rexo falls back to repository env files:
  - `.rexo/.env` (higher file precedence)
  - `.env` (root)
- This applies to template `{{env.<VAR>}}` lookups and provider environment-driven behavior.
- `runtime.environment.loadFiles: false` disables the file fallback. Template lookups
  still see Rexo's process environment even when run-step inheritance is disabled;
  see [runtime environment controls](runtime.md#runtimeenvironment).
- Run-step overlays use a different precedence order: enabled dotenv values can
  override ambient values in the child process. Do not assume `{{env.VAR}}`
  and the executing shell's `VAR` have the same value. Prefer mapped secrets
  over interpolating credentials into command text.

---

## Available Variables

Available in any `run` step string:

| Path | Source |
| --- | --- |
| `{{args.<name>}}` | Positional/named args from CLI |
| `{{options.<name>}}` | Option flags from CLI |
| `{{env.<VAR>}}` | Environment variables |
| `{{repo.<field>}}` | Repository/runtime metadata (root, branch, commitSha, shortSha, remoteUrl) |
| `{{git.<field>}}` | Git metadata (branch, commitSha, shortSha, remoteUrl, isCleanWorkingTree) |
| `{{ci.<field>}}` | CI metadata (isCi, provider, buildId, runNumber, workflowName, actor, tag, buildUrl, isPullRequest) |
| `{{outputs.<path>}}` | Resolved output paths from `outputs` config |
| `{{settings.<path>}}` | Resolved `settings` values |
| `{{vars.<path>}}` | Resolved `vars` values |
| `{{secrets.<name>}}` | Resolved secret values for template-exposed individual items and [collection members](secret-collections.md#consume-collection-members) |
| `{{environment.name}}` | Selected environment name |
| `{{environment.sourceBranch}}` | Normalized source branch used for automatic selection, when available |
| `{{environment.selectionSource}}` | Selection source: `cli`, `environment-variable`, `branch`, or `unresolved` |
| `{{environment.branchSource}}` | Source of branch metadata, such as `github-actions` or `local-git` |
| `{{environment.matchedPattern}}` | Branch pattern that selected the environment, when applicable |
| `{{environment.isExplicit}}` | Whether the environment was explicitly selected |
| `{{environment.isResolved}}` | Whether an environment was selected |
| `{{version.<field>}}` | Resolved version after `builtin:resolve-version` |
| `{{steps.<id>.outputs.<key>}}` | Raw output from a completed step |
| `{{steps.<id>.success}}` | Step success (`true`/`false`) |
| `{{steps.<id>.exitCode}}` | Step exit code |
| `{{push.<field>}}` | Aggregated push summary derived from step outputs |

`repo.branch`, `repo.commitSha`, `repo.shortSha`, and `repo.remoteUrl` remain available for compatibility. Prefer `git.*` for new templates.

The existing `ci.*` namespace also represents explicitly selected [AWX and standalone Ansible contexts](../integrations/ansible.md#optional-metadata-contract). AWX has `ci.isCi: true`; standalone Ansible has `ci.isCi: false` when no existing CI context takes precedence. `ci.provider` can therefore be populated even when `ci.isCi` is false. Optional job metadata may be absent; Git fields still describe the actual repository.

Dry-run is exposed through the options bag as `{{options.dry-run}}`, so commands and
steps can branch on it directly in `run` strings and `when` expressions.

### `version.*` fields

When version is resolved, these fields are available:

- `semver`
- `major`, `minor`, `patch`
- `prerelease`
- `preReleaseTag`
- `preReleaseLabel`
- `preReleaseNumber`
- `preReleaseLabelWithDash`
- `preReleaseTagWithDash`
- `commitSha`, `shortSha`
- `isPrerelease`, `isStable`

### `push.*` fields

The push summary is derived from `__artifacts` and `__pushDecisions` emitted by push-related builtins/commands.

- `hasData` (`true`/`false`)
- `anyPushed` (`true`/`false`)
- `pushedCount`
- `allPushed` (`true`/`false`; nonempty publication set, every selected artifact published)
- `artifactCount`
- `decisionCount`
- `allowedCount`
- `deniedCount`
- `anyBlocked` (`true`/`false`)
- `blockReasons` (distinct denied reasons joined with ` | `)

Publication summaries count distinct artifact type/name identities, not repeated build/nested-step
entries or tags. Dry runs do not count as publication. For equivalent CI variables and workflow
gates, see [CI/CD Emission Reference](ci-output-emission.md).

### `git.*` fields

- `branch`
- `commitSha`
- `shortSha`
- `remoteUrl`
- `isCleanWorkingTree` (`true`/`false`)

---

## Filters

Pipe syntax: `{{value | slug}}`, `{{value | upper}}`, `{{value | lower}}`,
`{{value | default(fallback)}}`, `{{value | coalesce(a, b, 'fallback')}}`

Coalescing operator syntax: `{{args.tag ?? vars.release.tag ?? 'dev'}}`

Supported filters:

- `slug` — Convert to slug format (lowercase, hyphens)
- `upper` — Convert to uppercase
- `lower` — Convert to lowercase
- `default(fallback)` — Use fallback value if variable is empty, whitespace-only, or missing
- `coalesce(a, b, c)` — Return the first non-empty value from the current value, then each fallback candidate in order. Whitespace-only values count as empty.
- `abspath` — Resolve a repo-relative path to an absolute path rooted at the current repository.
- `prefix(text)` — Prepend text if value is non-empty
- `suffix(text)` — Append text if value is non-empty
- `trim` — Remove leading/trailing whitespace
- `replace(pattern, replacement)` — Literal string replace.
- `replacePattern(regex, replacement)` — Regex replace. The regex must be a regex literal like `/foo(\d+)/`, and the replacement may use capture groups such as `$1`.

Chain filters with pipes:

```text
{{args.dir | suffix('/dotnet-build.sarif') | abspath | prefix('/p:ErrorLog=') | suffix('%2Cversion=2.1')}}
```

Coalescing examples:

```text
{{args.version | coalesce(vars.release.version, env.RELEASE_VERSION, '0.1.0-dev')}}
{{args.dir | coalesce(outputs.analysis.reports, 'artifacts/analysis') | suffix('/report.sarif')}}
{{args.tag ?? vars.release.tag ?? env.RELEASE_TAG ?? 'dev'}}
```

Regex replace example:

```text
{{args.branch | replacePattern(/feature\/(.*)/, '$1')}}
```

---

## Equality Expressions

Supported whole-expression comparisons:

- `==` (equality)
- `!=` (inequality)

Examples:

```text
{{version.major == '1'}}        // true if major version is 1
{{options.ci != ''}}             // true if ci option is set
```

Boolean literal support:

```text
{{options.confirm == true}}      // true if confirm option is true
{{options.dry-run == true}}      // true if dry-run is enabled for the invocation
```

When a variable is missing/undefined:

- `{{missing.var == 'value'}}` → `false`
- `{{missing.var != 'value'}}` → `true`

This design enables policy-layer branching with missing vars defaulting gracefully.

## Logical Operators

Conditions can be combined with `&&`, `||`, unary `!` and parentheses. Each operand is a path,
a comparison, or a quoted literal; truthiness treats empty, `false`, `0` and `no` as false.
The result renders as `true` or `false`.

```text
{{vars.dotnet.analyze.sarif.enabled && outputs.analysis.sarif != ''}}
{{!options.dry-run && (options.force || steps.tag-exists.outputs.tagExists != 'TAG_EXISTS')}}
{{!(vars.dotnet.test.coverage.enabled)}}
```

Operators inside quoted literals are ignored (`{{options.a == 'a&&b'}}`).

## `??` vs `default(...)` precedence

`??` is evaluated before filters, so in `{{a ?? b | prefix(' ')}}` the filter applies only to `b`.
To apply a filter to the coalesced result, use `default` (or `coalesce`) instead, which accepts
several fallbacks resolved as paths or literals:

```text
{{vars.legacyKey | default(vars.newKey, '2.1') | prefix(' -p:Version=')}}
```

---

## Common Patterns

### Conditional step execution

```json
{
  "id": "push",
  "uses": "builtin:push-artifacts",
  "when": "{{options.push}}",
  "with": {
    "confirm": "{{options.push}}"
  }
}
```

### Push-aware branching

```json
{
  "id": "notify-push-blocks",
  "run": "echo Push blocked: {{push.blockReasons}}",
  "when": "{{push.anyBlocked}}"
}
```

### Build arg composition

```json
{
  "run": "dotnet build {{args.target | prefix('--target ')}} {{options.extraArgs}}"
}
```

Both args map gracefully when missing (returns empty string).
