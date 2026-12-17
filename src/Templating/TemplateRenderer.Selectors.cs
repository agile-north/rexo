namespace Rexo.Templating;

using System.Text;
using System.Text.RegularExpressions;
using Rexo.Core.Models;

public sealed partial class TemplateRenderer
{
    private static readonly Regex SelectorEnvironmentName = new(
        @"^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>Checks whether a name is a portable environment variable identifier.</summary>
    public static bool IsPortableEnvironmentName(string name) => SelectorEnvironmentName.IsMatch(name);

    /// <summary>Validates a selector without looking up environment values.</summary>
    public static SelectorTemplateResult ValidateSelector(string selector) =>
        ProcessSelector(selector, null);

    /// <summary>Resolves an environment-only selector without changing normal template rendering.</summary>
    public static SelectorTemplateResult ResolveSelector(string selector, ExecutionContext context) =>
        ProcessSelector(selector, context.GetEnvironmentValue);

    /// <summary>Resolves a selector using the caller's environment lookup.</summary>
    public static SelectorTemplateResult ResolveSelector(string selector, Func<string, string?> lookup) =>
        ProcessSelector(selector, lookup ?? throw new ArgumentNullException(nameof(lookup)));

    private static SelectorTemplateResult ProcessSelector(string selector, Func<string, string?>? lookup)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var expressions = new List<(int Start, int End, IReadOnlyList<string> Candidates)>();
        var position = 0;
        while (position < selector.Length)
        {
            var open = selector.IndexOf("{{", position, StringComparison.Ordinal);
            var strayClose = selector.IndexOf("}}", position, StringComparison.Ordinal);
            if (strayClose >= 0 && (open < 0 || strayClose < open))
            {
                return new(null, SelectorTemplateFailure.Malformed);
            }

            if (open < 0)
            {
                break;
            }

            var close = selector.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0 || selector.IndexOf("{{", open + 2, close - open - 2, StringComparison.Ordinal) >= 0)
            {
                return new(null, SelectorTemplateFailure.Malformed);
            }

            var failure = ParseSelectorExpression(selector[(open + 2)..close], out var candidates);
            if (failure != SelectorTemplateFailure.None)
            {
                return new(null, failure);
            }

            expressions.Add((open, close + 2, candidates));
            position = close + 2;
        }

        if (lookup is null)
        {
            return new(null, SelectorTemplateFailure.None);
        }

        if (expressions.Count == 0)
        {
            return new(selector, SelectorTemplateFailure.None);
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var builder = new StringBuilder();
        position = 0;
        foreach (var (start, end, candidates) in expressions)
        {
            builder.Append(selector, position, start - position);
            string? firstInput = null;
            var selected = ResolveFirstNonEmpty(candidates, candidate =>
            {
                if (candidate.StartsWith("env.", StringComparison.OrdinalIgnoreCase))
                {
                    var name = candidate[4..];
                    firstInput ??= name;
                    if (!values.TryGetValue(name, out var value))
                    {
                        value = lookup(name);
                        values.Add(name, value);
                    }

                    return value;
                }

                return candidate[1..^1];
            });
            if (selected is null)
            {
                return new(null, SelectorTemplateFailure.MissingInput, firstInput);
            }

            builder.Append(selected);
            position = end;
        }

        builder.Append(selector, position, selector.Length - position);
        var resolved = builder.ToString();
        if (string.IsNullOrWhiteSpace(resolved) ||
            resolved.Any(char.IsControl) ||
            resolved.TrimStart().StartsWith('-'))
        {
            return new(null, SelectorTemplateFailure.UnsafeValue);
        }

        return new(resolved, SelectorTemplateFailure.None);
    }

    private static SelectorTemplateFailure ParseSelectorExpression(
        string expression,
        out IReadOnlyList<string> candidates)
    {
        candidates = [];
        expression = expression.Trim();
        if (expression.Length == 0)
        {
            return SelectorTemplateFailure.Malformed;
        }

        var depth = 0;
        char quote = '\0';
        foreach (var character in expression)
        {
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }
            }
            else if (character is '\'' or '"')
            {
                quote = character;
            }
            else if (character == '(')
            {
                depth++;
            }
            else if (character == ')' && --depth < 0)
            {
                return SelectorTemplateFailure.Malformed;
            }
        }

        if (depth != 0 || quote != '\0')
        {
            return SelectorTemplateFailure.Malformed;
        }

        var parts = SplitCoalesceChain(expression);
        if (parts.Count == 1)
        {
            var pipe = expression.IndexOf('|', StringComparison.Ordinal);
            if (pipe >= 0)
            {
                var filter = expression[(pipe + 1)..].Trim();
                if (SplitTopLevel(filter, "|").Count > 1)
                {
                    return SelectorTemplateFailure.Unsupported;
                }
                var open = filter.IndexOf('(', StringComparison.Ordinal);
                if (open <= 0 || !filter.EndsWith(')'))
                {
                    return SelectorTemplateFailure.Malformed;
                }

                var name = filter[..open].Trim();
                if (name is not ("default" or "coalesce"))
                {
                    return SelectorTemplateFailure.Unsupported;
                }

                var args = SplitFilterArguments(filter[(open + 1)..^1]);
                if (args.Count == 0)
                {
                    return SelectorTemplateFailure.Malformed;
                }

                parts = new[] { expression[..pipe].Trim() }.Concat(args).ToArray();
            }
        }

        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index].Trim();
            if (part.Length == 0)
            {
                return SelectorTemplateFailure.Malformed;
            }

            if (part.StartsWith("env.", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsPortableEnvironmentName(part[4..]))
                {
                    return SelectorTemplateFailure.Malformed;
                }
            }
            else if (index > 0 && part.Length >= 2 &&
                     part[0] is '\'' or '"' && part[^1] == part[0] &&
                     !part[1..^1].Contains(part[0], StringComparison.Ordinal))
            {
                // Literal fallback.
            }
            else
            {
                return SelectorTemplateFailure.Unsupported;
            }
        }

        candidates = parts.Select(part => part.Trim()).ToArray();
        return SelectorTemplateFailure.None;
    }
}
