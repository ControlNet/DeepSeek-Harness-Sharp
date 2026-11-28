using System.Text.Json.Serialization;

namespace Dsh.Envira;

public sealed record EnviraRoute(
    int Entry,
    string Via,
    string Scope,
    string Key);

public sealed record EnviraItemStatus(
    string Id,
    string Kind,
    string Category,
    string Label,
    bool Present,
    string? Version = null,
    [property: JsonPropertyName("method_version")] string? MethodVersion = null,
    string? Ownership = null,
    string? Path = null,
    bool Desired = false,
    bool Seen = false,
    string? Via = null,
    string? Scope = null,
    EnviraRoute? Route = null,
    string? Latest = null,
    [property: JsonPropertyName("latest_error")] string? LatestError = null,
    string? Reason = null,
    [property: JsonPropertyName("last_error")] string? LastError = null);

public sealed record EnviraPlanStep(
    string Label,
    string? Cmd = null);

public sealed record EnviraPlanUnit(
    string Id,
    string Kind,
    string Action,
    string Via,
    string Scope,
    IReadOnlyList<EnviraPlanStep> Steps,
    IReadOnlyList<string> Deps,
    string Reason);

public sealed record EnviraSkippedItem(
    string Id,
    string Reason);

public sealed record EnviraLowSpace(
    string Dir,
    [property: JsonPropertyName("free_bytes")] ulong FreeBytes);

public sealed record EnviraPlan(
    IReadOnlyList<EnviraPlanUnit> Units,
    IReadOnlyList<EnviraSkippedItem> Skipped,
    [property: JsonPropertyName("needs_sudo")] bool NeedsSudo,
    [property: JsonPropertyName("low_space")] IReadOnlyList<EnviraLowSpace>? LowSpace = null);

public sealed record EnviraInstallInfo(
    string Channel,
    string Exe,
    string? Latest = null);

public sealed record EnviraFacts(
    string Os,
    [property: JsonPropertyName("distro_id")] string DistroId,
    [property: JsonPropertyName("distro_name")] string DistroName,
    string Arch,
    bool Wsl,
    [property: JsonPropertyName("user_mode")] bool UserMode);

public sealed record EnviraPathDir(
    string Dir,
    bool Exists);

/** Subset of `doctor --json` fields; omits `rc_duplicates` so shell exports are never retained or forwarded. */
public sealed record EnviraDoctor(
    string Envira,
    EnviraInstallInfo? Install,
    EnviraFacts Facts,
    IReadOnlyList<EnviraPathDir> Path);

public sealed record EnviraCatalogItem(
    string? Desc = null,
    string? Category = null);

public sealed record EnviraCatalogBundle(
    string? Name = null,
    string? Desc = null,
    IReadOnlyList<string>? Items = null,
    IReadOnlyList<string>? Bundles = null);

public sealed record EnviraCatalog(
    IReadOnlyDictionary<string, EnviraCatalogItem>? Tools = null,
    IReadOnlyDictionary<string, EnviraCatalogItem>? Configs = null,
    IReadOnlyDictionary<string, EnviraCatalogBundle>? Bundles = null);

public sealed record EnviraProbeOut(
    string Cmd,
    int Exit,
    string Output);

public sealed record EnviraExplain(
    EnviraItemStatus Item,
    string? Desc = null,
    EnviraProbeOut? Detect = null,
    EnviraPlan? Plan = null);

public sealed record EnviraRunEvent(
    string Event,
    int? Index = null,
    string? Id = null,
    string? Action = null,
    string? Via = null,
    string? Scope = null,
    string? Line = null,
    string? Outcome = null,
    string? Version = null,
    string? Error = null,
    string? Needs = null,
    double? Seconds = null,
    string? Message = null,
    string? Code = null,
    int? Ok = null,
    int? Total = null,
    IReadOnlyList<EnviraPlanUnit>? Units = null,
    IReadOnlyList<EnviraSkippedItem>? Skipped = null,
    [property: JsonPropertyName("needs_sudo")] bool? NeedsSudo = null);

public sealed record EnviraSnapshotItem(
    EnviraItemStatus Status,
    string? Description,
    IReadOnlyList<string> Bundles,
    bool IsRecommended);

public sealed record EnviraSnapshot(
    bool Available,
    bool PlatformSupported,
    string? ExecutablePath,
    string? Version,
    IReadOnlyList<EnviraSnapshotItem> Items);

public sealed class EnviraCommandException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
