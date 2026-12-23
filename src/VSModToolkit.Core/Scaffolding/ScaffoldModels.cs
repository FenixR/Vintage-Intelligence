namespace VSModToolkit.Core.Scaffolding;

public sealed record ScaffoldRequest(
    string OutputDirectory,
    string ModId,
    string ModName,
    string TemplateType = "content",
    string Side = "Universal",
    string Version = "1.0.0",
    string Author = "ModAuthor",
    string Description = "",
    bool IncludeHarmony = false,
    bool Overwrite = false,
    bool IncludeNetworking = false);

public sealed record ScaffoldResult(
    string OutputDirectory,
    string ModId,
    string TemplateType,
    string Side,
    IReadOnlyList<string> CreatedFiles);
