using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Provides independently authorized recovery and bounded organization deletion for local development.</summary>
public sealed class DevelopmentDeletionRuntime
{
    private readonly string applicationConnection;
    private readonly string organizationRecoveryConnection;
    private readonly string accountRecoveryConnection;
    private readonly string journalPath;
    private readonly DevelopmentDeletionEnrollment enrollment;
    private readonly IDeletionJournal journal;
    private readonly long recoveryGeneration;
    private (string Server, string Database)? verifiedIdentity;

    /// <summary>Creates a runtime for the enrolled user's fixed journal.</summary>
    /// <param name="applicationConnection">The connection used by the host being guarded.</param>
    /// <param name="organizationRecoveryConnection">The read-only organization recovery connection.</param>
    /// <param name="accountRecoveryConnection">The read-only account recovery connection.</param>
    /// <param name="enrollment">The host's active enrollment handle.</param>
    /// <param name="evidenceContainer">The independently protected evidence containers, when enabled.</param>
    /// <param name="minimumRetentionDays">The required locked retention period when evidence storage is enabled.</param>
    public DevelopmentDeletionRuntime(string applicationConnection, string organizationRecoveryConnection,
        string accountRecoveryConnection, DevelopmentDeletionEnrollment enrollment, DeletionEvidenceContainers? evidenceContainer = null,
        int? minimumRetentionDays = null)
    {
        if (!enrollment.IsEnrolled || !enrollment.IsActive)
            throw new InvalidOperationException("Development deletion has not been enrolled.");
        this.enrollment = enrollment;
        this.applicationConnection = Required(applicationConnection);
        this.organizationRecoveryConnection = Required(organizationRecoveryConnection);
        this.accountRecoveryConnection = Required(accountRecoveryConnection);
        journalPath = enrollment.JournalPath;
        if (evidenceContainer is not null && minimumRetentionDays is null)
            throw new ArgumentException("Evidence storage requires its minimum retention period.", nameof(minimumRetentionDays));
        if (evidenceContainer is null && minimumRetentionDays is not null)
            throw new ArgumentException("A retention period requires evidence storage.", nameof(evidenceContainer));
        journal = evidenceContainer is null
            ? new LocalDeletionJournal(journalPath)
            : new BlobDeletionJournal(evidenceContainer, minimumRetentionDays!.Value);
        recoveryGeneration = journal.GetRecoveryGeneration();
    }

    /// <summary>Gets the generation the host must present for deletion operations.</summary>
    public long RecoveryGeneration => recoveryGeneration;

    /// <summary>Verifies the enrolled journal and both deletion inventories before host exposure.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed only when recovery is safe.</returns>
    public async Task EnsureSafeAsync(CancellationToken cancellationToken)
    {
        EnsureActive();
        verifiedIdentity = null;
        await using var application = Context(applicationConnection);
        await using var organizations = Context(organizationRecoveryConnection);
        await using var accounts = Context(accountRecoveryConnection);
        await EnsureSameDatabaseAsync(application, organizations, cancellationToken);
        await new DevelopmentDeletionRecoveryGuard(organizations, accounts, journalPath, journal, recoveryGeneration)
            .EnsureSafeAsync(cancellationToken);
        verifiedIdentity = await DevelopmentDeletionRecoveryGuard.DatabaseIdentityAsync(application, cancellationToken);
    }

    /// <summary>Returns the identity verified by this active runtime's startup guard.</summary>
    /// <param name="server">The verified SQL Server name, if available.</param>
    /// <param name="database">The verified database name, if available.</param>
    /// <returns>True when the enrollment handle remains active and the startup guard passed.</returns>
    public bool TryGetVerifiedIdentity(out string server, out string database)
    {
        if (enrollment.IsActive && verifiedIdentity is { } identity)
        {
            server = identity.Server;
            database = identity.Database;
            return true;
        }
        server = database = string.Empty;
        return false;
    }

    /// <summary>Checks recovery contexts against the host database before non-exposing account recovery.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed when all contexts target the same database.</returns>
    public async Task VerifyRecoveryTargetsAsync(CancellationToken cancellationToken)
    {
        EnsureActive();
        await using var application = Context(applicationConnection);
        await using var organizations = Context(organizationRecoveryConnection);
        await using var accounts = Context(accountRecoveryConnection);
        await EnsureSameDatabaseAsync(application, organizations, cancellationToken);
        await EnsureSameDatabaseAsync(application, accounts, cancellationToken);
    }

