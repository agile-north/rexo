namespace Rexo.Core.Environment;

/// <summary>
/// Loads repository-scoped environment files used as fallbacks to process environment values.
/// Merge precedence is root .env, then .rexo/.env.
/// </summary>
public static class RepositoryEnvironmentFiles
{
    public static IReadOnlyDictionary<string, string> Load(string repositoryRoot) =>
        Load(repositoryRoot, true);

    public static IReadOnlyDictionary<string, string> Load(string repositoryRoot, bool enabled) =>
        MergeLayers(LoadLayers(repositoryRoot, enabled), StringComparer.Ordinal);

    public static IReadOnlyList<IReadOnlyDictionary<string, string>> LoadLayers(
        string repositoryRoot,
        bool enabled)
    {
        if (!enabled)
        {
            return [];
        }

        var layers = new List<IReadOnlyDictionary<string, string>>(2);
        var rootLayer = new Dictionary<string, string>(StringComparer.Ordinal);
        MergeFile(Path.Join(repositoryRoot, ".env"), rootLayer);
        layers.Add(rootLayer);
        var nestedLayer = new Dictionary<string, string>(StringComparer.Ordinal);
        MergeFile(Path.Join(repositoryRoot, ".rexo", ".env"), nestedLayer);
        layers.Add(nestedLayer);

        return layers;
    }

    public static IReadOnlyDictionary<string, string> MergeLayers(
        IReadOnlyList<IReadOnlyDictionary<string, string>> layers,
        StringComparer comparer)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(comparer);
        var values = new Dictionary<string, string>(comparer);
        foreach (var layer in layers)
        {
            foreach (var (key, value) in layer)
            {
                values[key] = value;
            }
        }

        return values;
    }

    private static void MergeFile(string path, Dictionary<string, string> target)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var line in File.ReadAllLines(path).Select(rawLine => rawLine.Trim()))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if ((value.StartsWith('"') && value.EndsWith('"')) ||
                (value.StartsWith('\'') && value.EndsWith('\'')))
            {
                value = value[1..^1];
            }

            target[key] = value;
        }
    }
}
