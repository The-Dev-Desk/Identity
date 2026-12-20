extern alias worker;
using Identity.Infrastructure.Images;
using Xunit;
using ImageRecoveryVerificationReport = worker::Identity.Worker.ImageRecoveryVerificationReport;

namespace Identity.IntegrationTests.Features;

/// <summary>Verifies operator-facing recovery-check outcomes.</summary>
public sealed class ImageRecoveryVerificationReportTests
{
    /// <summary>Untracked empty blobs require operator review rather than a successful exit.</summary>
    /// <param name="orphans">The number of untracked empty blobs.</param>
    /// <param name="exitCode">The expected process exit code.</param>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    public void ReportsCountsAndRequiresReviewForUntrackedBlobs(long orphans, int exitCode)
    {
        using var output = new StringWriter();
        var result = new ImageRestoreVerificationResult(5, orphans);
        Assert.Equal(exitCode, ImageRecoveryVerificationReport.Write(output, result));
        Assert.Contains($"Checked 5 image slots; found {orphans} empty untracked blobs.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Other recovery and deletion safeguards remain required.", output.ToString(), StringComparison.Ordinal);
    }
}
