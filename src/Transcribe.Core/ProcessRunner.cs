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
    /// A process seam that streams stdout and stderr lines while the process runs;
    /// returns the exit code and both captured streams.
    /// </summary>
    public delegate (int ReturnCode, string Stdout, string Stderr) StreamingRunner(
        string[] command, int timeoutMs, Action<string>? onStdoutLine, Action<string>? onStderrLine,
        CancellationToken cancellationToken);

    /// <summary>The default streaming seam: the shared process runner, line by line.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static StreamingRunner DefaultStreamingRunner(
        string toolName, IDictionary<string, string>? environment = null) =>
        (command, timeoutMs, onStdoutLine, onStderrLine, cancellationToken) =>
    {
        var (returnCode, stdout, stderr) = Run(command, timeoutMs, environment, toolName, onStderrLine, onStdoutLine, cancellationToken);
        return (returnCode, stdout, stderr);
    };

    /// <summary>
    /// A process seam that runs one command with a timeout and an optional
    /// environment override; returns the exit code and both captured streams.
    /// </summary>
    public delegate (int ReturnCode, string Stdout, string Stderr) CommandRunner(
        string[] command, int timeoutMs, IDictionary<string, string>? environment,
        CancellationToken cancellationToken);

    /// <summary>The default command seam: the shared process runner.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static CommandRunner DefaultCommandRunner(string toolName) => (command, timeoutMs, environment, cancellationToken) =>
        Run(command, timeoutMs, environment, toolName, cancellationToken: cancellationToken);

    /// <summary>
    /// Runs one command through the streaming seam, forwarding the lines of both
    /// streams to <paramref name="onLogLine"/> and returning the exit code and
    /// the combined output (stdout, then stderr).
    /// </summary>
    public static (int ReturnCode, string Output) RunLogged(
        StreamingRunner streaming, string[] command, int timeoutMs, Action<string>? onLogLine,
        CancellationToken cancellationToken = default)
    {
        var (returnCode, stdout, stderr) = streaming(command, timeoutMs, onLogLine, onLogLine, cancellationToken);
        return (returnCode, stdout + "\n" + stderr);
    }

    /// <summary>
    /// Runs one <paramref name="command"/> with a timeout, capturing both streams.
    /// When <paramref name="onStderrLine"/> or <paramref name="onStdoutLine"/> is
    /// given, that stream is delivered line by line while the process runs
    /// (whisper's progress lines and the model's generated text arrive this way).
    /// </summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static (int ReturnCode, string Stdout, string Stderr) Run(
        string[] command,
        int timeoutMs,
        IDictionary<string, string>? environment = null,
        string toolName = "the process",
        Action<string>? onStderrLine = null,
        Action<string>? onStdoutLine = null,
        CancellationToken cancellationToken = default)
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
                    // the tools write UTF-8 (llama's banner, whisper's
                    // transcript, the CLIs' JSON); the ANSI code page would
                    // mangle every non-ASCII character
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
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
            // a cancellation kills the process tree; the wait below then
            // returns and ThrowIfCancellationRequested surfaces the cancellation
            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // the process already exited
                }
            });
            // read the streams on side threads: reading them sequentially can
            // deadlock once a pipe buffer fills up. A stream is captured whole
            // (byte for byte) or line by line (with the line callback), never
            // both.
            Thread Stream(
                System.IO.StreamReader text, Action<string>? onLine,
                System.Text.StringBuilder sinkWhole, System.Text.StringBuilder sinkLined) =>
                new(() =>
                {
                    if (onLine is null)
                    {
                        sinkWhole.Append(text.ReadToEnd());
                        return;
                    }

                    while (text.ReadLine() is { } line)
                    {
                        onLine(line);
                        sinkLined.AppendLine(line);
                    }
                })
                {
                    IsBackground = true, // ends once the process closes its streams
                };

            var stdoutWhole = new System.Text.StringBuilder();
            var stdoutLined = new System.Text.StringBuilder();
            var stderrWhole = new System.Text.StringBuilder();
            var stderrLined = new System.Text.StringBuilder();
            var stdoutReader = Stream(process.StandardOutput, onStdoutLine, stdoutWhole, stdoutLined);
            var stderrReader = Stream(process.StandardError, onStderrLine, stderrWhole, stderrLined);
            stdoutReader.Start();
            stderrReader.Start();

            // wait for the process FIRST: joining the readers before this would
            // block until the process closes its pipes (i.e. until it exits), so
            // the timeout would never fire for a hung tool.
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // the process already exited between the wait and the kill
                }

                // grandchildren can keep the pipes open, so the joins are bounded
                stdoutReader.Join(TimeSpan.FromSeconds(5));
                stderrReader.Join(TimeSpan.FromSeconds(5));
                cancellationToken.ThrowIfCancellationRequested();
                return (1, "", $"{toolName} timed out");
            }

            // flush the redirected streams now that the process has exited
            process.WaitForExit();
            stdoutReader.Join(TimeSpan.FromSeconds(5));
            stderrReader.Join(TimeSpan.FromSeconds(5));
            cancellationToken.ThrowIfCancellationRequested();
            return (
                process.ExitCode,
                onStdoutLine is null ? stdoutWhole.ToString() : stdoutLined.ToString(),
                onStderrLine is null ? stderrWhole.ToString() : stderrLined.ToString());
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            return (1, "", $"{toolName} could not be started");
        }
    }
}
