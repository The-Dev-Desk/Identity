using Identity.Application.Features.Invitations.Delivery;
using Identity.Application.Features.Invitations.Secrets;
using Identity.Application.Operations;
using Identity.Application.ProviderLogs;
using Identity.Auth0;
using Identity.Infrastructure.Email;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Security;
using Identity.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args is ["--initialize-deletion-evidence"])
{
    var initialization = Host.CreateApplicationBuilder();
    DeletionEvidenceStorageClient.InitializeForOperator(initialization.Configuration);
    Console.WriteLine("Deletion evidence retention policies verified.");
    return;
}

if (args.Length > 0 && args[0] is ("--place-audit-hold" or "--release-audit-hold" or "--reconcile-audit-holds"))
{
    var isPlace = args[0] == "--place-audit-hold";
    var isRelease = args[0] == "--release-audit-hold";
    if (args.Length != (isPlace ? 4 : isRelease ? 2 : 1))
        throw new ArgumentException(isPlace
            ? "Usage: --place-audit-hold <hold-id> <global|organization|user> <subject-id|->"
            : isRelease ? "Usage: --release-audit-hold <hold-id>" : "Usage: --reconcile-audit-holds");
    var holdId = Guid.Empty;
    if ((isPlace || isRelease) && (!Guid.TryParse(args[1], out holdId) || holdId == Guid.Empty))
        throw new ArgumentException("The hold identifier must be a nonempty GUID.");

    Guid? subjectId = null;
    if (isPlace && args[3] != "-")
    {
        if (!Guid.TryParse(args[3], out var parsedSubject) || parsedSubject == Guid.Empty)
            throw new ArgumentException("The subject identifier must be a nonempty GUID or '-'.");
        subjectId = parsedSubject;
    }

    var operatorBuilder = Host.CreateApplicationBuilder();
    var operatorConnection = operatorBuilder.Configuration.GetConnectionString("IdentityAuditHoldOperator");
    if (string.IsNullOrWhiteSpace(operatorConnection))
        throw new InvalidOperationException("ConnectionStrings:IdentityAuditHoldOperator is required for legal-hold operations.");
    var operatorEvidenceContainer = DeletionEvidenceStorageClient.CreateForOperator(
        operatorBuilder.Configuration, out var retentionDays);
    var coordinator = new AuditLegalHoldCoordinator(operatorConnection, operatorEvidenceContainer, retentionDays);
    Console.Error.Write("Audit reason: ");
    var reason = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(reason))
        throw new ArgumentException("A nonempty audit reason is required.");
    if (isPlace)
        await coordinator.PlaceAsync(holdId, args[2], subjectId, reason, CancellationToken.None);
    else if (isRelease)
        await coordinator.ReleaseAsync(holdId, reason, CancellationToken.None);
    else
    {
        var reconciled = await coordinator.ReconcileAsync(reason, CancellationToken.None);
        Console.WriteLine($"Legal holds reconciled from protected evidence: {reconciled}");
        return;
    }
    Console.WriteLine(isPlace ? $"Legal hold placed: {holdId:N}" : $"Legal hold release confirmed: {holdId:N}");
    return;
}

if (args is ["--prepare-deletion-restore"] or ["--synchronize-deletion-recovery-generation"])
{
    var recovery = Host.CreateApplicationBuilder();
    var connection = recovery.Configuration.GetConnectionString("DeletionRecoveryOperator");
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("ConnectionStrings:DeletionRecoveryOperator is required.");
    var recoveryEvidenceContainer = DeletionEvidenceStorageClient.CreateForOperator(recovery.Configuration, out var retentionDays);
    var coordinator = new DeletionRecoveryGenerationCoordinator(connection, recoveryEvidenceContainer, retentionDays);
    var generation = args[0] == "--prepare-deletion-restore"
        ? await coordinator.PrepareRestoreAsync(CancellationToken.None)
        : await coordinator.SynchronizeAfterRestoreAsync(CancellationToken.None);
    Console.WriteLine($"Deletion recovery generation: {generation}");
    return;
}

