using System.Data;
using System.Transactions;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Images;

/// <summary>Uses the image recovery procedures to read and complete pending operations.</summary>
/// <param name="db">The independent database context.</param>
internal sealed class SqlImagePendingStore(IdentityDbContext db) : IImagePendingQueue
{
    /// <summary>Lists a bounded page of recoverable operations without returning image bytes.</summary>
    /// <param name="after">The last operation from the previous page, if any.</param>
    /// <param name="limit">The maximum number of operations to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The next page of pending operations.</returns>
    public async Task<IReadOnlyList<ImageOperation>> ListAsync(ImageOperation? after, int limit, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        EnsureIndependent();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand("dbo.usp_ListPendingImages",
                (SqlConnection)db.Database.GetDbConnection()) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add("@AfterKind", SqlDbType.TinyInt).Value = after is null ? DBNull.Value : (byte)after.Kind;
            command.Parameters.Add("@AfterOwnerId", SqlDbType.UniqueIdentifier).Value = after is null ? DBNull.Value : after.OwnerId;
            command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var operations = new List<ImageOperation>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var kind = (ImageOwnerKind)reader.GetByte(0);
                if (kind is not (ImageOwnerKind.User or ImageOwnerKind.Organization))
                    throw new InvalidOperationException("The image recovery procedure returned an unknown owner kind.");
                operations.Add(new ImageOperation(kind, reader.GetGuid(1), reader.GetGuid(2)));
            }
            return operations;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadAsync(ImageOperation operation, CancellationToken cancellationToken)
    {
        EnsureIndependent();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand("dbo.usp_ReadPendingImage", operation);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is DBNull ? null : value as byte[]
                ?? throw new InvalidOperationException("The image recovery procedure returned an unexpected result.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(ImageOperation operation, string? blobVersionId, CancellationToken cancellationToken)
    {
        if (blobVersionId is not null && (string.IsNullOrWhiteSpace(blobVersionId) || blobVersionId.Length > 256))
            throw new ArgumentException("The blob version identifier is invalid.", nameof(blobVersionId));
        EnsureIndependent();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand("dbo.usp_CompleteImage", operation);
            command.Parameters.Add("@BlobVersionId", SqlDbType.NVarChar, 256).Value = (object?)blobVersionId ?? DBNull.Value;
            return await command.ExecuteScalarAsync(cancellationToken) is bool result
                ? result : throw new InvalidOperationException("The image completion procedure returned an unexpected result.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private SqlCommand CreateCommand(string procedure, ImageOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var command = new SqlCommand(procedure, (SqlConnection)db.Database.GetDbConnection()) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Kind", SqlDbType.TinyInt).Value = (byte)operation.Kind;
        command.Parameters.Add("@OwnerId", SqlDbType.UniqueIdentifier).Value = operation.OwnerId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = operation.OperationId;
        return command;
    }

    private void EnsureIndependent()
    {
        if (db.Database.CurrentTransaction is not null || Transaction.Current is not null)
            throw new InvalidOperationException("Image recovery requires an independent database transaction.");
    }
}
