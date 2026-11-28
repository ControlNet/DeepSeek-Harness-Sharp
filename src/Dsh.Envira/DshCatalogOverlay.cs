namespace Dsh.Envira;

/** Embedded supplemental catalog overlay and capability-to-item mapping. */
public static class DshCatalogOverlay
{
    private const string ResourceName = "Dsh.Envira.DshCatalogOverlay.toml";
    private const string OverlayFileName = "90-dsh.toml";

    public static IReadOnlyList<string> RecommendedIds { get; } =
    [
        "codex",
        "claude",
        "opencode",
        "kilo",
        "nodejs",
        "uv",
        "bun",
        "ripgrep",
        "fd",
        "gh",
        "git",
        "lazygit",
    ];

    private static readonly HashSet<string> RecommendedSet = new(RecommendedIds, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> CapabilityMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["codex"] = "codex",
        ["claude"] = "claude",
        ["claude-code"] = "claude",
        ["opencode"] = "opencode",
        ["kilo"] = "kilo",
        ["kilo-code"] = "kilo",
        ["npx"] = "nodejs",
        ["node"] = "nodejs",
        ["nodejs"] = "nodejs",
        ["npm"] = "nodejs",
        ["uvx"] = "uv",
        ["uv"] = "uv",
        ["bun"] = "bun",
        ["bunx"] = "bun",
        ["rg"] = "ripgrep",
        ["ripgrep"] = "ripgrep",
        ["fd"] = "fd",
        ["gh"] = "gh",
        ["git"] = "git",
        ["lazygit"] = "lazygit",
        ["texlab"] = "texlab",
    };

    public static bool IsRecommended(string id) => RecommendedSet.Contains(id);

    public static string? TryResolveItemId(string? capabilityOrCommand)
    {
        if (string.IsNullOrWhiteSpace(capabilityOrCommand))
            return null;
        return CapabilityMap.GetValueOrDefault(capabilityOrCommand.Trim());
    }

    public static string ReadEmbeddedOverlay()
    {
        using var stream = typeof(DshCatalogOverlay).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource {ResourceName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string EnsureOverlayFile(string? homeDirectory = null)
    {
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
        var directory = Path.Combine(home, ".config", "envira", "catalog.d");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, OverlayFileName);
        var desired = ReadEmbeddedOverlay();
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), desired, StringComparison.Ordinal))
            return path;
        File.WriteAllText(path, desired);
        return path;
    }
}
