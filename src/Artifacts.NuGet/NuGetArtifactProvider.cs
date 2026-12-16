namespace Rexo.Artifacts.NuGet;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rexo.Artifacts;
using Rexo.Core.Abstractions;
using Rexo.Core.Environment;
using Rexo.Core.Models;

public sealed class NuGetArtifactProvider : IArtifactProvider, IPreparedArtifactPublisher
{
    public static void Register(ArtifactProviderRegistry registry) =>
        registry.Register("nuget", new NuGetArtifactProvider());

    private readonly Func<string, string, CancellationToken, Task<(int ExitCode, string Output)>> _runDotnetAsync;

    public NuGetArtifactProvider(
        Func<string, string, CancellationToken, Task<(int ExitCode, string Output)>>? runDotnetAsync = null)
    {
        _runDotnetAsync = runDotnetAsync ?? RunDotnetAsync;
    }

    public string Type => "nuget";

    public async Task<PreparedArtifact> PrepareAsync(
        ArtifactConfig artifact, ExecutionContext context, CancellationToken cancellationToken)
    {
        return await PreparedArtifactFiles.PrepareAsync(artifact,
            ResolvePreparedPaths(artifact, context), context.RepositoryRoot, cancellationToken);
    }

    private static async Task ValidatePreparedFilesAsync(
        ArtifactConfig artifact, PreparedArtifact prepared, ExecutionContext context, CancellationToken cancellationToken)
    {
        if (!PreparedArtifactFiles.MatchesPaths(prepared, artifact,
            ResolvePreparedPaths(artifact, context), context.RepositoryRoot))
        {
            throw new InvalidOperationException("Prepared NuGet outputs do not match the configured package and version.");
        }
        await PreparedArtifactFiles.ValidateAsync(prepared, context.RepositoryRoot, cancellationToken);
    }

