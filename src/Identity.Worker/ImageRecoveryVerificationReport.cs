using Identity.Infrastructure.Images;

namespace Identity.Worker;

/// <summary>Reports a read-only image recovery check without exposing slot identifiers.</summary>
internal static class ImageRecoveryVerificationReport
{
    /// <summary>Writes the result and returns a nonzero exit code for untracked tombstones.</summary>
    /// <param name="output">The operator-facing output.</param>
    /// <param name="result">The completed verification result.</param>
    /// <returns>Zero when no untracked blobs were found, otherwise two.</returns>
    internal static int Write(TextWriter output, ImageRestoreVerificationResult result)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(result);
        output.WriteLine($"Checked {result.SlotsChecked} image slots; found {result.EmptyOrphanBlobs} empty untracked blobs. Other recovery and deletion safeguards remain required.");
        return result.EmptyOrphanBlobs == 0 ? 0 : 2;
    }
}