    /// <summary>Checks whether the journal contains a pending account intent before host startup.</summary>
    /// <param name="cancellationToken">A token for cancelling the journal read.</param>
    /// <returns>True when account recovery must be attempted before the shared guard.</returns>
    public async Task<bool> HasPendingAccountsAsync(CancellationToken cancellationToken)
    {
        EnsureActive();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        return journal.Read().Any(x => x.Kind == "user" && x.Phase == "pending");
    }

    /// <summary>Replays proven organization image purges before exposing the enrolled database.</summary>
    /// <param name="mutationConnection">The local organization deletion connection, required when reservations exist.</param>
    /// <param name="container">The private image container.</param>
    /// <param name="timeProvider">The eligibility clock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed after all proven reservations are replayed.</returns>
    public async Task RecoverOrganizationImagesAsync(string? mutationConnection, BlobContainerClient container,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        EnsureActive();
        if (!enrollment.HasExclusiveHostLock)
            throw new InvalidOperationException("Stop every enrolled host before organization image recovery.");
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(timeProvider);
        await VerifyRecoveryTargetsAsync(cancellationToken);
        await using var recovery = Context(organizationRecoveryConnection);
        var intents = await new OrganizationDeletionStore(recovery, timeProvider).ListImagePurgeIntentsAsync(cancellationToken);
        if (intents.Count > 100)
            throw new InvalidOperationException("Organization image recovery exceeded its startup bound.");
        if (intents.Count == 0)
            return;
        await using var mutation = Context(Required(mutationConnection));
        await using var application = Context(applicationConnection);
        await using var accounts = Context(accountRecoveryConnection);
        await EnsureSameDatabaseAsync(application, mutation, cancellationToken);
        var imageStore = new SqlImagePurgeStore(mutation, ImageOwnerKind.Organization);
        var coordinator = new OrganizationDeletionCoordinator(mutation, timeProvider, journalPath, accounts,
            new OrganizationImagePurge(imageStore, new ImageBlobStore(container)), journal, recoveryGeneration);
        foreach (var intent in intents)
        {
            EnsureActive();
            await coordinator.ResumeImagePurgeAsync(intent.OperationId, intent.OrganizationId, intent.Version, cancellationToken);
        }
    }