if (args.Length > 0 && args[0] == "--cleanup-audit")
{
    if (args.Length != 2 || !int.TryParse(args[1], out var maximumCount) || maximumCount is < 1 or > 500)
        throw new ArgumentException("Usage: --cleanup-audit <maximum-count-from-1-to-500>");
    var cleanup = Host.CreateApplicationBuilder();
    var connection = cleanup.Configuration.GetConnectionString("IdentityAuditCleanupOperator");
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("ConnectionStrings:IdentityAuditCleanupOperator is required.");
    var containers = DeletionEvidenceStorageClient.CreateForOperator(cleanup.Configuration, out var retentionDays);
    var coordinator = new AuditCleanupCoordinator(connection, containers, retentionDays);
    Console.Error.Write("Non-sensitive audit reason: ");
    var reason = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(reason))
        throw new ArgumentException("A nonempty audit reason is required.");
    var result = await coordinator.RunAsync(maximumCount, reason, CancellationToken.None);
    Console.WriteLine($"Audit records deleted: {result.DeletedCount}; blocked by SQL hold: {result.BlockedByHold}");
    return;
}

if (args.Length > 0 && args[0] is ("--list-uncertain-provider-deletions" or "--resolve-uncertain-provider-deletion"
    or "--list-uncertain-local-provider-deletions" or "--resolve-uncertain-local-provider-deletion"))
{
    var local = args[0].Contains("-local-", StringComparison.Ordinal);
    var resolve = args[0] is "--resolve-uncertain-provider-deletion" or "--resolve-uncertain-local-provider-deletion";
    if (args.Length != (resolve ? 3 : 1))
        throw new ArgumentException(resolve
            ? $"Usage: {args[0]} <operation-id> <attempt-id>"
            : $"Usage: {args[0]}");
    var operationId = Guid.Empty;
    var attemptId = Guid.Empty;
    if (resolve && (!Guid.TryParse(args[1], out operationId) || operationId == Guid.Empty ||
                    !Guid.TryParse(args[2], out attemptId) || attemptId == Guid.Empty))
        throw new ArgumentException("Operation and attempt identifiers must be nonempty GUIDs.");
    var recovery = Host.CreateApplicationBuilder();
    var connection = recovery.Configuration.GetConnectionString("DeletionRecoveryOperator");
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("ConnectionStrings:DeletionRecoveryOperator is required.");
    using var localEnrollment = local ? DevelopmentDeletionEnrollment.OpenExclusiveHost(recovery.Environment.IsDevelopment()) : null;
    ProviderDeletionAttemptCoordinator coordinator;
    if (local)
    {
        var enabledValue = recovery.Configuration["DeletionEvidence:Enabled"];
        if (enabledValue is not null && (!bool.TryParse(enabledValue, out var enabled) || enabled))
            throw new InvalidOperationException("Local request recovery requires Blob evidence to be disabled.");
        coordinator = ProviderDeletionAttemptCoordinator.CreateForDevelopment(connection, localEnrollment!);
    }
    else
    {
        var containers = DeletionEvidenceStorageClient.CreateForOperator(recovery.Configuration, out var retentionDays);
        coordinator = new ProviderDeletionAttemptCoordinator(connection, containers, retentionDays);
    }
    if (!resolve)
    {
        foreach (var attempt in await coordinator.ListPendingAsync(CancellationToken.None))
            Console.WriteLine($"Operation: {attempt.OperationId:N} Attempt: {attempt.AttemptId:N}");
        foreach (var operation in await coordinator.ListUntrackedPendingAsync(CancellationToken.None))
            Console.WriteLine($"Operation: {operation:N} predates provider request tracking; manual investigation required.");
        return;
    }
    Console.Error.WriteLine("Only resolve after independently confirming every possible matching request can no longer execute. A timeout is not confirmation.");
    Console.Error.Write("Type CONFIRM to attest all possible matching requests are no longer in flight: ");
    if (Console.ReadLine() != "CONFIRM")
        throw new InvalidOperationException("Provider deletion request resolution was not confirmed.");
    Console.Error.Write("Non-sensitive audit reason and evidence reference: ");
    var reason = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(reason))
        throw new ArgumentException("A nonempty audit reason is required.");
    await coordinator.ResolveAsync(operationId, attemptId, reason, CancellationToken.None);
    Console.WriteLine($"Provider deletion request resolved: {attemptId:N}");
    return;
}

if (args is ["--initialize-development-deletion"])
{
    var initialization = Host.CreateApplicationBuilder();
    DevelopmentDeletionEnrollment.Initialize(initialization.Environment.IsDevelopment());
    return;
}

