using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.Patches;

public sealed record VsPatchDependency(string ModId, bool Invert = false);

public sealed record VsPatchCondition(string When, string? IsValue = null, bool UseValue = false);

public sealed record VsJsonPatch(
    string Op,
    string Path,
    JToken? Value = null,
    string? FromPath = null,
    string? File = null,
    string? Side = null,
    bool Enabled = true,
    IReadOnlyList<VsPatchDependency>? DependsOn = null,
    VsPatchCondition? Condition = null);

public enum PatchOutcomeStatus
{
    Applied,
    SkippedDisabled,
    SkippedSide,
    SkippedDependsOn,
    SkippedCondition,
    TargetFileNotFound,
    InvalidPointerPath,
    OperationError
}

public sealed record PatchOutcomeEntry(
    string SourceModId,
    string PatchFile,
    int PatchIndex,
    string Op,
    string TargetAsset,
    string PointerPath,
    PatchOutcomeStatus Status,
    string Message);

public sealed record ModifiedAssetDiff(
    string AssetPath,
    IReadOnlyList<string> ModifiedByMods,
    string BeforeJson,
    string AfterJson,
    string UnifiedDiff);

public sealed record PatchSimulationReport(
    string ModPath,
    string TargetModId,
    string TargetVersion,
    string SimulatedSide,
    IReadOnlyList<string> LoadOrder,
    IReadOnlyList<PatchOutcomeEntry> Entries,
    IReadOnlyList<ModifiedAssetDiff> ModifiedAssets)
{
    public int AppliedCount => Entries.Count(e => e.Status == PatchOutcomeStatus.Applied);
    public int SkippedCount => Entries.Count(e => e.Status is PatchOutcomeStatus.SkippedDisabled or PatchOutcomeStatus.SkippedSide or PatchOutcomeStatus.SkippedDependsOn or PatchOutcomeStatus.SkippedCondition);
    public int NotFoundCount => Entries.Count(e => e.Status == PatchOutcomeStatus.TargetFileNotFound);
    public int ErrorCount => Entries.Count(e => e.Status is PatchOutcomeStatus.InvalidPointerPath or PatchOutcomeStatus.OperationError);
}

public sealed class PatchPathNotFoundException : Exception
{
    public PatchPathNotFoundException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class PatchApplicationException : Exception
{
    public PatchApplicationException(string message, Exception? inner = null) : base(message, inner) { }
}
