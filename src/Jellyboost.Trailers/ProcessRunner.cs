using System.Diagnostics;
using System.Text;

namespace Jellyboost.Trailers;

/// <summary>The result of a command.</summary>
/// <param name="ExitCode">Its exit code.</param>
/// <param name="Output">What it printed.</param>
/// <param name="Error">What it printed on stderr (the end of it).</param>
public sealed record ProcessResult(int ExitCode, string Output, string Error);

/// <summary>Runs commands (replaced in tests).</summary>
public class ProcessRunner
{
    private const int MaxErrorChars = 4000;

    /// <summary>Runs a command to its end, killing it on timeout or cancellation.</summary>
    /// <param name="fileName">The program.</param>
    /// <param name="arguments">Its arguments (no shell involved).</param>
    /// <param name="timeout">How long it may run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result.</returns>
    public virtual async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in arguments)
        {
            start.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (output)
                {
                    output.AppendLine(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (error)
                {
                    error.AppendLine(e.Data);
                    if (error.Length > MaxErrorChars * 2)
                    {
                        error.Remove(0, error.Length - MaxErrorChars);
                    }
                }
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException)
            {
                // already ended
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(fileName)} ran longer than {timeout}");
        }

        string err;
        lock (error)
        {
            err = error.Length > MaxErrorChars ? error.ToString(error.Length - MaxErrorChars, MaxErrorChars) : error.ToString();
        }

        lock (output)
        {
            return new ProcessResult(process.ExitCode, output.ToString(), err);
        }
    }
}
