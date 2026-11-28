using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Dsh.Boot;
using Dsh.Runtime;

namespace Dsh.Envira;

/** Resolves or downloads and SHA-256 verifies the user-level software manager binary under HarnessHome. */
public static class EnviraBootstrapper
{
    private const string BinaryName = "envira";
    private const string ChecksumsAsset = "SHA256SUMS";
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

    public static bool IsSupportedPlatform
        => (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture is Architecture.X64 or Architecture.Arm64)
            || (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64);

    public static string AssetNameForCurrentPlatform()
    {
        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => "envira-x86_64-linux",
                Architecture.Arm64 => "envira-aarch64-linux",
                _ => throw new PlatformNotSupportedException($"Unsupported Linux architecture: {RuntimeInformation.OSArchitecture}"),
            };
        }
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64)
            return "envira-aarch64-macos";
        throw new PlatformNotSupportedException("Native software management requires Linux (x86_64/aarch64) or Apple Silicon macOS; on Windows, add and select a WSL machine.");
    }

    public static string ManagedBinaryPath(HarnessHome home)
        => Path.Combine(home.Root, "tools", BinaryName, BinaryName);

    public static string? ResolveExisting(EnviraOptions options, HarnessHome home)
    {
        if (!string.IsNullOrWhiteSpace(options.Executable))
        {
            var configured = ResolveCommand(options.Executable.Trim());
            if (configured is not null)
                return configured;
        }
        if (ResolveOnPath(BinaryName) is { } onPath)
            return onPath;
        var managed = ManagedBinaryPath(home);
        return IsExecutableFile(managed) ? managed : null;
    }

    public static (string AssetUrl, string ChecksumsUrl) ReleaseUrls(EnviraOptions options, string assetName)
    {
        var baseUrl = (string.IsNullOrWhiteSpace(options.ReleaseBaseUrl) ? EnviraOptions.DefaultReleaseBaseUrl : options.ReleaseBaseUrl).TrimEnd('/');
        var version = string.IsNullOrWhiteSpace(options.ReleaseVersion) ? EnviraOptions.DefaultReleaseVersion : options.ReleaseVersion.Trim();
        if (string.Equals(version, EnviraOptions.DefaultReleaseVersion, StringComparison.OrdinalIgnoreCase))
            return ($"{baseUrl}/latest/download/{assetName}", $"{baseUrl}/latest/download/{ChecksumsAsset}");
        var tag = version.StartsWith('v') ? version : $"v{version}";
        return ($"{baseUrl}/download/{tag}/{assetName}", $"{baseUrl}/download/{tag}/{ChecksumsAsset}");
    }

    public static string ParseSha256Sums(string checksumsText, string assetName)
    {
        foreach (var rawLine in checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                continue;
            var hash = parts[0].Trim();
            var file = parts[1].Trim().TrimStart('*');
            if (hash.Length == 64 && hash.All(char.IsAsciiHexDigit)
                && string.Equals(Path.GetFileName(file), assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        throw new InvalidDataException($"SHA-256 checksum entry for {assetName} was not found in {ChecksumsAsset}.");
    }

    public static async Task<string> EnsureAsync(
        EnviraOptions options,
        HarnessHome home,
        OutboundProxy? proxy = null,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<(byte[] Binary, string Sha256Hex)>>? downloader = null)
    {
        if (ResolveExisting(options, home) is { } existing)
            return existing;
        if (!IsSupportedPlatform)
            throw new PlatformNotSupportedException("Native software management requires Linux (x86_64/aarch64) or Apple Silicon macOS; on Windows, add and select a WSL machine.");
        if (!options.AutoBootstrap)
            throw new InvalidOperationException("The software manager binary was not found and automatic download is disabled.");

        var asset = AssetNameForCurrentPlatform();
        var (assetUrl, checksumsUrl) = ReleaseUrls(options, asset);
        progress?.Invoke($"Downloading {asset}...");
        var (binary, expectedHash) = downloader is not null
            ? await downloader(assetUrl, cancellationToken).ConfigureAwait(false)
            : await DownloadWithChecksumAsync(asset, assetUrl, checksumsUrl, proxy, cancellationToken).ConfigureAwait(false);

        var actualHash = Convert.ToHexStringLower(SHA256.HashData(binary));
        if (!string.Equals(actualHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum verification failed for {asset}: expected {expectedHash}, got {actualHash}.");

        var target = ManagedBinaryPath(home);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{BinaryName}-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, binary, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(temp, target, overwrite: true);
            progress?.Invoke($"Installed to {target}");
            return target;
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    private static async Task<(byte[] Binary, string Sha256Hex)> DownloadWithChecksumAsync(
        string asset,
        string assetUrl,
        string checksumsUrl,
        OutboundProxy? proxy,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);
        using var handler = proxy?.CreateHandler();
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        var checksumsTask = http.GetStringAsync(checksumsUrl, timeout.Token);
        var binaryTask = http.GetByteArrayAsync(assetUrl, timeout.Token);
        await Task.WhenAll(checksumsTask, binaryTask).ConfigureAwait(false);
        var expected = ParseSha256Sums(await checksumsTask.ConfigureAwait(false), asset);
        return (await binaryTask.ConfigureAwait(false), expected);
    }

    private static string? ResolveCommand(string executable)
        => Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar)
            ? IsExecutableFile(executable) ? Path.GetFullPath(executable) : null
            : ResolveOnPath(executable);

    private static string? ResolveOnPath(string executable)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, executable);
            if (IsExecutableFile(candidate))
                return candidate;
        }
        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows())
            return true;
        const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & anyExecute) != 0;
    }
}
