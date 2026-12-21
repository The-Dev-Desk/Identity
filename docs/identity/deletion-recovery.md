# Deletion and restore recovery

## Recovery generation

Deletion-capable API and worker hosts capture the generation from the independent
control evidence container at startup. That immutable history is outside SQL
backups. New installations start at generation `0`.

The database stores the active generation in `DeletionRecoveryState`. Account and
organization deletion acquire the SQL recovery barrier and verify their configured
generation before making changes. The barrier serializes generation updates with
in-flight deletion operations. A host configured with an older generation fails
closed rather than resuming deletion after recovery.
Development deletion also rechecks external hold evidence and the recovery
generation between its SQL, image, and provider steps. A check cannot cancel or
fence an external request already sent; the coordinated shutdown and recovery
rehearsal are still required.

The operator commands `--prepare-deletion-restore` and
`--synchronize-deletion-recovery-generation` read
`ConnectionStrings:DeletionRecoveryOperator` and both configured evidence
containers, including the separately protected provider-response container. Their
SQL principal must be assigned the `DeletionRecoveryOperator`
role. The first command advances external history and the SQL fence; the second
reapplies the external high-water mark after a restore.
The operator command uses Azure CLI authentication for Blob evidence access, and
the SQL connection must use verified TLS. Grant only the required Blob data access
and SQL role membership to the recovery operator. Initialize the evidence
policies as described in the [readiness guide](production-readiness.md) before
starting evidence-enabled hosts.

The initialized deletion-evidence container also contains a permanent
`_system/coordination-lock` blob. Cooperating deletion, hold and recovery
operations acquire its infinite lease before their SQL barrier, including when
they connect to different databases. A missing blob or unavailable lease blocks
the operation; runtime hosts do not recreate it. Exclude it from lifecycle
deletion. An interrupted or uncertain acquisition, crashed host, or failed
release can leave the lease held indefinitely. Do not break the lease or
reinitialize missing evidence while any host or external request might still be
active: stop all hosts, investigate and reconcile in-flight provider and Blob
work, and obtain operator approval first. Lease breaking requires separately
authorized Blob write access.

The shared lease assumes all participants use the same evidence container and
do not bypass or forcibly break it. It cannot revoke an already-sent request or
prove that a timed-out provider request has stopped. Continue to follow the
coordinated shutdown and restore procedure; validate Azure lease, immutable
storage and operator recovery behavior in the isolated rehearsal.

## Uncertain provider requests

The Development account-deletion coordinator records an independent attempt
before sending each provider request. A failed, cancelled, or interrupted call
leaves the attempt pending; a restart does not retry it, complete the account
deletion, or permit restore preparation. A successful response is recorded in
the worker-controlled provider-response
container. Operator resolutions are recorded separately in the operator-only
control container. Completion evidence in the shared runtime-writable container
is rejected without a matching protected proof. A forged completion can be
listed as uncertain and resolved only if its account operation remains pending;
conflicting completed account evidence requires incident investigation.
Production provider deletion remains disabled: the application does
not yet prove exclusive ownership of an Auth0 user shared with other clients.

An individually attributable operator with the `DeletionRecoveryOperator` SQL
role and authorized access to the current evidence containers can run
`--list-uncertain-provider-deletions`. It reports operation and attempt IDs,
not provider identities. Investigate using the approved restricted account
inventory, provider evidence and independent operational records. Attempt
evidence does not identify which linked provider identity was targeted or carry
a provider-side request ID. **Do not resolve based on a timeout, cancellation,
process exit, or a lease break.** Resolve only after independent evidence
establishes that every possible provider request for this account that could
correspond to the attempt can no longer execute; if that cannot be established,
leave it blocked and escalate. Stop all hosts and account for in-flight work
before breaking a lease.

Account intents without provider-attempt tracking are unsupported and cause
evidence reads to fail closed. There is no migration or automatic recovery for
the old format. For a fresh pre-production installation, use newly initialized
evidence only after stopping all hosts and independently confirming that no
provider or Blob requests can still complete. Do not discard existing evidence
or connect an existing database to replacement evidence to bypass this check.

When verification and approval are complete, run
`--resolve-uncertain-provider-deletion <operation-id> <attempt-id>`, type
`CONFIRM`, and provide a non-sensitive reason including an evidence reference.
The command checks the SQL recovery barrier and generation, records an
attributable SQL audit event, then appends protected resolution evidence. The
SQL database must still contain the matching disabled, pending account request.
If the evidence write fails or its outcome is uncertain, it might or might not
have persisted; inspect both stores before repeating the attestation. A
resolution attests only that the old request cannot
execute; it does not assert that deletion succeeded. A later retry may send
another request after all normal deletion and hold checks.