    private static IReadOnlyList<string> ResolvePreparedPaths(ArtifactConfig artifact, ExecutionContext context)
    {
        var version = context.Version?.NuGetVersion ?? context.Version?.SemVer
            ?? throw new InvalidOperationException("Prepared NuGet publication requires a resolved version.");
        var output = GetSetting(artifact, "output") ?? "artifacts/packages";
        var paths = new List<string> { $"{output}/{artifact.Name}.{version}.nupkg" };
        if (IsTrue(GetSetting(artifact.Settings, "symbols.enabled")))
        {
            var symbols = ResolveSymbolPattern(artifact, output, version);
            if (symbols.Contains('*', StringComparison.Ordinal) || symbols.Contains('?', StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Prepared symbol publication requires an exact path, not a pattern.");
            }
            paths.Add(symbols);
        }
        return paths;
    }

    public Task ValidatePreparedAsync(
        ArtifactConfig artifact, PreparedArtifact prepared, ArtifactManifestEntry build,
        ExecutionContext context, CancellationToken cancellationToken) =>
        ValidatePreparedFilesAsync(artifact, prepared, context, cancellationToken);

    public async Task<ArtifactPushResult> PushPreparedAsync(
        ArtifactConfig artifact, PreparedArtifact prepared, ExecutionContext context, CancellationToken cancellationToken) =>
        await PushPreparedCoreAsync(artifact, prepared, context, verified: true, cancellationToken);

    private async Task<ArtifactPushResult> PushPreparedCoreAsync(
        ArtifactConfig artifact, PreparedArtifact prepared, ExecutionContext context, bool verified, CancellationToken cancellationToken)
    {
        await ValidatePreparedFilesAsync(artifact, prepared, context, cancellationToken);
        var output = GetSetting(artifact, "output") ?? "artifacts/packages";
        var version = context.Version?.NuGetVersion ?? context.Version?.SemVer;
        var reference = Path.GetRelativePath(context.RepositoryRoot,
            ResolveRepositoryPath(context.RepositoryRoot, $"{output}/{artifact.Name}.{version}.nupkg")).Replace('\\', '/');
        var package = prepared.Outputs.Single(entry => entry.Reference == reference);
        var symbols = prepared.Outputs.SingleOrDefault(entry => entry.Reference != reference);
        return await PushPackagesAsync(artifact, context, [package.Reference], symbols?.Reference, verified, cancellationToken);
    }

    public async Task<ArtifactBuildResult> BuildAsync(
        ArtifactConfig artifact,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        var project = GetSetting(artifact, "project") ?? string.Empty;
        var output = GetSetting(artifact, "output") ?? "artifacts/packages";
        var version = context.Version?.SemVer;
        var handoffPaths = ResolveFreshHandoffPaths(artifact, context, output);

        var outputPath = ResolveRepositoryPath(context.RepositoryRoot, output);
        if (artifact.SourceProject is not null)
        {
            var relativeOutput = Path.GetRelativePath(context.RepositoryRoot, outputPath).Replace('\\', '/');
            _ = PreparedArtifactFiles.ResolvePath(context.RepositoryRoot, $"{relativeOutput}/.rexo-output-check");
            var symbols = GetSetting(artifact.Settings, "symbols.pattern");
            if (IsTrue(GetSetting(artifact.Settings, "symbols.enabled")) &&
                symbols is not null && (symbols.Contains('*', StringComparison.Ordinal) || symbols.Contains('?', StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Discovered NuGet artifacts require an exact symbols.pattern, not a glob.");
            }
        }
        if (artifact.SourceProject is not null && context.IsDryRun)
        {
            return new ArtifactBuildResult(artifact.Name, true, null);
        }
        if (artifact.SourceProject is not null && context.Version is null)
        {
            throw new InvalidOperationException("Discovered NuGet artifacts require a resolved version before packing.");
        }
        Directory.CreateDirectory(outputPath);

        var projectArgument = string.IsNullOrEmpty(project) ? string.Empty : QuoteArgument(project);
        var args = $"pack {projectArgument} --configuration Release --output {QuoteArgument(output)}";
        var noRestore = GetSetting(artifact, "noRestore");
        if (noRestore is not null)
        {
            if (!bool.TryParse(noRestore, out var skipRestore))
            {
                throw new InvalidOperationException("NuGet setting 'noRestore' must be a boolean.");
            }
            if (skipRestore)
            {
                args += " --no-restore";
            }
        }
        if (!string.IsNullOrEmpty(version))
        {
            args += $" {QuoteArgument($"/p:Version={version}")}";
        }
        var commitSha = context.Version?.CommitSha;
        if (!string.IsNullOrWhiteSpace(commitSha) && !string.Equals(commitSha, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            args += $" {QuoteArgument($"/p:SourceRevisionId={commitSha}")}";
        }
        if (artifact.SourceProject is not null)
        {
            args += $" /p:PackageVersion={context.Version?.NuGetVersion ?? version}";
        }

        ArtifactOutput.WriteCommand(context, $"  > dotnet {args}");

        var result = await _runDotnetAsync(args, context.RepositoryRoot, cancellationToken);
        WriteToolOutput(result.Output);
        IReadOnlyList<PreparedArtifactOutput> handoffOutputs = [];
        if (result.ExitCode == 0 && handoffPaths is not null && !context.IsDryRun)
        {
            try
            {
                handoffOutputs = (await PreparedArtifactFiles.PrepareAsync(
                    artifact, handoffPaths, context.RepositoryRoot, cancellationToken)).Outputs;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Console.Error.WriteLine($"  NuGet handoff evidence unavailable: {ex.Message}");
            }
        }

        if (result.ExitCode == 0 && artifact.SourceProject is not null)
        {
            var prepared = await PrepareAsync(artifact, context, cancellationToken);
            var package = prepared.Outputs[0];
            return new ArtifactBuildResult(artifact.Name, true,
                PreparedArtifactFiles.ResolvePath(context.RepositoryRoot, package.Reference))
                { HandoffOutputs = handoffOutputs };
        }

        return new ArtifactBuildResult(
            Name: artifact.Name,
            Success: result.ExitCode == 0,
            Location: result.ExitCode == 0 ? outputPath : null)
            { HandoffOutputs = handoffOutputs };
    }

    private static IReadOnlyList<string>? ResolveFreshHandoffPaths(
        ArtifactConfig artifact, ExecutionContext context, string output)
    {
        var version = context.Version?.NuGetVersion ?? context.Version?.SemVer;
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }
        var paths = new List<string> { $"{output}/{artifact.Name}.{version}.nupkg" };
        if (IsTrue(GetSetting(artifact.Settings, "symbols.enabled")))
        {
            var symbols = ResolveSymbolPattern(artifact, output, version);
            if (symbols.Contains('*', StringComparison.Ordinal) || symbols.Contains('?', StringComparison.Ordinal))
            {
                return null;
            }
            paths.Add(symbols);
        }
        return paths.Any(path => File.Exists(ResolveRepositoryPath(context.RepositoryRoot, path))) ? null : paths;
    }

    public Task<ArtifactTagResult> TagAsync(
        ArtifactConfig artifact,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        // NuGet packages are versioned at pack time, no separate tagging step needed
        var tags = context.Version is not null
            ? new[] { context.Version.SemVer }
            : Array.Empty<string>();

        return Task.FromResult(new ArtifactTagResult(artifact.Name, true, tags));
    }

    public async Task<ArtifactPushResult> PushAsync(
        ArtifactConfig artifact,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (artifact.SourceProject is not null)
        {
            var prepared = await PrepareAsync(artifact, context, cancellationToken);
            return await PushPreparedCoreAsync(artifact, prepared, context, verified: false, cancellationToken);
        }
        var output = GetSetting(artifact, "output") ?? "artifacts/packages";
        var packageVersion = context.Version?.NuGetVersion ?? context.Version?.SemVer;
        var packageTargets = ResolvePackageTargets(context.RepositoryRoot, output, artifact.Name, packageVersion);
        var symbolPattern = ResolveSymbolPattern(artifact, output, packageVersion);
        return await PushPackagesAsync(artifact, context, packageTargets, symbolPattern, verified: false, cancellationToken);
    }

    private async Task<ArtifactPushResult> PushPackagesAsync(
        ArtifactConfig artifact, ExecutionContext context, IReadOnlyList<string> packageTargets,
        string? symbolPattern, bool verified, CancellationToken cancellationToken)
    {
        if (verified && IsTrue(GetSetting(artifact.Settings, "symbols.enabled")) &&
            (symbolPattern is null || !HasMatchingFiles(context.RepositoryRoot, symbolPattern)))
        {
            throw new InvalidOperationException("Verified NuGet symbol package is missing.");
        }
        var fileEnv = FeedAuthResolver.OverlayMappedEnvironment(RepositoryEnvironmentFiles.Load(context.RepositoryRoot, context.LoadEnvironmentFiles), context.MappedSecretEnvironment);
        var source = ResolveSource(artifact, fileEnv);
        var auth = ResolveAuth(artifact, source, GetSetting(artifact.Settings, "target.apiKeyEnv"), fileEnv);
        if (!auth.HasCredentials)
        {
            Console.Error.WriteLine("NuGet auth preflight failed: no API token resolved from env/CI identity.");
            return new ArtifactPushResult(artifact.Name, false, Array.Empty<string>());
        }

        foreach (var packageTarget in packageTargets)
        {
            var args = $"nuget push {QuoteArgument(packageTarget, alwaysQuote: true)} --source {QuoteArgument(source)}";
            if (!verified) args += " --skip-duplicate";
            if (!string.IsNullOrEmpty(auth.Secret))
            {
                args += $" --api-key {auth.Secret}";
            }

            ArtifactOutput.WriteCommand(context, $"  > dotnet {MaskSecret(args, auth.Secret)}");

            var result = await _runDotnetAsync(args, context.RepositoryRoot, cancellationToken);
            WriteToolOutput(result.Output, auth.Secret);
            if (result.ExitCode != 0)
            {
                return new ArtifactPushResult(artifact.Name, false, Array.Empty<string>());
            }
        }

        var published = new List<string> { $"{source}/{artifact.Name}" };

        var pushSymbols = IsTrue(GetSetting(artifact.Settings, "symbols.enabled"));
        if (pushSymbols && symbolPattern is not null && HasMatchingFiles(context.RepositoryRoot, symbolPattern))
        {
            var symbolSource = ResolveSymbolSource(artifact, source, fileEnv);
            var symbolAuth = ResolveSymbolAuth(
                artifact,
                symbolSource,
                GetSetting(artifact.Settings, "symbols.apiKeyEnv"),
                fileEnv,
                auth.Secret);

            if (!symbolAuth.HasCredentials)
            {
                Console.Error.WriteLine("NuGet symbol auth preflight failed: no API token resolved from env/CI identity.");
                return new ArtifactPushResult(artifact.Name, false, Array.Empty<string>());
            }

            var symbolArgs = $"nuget push {QuoteArgument(symbolPattern, alwaysQuote: true)} --source {QuoteArgument(symbolSource)}";
            if (!verified) symbolArgs += " --skip-duplicate";
            if (!string.IsNullOrEmpty(symbolAuth.Secret))
            {
                symbolArgs += $" --api-key {symbolAuth.Secret}";
            }

            ArtifactOutput.WriteCommand(context, $"  > dotnet {MaskSecret(symbolArgs, symbolAuth.Secret)}");

            var symbolResult = await _runDotnetAsync(symbolArgs, context.RepositoryRoot, cancellationToken);
            WriteToolOutput(symbolResult.Output, auth.Secret, symbolAuth.Secret);
            if (symbolResult.ExitCode != 0)
            {
                return new ArtifactPushResult(artifact.Name, false, Array.Empty<string>());
            }

            published.Add($"{symbolSource}/{artifact.Name} (symbols)");
        }
        else if (verified && pushSymbols)
        {
            Console.Error.WriteLine("Verified NuGet symbol package disappeared before publication.");
            return new ArtifactPushResult(artifact.Name, false, published);
        }

        return new ArtifactPushResult(artifact.Name, true, published);
    }

    private static bool HasMatchingFiles(string repositoryRoot, string pattern)
    {
        var normalized = pattern.Replace('/', Path.DirectorySeparatorChar);
        var directory = Path.GetDirectoryName(normalized);
        var searchPattern = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(searchPattern))
        {
            return false;
        }

        var absoluteDirectory = string.IsNullOrWhiteSpace(directory)
            ? repositoryRoot
            : ResolveRepositoryPath(repositoryRoot, directory);

        return Directory.Exists(absoluteDirectory)
            && Directory.EnumerateFiles(absoluteDirectory, searchPattern, SearchOption.TopDirectoryOnly).Any();
    }

    private static string ResolveSymbolSource(
        ArtifactConfig artifact,
        string primarySource,
        IReadOnlyDictionary<string, string> fileEnv)
    {
        return FeedAuthResolver.ResolveTargetValue(
                   defaultEnvName: "NUGET_SYMBOL_TARGET_SOURCE",
                   configuredEnvName: GetSetting(artifact.Settings, "symbols.sourceEnv"),
                   configuredValue: GetSetting(artifact.Settings, "symbols.source"),
                   fileEnv: fileEnv)
               ?? primarySource;
    }

    private static string ResolveSymbolPattern(ArtifactConfig artifact, string output, string? packageVersion)
    {
        var configuredPattern = GetSetting(artifact.Settings, "symbols.pattern");
        if (!string.IsNullOrWhiteSpace(configuredPattern))
        {
            return configuredPattern;
        }

        return string.IsNullOrWhiteSpace(packageVersion)
            ? $"{output}/{artifact.Name}.*.snupkg"
            : $"{output}/{artifact.Name}.{packageVersion}.snupkg";
    }

    private static IReadOnlyList<string> ResolvePackageTargets(
        string repositoryRoot,
        string output,
        string artifactName,
        string? packageVersion)
    {
        if (!string.IsNullOrWhiteSpace(packageVersion))
        {
            return [$"{output}/{artifactName}.{packageVersion}.nupkg"];
        }

        var discovered = DiscoverArtifactPackageFiles(repositoryRoot, output, artifactName, ".nupkg", includeSymbols: false);
        if (discovered.Count > 0)
        {
            return discovered;
        }

        // Backward-compatible fallback when no local files can be discovered.
        return [$"{output}/{artifactName}.*.nupkg"];
    }

    private static IReadOnlyList<string> DiscoverArtifactPackageFiles(
        string repositoryRoot,
        string output,
        string artifactName,
        string extension,
        bool includeSymbols)
    {
        var outputDirectory = ResolveRepositoryPath(
            repositoryRoot,
            output.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(outputDirectory))
        {
            return Array.Empty<string>();
        }

        var artifactPrefix = artifactName + ".";
        var matches = new List<string>();

        foreach (var filePath in Directory.EnumerateFiles(outputDirectory, "*" + extension, SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(filePath);
            if (!fileName.StartsWith(artifactPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var suffix = fileName[artifactPrefix.Length..];
            if (suffix.Length == 0)
            {
                continue;
            }

            if (!includeSymbols && suffix.StartsWith("symbols.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!char.IsDigit(suffix[0]))
            {
                continue;
            }

            var relative = Path.GetRelativePath(repositoryRoot, filePath).Replace(Path.DirectorySeparatorChar, '/');
            matches.Add(relative);
        }

        matches.Sort(StringComparer.OrdinalIgnoreCase);
        return matches;
    }

    private static string ResolveRepositoryPath(string repositoryRoot, string path) =>
        Path.GetFullPath(
            Path.IsPathRooted(path)
                ? path
                : Path.Join(repositoryRoot, path));

    private static FeedAuthResolution ResolveSymbolAuth(
        ArtifactConfig artifact,
        string source,
        string? configuredApiKeyEnv,
        IReadOnlyDictionary<string, string> fileEnv,
        string? primarySecret)
    {
        var ciInferenceEnabled = FeedAuthResolver.IsArtifactCiInferenceEnabled(artifact.Settings);
        var secret = FeedAuthResolver.ResolveSecret(
            defaultEnvName: "NUGET_SYMBOL_API_KEY",
            configuredEnvName: configuredApiKeyEnv,
            fileEnv: fileEnv,
            "NUGET_API_KEY",
            "NUGET_AUTH_TOKEN");

        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = primarySecret;
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            var githubFallback = FeedAuthResolver.ResolveGitHubPackagesTokenAuth(
                source,
                fileEnv,
                "nuget.pkg.github.com",
                ciInferenceEnabled);
            if (githubFallback.HasCredentials)
            {
                return githubFallback;
            }

            var gitLabFallback = FeedAuthResolver.ResolveGitLabPackageTokenAuth(
                source,
                fileEnv,
                username: null,
                ciInferenceEnabled: ciInferenceEnabled);
            if (gitLabFallback.HasCredentials)
            {
                return gitLabFallback;
            }

            var azureFallback = FeedAuthResolver.ResolveAzureArtifactsTokenAuth(
                source,
                fileEnv,
                username: null,
                ciInferenceEnabled: ciInferenceEnabled);
            if (azureFallback.HasCredentials)
            {
                return azureFallback;
            }

            return new FeedAuthResolution(false, null, null, source, null, "none");
        }

        return new FeedAuthResolution(true, null, secret, source, null, "env");
    }

    private static bool IsTrue(string? value) =>
        bool.TryParse(value, out var parsed) && parsed;

    private static string QuoteArgument(string value, bool alwaysQuote = false)
    {
        if (!alwaysQuote && value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
        {
            return value;
        }
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? (slashes * 2) + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(
        string arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet", arguments)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return (process.ExitCode, stdout + stderr);
    }

    private static void WriteToolOutput(string output, params string?[] secrets)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        var maskedOutput = output;
        foreach (var secret in secrets.Where(secret => !string.IsNullOrEmpty(secret)))
        {
            maskedOutput = MaskSecret(maskedOutput, secret);
        }

        Console.WriteLine(maskedOutput);
    }

    private static string MaskSecret(string text, string? secret) =>
        string.IsNullOrEmpty(secret)
            ? text
            : text.Replace(secret, "***", StringComparison.Ordinal);

    private static string ResolveSource(
        ArtifactConfig artifact,
        IReadOnlyDictionary<string, string> fileEnv)
    {
        return FeedAuthResolver.ResolveTargetValue(
                   defaultEnvName: "NUGET_TARGET_SOURCE",
                   configuredEnvName: GetSetting(artifact.Settings, "target.sourceEnv"),
                   configuredValue: GetSetting(artifact.Settings, "target.source"),
                   fileEnv: fileEnv)
               ?? "https://api.nuget.org/v3/index.json";
    }

    private static string? GetSetting(ArtifactConfig artifact, string key) =>
        GetSetting(artifact.Settings, key);

    private static string? GetSetting(IReadOnlyDictionary<string, JsonElement> settings, string path)
    {
        if (!TryGetSettingValue(settings, out var value, path))
        {
            return null;
        }

        return GetString(value);
    }

    private static bool TryGetSettingValue(
        IReadOnlyDictionary<string, JsonElement> settings,
        out JsonElement value,
        string path)
    {
        value = default;
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || !settings.TryGetValue(segments[0], out value))
        {
            return false;
        }

        for (var i = 1; i < segments.Length; i++)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segments[i], out value))
            {
                return false;
            }
        }

        return true;
    }

    private static string? GetString(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => bool.TrueString.ToLowerInvariant(),
            JsonValueKind.False => bool.FalseString.ToLowerInvariant(),
            JsonValueKind.Number => value.GetRawText(),
            _ => value.ToString(),
        };

    /// <summary>
    /// Resolves NuGet push credentials. Order: target.apiKeyEnv (or NUGET_API_KEY) /
    /// NUGET_AUTH_TOKEN → GITHUB_TOKEN for nuget.pkg.github.com → SYSTEM_ACCESSTOKEN
    /// for Azure Artifacts.
    /// </summary>
    private static FeedAuthResolution ResolveAuth(
        ArtifactConfig artifact,
        string source,
        string? configuredApiKeyEnv,
        IReadOnlyDictionary<string, string> fileEnv)
    {
        var ciInferenceEnabled = FeedAuthResolver.IsArtifactCiInferenceEnabled(artifact.Settings);
        var secret = FeedAuthResolver.ResolveSecret(
            defaultEnvName: "NUGET_API_KEY",
            configuredEnvName: configuredApiKeyEnv,
            fileEnv: fileEnv,
            "NUGET_AUTH_TOKEN");

        if (string.IsNullOrWhiteSpace(secret))
        {
            var githubFallback = FeedAuthResolver.ResolveGitHubPackagesTokenAuth(
                source,
                fileEnv,
                "nuget.pkg.github.com",
                ciInferenceEnabled);
            if (githubFallback.HasCredentials)
            {
                return githubFallback;
            }

            var gitLabFallback = FeedAuthResolver.ResolveGitLabPackageTokenAuth(
                source,
                fileEnv,
                username: null,
                ciInferenceEnabled: ciInferenceEnabled);
            if (gitLabFallback.HasCredentials)
            {
                return gitLabFallback;
            }

            var azureFallback = FeedAuthResolver.ResolveAzureArtifactsTokenAuth(
                source,
                fileEnv,
                username: null,
                ciInferenceEnabled: ciInferenceEnabled);
            if (azureFallback.HasCredentials)
            {
                return azureFallback;
            }

            return new FeedAuthResolution(false, null, null, source, null, "none");
        }

        return new FeedAuthResolution(true, null, secret, source, null, "env");
    }
}
