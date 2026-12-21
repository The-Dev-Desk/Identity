using System.Text;
using System.Text.Json;
using Identity.Infrastructure.Persistence.Operations;
using Xunit;

namespace Identity.UnitTests.Operations;

/// <summary>Verifies development deletion journals retain pending and committed intents.</summary>
public sealed class LocalDeletionJournalTests
{
    /// <summary>Reserves enough room to complete every admitted intent at the journal limit.</summary>
    [Fact]
    public void ReservesTerminalEventsForAllPendingOperations()
    {
        const int maximumBytes = 8 * 1024 * 1024;
        const string header = "Identity.LocalDeletionJournal.v1\n";
        var path = Path.Combine(Path.GetTempPath(), $"identity-journal-{Guid.NewGuid():N}");
        try
        {
            var filler = Guid.NewGuid();
            var target = Guid.NewGuid();
            static string Event(Guid operation, Guid resource, string phase) =>
                JsonSerializer.Serialize(new
                {
                    OperationId = operation, Kind = "user", ResourceId = resource, Phase = phase,
                    TracksProviderAttempts = phase == "pending"
                });
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            var pendingSize = Encoding.UTF8.GetByteCount(Event(first, target, "pending") + "\n");
            var terminalSize = Encoding.UTF8.GetByteCount(Event(first, target, "committed") + "\n");
            var prefix = header + Event(filler, target, "pending");
            var suffix = "\n" + Event(filler, target, "committed") + "\n";
            var padding = maximumBytes - 2 * (pendingSize + terminalSize) - Encoding.UTF8.GetByteCount(prefix + suffix);
            File.WriteAllText(path, prefix + new string(' ', padding) + suffix, new UTF8Encoding(false));

            var journal = new LocalDeletionJournal(path);
            journal.Begin(first, "user", target);
            journal.Begin(second, "user", target);
            journal.Begin(first, "user", target);
            Assert.Throws<InvalidDataException>(() => journal.Begin(Guid.NewGuid(), "user", target));
            journal.Commit(first, "user", target);
            journal.Cancel(second, "user", target);
            Assert.Equal(maximumBytes, new FileInfo(path).Length);
            Assert.Equal("committed", journal.Read().Single(operation => operation.OperationId == first).Phase);
            Assert.Equal("cancelled", journal.Read().Single(operation => operation.OperationId == second).Phase);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Persists idempotent operations and rejects conflicting or missing intents.</summary>
    [Fact]
    public void RecordsPendingAndCommittedOperations()
    {
        var path = Path.Combine(Path.GetTempPath(), $"identity-journal-{Guid.NewGuid():N}");
        try
        {
            var journal = new LocalDeletionJournal(path);
            Assert.Throws<FileNotFoundException>(() => journal.Read());
            journal.Initialize();
            Assert.Throws<IOException>(() => journal.Initialize());
            var operation = Guid.NewGuid();
            var target = Guid.NewGuid();
            journal.Begin(operation, "user", target);
            journal.Begin(operation, "user", target);
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.Throws<InvalidDataException>(() => journal.Commit(operation, "user", Guid.NewGuid()));
            Assert.Throws<InvalidDataException>(() => journal.Commit(Guid.NewGuid(), "user", target));
            journal.Commit(operation, "user", target);
            journal.Commit(operation, "user", target);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
            Assert.Throws<InvalidDataException>(() => journal.Begin(operation, "user", target));
            Assert.Throws<InvalidDataException>(() => journal.Cancel(operation, "user", target));
            var cancelled = Guid.NewGuid();
            journal.Begin(cancelled, "organization", target);
            journal.Cancel(cancelled, "organization", target);
            journal.Cancel(cancelled, "organization", target);
            Assert.Equal("cancelled", journal.Read().Single(x => x.OperationId == cancelled).Phase);
            Assert.Throws<InvalidDataException>(() => journal.Commit(cancelled, "organization", target));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Refuses a truncated journal rather than silently losing deletion intents.</summary>
    [Fact]
    public void RejectsTruncatedJournal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"identity-journal-{Guid.NewGuid():N}");
        try
        {
            var journal = new LocalDeletionJournal(path);
            journal.Initialize();
            File.AppendAllText(path, "{\"OperationId\":");
            Assert.Throws<InvalidDataException>(() => journal.Read());
            Assert.Throws<InvalidDataException>(() => journal.Begin(Guid.NewGuid(), "organization", Guid.NewGuid()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Rejects pending operations and restored data until committed deletions have been reconciled.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryRejectsPendingOrUnappliedDeletions()
    {
        var path = Path.Combine(Path.GetTempPath(), $"identity-journal-{Guid.NewGuid():N}");
        try
        {
            var journal = new LocalDeletionJournal(path);
            journal.Initialize();
            var operation = Guid.NewGuid();
            var resource = Guid.NewGuid();
            journal.Begin(operation, "user", resource);
            var guard = new LocalDeletionRecoveryGuard(journal);
            var checks = 0;
            Task<bool> IsApplied(LocalDeletionOperation _, CancellationToken __)
            {
                checks++;
                return Task.FromResult(false);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(IsApplied, CancellationToken.None));
            Assert.Equal(0, checks);
            journal.Commit(operation, "user", resource);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(IsApplied, CancellationToken.None));
            Assert.Equal(1, checks);
            await guard.EnsureSafeAsync((entry, _) => Task.FromResult(entry.ResourceId == resource), CancellationToken.None);
            var cancelled = Guid.NewGuid();
            var cancelledResource = Guid.NewGuid();
            journal.Begin(cancelled, "organization", cancelledResource);
            journal.Cancel(cancelled, "organization", cancelledResource);
            await guard.EnsureSafeAsync((entry, _) => Task.FromResult(entry.ResourceId == resource), CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
