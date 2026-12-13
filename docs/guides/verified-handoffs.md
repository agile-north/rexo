# Verified artifact handoffs

Use a verified handoff when the exact outputs of a successful unpublished release must be checked before publication, without rebuilding them. This is separate from ordinary build/tag/push and from environment promotion.

## Choose a supported provider

See the [provider capability matrix](../artifacts/README.md#provider-capabilities). NuGet and generic file packaging support verified publication. Docker supports verification of a local OCI archive only; neither ordinary nor verified push is permitted for archive mode. Other providers do not currently implement handoff capabilities.

## Configure the workflow

The following command definitions are an overlay for an existing repository configured with `embedded:standard` and a supported artifact provider. Configure fresh output paths and an unpublished release. Inspect the actual `release` command: a repository override might publish automatically.

```yaml
commands:
  prepare:
    description: Build and seal an unpublished release
    steps:
      - uses: builtin:resolve-version
      - id: completed-release
        command: release
        with:
          captureRunManifest: "true"
      - uses: builtin:seal-artifact-handoff
        with:
          fromStep: completed-release
          runManifest: artifacts/release-manifest.json
          path: artifacts/handoff.json
      - uses: builtin:verify-artifact-handoff
        with:
          path: artifacts/handoff.json
  verify handoff:
    description: Verify the original release outputs
    steps:
      - uses: builtin:resolve-version
      - uses: builtin:verify-artifact-handoff
        with:
          path: artifacts/handoff.json
  publish handoff:
    description: Publish only verified release outputs
    options:
      confirm:
        type: bool
        default: false
        description: Explicit publication confirmation
    steps:
      - uses: builtin:resolve-version
      - uses: builtin:push-artifact-handoff
        with:
          path: artifacts/handoff.json
          confirm: "{{options.confirm}}"
```

Each entry point resolves the version before sealing or verification; the runtime requires a resolved version matching the captured release. `prepare` captures the completed nested release's manifest and verifies its inventory. It must succeed in a non-dry-run invocation before the receipt is used. Retain the manifest, receipt and exact output files; protect their storage from untrusted changes. Use consistent repository-relative paths.

```bash
rx prepare
rx verify handoff
rx publish handoff --confirm
```

This example uses the default artifact group. For a named group or all groups, declare the group-selection options on each entry point, forward them to the delegated release, and use the same selection throughout. See [artifact groups](../builtins/artifacts.md#artifact-groups).

The final command is for providers supporting verified publication only. Test against a controlled destination first; ordinary push policies, credential requirements and publication gates still apply. A dry-run verifies evidence and simulates publication, not arbitrary shell steps in custom commands.

## Integrity requirements

The runtime compares the current repository commit, version, effective configuration hash, policy-lock hash, selected artifact group, complete build inventory and applicable CI run identity with the evidence. The version result must include the matching commit SHA. Use a provider/configuration that supplies it; do not assume a fixed or environment-only version is sufficient. Transfer artifacts and evidence only within the supported identity boundary; do not consume an untrusted PR receipt in a privileged release.

Do not rebuild, replace, rediscover or rename outputs after sealing. Missing or changed files, unsupported providers and incompatible identities fail closed. A receipt is local integrity evidence, not a signature, SBOM, remote registry digest or deployment record. Use external signing, registry immutability and CI trust controls when required.

See the [builtin contract](../builtins/artifacts.md#verified-artifact-handoff) for inputs and constraints, [provider implementation guide](../artifacts/verified-handoff-providers.md) for extension responsibilities, and [output contract](../configuration/output-contract.md) for run evidence.
