namespace Rexo.Execution.Secrets;

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

internal static class PrivateSecretProcess
{
    private const int OutputLimit = 1024 * 1024;

    internal sealed record Result(
        bool Started,
        int ExitCode,
        string? StandardOutput,
        bool OutputLimitExceeded,
        bool AuthenticationFailure);

    internal static async Task<Result> RunAsync(
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(command)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }
        if (environmentOverrides is not null)
        {
            foreach (var (name, value) in environmentOverrides)
            {
                process.StartInfo.Environment[name] = value;
            }
        }

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return new(false, 127, null, false, false);
        }
        catch (FileNotFoundException)
        {
            return new(false, 127, null, false, false);
        }

        using var registration = cancellationToken.Register(() => TryTerminate(process));
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, process, capture: true, cancellationToken);
        var stderrTask = ReadBoundedAsync(process.StandardError, process, capture: false, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            cancellationToken.ThrowIfCancellationRequested();
            var exceededLimit = stdout.LimitExceeded || stderr.LimitExceeded;
            return new(true, process.ExitCode,
                process.ExitCode == 0 && !exceededLimit ? stdout.Content : null,
                exceededLimit,
                stderr.AuthenticationFailure);
        }
        finally
        {
            TryTerminate(process);
        }
    }

    private static async Task<(string? Content, bool LimitExceeded, bool AuthenticationFailure)> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        bool capture,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var output = new StringBuilder();
        var totalLength = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            totalLength += count;
            if (totalLength > OutputLimit)
            {
                TryTerminate(process);
                return (null, true, false);
            }

            output.Append(buffer, 0, count);
        }

        var stderr = capture ? null : output.ToString();
        return (
            capture ? output.ToString() : null,
            false,
            stderr is not null && ContainsAuthenticationFailure(stderr));
    }

    private static bool ContainsAuthenticationFailure(string stderr) =>
        stderr.Contains("not signed in", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase);

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process has already exited.
        }
        catch (Win32Exception)
        {
            // The process may exit between the status check and the kill.
        }
    }
}
