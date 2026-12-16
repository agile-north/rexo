namespace Rexo.Execution.Tests;

internal sealed class CiEnvironmentVariableScope : IDisposable
{
    private readonly Dictionary<string, string?> _savedValues;

    public CiEnvironmentVariableScope(params IReadOnlyList<string> variableNames)
    {
        _savedValues = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var variableName in variableNames)
        {
            _savedValues[variableName] = Environment.GetEnvironmentVariable(variableName);
            Environment.SetEnvironmentVariable(variableName, null);
        }
    }

    public void Dispose()
    {
        foreach (var (variableName, value) in _savedValues)
        {
            Environment.SetEnvironmentVariable(variableName, value);
        }
    }

    public static CiEnvironmentVariableScope CreateIsolatedCiScope() =>
        new(
            "CI",
            "GITHUB_ACTIONS",
            "GITHUB_REPOSITORY",
            "GITHUB_ACTOR",
            "GITHUB_TOKEN",
            "GITHUB_EVENT_NAME",
            "GITHUB_REF",
            "GITHUB_REF_NAME",
            "GITHUB_REF_TYPE",
            "GITLAB_CI",
            "CI_REGISTRY",
            "CI_PROJECT_PATH",
            "CI_REGISTRY_USER",
            "CI_REGISTRY_PASSWORD",
            "CI_JOB_TOKEN",
            "TF_BUILD",
            "BUILD_SOURCEBRANCH",
            "BUILD_REASON",
            "BITBUCKET_BUILD_NUMBER",
            "REXO_AUTOMATION_CONTEXT",
            "REXO_AUTOMATION_JOB_ID",
            "REXO_AUTOMATION_RUN_NUMBER",
            "REXO_AUTOMATION_JOB_NAME",
            "REXO_AUTOMATION_WORKFLOW_NAME",
            "REXO_AUTOMATION_ACTOR",
            "REXO_AUTOMATION_JOB_URL");
}
