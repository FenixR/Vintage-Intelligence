namespace VSModToolkit.Core.InstallRegistry;

public sealed record VsInstallProfile(
    string VersionId,
    string GamePath,
    string Tfm,
    string ApiFileVersion,
    string? Alias = null,
    string? DefaultDataPath = null,
    IReadOnlyList<string>? ModPaths = null,
    DateTimeOffset? IndexedAtUtc = null
)
{
    public IReadOnlyList<string> ModPaths { get; init; } = ModPaths ?? Array.Empty<string>();
}

internal sealed class InstallRegistryDocument
{
    public string? DefaultVersionId { get; set; }
    public List<VsInstallProfile> Installs { get; set; } = new();
}
