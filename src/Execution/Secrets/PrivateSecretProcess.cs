namespace Rexo.Execution.Secrets;

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

internal static class PrivateSecretProcess
{
    private const int OutputLimit = 1024 * 1024;

    internal static async Task<string?> RunAsync(string command, IReadOnlyList<string> args, CancellationToken cancellationToken)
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

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        using var registration = cancellationToken.Register(() => TryTerminate(process));
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, process, cancellationToken);
        var stderrTask = ReadBoundedAsync(process.StandardError, process, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode == 0 && stdout is not null && stderr is not null ? stdout : null;
        }
        finally
        {
            TryTerminate(process);
        }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, Process process, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var output = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (output.Length + count > OutputLimit)
            {
                TryTerminate(process);
                return null;
            }

            output.Append(buffer, 0, count);
        }

        return output.ToString();
    }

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
