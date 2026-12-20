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
the operation to finish. This is a conservative development safeguard, not a
production legal-hold guarantee: session loss or database restore can remove the
lock or lose a hold while an external request is in flight. Direct SQL, external
systems and backups do not consult the registry. Continue independent legal-hold
procedures; do not run cleanup or deletion if a hold might be unregistered or
the registry may be stale. Production account and organization deletion remain
unimplemented. A hold can stop the development worker or prevent pending-operation
recovery; resolve and release it through the approved operator process before
restarting the worker.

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
EXEC dbo.usp_PlaceAuditLegalHold @Id = '00000000-0000-0000-0000-000000000001',
    @Scope = N'global', @SubjectId = NULL, @Reason = N'approved hold';
EXEC dbo.usp_ReleaseAuditLegalHold @Id = '00000000-0000-0000-0000-000000000001',
    @Reason = N'approved release';
```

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

Call `dbo.usp_CleanupAudit @MaximumCount = 500, @Reason = N'approved cleanup'`
outside a transaction with implicit transactions disabled. The permitted batch
size is 1–500. Check the returned deleted count and `BlockedByHold`, committed
`audit.cleanup` event, independent database audit and trigger health. Repeat
only after renewing the approval and hold checks. Zero deleted is not proof
that retention is complete. A failed or uncertain call must be investigated,
not blindly retried.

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
events expire and prevents unsafe downgrade. An upgrade from a policy schema
without that bit treats its history as changed.

**Remaining indefinite retention:** released `AuditLegalHolds` retain scope,
subject identifiers and timestamps without a cleanup policy; these can be
personal data. `AuditOrganizations` and organization deletion markers also
retain linkable identifiers without cleanup. Provider event receipts have no
cleanup policy and their identifiers may be linkable to people. These stores
need separate retention and legal review; this procedure does not clean them.
Cleanup does not erase backups or other stores.

## Required integration contract for other deletion

Before any other deletion is enabled, implement and independently review a
fail-closed protocol across *all* deletion paths and stores. It must serialize
hold placement and release with each affected deletion through completion,
including external side effects; SQL procedures use the transaction-owned
exclusive application lock `Identity.AuditRetention` as a starting point, not
as a complete distributed protocol. Missing, stale, unavailable, ambiguous,
or unreconciled hold state must block deletion. Define how global, organization,
and user holds apply to actor, subject, target, tenant, provider records, images
and backups, including records without resolvable identifiers. Consult all
active overlapping holds, protect placement/release races, preserve runtime
append-only audit permissions and trigger protections, and test rollback,
concurrency, restore and recovery. Independently protect and reconcile hold
and deletion evidence.
