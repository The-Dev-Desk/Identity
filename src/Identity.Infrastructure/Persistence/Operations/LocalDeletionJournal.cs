using System.Text;
using System.Text.Json;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Records development deletion intents separately from the database backup.</summary>
/// <remarks>This local file is not a production-grade deletion journal. A pending intent must be reconciled before a restored database is exposed.</remarks>
internal sealed class LocalDeletionJournal : IDeletionJournal
{
    private const string Header = "Identity.LocalDeletionJournal.v1\n";
    private const string GenerationHeader = "Identity.LocalDeletionRecoveryGeneration.v1\n";
    private const long MaximumBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Encoding = new(false, true);
    private readonly string path;

    /// <summary>Creates a journal handle for an absolute file path.</summary>
    /// <param name="path">The location outside the database backup.</param>
    public LocalDeletionJournal(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("The journal path must be absolute.", nameof(path));
        this.path = path;
    }

    /// <summary>Creates a new journal; an existing journal is never overwritten.</summary>
    public void Initialize()
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.GetBytes(Header));
        stream.Flush(true);
    }

    /// <summary>Durably records a deletion intent before the associated database transaction commits.</summary>
    /// <param name="operationId">The unique operation identifier.</param>
    /// <param name="kind">The resource kind: user or organization.</param>
    /// <param name="resourceId">The local resource identifier.</param>
    public void Begin(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        Append(new JournalEvent(operationId, kind, resourceId, "pending", TracksProviderAttempts: kind == "user"));
    }

    /// <summary>Marks an existing deletion intent committed after its database transaction commits.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="kind">The resource kind.</param>
    /// <param name="resourceId">The local resource identifier.</param>
    public void Commit(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        if (ReadProviderAttempts().Any(attempt => attempt.OperationId == operationId && attempt.IsPending))
            throw new InvalidOperationException("An unresolved provider deletion request prevents completion.");
        Append(new JournalEvent(operationId, kind, resourceId, "committed"));
    }

    /// <summary>Cancels an intent only after confirming that its database transaction did not commit.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="kind">The resource kind.</param>
    /// <param name="resourceId">The local resource identifier.</param>
    public void Cancel(Guid operationId, string kind, Guid resourceId)
    {
        ValidateDeletionKind(kind);
        if (ReadProviderAttempts().Any(attempt => attempt.OperationId == operationId))
            throw new InvalidOperationException("A provider deletion request prevents cancellation.");
        Append(new JournalEvent(operationId, kind, resourceId, "cancelled"));
    }

    /// <summary>Reads all intents, including incomplete operations requiring reconciliation.</summary>
    /// <returns>The journal operations.</returns>
    public IReadOnlyList<LocalDeletionOperation> Read()
    {
        var operations = ReadAll();
        ProviderDeletionAttemptEvidence.Validate(operations);
        return operations.Where(operation => operation.Kind != "provider").ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttempts() =>
        ProviderDeletionAttemptEvidence.Validate(ReadAll());

    /// <inheritdoc />
    public void BeginProviderAttempt(Guid attemptId, Guid operationId)
    {
        ProviderDeletionAttemptEvidence.EnsureCanBegin(ReadAll(), operationId);
        Append(new JournalEvent(attemptId, "provider", operationId, "pending"));
    }

    /// <inheritdoc />
    public void CompleteProviderAttempt(Guid attemptId, Guid operationId)
    {
        if (!ReadProviderAttempts().Any(attempt => attempt.AttemptId == attemptId && attempt.OperationId == operationId))
            throw new InvalidOperationException("The provider deletion request is not recorded.");
        Append(new JournalEvent(attemptId, "provider", operationId, "committed"));
    }

    /// <inheritdoc />
    public void ResolveProviderAttempt(Guid attemptId, Guid operationId) => CompleteProviderAttempt(attemptId, operationId);

    private LocalDeletionOperation[] ReadAll()
    {
        using var stream = Open();
        return Parse(stream).Values.ToArray();
    }

    /// <inheritdoc />
    public async Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) =>
        await DevelopmentDeletionJournalLock.AcquireAsync(path, cancellationToken);

    /// <inheritdoc />
    public void EnsureReady() { }

    /// <inheritdoc />
    public long GetRecoveryGeneration()
    {
        try
        {
            using var stream = new FileStream(GenerationPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ParseGeneration(stream);
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    /// <inheritdoc />
    public long AdvanceRecoveryGeneration()
    {
        using var stream = new FileStream(GenerationPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length == 0)
        {
            stream.Write(Encoding.GetBytes(GenerationHeader));
            stream.Flush(true);
        }
        var next = checked(ParseGeneration(stream) + 1);
        var bytes = Encoding.GetBytes(next.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
        if (stream.Length + bytes.Length > MaximumBytes)
            throw new InvalidDataException("The local deletion recovery generation history exceeds its size limit.");
        stream.Position = stream.Length;
        stream.Write(bytes);
        stream.Flush(true);
        return next;
    }

    private void Append(JournalEvent entry)
    {
        Validate(entry);
        using var stream = Open();
        var operations = Parse(stream);
        if (operations.TryGetValue(entry.OperationId, out var existing))
        {
            if (existing.Kind != entry.Kind || existing.ResourceId != entry.ResourceId)
                throw new InvalidDataException("A journal operation cannot change its target.");
            if (entry.Phase == existing.Phase)
                return;
            if (existing.Phase != "pending" || entry.Phase == "pending")
                throw new InvalidDataException("A completed journal operation cannot change.");
        }
        else if (entry.Phase != "pending")
        {
            throw new InvalidDataException("A deletion must be recorded before it is committed.");
        }

        var bytes = Encoding.GetBytes(JsonSerializer.Serialize(entry) + "\n");
        var reserved = entry.Phase == "pending"
            ? operations.Values.Where(operation => operation.Phase == "pending")
                .Sum(operation => CompletionSize(operation.OperationId, operation.Kind, operation.ResourceId))
              + CompletionSize(entry.OperationId, entry.Kind, entry.ResourceId)
            : 0;
        if (stream.Length + bytes.Length + reserved > MaximumBytes)
            throw new InvalidDataException("The development deletion journal is full.");
        stream.Position = stream.Length;
        stream.Write(bytes);
        stream.Flush(true);
    }

    private static long CompletionSize(Guid operationId, string kind, Guid resourceId) =>
        Math.Max(
            Encoding.GetByteCount(JsonSerializer.Serialize(new JournalEvent(operationId, kind, resourceId, "committed")) + "\n"),
            Encoding.GetByteCount(JsonSerializer.Serialize(new JournalEvent(operationId, kind, resourceId, "cancelled")) + "\n"));

    private FileStream Open() => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private string GenerationPath => path + ".generation";

    private static long ParseGeneration(FileStream stream)
    {
        if (stream.Length > MaximumBytes)
            throw new InvalidDataException("The local deletion recovery generation history exceeds its size limit.");
        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var content = reader.ReadToEnd();
        if (!content.StartsWith(GenerationHeader, StringComparison.Ordinal) || !content.EndsWith('\n'))
            throw new InvalidDataException("The local deletion recovery generation history is incomplete or invalid.");
        var lines = content[GenerationHeader.Length..].Split('\n');
        var generation = 0L;
        foreach (var line in lines[..^1])
        {
            if (!long.TryParse(line, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) ||
                value != generation + 1)
                throw new InvalidDataException("The local deletion recovery generation history is invalid.");
            generation = value;
        }
        return generation;
    }

    private static Dictionary<Guid, LocalDeletionOperation> Parse(FileStream stream)
    {
        if (stream.Length > MaximumBytes)
            throw new InvalidDataException("The development deletion journal exceeds its size limit.");
        using var reader = new StreamReader(stream, Encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var content = reader.ReadToEnd();
        if (!content.StartsWith(Header, StringComparison.Ordinal) || !content.EndsWith('\n'))
            throw new InvalidDataException("The deletion journal is incomplete or invalid.");

        var operations = new Dictionary<Guid, LocalDeletionOperation>();
        var lines = content[Header.Length..].Split('\n');
        foreach (var line in lines[..^1])
        {
            if (line.Length == 0)
                throw new InvalidDataException("The deletion journal contains an empty event.");
            JournalEvent entry;
            try
            {
                entry = JsonSerializer.Deserialize<JournalEvent>(line) ?? throw new InvalidDataException("The deletion journal contains an empty event.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("The deletion journal contains an invalid event.", exception);
            }
            Validate(entry);
            if (entry.Phase == "pending")
            {
                if (!operations.TryAdd(entry.OperationId, new(entry.OperationId, entry.Kind, entry.ResourceId, entry.Phase)))
                    throw new InvalidDataException("The deletion journal contains a duplicate intent.");
            }
            else if (!operations.TryGetValue(entry.OperationId, out var existing) || existing.Phase != "pending" ||
                existing.Kind != entry.Kind || existing.ResourceId != entry.ResourceId)
            {
                throw new InvalidDataException("The deletion journal contains an invalid completion.");
            }
            else
            {
                operations[entry.OperationId] = existing with { Phase = entry.Phase };
            }
        }
        return operations;
    }

    private static void Validate(JournalEvent entry)
    {
        if (entry.OperationId == Guid.Empty || entry.ResourceId == Guid.Empty ||
            entry.Kind is not ("user" or "organization" or "provider") || entry.Phase is not ("pending" or "committed" or "cancelled"))
            throw new InvalidDataException("The deletion journal contains invalid operation data.");
        if (entry.Kind == "user" && entry.Phase == "pending" && !entry.TracksProviderAttempts)
            throw new InvalidDataException("The deletion journal uses an unsupported account intent without provider request tracking.");
    }

    private static void ValidateDeletionKind(string kind)
    {
        if (kind is not ("user" or "organization"))
            throw new ArgumentException("The deletion kind is invalid.", nameof(kind));
    }

    private sealed record JournalEvent(Guid OperationId, string Kind, Guid ResourceId, string Phase, bool TracksProviderAttempts = false);
}

/// <summary>A development deletion operation and its durable journal state.</summary>
/// <param name="OperationId">The operation identifier.</param>
/// <param name="Kind">The resource kind.</param>
/// <param name="ResourceId">The resource identifier.</param>
/// <param name="Phase">The pending, committed, or cancelled state.</param>
internal sealed record LocalDeletionOperation(Guid OperationId, string Kind, Guid ResourceId, string Phase);
