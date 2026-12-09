using System.Diagnostics;

namespace Cntryl.Portia.Compiler.Benchmarks;

static class CompilerProcess
{
    public static async Task<string> RunAsync(string command, string[] arguments, string directory, CancellationToken ct)
    {
        var info = new ProcessStartInfo(command)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (command == "dotnet")
            info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";

        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start " + command);
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(command + " exited " + process.ExitCode + ":\n" + error + output);

        return output;
    }
}
