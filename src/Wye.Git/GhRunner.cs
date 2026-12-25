using System.Diagnostics;
using System.Text;

namespace Wye.Git;

public sealed record GhResult(int ExitCode, string Stdout, string Stderr);

public sealed class GhException(string message, string[] args, GhResult result)
    : Exception(message)
{
    public IReadOnlyList<string> Args { get; } = args;
    public GhResult Result { get; } = result;
}

/// <summary>
/// Executa o GitHub CLI (`gh`) como processo filho não-interativo.
/// </summary>
public sealed class GhRunner(string ghPath)
{
    private static readonly IReadOnlySet<int> DefaultSuccessExitCodes = new HashSet<int> { 0 };

    public string GhPath { get; } = ghPath;

    public async Task<GhResult> RunAsync(
        IReadOnlyList<string> args,
        string? stdin = null,
        IReadOnlySet<int>? successExitCodes = null,
        CancellationToken cancellationToken = default)
    {
        var allowed = successExitCodes ?? DefaultSuccessExitCodes;
        var psi = new ProcessStartInfo(GhPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["GH_PROMPT_DISABLED"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        psi.Environment["TERM"] = "dumb";

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await using (cancellationToken.Register(() => TryKill(process)))
        {
            if (stdin is not null)
            {
                var bytes = new UTF8Encoding(false).GetBytes(stdin);
                await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken);
            }

            process.StandardInput.Close();

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            await process.WaitForExitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var result = new GhResult(process.ExitCode, stdout, stderr);
            if (!allowed.Contains(result.ExitCode))
            {
                var message = stderr.Trim();
                if (message.Length == 0)
                {
                    message = $"gh {string.Join(' ', args)} terminou com código {result.ExitCode}";
                }

                throw new GhException(message, [.. args], result);
            }

            return result;
        }
    }

    private static void TryKill(Process process)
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
        }
    }
}
