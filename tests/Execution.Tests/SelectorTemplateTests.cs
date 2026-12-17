namespace Rexo.Execution.Tests;

using Rexo.Core.Models;
using Rexo.Templating;

[Collection("EnvVar Mutation Sequential")]
public sealed class SelectorTemplateTests
{
    private static ExecutionContext Context(params (string Name, string Value)[] variables) =>
        new("", null, null, new Dictionary<string, object?>())
        {
            FileEnvironment = variables.ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal),
        };

    [Theory]
    [InlineData("literal/path", "literal/path")]
    [InlineData("{{env.REXO_SELECTOR_TEST_A}}", "vault name")]
    [InlineData("op://{{env.REXO_SELECTOR_TEST_A}}/{{env.REXO_SELECTOR_TEST_B}}", "op://vault name/item:1")]
    [InlineData("{{env.REXO_SELECTOR_MISSING ?? env.REXO_SELECTOR_TEST_B ?? 'development'}}", "item:1")]
    [InlineData("{{env.REXO_SELECTOR_MISSING | default(env.REXO_SELECTOR_TEST_B, 'development')}}", "item:1")]
    [InlineData("{{env.REXO_SELECTOR_MISSING | coalesce(env.REXO_SELECTOR_ABSENT, 'development')}}", "development")]
    public void ResolvesSupportedExpressions(string template, string expected)
    {
        var result = TemplateRenderer.ResolveSelector(template,
            Context(("REXO_SELECTOR_TEST_A", "vault name"), ("REXO_SELECTOR_TEST_B", "item:1")));

        Assert.True(result.Success);
        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData("{{", SelectorTemplateFailure.Malformed)]
    [InlineData("}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.BAD-NAME}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A ?? }}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A | default()}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A ?? 'unterminated}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A | default(env.B, )}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A | default(env.B}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{secrets.password}}", SelectorTemplateFailure.Unsupported)]
    [InlineData("{{vars.environment}}", SelectorTemplateFailure.Unsupported)]
    [InlineData("{{env.A | upper}}", SelectorTemplateFailure.Malformed)]
    [InlineData("{{env.A | upper()}}", SelectorTemplateFailure.Unsupported)]
    [InlineData("{{env.A | coalesce(env.B) | lower()}}", SelectorTemplateFailure.Unsupported)]
    [InlineData("{{env.A ?? vars.other}}", SelectorTemplateFailure.Unsupported)]
    public void ValidatesWithoutLookingUpInputs(string template, SelectorTemplateFailure failure)
    {
        Assert.Equal(failure, TemplateRenderer.ValidateSelector(template).Failure);
    }

    [Fact]
    public void MissingValuesFailWithoutReturningPartialSelector()
    {
        var result = TemplateRenderer.ResolveSelector("secret/{{env.REXO_SELECTOR_ABSENT}}", Context());

        Assert.Equal(SelectorTemplateFailure.MissingInput, result.Failure);
        Assert.Equal("REXO_SELECTOR_ABSENT", result.Input);
        Assert.Null(result.Value);
    }

    [Theory]
    [InlineData("-option")]
    [InlineData(" \t-option")]
    [InlineData("path\nother")]
    [InlineData("path\0other")]
    public void RejectsUnsafeDynamicValues(string value)
    {
        var result = TemplateRenderer.ResolveSelector("{{env.REXO_SELECTOR_UNSAFE}}",
            Context(("REXO_SELECTOR_UNSAFE", value)));

        Assert.Equal(SelectorTemplateFailure.UnsafeValue, result.Failure);
        Assert.Null(result.Value);
    }

    [Fact]
    public void DoesNotRecursivelyEvaluateValues()
    {
        var result = TemplateRenderer.ResolveSelector("{{env.REXO_SELECTOR_RECURSIVE}}",
            Context(("REXO_SELECTOR_RECURSIVE", "{{env.OTHER}}")));

        Assert.Equal("{{env.OTHER}}", result.Value);
    }

    [Fact]
    public void EmptyCandidatesUseOnlyExplicitFallback()
    {
        var result = TemplateRenderer.ResolveSelector(
            "{{env.REXO_SELECTOR_EMPTY ?? env.REXO_SELECTOR_WHITE ?? 'chosen'}}",
            Context(("REXO_SELECTOR_EMPTY", ""), ("REXO_SELECTOR_WHITE", "  ")));

        Assert.Equal("chosen", result.Value);
    }

    [Theory]
    [InlineData("{{env.REXO_SELECTOR_ALL_EMPTY ?? ''}}")]
    [InlineData("prefix/{{env.REXO_SELECTOR_ALL_EMPTY}}")]
    [InlineData("{{env.REXO_SELECTOR_ALL_EMPTY | default('  ')}}")]
    public void EmptyFallbacksFailInsteadOfReturningPartialValues(string template)
    {
        var result = TemplateRenderer.ResolveSelector(template, Context(("REXO_SELECTOR_ALL_EMPTY", "")));
        Assert.Equal(SelectorTemplateFailure.MissingInput, result.Failure);
        Assert.Null(result.Value);
    }

    [Fact]
    public void ProcessEnvironmentTakesPrecedenceOverFileEnvironment()
    {
        const string name = "REXO_SELECTOR_PROCESS_PRECEDENCE_TEST";
        var original = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "process source");
            var result = TemplateRenderer.ResolveSelector("{{env.REXO_SELECTOR_PROCESS_PRECEDENCE_TEST}}",
                Context((name, "file source")));
            Assert.Equal("process source", result.Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, original);
        }
    }

    [Fact]
    public void FileEnvironmentCanBeDisabled()
    {
        var context = Context(("REXO_SELECTOR_DISABLED_FILE_TEST", "file source")) with
        {
            LoadEnvironmentFiles = false,
        };
        var result = TemplateRenderer.ResolveSelector("{{env.REXO_SELECTOR_DISABLED_FILE_TEST}}", context);
        Assert.Equal(SelectorTemplateFailure.MissingInput, result.Failure);
    }

    [Fact]
    public void GeneralRenderingRemainsPermissive()
    {
        var renderer = new TemplateRenderer();
        Assert.Equal("prefix/", renderer.Render("prefix/{{env.REXO_SELECTOR_UNKNOWN}}", Context()));
    }
}
