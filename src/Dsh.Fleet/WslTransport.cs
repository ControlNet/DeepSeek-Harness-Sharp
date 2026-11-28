using System.Diagnostics;
using System.Text;

namespace Dsh.Fleet;

/** Runs commands and stdio host sessions inside a Windows WSL distribution via `wsl.exe --exec /bin/sh -c ...`. */
public sealed class WslTransport(MachineSpec machine, string? wslExecutablePath = null) : IRemoteMachineTransport
{
    private const string ExecutableName = "wsl.exe";
    private const string Utf8MessagesName = "WSL_UTF8";
    private const string Enabled = "1";

    public MachineSpec Machine => machine;

    public static bool IsAvailable(string? wslExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(wslExecutablePath))
            return File.Exists(wslExecutablePath);
        if (!OperatingSystem.IsWindows())
            return false;
        return File.Exists(Path.Combine(Environment.SystemDirectory, ExecutableName));
    }

    public static string ResolveExecutable(string? wslExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(wslExecutablePath))
            return File.Exists(wslExecutablePath)
                ? wslExecutablePath
                : throw new FileNotFoundException($"WSL executable not found: {wslExecutablePath}", wslExecutablePath);
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("WSL machines are supported only on Windows.");
        var path = Path.Combine(Environment.SystemDirectory, ExecutableName);
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"WSL is not installed ({path} not found); install it with `wsl.exe --install` from an elevated prompt.");
    }

    public static async Task<IReadOnlyList<string>> ListDistrosAsync(CancellationToken cancellationToken, string? wslExecutablePath = null)
    {
        if (!IsAvailable(wslExecutablePath))
            return [];
        var startInfo = new ProcessStartInfo(ResolveExecutable(wslExecutablePath))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment[Utf8MessagesName] = Enabled;
        startInfo.ArgumentList.Add("--list");
        startInfo.ArgumentList.Add("--quiet");
        var result = await SshTransport.CaptureProcessAsync(startInfo, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return [];
        var cleaned = result.StdOut.Replace("\0", "", StringComparison.Ordinal).Replace("\uFEFF", "", StringComparison.Ordinal);
        return cleaned
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => name.Length > 0)
            .ToList();
    }

    public static IRemoteMachineTransport Create(MachineSpec machine, FleetOptions options) => machine.Kind switch
    {
        MachineKinds.Wsl => new WslTransport(machine, options.WslExecutablePath),
        MachineKinds.Ssh or MachineKinds.Iroh => new SshTransport(machine, options.SshTransportAdapter),
        _ => throw new InvalidOperationException($"Machine \"{machine.Name}\" ({machine.Kind}) does not use a remote transport."),
    };

    internal SshCommandChannel OpenCommand(string command)
    {
        var startInfo = BuildStartInfo(command);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("failed to start wsl");
        var stderr = new StringBuilder();
        _ = SshTransport.DrainAsync(process.StandardError, stderr);
        return new SshCommandChannel(process, askPass: null, () => SshTransport.Describe(stderr));
    }

    public async Task<RemoteProcessResult> CaptureAsync(string command, CancellationToken cancellationToken)
    {
        var result = await SshTransport.CaptureProcessAsync(BuildStartInfo(command), cancellationToken).ConfigureAwait(false);
        return result with { TransportFailed = result.ExitCode is < 0 or > 255 };
    }

    public async Task<string> RunAsync(string command, CancellationToken cancellationToken)
    {
        var result = await CaptureAsync(command, cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0
            ? result.StdOut
            : throw new IOException($"{machine.Target} WSL command failed: {result.FailureDetail}");
    }

    public async Task UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken)
    {
        var destination = remotePath.StartsWith('/') || remotePath == "~" || remotePath.StartsWith("~/", StringComparison.Ordinal)
            ? RemoteShell.Quote(remotePath)
            : RemoteShell.Quote($"~/{remotePath.TrimStart('/')}");
        var script = $"set -e; target={destination}; mkdir -p \"$(dirname \"$target\")\"; cat > \"$target\"";
        var process = Process.Start(BuildStartInfo(script)) ?? throw new InvalidOperationException("failed to start wsl");
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await using (var source = File.OpenRead(localPath))
                    await source.CopyToAsync(process.StandardInput.BaseStream, cancellationToken).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                throw;
            }
            _ = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? "(no stderr)" : stderr.Trim();
                throw new IOException($"{machine.Target} WSL upload failed: {detail}");
            }
        }
    }

    public string CommandLine(string remoteCommand)
    {
        List<string> parts = [ExecutableName];
        if (!string.IsNullOrWhiteSpace(machine.WslDistro))
        {
            parts.Add("-d");
            parts.Add(RemoteShell.Quote(machine.WslDistro.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(machine.User))
        {
            parts.Add("-u");
            parts.Add(RemoteShell.Quote(machine.User.Trim()));
        }
        parts.Add("--exec");
        parts.Add("/bin/sh");
        parts.Add("-c");
        parts.Add(RemoteShell.Quote(remoteCommand));
        return string.Join(' ', parts);
    }

    private ProcessStartInfo BuildStartInfo(string command)
    {
        var startInfo = new ProcessStartInfo(ResolveExecutable(wslExecutablePath))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment[Utf8MessagesName] = Enabled;
        if (!string.IsNullOrWhiteSpace(machine.WslDistro))
        {
            startInfo.ArgumentList.Add("-d");
            startInfo.ArgumentList.Add(machine.WslDistro.Trim());
        }
        if (!string.IsNullOrWhiteSpace(machine.User))
        {
            startInfo.ArgumentList.Add("-u");
            startInfo.ArgumentList.Add(machine.User.Trim());
        }
        startInfo.ArgumentList.Add("--exec");
        startInfo.ArgumentList.Add("/bin/sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);
        return startInfo;
    }
}
