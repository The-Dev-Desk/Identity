# Audit retention policy and hold registry

The database migration records a per-database policy of **12 calendar months**
by default. An approved operator can select 90–2,555 days or 4–84 calendar
months. These choices do not exceed seven calendar years; 2,555 days is not
equivalent to seven calendar years when leap days occur. The setting is a
retention target, not a deletion schedule or a guarantee of deletion.

The operator-invoked audit cleanup described below blocks on **any** active
registered hold, regardless of scope. It is not scheduled or run by the worker.
The coordinated Development-only organization and account deletion paths block
on any active registered hold. They hold a dedicated SQL session lock during
their normal image and provider operations, so registered hold changes wait for
the operation to finish. They also check a recovery generation retained outside
SQL backups, which fences stale deletion hosts after the documented restore
procedure. This remains a Development safeguard, not a production legal-hold
guarantee. Direct SQL and external systems do not consult the registry. Continue
independent legal-hold procedures; do not run cleanup or deletion if a hold might
be unregistered or the registry may be stale. Production account and organization
deletion remain disabled. A hold can stop the development worker or prevent
pending-operation recovery; resolve and release it through the approved operator
process before restarting the worker.

## MVP policy baseline

These are conservative operating defaults, not a claim of legal compliance.
Obtain privacy/legal review before applying them to customer production data.

- Keep the configurable 12-calendar-month audit-event default. Cleanup stays
  manual and approval-based; do not schedule it for the MVP.
- An active legal hold has no automatic expiry. It blocks audit cleanup and
  covered deletion. Only an authorized, audited release ends the hold.
- Control evidence requires an independently managed container-level Azure
  legal hold in addition to finite locked retention (120–2,555 days). This
  protects all control evidence while the Azure hold remains active, including
  released-hold metadata and recovery generations. The application refuses
  evidence operations when the container hold is absent. Live Azure behavior,
  permissions, monitoring, and the controlled release and cleanup process
  still require verification and legal/privacy review before production use.
- Keep released hold metadata for 12 months after release, then make it
  eligible for cleanup only after independently reconciling the hold registry
  and evidence. This metadata cleanup is not implemented.
- Keep organization-deletion markers and provider-event receipts for at least
  120 days after completed deletion: the 90-day backup-deletion target plus a
  30-day restore/reconciliation buffer. New organization-deletion markers have a
  database-generated UTC completion time; older markers remain undated and must
  not be assigned an inferred age. Do not remove records until every
  restorable backup containing the deleted state has expired and restore
  reconciliation has completed. Cleanup for these records is not implemented.
  Provider receipt deduplication also permits operator replay without an
  established maximum replay horizon; age alone cannot establish that a receipt
  is safe to remove. Establish and enforce that horizon, including restore and
  replay behavior, before implementing receipt cleanup.
- Keep immutable generation, deletion, and hold evidence at least as long as
  any SQL backup remains restorable; the configured minimum is 120 days and must
  be extended if backup retention is longer.
- A legal hold overrides normal retention and backup expiry for the covered
  records. Reconcile held data after restoration before resuming cleanup.

Keep the 24-hour RTO and one-hour RPO as MVP targets, with Azure SQL's current
seven-day point-in-time recovery window. These targets are unproven until a
SQL/Blob/provider restore rehearsal succeeds. Do not extend backup retention or
add recovery services without reviewing their cost first.

## Operator procedure

After applying the migration through the controlled process, use individually
attributable, approved, time-limited SQL access and independent privileged
access auditing. No runtime role is granted these procedures. Grant only the
necessary procedure execution and read access to an authorized operator, never
direct table mutation or audit mutation. The procedures require their own
transaction and must not be called within an enclosing transaction or with
implicit transactions enabled. Supply a non-sensitive, nonblank reason of at
most 1,000 characters:

```sql
EXEC dbo.usp_SetAuditRetentionPolicy @Unit = N'months', @Amount = 12, @Reason = N'approved policy';
```

Place, release, and reconcile holds using the coordinated worker commands in
the [readiness guide](production-readiness.md), not direct SQL calls. Those
commands record external control evidence and use the restricted
`AuditHoldOperator` SQL role.

Use a unique, nonzero hold ID. Scopes are `global`, `organization`, and `user`;
the latter two require the corresponding nonzero internal ID. There is no
foreign key: historical identifiers must remain representable after deletion.
Multiple holds may overlap; releasing one does not release another. A hold ID
cannot be reused. Placement and release commit an audit event atomically with
the registry change; policy changes also record old and new values. Review the
registry, audit events, independently recorded approval and the actual outcome.
Protect identifiers and reasons from inappropriate disclosure. Audit and hold
tables are not an independently tamper-proof record against privileged SQL
access. Restore from an older backup can lose later holds or policy changes:
reconcile with an independently protected, current hold inventory before
resuming any deletion. Downgrade is refused once the policy has been changed
or a hold recorded.

