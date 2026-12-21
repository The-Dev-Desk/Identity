using System.Diagnostics;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Stores deletion events as immutable, create-only blobs in a protected container.</summary>
/// <remarks>
/// All configured containers must have locked time-based immutability policies with protected append writes enabled.
/// The control container must also have an independently managed legal hold.
/// Callers must hold the shared Blob lease and SQL deletion/hold barrier while changing evidence.
/// </remarks>
internal sealed class BlobDeletionJournal : IDeletionJournal, IDeletionHoldEvidence
{
    private const string Prefix = "v1/";
    private const string HoldPrefix = "holds/";
    private const string GenerationPrefix = "control/recovery-generation/";
    private const string ProviderResponsePrefix = "provider-responses/";
    private const string ProviderResolutionPrefix = "provider-resolutions/";
    private const string CoordinationBlobName = "_system/coordination-lock";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BlobContainerClient container;
    private readonly BlobContainerClient control;
    private readonly BlobContainerClient? providerResponses;
    private readonly int minimumRetentionDays;
    private readonly bool skipPolicyValidation;
    private readonly bool initializeControl;
    private readonly object readinessLock = new();
    private bool policyVerified;

    /// <summary>Creates a journal that verifies a locked Blob immutability policy before use.</summary>
    /// <param name="containers">The distinct deletion, control, and provider-response evidence containers.</param>
    /// <param name="minimumRetentionDays">The minimum locked retention period required for every evidence event.</param>
    /// <param name="initializeControl">Whether the operator can create the control retention probe.</param>
    /// <param name="skipPolicyValidation">Whether to skip immutability validation in isolated tests.</param>
    internal BlobDeletionJournal(DeletionEvidenceContainers containers, int minimumRetentionDays,
        bool initializeControl = false, bool skipPolicyValidation = false)
    {
        ArgumentNullException.ThrowIfNull(containers);
        if (minimumRetentionDays is < 120 or > 2555)
            throw new ArgumentOutOfRangeException(nameof(minimumRetentionDays));
        container = containers.Deletions;
        control = containers.Control;
        providerResponses = containers.ProviderResponses;
        this.minimumRetentionDays = minimumRetentionDays;
        this.initializeControl = initializeControl;
        this.skipPolicyValidation = skipPolicyValidation;
    }

    /// <inheritdoc />
    public void EnsureReady()
    {
        if (skipPolicyValidation)
            return;

        VerifyControlLegalHold(control);
        if (policyVerified)
            return;

        lock (readinessLock)
        {
            if (policyVerified)
                return;
            VerifyPolicy(container, createProbe: true);
            VerifyPolicy(control, initializeControl);
            if (providerResponses is not null)
                VerifyPolicy(providerResponses, initializeControl);
            policyVerified = true;
        }
    }

    private static void VerifyControlLegalHold(BlobContainerClient evidence)
    {
        if (evidence.GetProperties().Value.HasLegalHold != true)
            throw new InvalidOperationException("The control evidence container must have an active legal hold.");
    }

