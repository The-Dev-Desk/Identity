using Azure.Storage.Blobs;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Identity.Infrastructure.Persistence.Users.Deletion;

/// <summary>Connection settings for guarded local account deletion.</summary>
public sealed class DevelopmentAccountDeletionConnections
{
    /// <summary>Creates settings for the three dedicated SQL roles and an existing external journal.</summary>
    /// <param name="mutation">The account mutation connection string.</param>
    /// <param name="accountRecovery">The account recovery connection string.</param>
    /// <param name="organizationRecovery">The organization recovery connection string.</param>
    /// <param name="journalPath">The absolute path of the existing external journal.</param>
    /// <param name="recoveryGeneration">The generation configured for this host.</param>
    public DevelopmentAccountDeletionConnections(string mutation, string accountRecovery, string organizationRecovery,
        string journalPath, long recoveryGeneration = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutation);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountRecovery);
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationRecovery);
        if (string.IsNullOrWhiteSpace(journalPath) || !Path.IsPathFullyQualified(journalPath))
            throw new ArgumentException("The existing journal path must be absolute.", nameof(journalPath));
        if (recoveryGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(recoveryGeneration));
        Mutation = mutation;
        AccountRecovery = accountRecovery;
        OrganizationRecovery = organizationRecovery;
        JournalPath = Path.GetFullPath(journalPath);
        RecoveryGeneration = recoveryGeneration;
    }

    /// <summary>Gets the account mutation connection string.</summary>
    internal string Mutation { get; }

    /// <summary>Gets the account recovery connection string.</summary>
    internal string AccountRecovery { get; }

    /// <summary>Gets the organization recovery connection string.</summary>
    internal string OrganizationRecovery { get; }

    /// <summary>Gets the external deletion journal path.</summary>
    internal string JournalPath { get; }

    /// <summary>Gets the generation the deletion host must present.</summary>
    internal long RecoveryGeneration { get; }

    /// <summary>Verifies the mutation principal targets the guarded database and can execute its required procedures.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="runtime">The verified development deletion runtime.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task VerifyMutationTargetAsync(DevelopmentDeletionRuntime runtime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!runtime.TryGetVerifiedIdentity(out var server, out var database))
            throw new InvalidOperationException("The enrolled database has not passed the startup guard.");
        await using var connection = new SqlConnection(DevelopmentDeletionRuntime.ValidateLocalConnection(Mutation));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), DB_NAME(),
                HAS_PERMS_BY_NAME(N'dbo.usp_PrepareAccountDeletionForUser', N'OBJECT', N'EXECUTE'),
                HAS_PERMS_BY_NAME(N'dbo.usp_CompleteAccountDeletionChecked', N'OBJECT', N'EXECUTE');
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1) ||
            reader.GetString(0) != server || reader.GetString(1) != database ||
            reader.IsDBNull(2) || reader.IsDBNull(3) || reader.GetInt32(2) != 1 || reader.GetInt32(3) != 1)
            throw new InvalidOperationException("The account deletion mutation connection is not authorized for the guarded database.");
    }
}

/// <summary>Registers, but does not activate or schedule, local account deletion.</summary>
public static class DevelopmentAccountDeletionRegistration
{
    /// <summary>Registers only the guarded request queue; it cannot perform provider deletion.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="environment">The host environment, which must be Development.</param>
    /// <param name="connections">The dedicated database and journal settings.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddDevelopmentAccountDeletionQueue(this IServiceCollection services,
        IHostEnvironment environment, DevelopmentAccountDeletionConnections connections)
    {
        Validate(services, environment, connections);
        services.AddScoped<DevelopmentAccountDeletionRuntime>(provider => new DevelopmentAccountDeletionRuntime(
            connections, provider.GetRequiredService<IDevelopmentAccountDeletionGate>(), null, null,
            provider.GetService<IDeletionJournal>()));
        services.AddScoped<IDevelopmentAccountDeletionQueue>(provider => provider.GetRequiredService<DevelopmentAccountDeletionRuntime>());
        return services;
    }

    /// <summary>Registers scoped queue and recovery operations for an explicitly guarded Development host.</summary>
    /// <remarks>The caller must separately register a trustworthy gate and provider; this method does not register either.</remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="environment">The host environment, which must be Development.</param>
    /// <param name="connections">The dedicated database and journal settings.</param>
    /// <param name="imageContainer">The image container when image storage is enabled.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddDevelopmentAccountDeletionPersistence(this IServiceCollection services,
        IHostEnvironment environment, DevelopmentAccountDeletionConnections connections, BlobContainerClient? imageContainer = null)
    {
        Validate(services, environment, connections);
        services.AddScoped<DevelopmentAccountDeletionRuntime>(provider => new DevelopmentAccountDeletionRuntime(
            connections, provider.GetRequiredService<IDevelopmentAccountDeletionGate>(),
            provider.GetRequiredService<IIdentityDeletionProvider>(), imageContainer,
            provider.GetService<IDeletionJournal>()));
        services.AddScoped<IDevelopmentAccountDeletionQueue>(provider => provider.GetRequiredService<DevelopmentAccountDeletionRuntime>());
        services.AddScoped<IDevelopmentAccountDeletionRecovery>(provider => provider.GetRequiredService<DevelopmentAccountDeletionRuntime>());
        return services;
    }

    private static void Validate(IServiceCollection services, IHostEnvironment environment, DevelopmentAccountDeletionConnections connections)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(connections);
        if (!environment.IsDevelopment())
            throw new InvalidOperationException("Account deletion persistence is restricted to Development.");
        if (!File.Exists(connections.JournalPath))
            throw new InvalidOperationException("The initialized deletion journal is missing.");
    }
}