if (args is ["--verify-image-restore"])
{
    var verification = Host.CreateApplicationBuilder();
    var connection = verification.Configuration.GetConnectionString("ImageRecoveryVerification");
    var expectedDatabase = verification.Configuration["ImageRecoveryVerification:ExpectedDatabase"];
    var expectedContainer = verification.Configuration["ImageRecoveryVerification:ExpectedContainerUri"];
    if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(expectedDatabase) ||
        !Uri.TryCreate(expectedContainer, UriKind.Absolute, out var expectedContainerUri))
        throw new InvalidOperationException("Image recovery verification requires its SQL connection, expected database, and expected container URI.");
    var container = ImageStorageClient.Create(verification.Configuration, verification.Environment);
    var result = await ImageRestoreVerifier.VerifyAsync(connection, expectedDatabase, container, expectedContainerUri, CancellationToken.None);
    Environment.ExitCode = ImageRecoveryVerificationReport.Write(Console.Out, result);
    return;
}

var builder = Host.CreateApplicationBuilder(args);
var imageContainer = builder.Configuration.GetValue<bool>("Images:Enabled")
    ? ImageStorageClient.Create(builder.Configuration, builder.Environment) : null;
var deletionEvidenceEnabled = builder.Configuration.GetValue<bool>("DeletionEvidence:Enabled");
var evidenceRetentionDays = deletionEvidenceEnabled
    ? builder.Configuration.GetValue<int>("DeletionEvidence:MinimumRetentionDays") : (int?)null;
var evidenceContainer = deletionEvidenceEnabled
    ? DeletionEvidenceStorageClient.Create(builder.Configuration, builder.Environment) : null;
if (deletionEvidenceEnabled)
{
    builder.Services.AddDeletionEvidenceStorage(evidenceContainer!, evidenceRetentionDays!.Value);
}
DevelopmentDeletionEnrollment? exclusiveEnrollment = null;
try
{
    exclusiveEnrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(builder.Environment.IsDevelopment());
}
catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
{
    // Another enrolled host must stop before any pending account is recovered.
}
if (exclusiveEnrollment is not null)
{
    using (exclusiveEnrollment)
    {
        if (exclusiveEnrollment.IsEnrolled)
        {
            var recoveryRuntime = new DevelopmentDeletionRuntime(
                builder.Configuration.GetConnectionString("Identity")!,
                builder.Configuration.GetConnectionString("IdentityOrganizationRecovery")!,
                builder.Configuration.GetConnectionString("IdentityAccountRecovery")!, exclusiveEnrollment,
                evidenceContainer, evidenceRetentionDays);
            await DevelopmentAccountRecoveryStartup.RecoverAsync(builder, exclusiveEnrollment, recoveryRuntime, CancellationToken.None,
                imageContainer: imageContainer, evidenceContainer: evidenceContainer, evidenceRetentionDays: evidenceRetentionDays);
            if (imageContainer is not null)
                await recoveryRuntime.RecoverOrganizationImagesAsync(
                    builder.Configuration.GetConnectionString("IdentityOrganizationDeletion"), imageContainer, TimeProvider.System,
                    CancellationToken.None);
            await recoveryRuntime.EnsureSafeAsync(CancellationToken.None);
        }
    }
}
using var enrollment = DevelopmentDeletionEnrollment.OpenHost(builder.Environment.IsDevelopment());
var organizationPurgeEnabled = builder.Configuration.GetValue<bool>("Worker:OrganizationDeletionEnabled");
if (organizationPurgeEnabled && (!builder.Environment.IsDevelopment() || !enrollment.IsEnrolled))
    throw new InvalidOperationException("Organization deletion requires an enrolled Development host.");

DevelopmentDeletionRuntime? deletionRuntime = null;
if (enrollment.IsEnrolled)
{
    deletionRuntime = new DevelopmentDeletionRuntime(
        builder.Configuration.GetConnectionString("Identity")!,
        builder.Configuration.GetConnectionString("IdentityOrganizationRecovery")!,
        builder.Configuration.GetConnectionString("IdentityAccountRecovery")!, enrollment, evidenceContainer, evidenceRetentionDays);
    if (await deletionRuntime.HasPendingAccountsAsync(CancellationToken.None))
        throw new InvalidOperationException("Stop every enrolled host before account recovery, then restart the worker and API.");
    await deletionRuntime.EnsureSafeAsync(CancellationToken.None);
}

var accountDeletionEnabled = await DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(
    builder, enrollment, deletionRuntime, CancellationToken.None, imageContainer);