    private void VerifyPolicy(BlobContainerClient evidence, bool createProbe)
    {
        if (evidence.GetProperties().Value.HasImmutabilityPolicy != true)
            throw new InvalidOperationException("An evidence container has no immutability policy.");

        var probe = evidence.GetBlobClient($"_system/retention-check-{minimumRetentionDays}.json");
        if (createProbe)
        {
            try
            {
                probe.Upload(BinaryData.FromString("{}"), new BlobUploadOptions
                {
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
                });
            }
            catch (RequestFailedException exception) when (
                (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
                (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet"))
            {
            }
        }
        var properties = probe.GetProperties().Value;
        var policy = properties.ImmutabilityPolicy;
        if (policy?.PolicyMode != BlobImmutabilityPolicyMode.Locked || policy.ExpiresOn is not { } expiresOn ||
            expiresOn - properties.CreatedOn < TimeSpan.FromDays(minimumRetentionDays))
            throw new InvalidOperationException("Evidence requires a locked Blob immutability policy with the configured retention.");
    }

    /// <inheritdoc />
    public long GetRecoveryGeneration()
    {
        EnsureReady();
        var generation = 0L;
        foreach (var item in control.GetBlobs(BlobTraits.None, BlobStates.None, GenerationPrefix, CancellationToken.None)
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            var expected = checked(generation + 1);
            var name = item.Name[GenerationPrefix.Length..];
            if (!name.EndsWith(".json", StringComparison.Ordinal) ||
                !long.TryParse(name.AsSpan(0, name.Length - ".json".Length), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var namedGeneration) ||
                namedGeneration != expected)
                throw new InvalidDataException("The protected recovery generation history is invalid.");
            var entry = ReadGenerationEvent(item.Name);
            if (entry.Generation != namedGeneration)
                throw new InvalidDataException("The protected recovery generation event does not match its name.");
            generation = namedGeneration;
        }
        return generation;
    }

    /// <inheritdoc />
    public long AdvanceRecoveryGeneration()
    {
        var next = checked(GetRecoveryGeneration() + 1);
        var blob = control.GetBlobClient(GenerationEventName(next));
        var content = BinaryData.FromObjectAsJson(new RecoveryGenerationEvent(next), JsonOptions);
        try
        {
            blob.Upload(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            });
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
            (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet"))
        {
            throw new InvalidDataException("The recovery generation changed concurrently; retry under the recovery barrier.", exception);
        }
        return next;
    }

    /// <inheritdoc />
    public async Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureReady();
        var blob = container.GetBlobClient(CoordinationBlobName);
        await blob.GetPropertiesAsync(cancellationToken: cancellationToken);
        var elapsed = Stopwatch.StartNew();
        var lease = blob.GetBlobLeaseClient(Guid.NewGuid().ToString());
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lease.AcquireAsync(TimeSpan.FromSeconds(-1), cancellationToken: cancellationToken);
                return new CoordinationLease(lease);
            }
            catch (RequestFailedException exception) when (exception.Status == 409 && exception.ErrorCode == "LeaseAlreadyPresent")
            {
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(60))
                    throw new TimeoutException("Timed out acquiring the deletion evidence coordination lease.", exception);
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
    }

    /// <summary>Creates the permanent coordination blob without replacing existing evidence.</summary>
    /// <remarks>Only an operator may initialize it after stopping all hosts and accounting for in-flight work.</remarks>
    internal void InitializeCoordinationLock()
    {
        var blob = container.GetBlobClient(CoordinationBlobName);
        if (blob.Exists())
            return;
        try
        {
            blob.Upload(BinaryData.FromString("{}"), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            });
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
            (exception.Status == 412 && exception.ErrorCode is "ConditionNotMet" or "LeaseIdMissing"))
        {
            blob.GetProperties();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<LocalDeletionOperation> Read()
    {
        var operations = ReadAll();
        ValidateProviderAttempts(operations);
        return operations.Where(operation => operation.Kind != "provider").ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttempts() => ValidateProviderAttempts(ReadAll());

    /// <inheritdoc />
    public IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttemptsForResolution()
    {
        var operations = ReadAll();
        var attempts = ProviderDeletionAttemptEvidence.Validate(operations)
            .Select(attempt => !attempt.IsPending && !HasProtectedProviderProof(attempt)
                ? attempt with { IsPending = true }
                : attempt)
            .ToArray();
        if (attempts.Any(attempt => attempt.IsPending &&
                !operations.Any(operation => operation.OperationId == attempt.OperationId &&
                                             operation.Kind == "user" && operation.Phase == "pending")))
            throw new InvalidDataException("An unresolved provider request belongs to a completed account operation.");
        return attempts;
    }

    private IReadOnlyList<ProviderDeletionAttempt> ValidateProviderAttempts(IReadOnlyCollection<LocalDeletionOperation> operations)
    {
        var attempts = ProviderDeletionAttemptEvidence.Validate(operations);
        foreach (var attempt in attempts.Where(attempt => !attempt.IsPending))
        {
            if (!HasProtectedProviderProof(attempt))
                throw new InvalidDataException("A completed provider request lacks protected response or operator evidence.");
        }
        return attempts;
    }

    private bool HasProtectedProviderProof(ProviderDeletionAttempt attempt)
    {
        if (providerResponses is null)
            throw new InvalidOperationException("Protected provider response evidence is not configured.");
        return HasProviderProof(providerResponses, ProviderResponsePrefix, attempt.AttemptId, attempt.OperationId) ||
               HasProviderProof(control, ProviderResolutionPrefix, attempt.AttemptId, attempt.OperationId);
    }

    private LocalDeletionOperation[] ReadAll()
    {
        EnsureReady();
        var operations = new Dictionary<Guid, LocalDeletionOperation>();
        var blobs = container.GetBlobs(BlobTraits.None, BlobStates.None, Prefix, CancellationToken.None)
            .OrderBy(item => item.Name.EndsWith("/pending.json", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.Ordinal);
        foreach (var item in blobs)
        {
            var entry = ReadEvent(item.Name);
            Validate(entry);
            var expectedName = EventName(entry.OperationId, entry.Phase);
            if (!string.Equals(item.Name, expectedName, StringComparison.Ordinal))
                throw new InvalidDataException("Deletion evidence event name does not match its content.");

            if (entry.Phase == "pending")
            {
                if (!operations.TryAdd(entry.OperationId,
                    new(entry.OperationId, entry.Kind, entry.ResourceId, entry.Phase)))
                    throw new InvalidDataException("Deletion evidence contains a duplicate intent.");
                continue;
            }

            if (!operations.TryGetValue(entry.OperationId, out var existing) ||
                existing.Phase != "pending" || existing.Kind != entry.Kind || existing.ResourceId != entry.ResourceId)
                throw new InvalidDataException("Deletion evidence contains an invalid completion.");
            operations[entry.OperationId] = existing with { Phase = entry.Phase };
        }

        return operations.Values.ToArray();
    }

    /// <inheritdoc />
    public void Begin(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        WriteOnce(new(operationId, kind, resourceId, "pending", TracksProviderAttempts: kind == "user"));
    }

    /// <inheritdoc />
    public void Commit(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        if (ReadProviderAttempts().Any(attempt => attempt.OperationId == operationId && attempt.IsPending))
            throw new InvalidOperationException("An unresolved provider deletion request prevents completion.");
        WriteOnce(new(operationId, kind, resourceId, "committed"));
    }

    /// <inheritdoc />
    public void Cancel(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        if (ReadProviderAttempts().Any(attempt => attempt.OperationId == operationId))
            throw new InvalidOperationException("A provider deletion request prevents cancellation.");
        WriteOnce(new(operationId, kind, resourceId, "cancelled"));
    }

    /// <inheritdoc />
    public void BeginProviderAttempt(Guid attemptId, Guid operationId)
    {
        if (providerResponses is null)
            throw new InvalidOperationException("Protected provider response evidence is not configured.");
        providerResponses.GetProperties();
        var operations = ReadAll();
        ValidateProviderAttempts(operations);
        ProviderDeletionAttemptEvidence.EnsureCanBegin(operations, operationId);
        WriteOnce(new(attemptId, "provider", operationId, "pending"));
    }

    /// <inheritdoc />
    public void CompleteProviderAttempt(Guid attemptId, Guid operationId)
    {
        if (!ReadProviderAttempts().Any(attempt => attempt.AttemptId == attemptId && attempt.OperationId == operationId))
            throw new InvalidOperationException("The provider deletion request is not recorded.");
        if (providerResponses is null)
            throw new InvalidOperationException("Protected provider response evidence is not configured.");
        WriteProviderProof(providerResponses, ProviderResponsePrefix, attemptId, operationId);
        WriteOnce(new(attemptId, "provider", operationId, "committed"));
    }

    /// <inheritdoc />
    public void ResolveProviderAttempt(Guid attemptId, Guid operationId)
    {
        if (!ReadProviderAttemptsForResolution().Any(attempt =>
                attempt.AttemptId == attemptId && attempt.OperationId == operationId && attempt.IsPending))
            throw new InvalidOperationException("The provider deletion request is not recorded.");
        if (providerResponses is null)
            throw new InvalidOperationException("Protected provider response evidence is not configured.");
        WriteProviderProof(control, ProviderResolutionPrefix, attemptId, operationId);
        WriteOnce(new(attemptId, "provider", operationId, "committed"));
    }

    private static bool HasProviderProof(BlobContainerClient target, string prefix, Guid attemptId, Guid operationId)
    {
        try
        {
            var content = target.GetBlobClient($"{prefix}{attemptId:N}.json").DownloadContent().Value.Content;
            var proof = content.ToObjectFromJson<ProviderProof>(JsonOptions);
            if (proof is null || proof.AttemptId != attemptId || proof.OperationId != operationId)
                throw new InvalidDataException("Protected provider request proof conflicts with its attempt.");
            return true;
        }
        catch (RequestFailedException exception) when (exception.Status == 404 && exception.ErrorCode == "BlobNotFound")
        {
            return false;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Protected provider request proof is invalid.", exception);
        }
    }

    private static void WriteProviderProof(BlobContainerClient target, string prefix, Guid attemptId, Guid operationId)
    {
        var blob = target.GetBlobClient($"{prefix}{attemptId:N}.json");
        try
        {
            blob.Upload(BinaryData.FromObjectAsJson(new ProviderProof(attemptId, operationId), JsonOptions),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } });
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
            (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet"))
        {
            if (!HasProviderProof(target, prefix, attemptId, operationId))
                throw new InvalidDataException("Protected provider request proof could not be verified.", exception);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<DeletionHoldEvidence> ReadHolds()
    {
        EnsureReady();
        var holds = new Dictionary<Guid, DeletionHoldEvidence>();
        var blobs = control.GetBlobs(BlobTraits.None, BlobStates.None, HoldPrefix, CancellationToken.None)
            .OrderBy(item => HoldEventOrder(item.Name))
            .ThenBy(item => item.Name, StringComparer.Ordinal);
        foreach (var item in blobs)
        {
            var entry = ReadHoldEvent(item.Name);
            Validate(entry);
            if (!string.Equals(item.Name, HoldEventName(entry.HoldId, entry.Phase), StringComparison.Ordinal))
                throw new InvalidDataException("Legal-hold evidence event name does not match its content.");
            ApplyHoldEvent(holds, entry);
        }
        return holds.Values.OrderBy(hold => hold.HoldId).ToArray();
    }

    /// <inheritdoc />
    public void PlaceHold(Guid holdId, string scope, Guid? subjectId) =>
        WriteHoldOnce(new(holdId, scope, subjectId, "placed", DateTimeOffset.UtcNow));

    /// <inheritdoc />
    public void RequestHoldRelease(Guid holdId)
    {
        var hold = ReadHold(holdId);
        if (hold.ReleaseRequestedAt is not null)
            return;
        WriteHoldOnce(new(holdId, hold.Scope, hold.SubjectId, "release-requested", DateTimeOffset.UtcNow));
    }

    /// <inheritdoc />
    public void ConfirmHoldReleased(Guid holdId)
    {
        var hold = ReadHold(holdId);
        if (hold.ReleasedAt is not null)
            return;
        if (hold.ReleaseRequestedAt is null)
            throw new InvalidDataException("A legal hold cannot be released before a release request is recorded.");
        WriteHoldOnce(new(holdId, hold.Scope, hold.SubjectId, "released", DateTimeOffset.UtcNow));
    }

    private void WriteOnce(DeletionEvent entry)
    {
        EnsureReady();
        Validate(entry);
        var existing = ReadOperation(entry.OperationId);
        if (existing is not null)
        {
            if (existing.Kind != entry.Kind || existing.ResourceId != entry.ResourceId)
                throw new InvalidDataException("A deletion evidence operation cannot change its target.");
            if (existing.Phase == entry.Phase)
                return;
            if (existing.Phase != "pending" || entry.Phase == "pending")
                throw new InvalidDataException("A completed deletion evidence operation cannot change.");
        }
        else if (entry.Phase != "pending")
        {
            throw new InvalidDataException("Deletion evidence must be recorded before completion.");
        }

        var blob = container.GetBlobClient(EventName(entry.OperationId, entry.Phase));
        var content = BinaryData.FromObjectAsJson(entry, JsonOptions);
        try
        {
            blob.Upload(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            });
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
            (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet"))
        {
            var existingContent = blob.DownloadContent().Value.Content.ToString();
            if (!string.Equals(existingContent, content.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException("Deletion evidence event already exists with different content.", exception);
        }
    }

    private LocalDeletionOperation? ReadOperation(Guid operationId)
    {
        var operations = new Dictionary<Guid, LocalDeletionOperation>();
        var prefix = $"{Prefix}{operationId:N}/";
        var blobs = container.GetBlobs(BlobTraits.None, BlobStates.None, prefix, CancellationToken.None)
            .OrderBy(item => item.Name.EndsWith("/pending.json", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.Ordinal);
        foreach (var item in blobs)
        {
            var entry = ReadEvent(item.Name);
            Validate(entry);
            if (!string.Equals(item.Name, EventName(entry.OperationId, entry.Phase), StringComparison.Ordinal) ||
                entry.OperationId != operationId)
                throw new InvalidDataException("Deletion evidence event name does not match its content.");

            if (entry.Phase == "pending")
            {
                if (!operations.TryAdd(entry.OperationId,
                    new(entry.OperationId, entry.Kind, entry.ResourceId, entry.Phase)))
                    throw new InvalidDataException("Deletion evidence contains a duplicate intent.");
                continue;
            }

            if (!operations.TryGetValue(entry.OperationId, out var existing) ||
                existing.Phase != "pending" || existing.Kind != entry.Kind || existing.ResourceId != entry.ResourceId)
                throw new InvalidDataException("Deletion evidence contains an invalid completion.");
            operations[entry.OperationId] = existing with { Phase = entry.Phase };
        }
        return operations.GetValueOrDefault(operationId);
    }

    private DeletionHoldEvidence ReadHold(Guid holdId)
    {
        if (holdId == Guid.Empty)
            throw new ArgumentException("The hold identifier must be nonempty.", nameof(holdId));
        return ReadHolds().SingleOrDefault(hold => hold.HoldId == holdId)
            ?? throw new InvalidDataException("The legal hold is not present in external evidence.");
    }

    private void WriteHoldOnce(HoldEvent entry)
    {
        EnsureReady();
        Validate(entry);
        var existing = ReadHolds().SingleOrDefault(hold => hold.HoldId == entry.HoldId);
        if (existing is not null)
        {
            if (existing.Scope != entry.Scope || existing.SubjectId != entry.SubjectId)
                throw new InvalidDataException("A legal hold cannot change its scope or subject.");
            var allowed = entry.Phase switch
            {
                "placed" => true,
                "release-requested" => existing.ReleaseRequestedAt is null && existing.ReleasedAt is null,
                "released" => existing.ReleaseRequestedAt is not null && existing.ReleasedAt is null,
                _ => false
            };
            if (!allowed)
            {
                if (entry.Phase == "placed" ||
                    (entry.Phase == "release-requested" && existing.ReleaseRequestedAt is not null) ||
                    (entry.Phase == "released" && existing.ReleasedAt is not null))
                    return;
                throw new InvalidDataException("The legal-hold evidence transition is invalid.");
            }
        }
        else if (entry.Phase != "placed")
        {
            throw new InvalidDataException("Legal-hold evidence must be placed before release.");
        }

        var blob = control.GetBlobClient(HoldEventName(entry.HoldId, entry.Phase));
        var content = BinaryData.FromObjectAsJson(entry, JsonOptions);
        try
        {
            blob.Upload(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            });
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists") ||
            (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet"))
        {
            var stored = ReadHoldEvent(HoldEventName(entry.HoldId, entry.Phase));
            if (stored.HoldId != entry.HoldId || stored.Scope != entry.Scope || stored.SubjectId != entry.SubjectId ||
                stored.Phase != entry.Phase)
                throw new InvalidDataException("Legal-hold evidence event already exists with different content.", exception);
        }
    }

    private HoldEvent ReadHoldEvent(string name)
    {
        var json = control.GetBlobClient(name).DownloadContent().Value.Content.ToString();
        try
        {
            return JsonSerializer.Deserialize<HoldEvent>(json, JsonOptions)
                ?? throw new InvalidDataException("Legal-hold evidence contains an empty event.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Legal-hold evidence contains an invalid event.", exception);
        }
    }

    private RecoveryGenerationEvent ReadGenerationEvent(string name)
    {
        var json = control.GetBlobClient(name).DownloadContent().Value.Content.ToString();
        try
        {
            return JsonSerializer.Deserialize<RecoveryGenerationEvent>(json, JsonOptions)
                ?? throw new InvalidDataException("The protected recovery generation event is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The protected recovery generation event is invalid.", exception);
        }
    }

    private static void ApplyHoldEvent(IDictionary<Guid, DeletionHoldEvidence> holds, HoldEvent entry)
    {
        if (entry.Phase == "placed")
        {
            if (!holds.TryAdd(entry.HoldId,
                    new(entry.HoldId, entry.Scope, entry.SubjectId, entry.OccurredAt, null, null)))
                throw new InvalidDataException("Legal-hold evidence contains a duplicate placement.");
            return;
        }
        if (!holds.TryGetValue(entry.HoldId, out var existing) || existing.Scope != entry.Scope ||
            existing.SubjectId != entry.SubjectId)
            throw new InvalidDataException("Legal-hold evidence contains a change without a matching placement.");
        if (entry.Phase == "release-requested" && existing.ReleaseRequestedAt is null && existing.ReleasedAt is null)
        {
            holds[entry.HoldId] = existing with { ReleaseRequestedAt = entry.OccurredAt };
            return;
        }
        if (entry.Phase == "released" && existing.ReleaseRequestedAt is not null && existing.ReleasedAt is null)
        {
            holds[entry.HoldId] = existing with { ReleasedAt = entry.OccurredAt };
            return;
        }
        throw new InvalidDataException("Legal-hold evidence contains an invalid transition.");
    }

    private static int HoldEventOrder(string name) =>
        name.EndsWith("/placed.json", StringComparison.Ordinal) ? 0 :
        name.EndsWith("/release-requested.json", StringComparison.Ordinal) ? 1 :
        name.EndsWith("/released.json", StringComparison.Ordinal) ? 2 : 3;

    private DeletionEvent ReadEvent(string name)
    {
        var json = container.GetBlobClient(name).DownloadContent().Value.Content.ToString();
        try
        {
            return JsonSerializer.Deserialize<DeletionEvent>(json, JsonOptions)
                ?? throw new InvalidDataException("Deletion evidence contains an empty event.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Deletion evidence contains an invalid event.", exception);
        }
    }

    private static string EventName(Guid operationId, string phase) =>
        $"{Prefix}{operationId:N}/{phase}.json";

    private static string HoldEventName(Guid holdId, string phase) =>
        $"{HoldPrefix}{holdId:N}/{phase}.json";

    private static string GenerationEventName(long generation) =>
        $"{GenerationPrefix}{generation:D20}.json";

    private static void Validate(DeletionEvent entry)
    {
        if (entry.OperationId == Guid.Empty || entry.ResourceId == Guid.Empty ||
            entry.Kind is not ("user" or "organization" or "provider") ||
            entry.Phase is not ("pending" or "committed" or "cancelled"))
            throw new InvalidDataException("Deletion evidence contains invalid operation data.");
        if (entry.Kind == "user" && entry.Phase == "pending" && !entry.TracksProviderAttempts)
            throw new InvalidDataException("Deletion evidence uses an unsupported account intent without provider request tracking.");
    }

    private static void ValidateDeletionKind(string kind)
    {
        if (kind is not ("user" or "organization"))
            throw new ArgumentException("The deletion kind is invalid.", nameof(kind));
    }

    private static void Validate(HoldEvent entry)
    {
        var validSubject = entry.Scope == "global"
            ? entry.SubjectId is null
            : entry.Scope is "organization" or "user" && entry.SubjectId is { } subject && subject != Guid.Empty;
        if (entry.HoldId == Guid.Empty || entry.Phase is not ("placed" or "release-requested" or "released") ||
            entry.Scope is not ("global" or "organization" or "user") || !validSubject ||
            entry.OccurredAt == default)
            throw new InvalidDataException("Legal-hold evidence contains invalid hold data.");
    }

    private sealed record DeletionEvent(Guid OperationId, string Kind, Guid ResourceId, string Phase, bool TracksProviderAttempts = false);
    private sealed record ProviderProof(Guid AttemptId, Guid OperationId);
    private sealed record HoldEvent(Guid HoldId, string Scope, Guid? SubjectId, string Phase, DateTimeOffset OccurredAt);
    private sealed record RecoveryGenerationEvent(long Generation);

    private sealed class CoordinationLease(BlobLeaseClient lease) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
                return;
            lease.Release();
            disposed = true;
        }
    }
}