    /// <summary>Holds the local purge-worker lease for this host database.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A lease that must be disposed when the purge worker stops.</returns>
    public async Task<IDisposable> AcquireOrganizationPurgeLeaseAsync(CancellationToken cancellationToken)
    {
        EnsureActive();
        await using var application = Context(applicationConnection);
        var (server, database) = await DevelopmentDeletionRecoveryGuard.DatabaseIdentityAsync(application, cancellationToken);
        if (verifiedIdentity != (server, database))
            throw new InvalidOperationException("The shared development deletion guard has not passed for this database.");
        var stream = new FileStream(journalPath + ".purge-worker", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { server, database }));
            stream.SetLength(0);
            await stream.WriteAsync(bytes, cancellationToken);
            stream.Flush(true);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Checks for a running local purge worker serving this host database.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True only while a matching worker holds its lease.</returns>
    public async Task<bool> IsOrganizationPurgeEnabledAsync(CancellationToken cancellationToken)
    {
        if (!enrollment.IsActive)
            return false;
        if (verifiedIdentity is not { } identityForHost)
            return false;
        var (server, database) = identityForHost;
        var path = journalPath + ".purge-worker";
        try
        {
            using var probe = new FileStream(path + ".probe", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string[]? identity;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                identity = await JsonSerializer.DeserializeAsync<string[]>(stream, cancellationToken: cancellationToken);
            if (identity is not [var leasedServer, var leasedDatabase] || server != leasedServer || database != leasedDatabase)
                return false;
            try
            {
                using var unused = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            {
                return true;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (JsonException) { return false; }
    }

    /// <summary>Processes at most the specified number of eligible organizations.</summary>
    /// <param name="mutationConnection">The dedicated organization deletion connection.</param>
    /// <param name="limit">The maximum number of candidates, from one to one hundred.</param>
    /// <param name="timeProvider">The eligibility clock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="imageContainer">The image container when image storage is enabled.</param>
    /// <returns>The number of confirmed deletions; a proven blocked pending account defers remaining work.</returns>
    public async Task<int> PurgeBatchAsync(string mutationConnection, int limit, TimeProvider timeProvider,
        CancellationToken cancellationToken, BlobContainerClient? imageContainer = null)
    {
        EnsureActive();
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        ArgumentNullException.ThrowIfNull(timeProvider);
        await using var mutation = Context(Required(mutationConnection));
        await using var application = Context(applicationConnection);
        await using var accounts = Context(accountRecoveryConnection);
        if (verifiedIdentity is null ||
            verifiedIdentity != await DevelopmentDeletionRecoveryGuard.DatabaseIdentityAsync(application, cancellationToken))
            throw new InvalidOperationException("The shared development deletion guard has not passed for this database.");
        await EnsureSameDatabaseAsync(application, mutation, cancellationToken);
        var imageCleanup = imageContainer is null ? null :
            new OrganizationImagePurge(new SqlImagePurgeStore(mutation, ImageOwnerKind.Organization), new ImageBlobStore(imageContainer));
        var coordinator = new OrganizationDeletionCoordinator(
            mutation, timeProvider, journalPath, accounts, imageCleanup, journal, recoveryGeneration);
        if (!await coordinator.IsPurgeSafeAsync(cancellationToken))
            return 0;
        var candidates = await ListCandidatesAsync(mutation, timeProvider.GetUtcNow(), limit, cancellationToken);
        var count = 0;
        foreach (var (id, version) in candidates)
        {
            EnsureActive();
            cancellationToken.ThrowIfCancellationRequested();
            var result = await coordinator.TryPurgeAsync(Guid.NewGuid(), id, version, cancellationToken);
            if (result == OrganizationPurgeResult.Deferred)
                break;
            if (result == OrganizationPurgeResult.Deleted)
                count++;
        }
        return count;
    }

    private static async Task<IReadOnlyList<(Guid Id, long Version)>> ListCandidatesAsync(
        IdentityDbContext db, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand("dbo.usp_ListOrganizationDeletionCandidates",
                (SqlConnection)db.Database.GetDbConnection())
            { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;
            command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var results = new List<(Guid, long)>();
            while (await reader.ReadAsync(cancellationToken))
                results.Add((reader.GetGuid(0), reader.GetInt64(1)));
            return results;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static async Task EnsureSameDatabaseAsync(IdentityDbContext first, IdentityDbContext second, CancellationToken cancellationToken)
    {
        if (await DevelopmentDeletionRecoveryGuard.DatabaseIdentityAsync(first, cancellationToken) !=
            await DevelopmentDeletionRecoveryGuard.DatabaseIdentityAsync(second, cancellationToken))
            throw new InvalidOperationException("Development deletion contexts must target the host database.");
    }

    private static IdentityDbContext Context(string connection) => new(new DbContextOptionsBuilder<IdentityDbContext>()
        .UseSqlServer(connection, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable)).Options);

    /// <summary>Rejects database connections that do not explicitly target the local machine.</summary>
    /// <param name="value">The SQL Server connection string.</param>
    /// <returns>The validated connection string.</returns>
    public static string ValidateLocalConnection(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Development deletion database connections are required.");
        var connection = new SqlConnectionStringBuilder(value);
        var source = connection.DataSource;
        if (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            source = source[4..];
        var host = source.Split(',', '\\')[0].Trim('[', ']');
        if (!string.IsNullOrEmpty(connection.FailoverPartner) ||
            !(string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
              (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address))))
            throw new InvalidOperationException("Development deletion requires a loopback SQL Server connection.");
        return value;
    }

    private static string Required(string? value) => ValidateLocalConnection(
        value ?? throw new InvalidOperationException("Development deletion database connections are required."));

    private void EnsureActive()
    {
        if (!enrollment.IsActive)
            throw new InvalidOperationException("The development deletion enrollment handle is closed.");
    }
}
