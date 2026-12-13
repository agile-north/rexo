# Docker Artifact Provider (`type: "docker"`)

## What this page covers

This page documents Docker-specific artifact settings. For the common repository configuration, see the [configuration reference](../configuration/README.md). The [repository schema](../../rexo.schema.json) defines valid setting names and types.

## Lifecycle mapping

- Build: `docker build` / `docker buildx build`
- Tag: provider tag policy based on resolved version and branch classification
- Push: `docker push` with push-policy gates

## Settings reference

All paths below are relative to `artifacts[].settings`. The artifact's top-level `type` must be `docker`; optional `name` identifies the artifact and `group` selects its lifecycle lane.

### Build and image settings

| Setting | Behavior / default |
| --- | --- |
| `image` | Explicit image repository; when omitted, target/CI inference can supply a name. |
| `target.registry`, `target.repository` | Registry host and repository path; legacy flat `registry`, `repository` also supported. |
| `dockerfile` | Dockerfile path, default `Dockerfile`; `file` is a compatibility alias. |
| `context` | Build context, default `.`. |
| `runner` | `build` (default), `buildx` or `auto`. |
| `platform` | Platform passed to Docker. |
| `buildTarget` | Target Dockerfile stage. |
| `buildOutput` | Output option string or list passed through to Docker. |
| `buildArgs` | String, key/value object or list; values are rendered before being passed as build arguments. |
| `secrets.<id>` | Build secret source: exactly one of `env` (variable name) or `file` (source path). |
| `stages.<name>` | Named build requests with optional `target`, `output` (string/list), `runner`, `platform`. |
| `stageFallback` | Final full build after configured stages, default `true`. |
| `ociArchive` | Fresh repository-relative archive path, requires buildx; see [local OCI handoff](#local-oci-handoff). |

Use BuildKit secret mounts for secret inputs; never put credentials in Docker build arguments or image tags. The normal provider can use environment overrides such as `DOCKERFILE_PATH`, `DOCKER_CONTEXT`, `DOCKER_RUNNER`, `DOCKER_PLATFORM` and `DOCKER_BUILD_TARGET` before the corresponding settings.

### Tagging and classification

| Setting | Behavior |
| --- | --- |
| `tags` | Explicit strategy name or array: `full` / `semver`, `majorMinor` (also `majorminor` / `major-minor`), `major`, `branch`, `sha`, `latest-on-main`. |
| `latest` | Compatibility switch for an additional latest tag (default false). |
| `build.public` | Explicit classification override; legacy `publicBuild` also supported. |
| `classification.publicBranches`, `classification.nonPublicBranches` | Branch patterns used when no explicit classification is provided. Public matches are evaluated first. |
| `classification.publicBranchesShortcut`, `classification.nonPublicBranchesShortcut` | Delimited pattern shortcuts. Flat `publicBranches`, `nonPublicBranches` and their shortcuts are legacy alternatives. |
| `tagPolicy.public`, `tagPolicy.nonPublic` | Tag strategy or list selected by classification when explicit tags are absent. Default strategies when none selected: full, majorMinor, major. |
| `nonPublicMode` | `full-only` restricts non-public default tagging to full version. |
| `aliases.branch`, `aliases.sanitizedBranch`, `aliases.sanitize` | Additional branch-derived aliases and sanitation controls. |
| `aliases.prefix`, `aliases.suffix`, `aliases.nonPublicPrefix` | Alias decoration. |
| `aliases.rules` | Ordered rules with `match`, `template` and optional `sanitize: sanitized`; first matching rule applies. Match supports wildcard or regex syntax; template supports branch tokens and regex captures. |

Classification is a tagging/push-policy input, not an authorization guarantee. Set push rules independently.

### Publication, login and cleanup

| Setting | Behavior / default |
| --- | --- |
| `push.enabled` | Enable provider push (default true); legacy `pushEnabled`. |
| `push.branches` | Allowed branch patterns; legacy `pushBranches`. |
| `push.branchesShortcut` | Delimited branch list alternative. |
| `push.denyNonPublicPush` | Deny non-public pushes (default false); legacy `denyNonPublicPush`. |
| `login.registry` | Override Docker login host; `loginRegistry` also supported. |
| `cleanup.local` | `true`, `false` or `auto` (default, cleanup in CI); legacy `cleanupLocal`. |

`DOCKER_PUSH_ENABLED`, `DOCKER_PUSH_BRANCHES`, `DOCKER_TAG_LATEST` and `DOCKER_CLEANUP_LOCAL` can override their respective settings. Global [runtime push policy](../configuration/runtime.md#runtimepush), confirmation and provider constraints still apply. Do not infer publication from a successful build or tag.

Example configuration fragment:

```yaml
artifacts:
  - type: docker
    name: api
    settings:
      image: ghcr.io/example/api
      dockerfile: Dockerfile
      context: .
      runner: buildx
      platform: linux/amd64
      buildArgs:
        CONFIGURATION: Release
      classification:
        publicBranches: [main]
        nonPublicBranches: ["feature/*"]
      tagPolicy:
        public: [full, majorMinor]
        nonPublic: [full, sha]
      push:
        branches: [main]
        denyNonPublicPush: true
      cleanup:
        local: auto
```

Use `rx plan --push` when the active policy provides it to inspect eligibility before publishing. See [runtime configuration](../configuration/runtime.md) and [artifact lifecycle builtins](../builtins/artifacts.md).

### Local OCI handoff

For a no-push candidate, configure an OCI archive:

```yaml
settings:
  runner: buildx
  image: example/app
  ociArchive: artifacts/app.oci.tar
```

The path must be a normalized, repository-relative path without symlinks, commas or
quotes, and must not already exist. Buildx must support the OCI exporter (for example,
a configured `docker-container` builder). This mode cannot be combined with
`buildOutput` or stages. Rexo exports an archive instead of creating local tags,
records its SHA-256 in the release manifest, and does not perform registry login.
Buildx may still access configured base images and build dependencies; use an
offline Dockerfile and builder when network access is prohibited.

`builtin:seal-artifact-handoff` binds the archive to the recorded build hash,
configuration, version and commit. `builtin:verify-artifact-handoff` accepts
`with.path` and verifies the handoff without publication. Rexo checks the OCI
layout, referenced manifests and blob hashes as well as the entire archive hash.
Transfer the archive and receipt together. This local file hash is **not** a
registry digest, signature or proof of a later published image. Run image tests
against the verified archive with tooling that supports OCI archive import; the
handoff itself does not load or execute containers. Some Docker image stores
reject OCI archives with `docker load`; use an OCI-capable runtime or image store.

Archive mode rejects both ordinary and verified publication before any configured
artifact is pushed. It cannot yet publish the verified image or guarantee
registry tag immutability. Existing non-archive Docker behavior is unchanged.

## Auth

Docker login resolution is shared by Docker and Docker Compose providers:

1. `DOCKER_LOGIN_USERNAME` + `DOCKER_LOGIN_PASSWORD` (or `DOCKER_AUTH_*` aliases)
2. `GITHUB_ACTOR` + `GITHUB_TOKEN` for `ghcr.io` when explicit creds are absent
3. `CI_REGISTRY_USER` + `CI_REGISTRY_PASSWORD` (or `CI_JOB_TOKEN`) for GitLab Container Registry targets when explicit creds are absent

Registry resolution:

- `DOCKER_LOGIN_REGISTRY`
- `DOCKER_AUTH_REGISTRY`
- provider login setting (`loginRegistry`)
- inferred from target image

CI inference toggle:

- `settings.ciInference` (or `settings.target.ciInference`) defaults to `true`
- set to `false` to disable CI-based target/auth inference for this artifact

If Rexo resolves a container registry target (`ghcr.io`, GitLab Container Registry, or `*.azurecr.io`) but no credentials are found, it continues and prints a warning before push.

For Azure DevOps + ACR specifically, keep Docker auth explicit (for example `DOCKER_LOGIN_USERNAME` / `DOCKER_LOGIN_PASSWORD`) or perform a prior `docker login` task in the pipeline. Rexo does not currently infer ACR credentials from `SYSTEM_ACCESSTOKEN`.

## CI-aware target defaults

### GitHub Actions + GHCR

When all of the following are true:

- no explicit image is configured
- no explicit repository is configured
- `GITHUB_ACTIONS=true`
- `GITHUB_REPOSITORY` is set

Rexo infers repository as:

- `ghcr.io/<owner>/<repo>/<artifact-name>`

If the artifact name already matches the repository leaf, Rexo does not repeat it. A single Docker artifact in a repo named `rexo` becomes `ghcr.io/<owner>/rexo`, not `ghcr.io/<owner>/rexo/rexo`.

If the artifact name is an empty string, Rexo treats it as an explicit opt-out and appends nothing. If the name is omitted or null, Rexo falls back to the repo root name first.

Example inferred image for artifact `api` in `agile-north/rexo`:

- `ghcr.io/agile-north/rexo/api`

### GitLab CI (cloud or self-hosted)

When running in GitLab CI with:

- `GITLAB_CI=true`
- `CI_REGISTRY` set
- `CI_PROJECT_PATH` set

and no explicit image/target repository is configured, Rexo infers image as:

- `<CI_REGISTRY>/<CI_PROJECT_PATH>/<artifact-name>`

If the artifact name already matches the project leaf, Rexo does not repeat it.

An empty string name also suppresses the appended leaf here.

This works for both GitLab SaaS and self-hosted registries because `CI_REGISTRY` is used directly.

## Example

```json
{
  "type": "docker",
  "name": "api",
  "settings": {
    "image": "ghcr.io/org/api",
    "dockerfile": "Dockerfile",
    "context": ".",
    "latest": true
  }
}
```

## Minimal CI examples

GitHub Actions with GHCR inferred repository:

```json
{
  "type": "docker",
  "name": "api",
  "settings": {
    "target": {
      "registry": "ghcr.io"
    }
  }
}
```

GitLab CI with fully implicit target from CI env vars:

```json
{
  "type": "docker",
  "name": "api"
}
```