This is an operator attestation, not automatic proof of request termination.
SQL auditing can be rolled back by a database restore; retain the approval and
its evidence reference in an independent protected operator record. SQL auditing
and the evidence containers require separate privileged-access monitoring, and
the procedure must be validated in an isolated environment.

For an enrolled **local Development** installation with Blob evidence disabled,
stop every enrolled host and use `--list-uncertain-local-provider-deletions`
or `--resolve-uncertain-local-provider-deletion <operation-id> <attempt-id>`.
These commands require the exclusive enrollment lock, a loopback SQL operator
connection, the same independent verification and audited reason, and the
enrolled local journal. They refuse a non-Development environment or enabled
Blob evidence. Local files are not independently protected and are not a
production recovery mechanism.

## Coordinated restore procedure

1. Run `--prepare-deletion-restore`. It appends a new generation to the immutable
   external evidence and synchronizes SQL while holding the recovery barrier. The
   command waits for in-flight deletion operations to release the barrier; do not
   continue if it fails. Preparation refuses to advance while any account or
   organization deletion evidence remains pending. Investigate and reconcile
   pending operations using the approved recovery procedure; do not cancel
   evidence merely to make preparation succeed.
2. Stop or scale every API and worker revision to zero. Keep them stopped through
   restore and reconciliation. Do not rely on a local process lock to coordinate
   hosts running on separate machines.
3. Restore SQL and image Blob data to the coordinated recovery point. Do not replace
   any evidence container with an earlier copy; their current immutable
   deletion, legal-hold, and generation history is required for reconciliation.
   The containers currently share the image storage account: verify that the
   selected Blob restore excludes all evidence containers, or use a separately
   reviewed isolation design. Do not proceed if this cannot be demonstrated.
   Their locked retention must be at least 120 days and exceed the maximum age
   of any SQL backup that can still be restored.
4. Apply the latest approved SQL migrations while the application remains stopped.
   The recovery-generation state and procedures must exist before synchronization.
5. Before starting any application host, run
   `--synchronize-deletion-recovery-generation` against the restored SQL database.
   This restores the configured generation fence that the SQL backup may have rolled
   back.
6. Reconcile legal holds from their independent evidence using the operator
   reconciliation command. Resolve any pending deletion or image-purge evidence
   before exposing the database; the normal startup recovery checks must pass.
   Hold release and reconciliation require the SQL generation to match external
   evidence. A hold placement against an unsynchronized database records its
   external evidence but fails before updating SQL; synchronize and reconcile
   that evidence before resuming deletion.
7. Start the new API and worker revisions. Keep old revisions inactive. As part of
   the rehearsal, resume a host that captured the previous generation before the
   restore and verify it cannot pass the deletion barrier.
8. Verify sign-in, authorization, deletion state, Blob state, and audit evidence.
   Record measured recovery time and data-loss window; the documented RTO/RPO remain
   targets until a rehearsal demonstrates them.

If preparation fails, its external generation may already have advanced even
though SQL was not updated. Do not retry the restore or restart hosts. Stop all
hosts, account for in-flight external requests, and verify that the operator
connection targets the intended SQL database and current evidence containers.
Run `--synchronize-deletion-recovery-generation`, then rerun
`--prepare-deletion-restore` before proceeding. If synchronization fails, stop
and investigate; never roll back or replace the external generation history.

Do not perform a restore while application hosts are active. The generation fence
protects deletion operations, while the maintenance window and stopped revisions
prevent ordinary application writes from racing the coordinated restore.

For the Terraform-managed `images` container, Azure documents the inclusive
start and exclusive end range `images` to `images-0` for restoring the entire
container. After completing steps 1–2 and independently verifying the target
account and UTC recovery point, an operator can initiate that range with:

```text
az storage blob restore --resource-group <resource-group> --account-name <storage-account> --time-to-restore <UTC-time> --blob-range images images-0
```

Do not omit `--blob-range`: an omitted range selects the whole account. This
command does not restore SQL, synchronize the generation, reconcile holds, or
verify that hosts are stopped. Confirm the selected range and resulting data in
the isolated restore rehearsal. Azure restores block blobs only and does not
restore deleted containers; see Microsoft's [point-in-time restore guidance](https://learn.microsoft.com/en-us/azure/storage/blobs/point-in-time-restore-manage).

## Readiness boundary

Local integration tests prove the SQL generation guard and its fail-closed behavior.
They do not prove Azure SQL/Blob restore behavior, deployment revision control,
identity-provider outcomes, or the end-to-end RTO/RPO. Those require an authorized,
isolated Development environment and a recorded recovery rehearsal.
