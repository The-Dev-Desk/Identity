extern alias worker;
using Identity.Infrastructure.Images;
using Xunit;
using ImageRecoveryVerificationReport = worker::Identity.Worker.ImageRecoveryVerificationReport;

namespace Identity.IntegrationTests.Features;

/// <summary>Verifies operator-facing recovery-check outcomes.</summary>
public sealed class ImageRecoveryVerificationReportTests
{
    /// <summary>Recovery evidence gaps require operator review rather than a successful exit.</summary>
    /// <param name="orphans">The number of untracked empty blobs.</param>
    /// <param name="unverifiedVersions">The number of slots without a matching recorded blob version.</param>
    /// <param name="untrackedVersions">The number of historical versions without a matching SQL slot.</param>
    /// <param name="exitCode">The expected process exit code.</param>
    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(1, 0, 0, 2)]
    [InlineData(0, 1, 0, 2)]
    [InlineData(0, 0, 1, 2)]
    public void ReportsCountsAndRequiresReviewForUnverifiedRecoveryEvidence(
        long orphans, long unverifiedVersions, long untrackedVersions, int exitCode)
    {
        using var output = new StringWriter();
        var result = new ImageRestoreVerificationResult(5, orphans, 5 - unverifiedVersions, unverifiedVersions)
        {
            UntrackedHistoricalVersions = untrackedVersions
        };
        Assert.Equal(exitCode, ImageRecoveryVerificationReport.Write(output, result));
        Assert.Contains($"Checked 5 current image slots; verified {5 - unverifiedVersions} recorded blob versions; " +
            $"{unverifiedVersions} slots lack a verified historical version; found {orphans} empty untracked blobs " +
            $"and {untrackedVersions} untracked historical versions;",
            output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Other recovery and deletion safeguards remain required.", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Retained snapshots and soft-deleted items require review even when other evidence matches.</summary>
    /// <param name="snapshots">The number of untracked snapshots.</param>
    /// <param name="softDeleted">The number of untracked soft-deleted items.</param>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void ReportsUntrackedRetainedItems(long snapshots, long softDeleted)
    {
        using var output = new StringWriter();
        var result = new ImageRestoreVerificationResult(1, 0, 1, 0)
        {
            UntrackedSnapshots = snapshots,
            UntrackedSoftDeleted = softDeleted
        };
        Assert.Equal(2, ImageRecoveryVerificationReport.Write(output, result));
        Assert.Contains($"{snapshots} untracked snapshots and {softDeleted} soft-deleted items", output.ToString(), StringComparison.Ordinal);
    }
}
