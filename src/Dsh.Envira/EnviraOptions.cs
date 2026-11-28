using Dsh.Plugins;

namespace Dsh.Envira;

/** Plugin configuration for the user-level software manager (bound from plugins."@deepseek-ai/dsh-envira"). */
[DshPluginSettings]
public sealed record EnviraOptions
{
    public const string DefaultReleaseBaseUrl = "https://github.com/ControlNet/envira/releases";
    public const string DefaultReleaseVersion = "latest";

    [DshPluginSettings(Name = "executable")]
    public string? Executable { get; init; }

    [DshPluginSettings(Name = "autoBootstrap")]
    public bool AutoBootstrap { get; init; } = true;

    [DshPluginSettings(Name = "releaseBaseUrl")]
    public string ReleaseBaseUrl { get; init; } = DefaultReleaseBaseUrl;

    [DshPluginSettings(Name = "releaseVersion")]
    public string ReleaseVersion { get; init; } = DefaultReleaseVersion;

    [DshPluginSettings(Name = "noRemoteCatalog")]
    public bool NoRemoteCatalog { get; init; }

    [DshPluginSettings(Name = "installOverlay")]
    public bool InstallOverlay { get; init; } = true;

    [DshPluginSettings(Name = "stepTimeoutSeconds")]
    public int? StepTimeoutSeconds { get; init; }

    [DshPluginSettings(Name = "retries")]
    public int? Retries { get; init; }

    [DshPluginSettings(Name = "jobs")]
    public int? Jobs { get; init; }

    [DshPluginSettings(Name = "extraCatalogPaths")]
    public List<string>? ExtraCatalogPaths { get; init; }
}