## Controlled audit cleanup

No principal is placed in the `AuditCleanupOperator` role by the migration.
Only after legal approval, target-environment review, independent auditing and
restore rehearsal, grant that role temporarily to an individually attributable
operator login. Never grant it to runtime identities or use shared logins or
impersonation. No automatic cleanup is enabled. Reconcile all legal holds and
the policy against an independently protected current inventory before **each**
run, including after any restore; database contents alone cannot prove that a
later hold was not lost. If reconciliation or authorization is uncertain, do
not run cleanup.

Use the worker operator command `--cleanup-audit <maximum-count>` with
`ConnectionStrings:IdentityAuditCleanupOperator` assigned to the
`AuditCleanupOperator` role, verified SQL TLS, Azure CLI evidence access and
the configured evidence containers. The permitted batch size is 1–500. Supply
a non-sensitive reason at the prompt. The command acquires the shared evidence
lease and the SQL recovery barrier, verifies the external and SQL recovery
generation, and refuses cleanup if any independently recorded hold is active or
has an unconfirmed release. The SQL procedure separately checks registered
holds and records its audit event.

Check the returned deleted count and SQL hold result, committed `audit.cleanup`
event, independent database audit and trigger health. Repeat only after renewing
the approval and hold checks. Zero deleted is not proof that retention is
complete. A failed or uncertain call may have committed; investigate both the
SQL audit and resulting records rather than blindly retrying.

Do not invoke `dbo.usp_CleanupAudit` directly: SQL cannot verify the Blob lease
or independently protected holds. The SQL operator role can technically bypass
the command, so restrict and independently audit its use. A forced lease break,
privileged SQL or Blob changes, and unregistered holds are not fenced by this
command. Follow the coordinated restore and legal-hold procedures and rehearse
the complete operation before production use.

The procedure uses `EXECUTE AS OWNER` only within this fixed, restricted
module, records `ORIGINAL_LOGIN()`, and denies execution to runtime roles even
if they are mistakenly added to the cleanup role. It takes the same exclusive
transaction-owned lock as policy and hold changes. It validates the policy and
the exact enabled append-only trigger, checks all holds, and deletes only
eligible rows. It temporarily disables and reenables that trigger *within the
same transaction*; SQL Server's schema modification lock prevents concurrent
table access across that interval. Audit insertion, deletion and trigger state
roll back together on failure. Runtime identities retain their explicit
mutation and trigger-alteration denials; session context is not used. Trigger
DDL and table scans can block writers and health checks, so rehearse the
operational impact and use small batches. This is not protection against
privileged SQL administrators; independently audit their activity.

All audit events, including policy changes, holds and cleanup, expire by adding
the configured calendar months or fixed 24-hour days to each event's UTC
timestamp, clamping month-end as SQL Server `DATEADD(month, ...)` does. Any
active hold blocks all audit cleanup. A policy reduction must not bypass holds
or other legal obligations. Out-of-range timestamps cause cleanup to fail
closed. The non-personal `PolicyEverChanged` bit persists after policy audit
events expire and prevents unsafe downgrade.

**Remaining indefinite retention:** released `AuditLegalHolds` retain scope,
subject identifiers and timestamps without a cleanup policy; these can be
personal data. `AuditOrganizations` and organization deletion markers also
retain linkable identifiers without cleanup. Provider event receipts have no
cleanup policy and their identifiers may be linkable to people. These stores
need separate retention and legal review; this procedure does not clean them.
Cleanup does not erase backups or other stores.

## Remaining production deletion and retention scope

The Development-only account and organization coordinators described above
consult SQL and immutable Blob hold evidence while their SQL session lock is
held. The recovery-generation guard rejects stale deletion hosts at its guarded
barrier, but it does not make the SQL registry authoritative across database
restore or protect unrelated cleanup of hold history, organization deletion
markers, or provider receipts. These safeguards are not a production deletion
protocol.

Before enabling production deletion or automated cleanup of those retained
stores, implement and independently review a fail-closed protocol across all
affected paths and stores. It must serialize hold placement and release with
each deletion through completion, including external side effects; the SQL
application lock is a starting point, not a complete distributed protocol.
Missing, stale, unavailable, ambiguous, or unreconciled hold state must block
deletion. Define how global, organization, and user holds apply to actor,
subject, target, tenant, provider records, images, and backups, including
records without resolvable identifiers. Consult all active overlapping holds,
protect placement/release races, preserve runtime append-only audit permissions
and trigger protections, and test rollback, concurrency, restore, and recovery.
Independently protect and reconcile hold and deletion evidence.