if (organizationPurgeEnabled)
{
    var mutation = builder.Configuration.GetConnectionString("IdentityOrganizationDeletion");
    if (string.IsNullOrWhiteSpace(mutation))
        throw new InvalidOperationException("ConnectionStrings:IdentityOrganizationDeletion is required for organization deletion.");
    var batch = builder.Configuration.GetValue("Worker:OrganizationDeletionBatchSize", 25);
    var interval = builder.Configuration.GetValue("Worker:OrganizationDeletionIntervalSeconds", 60);
    if (batch is < 1 or > 100 || interval is < 5 or > 3600)
        throw new InvalidOperationException("Organization deletion batch size or interval is outside its permitted range.");
    builder.Services.AddHostedService(provider => new DevelopmentOrganizationPurgeWorker(
        deletionRuntime!, mutation, batch, TimeSpan.FromSeconds(interval),
        provider.GetRequiredService<ILogger<DevelopmentOrganizationPurgeWorker>>(), imageContainer));
}
var deliveryEnabled = builder.Configuration.GetValue<bool>("Worker:InvitationDeliveryEnabled");
var maintenanceEnabled = builder.Configuration.GetValue<bool>("Worker:MaintenanceEnabled");
var monitoringEnabled = builder.Configuration.GetValue<bool>("Worker:MonitoringEnabled");
var providerLogsEnabled = builder.Configuration.GetValue<bool>("Worker:ProviderLogsEnabled");
var monitorProviderCheckpoints = builder.Configuration.GetValue<bool>("Worker:MonitorProviderCheckpoints");

if (monitorProviderCheckpoints && !monitoringEnabled)
    throw new InvalidOperationException("Worker:MonitorProviderCheckpoints requires Worker:MonitoringEnabled.");

if (deliveryEnabled || maintenanceEnabled || monitoringEnabled || providerLogsEnabled)
{
    var connectionString = builder.Configuration.GetConnectionString("Identity");
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("ConnectionStrings:Identity must be configured when worker processing is enabled.");

    DatabaseConnectionSettings.Validate(connectionString, !builder.Environment.IsDevelopment());
    builder.Services.AddWorkerDatabase(connectionString);
}

if (providerLogsEnabled)
{
    string RequiredProvider(string key) => !string.IsNullOrWhiteSpace(builder.Configuration[key]) ? builder.Configuration[key]! :
        throw new InvalidOperationException($"{key} must be configured when provider log ingestion is enabled.");
    var settings = new Auth0Settings(RequiredProvider("Worker:Auth0Issuer"), RequiredProvider("Worker:Auth0ClientId"),
        RequiredProvider("Worker:Auth0ClientSecret"), builder.Configuration["Worker:Auth0ManagementIssuer"]);
    var initialLogId = RequiredProvider("Worker:Auth0InitialLogId");
    var interval = builder.Configuration.GetValue("Worker:ProviderLogPollSeconds", 15);
    var ageWarning = builder.Configuration.GetValue("Worker:ProviderLogAgeWarningSeconds", 300);
    var checkpointAgeWarning = builder.Configuration.GetValue("Worker:ProviderLogCheckpointAgeWarningSeconds", 600);

    if (interval is < 5 or > 3600)
        throw new InvalidOperationException("Worker:ProviderLogPollSeconds must be between 5 and 3600.");

    if (ageWarning is < 1 or > 604800)
        throw new InvalidOperationException("Worker:ProviderLogAgeWarningSeconds must be between 1 and 604800.");

    if (checkpointAgeWarning is < 1 or > 604800)
        throw new InvalidOperationException("Worker:ProviderLogCheckpointAgeWarningSeconds must be between 1 and 604800.");

    var providerConnection = builder.Configuration.GetConnectionString("IdentityProviderLogs");
    ProviderDatabaseConnectionSettings.Validate(builder.Configuration.GetConnectionString("Identity"), providerConnection, !builder.Environment.IsDevelopment());
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<IProviderLogUrlValidator, Auth0ProviderLogUrlValidator>();
    builder.Services.AddSingleton<IProviderLogSource>(_ => new Auth0ProviderLogSource(settings, initialLogId));
    builder.Services.AddProviderLogDatabase(providerConnection!);
    builder.Services.AddSingleton(new ProviderLogWorkerOptions(TimeSpan.FromSeconds(interval), TimeSpan.FromSeconds(ageWarning), TimeSpan.FromSeconds(checkpointAgeWarning)));
    builder.Services.AddHostedService<ProviderLogWorker>();
}

