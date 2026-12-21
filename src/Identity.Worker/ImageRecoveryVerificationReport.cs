using Identity.Infrastructure.Images;

namespace Identity.Worker;

/// <summary>Reports a read-only image recovery check without exposing slot identifiers.</summary>
internal static class ImageRecoveryVerificationReport
{
    /// <summary>Writes the result and returns a nonzero exit code when recovery evidence needs review.</summary>
    /// <param name="output">The operator-facing output.</param>
    /// <param name="result">The completed verification result.</param>
    /// <returns>Zero when no recovery evidence gaps are found, otherwise two.</returns>
    internal static int Write(TextWriter output, ImageRestoreVerificationResult result)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(result);
        output.WriteLine($"Checked {result.SlotsChecked} current image slots; verified {result.HistoricalVersionsVerified} recorded blob versions; " +
            $"{result.SlotsWithoutVerifiedHistoricalVersion} slots lack a verified historical version; found {result.EmptyOrphanBlobs} empty untracked blobs " +
            $"and {result.UntrackedHistoricalVersions} untracked historical versions; found {result.UntrackedSnapshots} untracked snapshots " +
            $"and {result.UntrackedSoftDeleted} soft-deleted items without SQL slots. " +
            "Other recovery and deletion safeguards remain required.");
        return result.EmptyOrphanBlobs == 0 && result.SlotsWithoutVerifiedHistoricalVersion == 0 &&
            result.UntrackedHistoricalVersions == 0 && result.UntrackedSnapshots == 0 && result.UntrackedSoftDeleted == 0 ? 0 : 2;
    }
}