/// <summary>Coordinates guarded account deletion requests and recovery batches.</summary>
internal sealed class DevelopmentAccountDeletionRuntime : IDevelopmentAccountDeletionQueue, IDevelopmentAccountDeletionRecovery, IAsyncDisposable
{
    private readonly IdentityDbContext mutation;
    private readonly IdentityDbContext accountRecovery;
    private readonly IdentityDbContext organizationRecovery;
    private readonly IDevelopmentAccountDeletionGate gate;
    private readonly AccountDeletionCoordinator coordinator;

    /// <summary>Creates the guarded deletion runtime.</summary>
    /// <param name="connections">The dedicated database and journal settings.</param>
    /// <param name="gate">The deletion and recovery guard.</param>
    /// <param name="provider">The identity deletion provider, when available.</param>
    /// <param name="imageContainer">The image container when image storage is enabled.</param>
    /// <param name="evidenceJournal">The external journal when protected evidence storage is enabled.</param>
    public DevelopmentAccountDeletionRuntime(DevelopmentAccountDeletionConnections connections,
        IDevelopmentAccountDeletionGate gate, IIdentityDeletionProvider? provider, BlobContainerClient? imageContainer = null,
        IDeletionJournal? evidenceJournal = null)
    {
        this.gate = gate;
        mutation = Context(connections.Mutation);
        accountRecovery = Context(connections.AccountRecovery);
        organizationRecovery = Context(connections.OrganizationRecovery);
        var imageCleanup = imageContainer is null ? null :
            new ImagePurge(new SqlImagePurgeStore(mutation, ImageOwnerKind.User), new ImageBlobStore(imageContainer));
        coordinator = new AccountDeletionCoordinator(mutation, accountRecovery, organizationRecovery, provider, connections.JournalPath,
            imageCleanup, evidenceJournal, connections.RecoveryGeneration);
    }

    /// <inheritdoc />
    public async Task<AccountDeletionPreparationStatus> EnqueueAsync(Guid userId, string issuer, string subject,
        string correlationId, CancellationToken cancellationToken)
    {
        EnsureAccepting();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, gate.RevocationToken);
        var result = await coordinator.PrepareAsync(Guid.NewGuid(), userId, issuer, subject, correlationId, linked.Token);
        EnsureAccepting();
        return result.Status;
    }

    /// <inheritdoc />
    public async Task<DevelopmentAccountDeletionBatch> ProcessBatchAsync(Guid? afterOperationId, int limit,
        TimeSpan perRequestTimeout, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, gate.RevocationToken);
        var processor = new AccountDeletionRecoveryProcessor(coordinator);
        var attempted = 0;
        var failed = 0;
        var cursor = afterOperationId;
        while (attempted < limit)
        {
            if (!gate.CanRunRecovery || gate.RevocationToken.IsCancellationRequested)
                throw new InvalidOperationException("Guarded account recovery is unavailable.");
            var result = await processor.ProcessBatchAsync(cursor, 1, perRequestTimeout, linked.Token);
            attempted += result.Attempted;
            failed += result.Failed;
            cursor = result.NextCursor;
            if (result.Attempted == 0)
                break;
        }
        return new DevelopmentAccountDeletionBatch(attempted, failed, cursor);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await mutation.DisposeAsync();
        await accountRecovery.DisposeAsync();
        await organizationRecovery.DisposeAsync();
    }

    private void EnsureAccepting()
    {
        if (!gate.IsGuardActive || !gate.IsRetryWorkerActive || gate.RevocationToken.IsCancellationRequested)
            throw new InvalidOperationException("Guarded account deletion is unavailable.");
    }

    private static IdentityDbContext Context(string connectionString) => new(new DbContextOptionsBuilder<IdentityDbContext>()
        .UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable)).Options);
}