if (monitoringEnabled)
{
    var interval = builder.Configuration.GetValue("Worker:MonitoringIntervalSeconds", 60);
    var warning = builder.Configuration.GetValue("Worker:OldestDueWarningSeconds", 300);
    var checkpointWarning = builder.Configuration.GetValue("Worker:ProviderLogCheckpointAgeWarningSeconds", 600);

    if (interval is < 5 or > 3600)
        throw new InvalidOperationException("Worker:MonitoringIntervalSeconds must be between 5 and 3600.");

    if (warning is < 1 or > 604800)
        throw new InvalidOperationException("Worker:OldestDueWarningSeconds must be between 1 and 604800.");

    if (monitorProviderCheckpoints && (checkpointWarning is < 1 or > 604800))
        throw new InvalidOperationException("Worker:ProviderLogCheckpointAgeWarningSeconds must be between 1 and 604800.");

    builder.Services.AddSingleton(new OperationalMonitorOptions(TimeSpan.FromSeconds(interval), TimeSpan.FromSeconds(warning),
        monitorProviderCheckpoints, TimeSpan.FromSeconds(checkpointWarning)));
    builder.Services.AddHostedService<OperationalMonitorWorker>();
}

if (maintenanceEnabled)
{
    builder.Services.AddHostedService<OperationalCleanupWorker>();
}

if (deliveryEnabled)
{
    string Required(string key) => !string.IsNullOrWhiteSpace(builder.Configuration[key]) ? builder.Configuration[key]! :
        throw new InvalidOperationException($"{key} must be configured when invitation delivery is enabled.");

    if (!Uri.TryCreate(Required("Worker:AcceptanceUri"), UriKind.Absolute, out var acceptanceUri))
        throw new InvalidOperationException("Worker:AcceptanceUri must be an absolute HTTPS URL.");

    InvitationDeliveryProcessor.ValidateAcceptanceUri(acceptanceUri);

    if (!Uri.TryCreate(Required("Worker:KeyVaultUri"), UriKind.Absolute, out var vaultUri))
        throw new InvalidOperationException("Worker:KeyVaultUri must be an HTTPS origin.");

    var maxAttempts = builder.Configuration.GetValue("Worker:InvitationMaxAttempts", 5);
    if (maxAttempts is < 1 or > 100)
        throw new InvalidOperationException("Worker:InvitationMaxAttempts must be between 1 and 100.");

    var keys = KeyVaultInvitationEncryptionKeyProvider.Create(vaultUri, Required("Worker:InvitationKeySecretName"), TimeProvider.System,
        builder.Configuration.GetValue<bool>("Worker:KeyVaultUseAzureCliCredential"), builder.Environment.IsDevelopment(),
        builder.Configuration["Worker:KeyVaultManagedIdentityClientId"]);
    var emailSettings = new SendGridSettings(Required("Worker:SendGridApiKey"), Required("Worker:SendGridSenderEmail"),
        Required("Worker:SendGridTemplateId"));
    builder.Services.AddSingleton<IInvitationEncryptionKeyProvider>(keys);
    builder.Services.AddSingleton<IInvitationSecretProtector, InvitationSecretProtector>();
    builder.Services.AddSingleton<IInvitationEmailProvider>(_ => new SendGridInvitationEmailProvider(emailSettings));
    builder.Services.AddScoped(provider => new InvitationDeliveryProcessor(provider.GetRequiredService<IInvitationDeliveryStore>(),
        provider.GetRequiredService<IInvitationSecretProtector>(), provider.GetRequiredService<IInvitationEmailProvider>(), acceptanceUri, maxAttempts));
    builder.Services.AddSingleton(new InvitationWorkerOptions(maxAttempts));
    builder.Services.AddHostedService<InvitationDeliveryWorker>();
}

using var host = builder.Build();
if (!deliveryEnabled)
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Identity.Worker").LogWarning("Invitation delivery is disabled.");

if (!deliveryEnabled && !maintenanceEnabled && !monitoringEnabled && !providerLogsEnabled && !organizationPurgeEnabled &&
    !accountDeletionEnabled && !deletionEvidenceEnabled)
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Identity.Worker").LogWarning("No worker processing is enabled.");

await host.RunAsync();
