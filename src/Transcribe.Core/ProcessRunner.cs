using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Transcribe.Core;

/// <summary>
/// Shared subprocess seam: runs one command with a timeout, captures both
/// streams, and reports expected failures (non-zero exit, launch failure,
/// timeout) as a result instead of throwing. <paramref name="environment"/>
/// (null = unchanged) is merged into the inherited environment.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Runs one <paramref name="command"/> with a timeout, capturing both streams.
    /// When <paramref name="onStderrLine"/> is given, stderr is delivered line by
    /// line while the process runs (whisper's progress lines arrive this way).
    /// </summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static (int ReturnCode, string Stdout, string Stderr) Run(
        string[] command,
        int timeoutMs,
        IDictionary<string, string>? environment = null,
        string toolName = "the process",
        Action<string>? onStderrLine = null)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = command[0],
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (var argument in command[1..])
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    process.StartInfo.Environment[key] = value;
                }
            }

            process.Start();
            // read stderr on a side thread: reading the two streams sequentially can
            // deadlock once a pipe buffer fills up
            var wholeStderr = string.Empty;
            var lineStderr = new System.Text.StringBuilder();
            var reader = new Thread(() =>
            {
                if (onStderrLine is null)
                {
                    wholeStderr = process.StandardError.ReadToEnd();
                    return;
                }

                while (process.StandardError.ReadLine() is { } line)
                {
                    onStderrLine(line);
                    lineStderr.AppendLine(line);
                }
            })
            {
                IsBackground = true, // ends once the process closes its streams
            };
            reader.Start();
            var stdout = process.StandardOutput.ReadToEnd();
            reader.Join();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                return (1, "", $"{toolName} timed out");
            }

            return (process.ExitCode, stdout, onStderrLine is null ? wholeStderr : lineStderr.ToString());
        }
        catch (Exception)
        {
            return (1, "", $"{toolName} could not be started");
        }
    }
}
