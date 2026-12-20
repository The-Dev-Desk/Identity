using System.Data;
using System.Security.Cryptography;
using System.Transactions;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Images;

/// <summary>Checks current blobs and recorded blob versions against a quiesced database's image evidence.</summary>
public static class ImageRestoreVerifier
{
    /// <summary>Checks all recorded slots without changing SQL or blob storage.</summary>
    /// <param name="connectionString">The restricted image-evidence reader connection.</param>
    /// <param name="expectedDatabase">The exact database name selected for verification.</param>
    /// <param name="container">The image container selected for verification.</param>
    /// <param name="expectedContainerUri">The exact expected container URI without credentials or query parameters.</param>
    /// <param name="cancellationToken">A token for cancelling verification.</param>
    /// <returns>Current slot, historical version, and untracked blob verification counts.</returns>
    public static async Task<ImageRestoreVerificationResult> VerifyAsync(string connectionString, string expectedDatabase,
        BlobContainerClient container, Uri expectedContainerUri, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDatabase);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(expectedContainerUri);
        if (!expectedContainerUri.IsAbsoluteUri || !string.IsNullOrEmpty(expectedContainerUri.UserInfo) ||
            !string.IsNullOrEmpty(expectedContainerUri.Query) || !string.IsNullOrEmpty(expectedContainerUri.Fragment) ||
            !string.Equals(expectedContainerUri.AbsoluteUri, container.Uri.AbsoluteUri, StringComparison.Ordinal))
            throw new InvalidOperationException("The image container does not match the expected container URI.");
        if (Transaction.Current is not null)
            throw new InvalidOperationException("Image restore verification requires an independent connection.");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var identity = new SqlCommand("SELECT DB_NAME();", connection))
        {
            if (await identity.ExecuteScalarAsync(cancellationToken) is not string database ||
                !string.Equals(database, expectedDatabase, StringComparison.Ordinal))
                throw new InvalidOperationException("The image verification database does not match the expected database.");
        }
        if (!(await container.ExistsAsync(cancellationToken)).Value)
            throw new InvalidOperationException("The configured image container is unavailable.");

        byte? afterKind = null;
        Guid? afterOwner = null;
        long count = 0;
        long historicalVersionsVerified = 0;
        long slotsWithoutVerifiedHistoricalVersion = 0;
        while (true)
        {
            var slots = new List<ImageEvidence>();
            await using (var command = new SqlCommand("dbo.usp_ListImageRecoveryEvidence", connection)
            {
                CommandType = CommandType.StoredProcedure
            })
            {
                command.Parameters.Add("@AfterKind", SqlDbType.TinyInt).Value = afterKind is null ? DBNull.Value : afterKind.Value;
                command.Parameters.Add("@AfterOwnerId", SqlDbType.UniqueIdentifier).Value = afterOwner is null ? DBNull.Value : afterOwner.Value;
                command.Parameters.Add("@Limit", SqlDbType.Int).Value = 100;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    slots.Add(new ImageEvidence(reader.GetByte(0), reader.GetGuid(1), reader.GetBoolean(2),
                        reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5)));
            }
            if (slots.Count == 0)
            {
                if (count == 0)
                    throw new InvalidOperationException("No image slots were found; verify the restored database and image inventory independently.");
                break;
            }
            foreach (var slot in slots)
            {
                try
                {
                    if (await VerifySlotAsync(container, slot, cancellationToken))
                        historicalVersionsVerified = checked(historicalVersionsVerified + 1);
                    else
                        slotsWithoutVerifiedHistoricalVersion = checked(slotsWithoutVerifiedHistoricalVersion + 1);
                }
                catch (InvalidOperationException exception)
                {
                    throw new InvalidOperationException(
                        $"Image recovery verification failed at slot {checked(count + 1)}: {exception.Message}", exception);
                }
                count = checked(count + 1);
            }
            afterKind = slots[^1].Kind;
            afterOwner = slots[^1].OwnerId;
        }
        var emptyOrphans = await CheckCurrentOrphansAsync(connection, container, cancellationToken);
        var historicalOrphans = await CheckHistoricalOrphansAsync(connection, container, cancellationToken);
        var (snapshots, softDeleted) = await CheckRetainedOrphansAsync(connection, container, cancellationToken);
        return new ImageRestoreVerificationResult(count, emptyOrphans, historicalVersionsVerified,
            slotsWithoutVerifiedHistoricalVersion)
        {
            UntrackedHistoricalVersions = historicalOrphans,
            UntrackedSnapshots = snapshots,
            UntrackedSoftDeleted = softDeleted
        };
    }

    private static async Task<long> CheckCurrentOrphansAsync(SqlConnection connection, BlobContainerClient container,
        CancellationToken cancellationToken)
    {
        long emptyOrphans = 0;
        await using var command = new SqlCommand("dbo.usp_ImageRecoverySlotExists", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        var kind = command.Parameters.Add("@Kind", SqlDbType.TinyInt);
        var owner = command.Parameters.Add("@OwnerId", SqlDbType.UniqueIdentifier);
        foreach (var (slotKind, prefix) in new[] { ((byte)0, "users/"), ((byte)1, "organizations/") })
        {
            kind.Value = slotKind;
            try
            {
                await foreach (var blob in container.GetBlobsAsync(
                    BlobTraits.None, BlobStates.None, prefix, cancellationToken))
                {
                    owner.Value = ParseOwnerId(blob.Name, prefix);
                    if (await command.ExecuteScalarAsync(cancellationToken) is not bool exists)
                        throw new InvalidOperationException("The image recovery inventory returned an unexpected result.");
                    if (!exists)
                    {
                        if (blob.Properties.ContentLength != 0)
                            throw new InvalidOperationException("An untracked image blob has content or an unknown length.");
                        emptyOrphans = checked(emptyOrphans + 1);
                    }
                }
            }
            catch (RequestFailedException)
            {
                throw new InvalidOperationException("The current image blob inventory could not be read.");
            }
        }
        return emptyOrphans;
    }

    private static async Task<long> CheckHistoricalOrphansAsync(SqlConnection connection, BlobContainerClient container,
        CancellationToken cancellationToken)
    {
        long untrackedVersions = 0;
        await using var command = new SqlCommand("dbo.usp_ImageRecoverySlotExists", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        var kind = command.Parameters.Add("@Kind", SqlDbType.TinyInt);
        var owner = command.Parameters.Add("@OwnerId", SqlDbType.UniqueIdentifier);
        foreach (var (slotKind, prefix) in new[] { ((byte)0, "users/"), ((byte)1, "organizations/") })
        {
            kind.Value = slotKind;
            Guid? lastOwner = null;
            var lastOwnerExists = false;
            try
            {
                await foreach (var blob in container.GetBlobsAsync(
                    BlobTraits.None, BlobStates.Version, prefix, cancellationToken))
                {
                    if (blob.VersionId is null || blob.IsLatestVersion == true)
                        continue;
                    var ownerId = ParseOwnerId(blob.Name, prefix);
                    if (lastOwner != ownerId)
                    {
                        owner.Value = ownerId;
                        if (await command.ExecuteScalarAsync(cancellationToken) is not bool exists)
                            throw new InvalidOperationException("The image recovery inventory returned an unexpected result.");
                        lastOwner = ownerId;
                        lastOwnerExists = exists;
                    }
                    if (!lastOwnerExists)
                        untrackedVersions = checked(untrackedVersions + 1);
                }
            }
            catch (RequestFailedException)
            {
                throw new InvalidOperationException("The historical image blob inventory could not be read.");
            }
        }
        return untrackedVersions;
    }

    private static async Task<(long Snapshots, long SoftDeleted)> CheckRetainedOrphansAsync(
        SqlConnection connection, BlobContainerClient container, CancellationToken cancellationToken)
    {
        long snapshots = 0;
        long softDeleted = 0;
        await using var command = new SqlCommand("dbo.usp_ImageRecoverySlotExists", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        var kind = command.Parameters.Add("@Kind", SqlDbType.TinyInt);
        var owner = command.Parameters.Add("@OwnerId", SqlDbType.UniqueIdentifier);
        foreach (var (slotKind, prefix) in new[] { ((byte)0, "users/"), ((byte)1, "organizations/") })
        {
            kind.Value = slotKind;
            Guid? lastOwner = null;
            var lastOwnerExists = false;
            try
            {
                await foreach (var blob in container.GetBlobsAsync(
                    BlobTraits.None, BlobStates.Snapshots | BlobStates.Deleted | BlobStates.Version, prefix, cancellationToken))
                {
                    var isSnapshot = !string.IsNullOrEmpty(blob.Snapshot);
                    if (!isSnapshot && !blob.Deleted)
                        continue;
                    var ownerId = ParseOwnerId(blob.Name, prefix);
                    if (lastOwner != ownerId)
                    {
                        owner.Value = ownerId;
                        if (await command.ExecuteScalarAsync(cancellationToken) is not bool exists)
                            throw new InvalidOperationException("The image recovery inventory returned an unexpected result.");
                        lastOwner = ownerId;
                        lastOwnerExists = exists;
                    }
                    if (!lastOwnerExists)
                    {
                        if (isSnapshot) snapshots = checked(snapshots + 1);
                        if (blob.Deleted) softDeleted = checked(softDeleted + 1);
                    }
                }
            }
            catch (RequestFailedException)
            {
                throw new InvalidOperationException("The retained image blob inventory could not be read.");
            }
        }
        return (snapshots, softDeleted);
    }

    private static Guid ParseOwnerId(string blobName, string prefix)
    {
        var name = blobName[prefix.Length..];
        if (!Guid.TryParseExact(name, "N", out var id) || id == Guid.Empty ||
            !string.Equals(name, id.ToString("N"), StringComparison.Ordinal))
            throw new InvalidOperationException("An image blob has an unexpected name.");
        return id;
    }

    private static async Task<bool> VerifySlotAsync(
        BlobContainerClient container, ImageEvidence slot, CancellationToken cancellationToken)
    {
        if (slot.Pending || slot.Hash is not { Length: 32 } || slot.OwnerId == Guid.Empty)
            throw new InvalidOperationException("An image slot is pending or lacks valid recovery evidence.");
        var prefix = slot.Kind switch
        {
            0 => "users",
            1 => "organizations",
            _ => throw new InvalidOperationException("An image slot has an invalid owner kind.")
        };
        var blob = container.GetBlobClient($"{prefix}/{slot.OwnerId:N}");
        var recordedVersionVerified = await VerifyRecordedVersionAsync(blob, slot, cancellationToken);
        try
        {
            using var download = (await blob.DownloadStreamingAsync(cancellationToken: cancellationToken)).Value;
            var length = download.Details.ContentLength;
            if (length is < 0 or > ImageNormalizer.MaximumInputBytes || slot.HasImage != (length > 0))
                throw new InvalidOperationException("An image blob has an unexpected length or presence state.");
            var content = new byte[(int)length];
            await download.Content.ReadExactlyAsync(content, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), slot.Hash))
                throw new InvalidOperationException(recordedVersionVerified
                    ? "The current image blob differs from SQL, but its recorded blob version is available and matches."
                    : "The current image blob does not match its recorded SQL fingerprint.");
        }
        catch (RequestFailedException)
        {
            throw new InvalidOperationException("An image blob could not be read for recovery verification.");
        }
        return recordedVersionVerified;
    }

    private static async Task<bool> VerifyRecordedVersionAsync(
        BlobClient blob, ImageEvidence slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.VersionId))
            return false;
        if (slot.VersionId.Length > 256)
            throw new InvalidOperationException("An image slot has an invalid recorded blob version identifier.");
        try
        {
            using var download = (await blob.WithVersion(slot.VersionId)
                .DownloadStreamingAsync(cancellationToken: cancellationToken)).Value;
            var length = download.Details.ContentLength;
            if (length is < 0 or > ImageNormalizer.MaximumInputBytes)
                throw new InvalidOperationException("A recorded image blob version has an unexpected length.");
            var content = new byte[(int)length];
            await download.Content.ReadExactlyAsync(content, cancellationToken);
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), slot.Hash!);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return false;
        }
        catch (RequestFailedException)
        {
            throw new InvalidOperationException("A recorded image blob version could not be read.");
        }
    }

    private sealed record ImageEvidence(byte Kind, Guid OwnerId, bool HasImage, bool Pending, string? VersionId, byte[]? Hash);
}

/// <summary>Summarizes a read-only comparison of SQL image slots and current blobs.</summary>
/// <param name="SlotsChecked">The number of SQL slots whose current blob content matched.</param>
/// <param name="EmptyOrphanBlobs">The number of empty current blobs without matching SQL slots.</param>
/// <param name="HistoricalVersionsVerified">The number of recorded historical blob versions that matched.</param>
/// <param name="SlotsWithoutVerifiedHistoricalVersion">The number of slots lacking a matching recorded historical version.</param>
public sealed record ImageRestoreVerificationResult(
    long SlotsChecked, long EmptyOrphanBlobs, long HistoricalVersionsVerified, long SlotsWithoutVerifiedHistoricalVersion)
{
    /// <summary>Gets the number of active historical versions without matching SQL image slots.</summary>
    public long UntrackedHistoricalVersions { get; init; }

    /// <summary>Gets the number of listed snapshots without matching SQL image slots.</summary>
    public long UntrackedSnapshots { get; init; }

    /// <summary>Gets the number of listed soft-deleted items without matching SQL image slots.</summary>
    public long UntrackedSoftDeleted { get; init; }
}
