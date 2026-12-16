# ADR 0023 — Authoritative host lifecycle revalidation

Accepted 2026-12-16 for the internal provider-neutral contract only.

## Context

The current AuthUser and IAuthUserStore model owns a GUID account and an Int32 security version. JWT validation checks active and verified state, compares both version claims against that version and checks tenant context. AuthSessionIssuer consumes an existing account. RefreshSessionUseCase prepares a replacement and delegates rotation to the store. None of those paths changes here. A host revision belongs to a different authority and cannot replace either future SharpAccess security or authorization revisions.

## Decision

Trusted server composition must explicitly select one cancellation-aware resolver bound to the configured realm, scope rules, identifier type and authoritative host source. Pass it the expected [ADR 0022](0022-host-identity-key.md) key from independently authenticated state. Never select trust, a key or a revision from request data, a header or lookup success. No host has a permanent-non-reuse exemption. Reject even a structurally valid mode 00 key because it lacks an incarnation.

The resolver must read current committed state as one coherent observation on each check. Return an immutable snapshot of the actual canonical key, host revision, uniqueness, activation, verification and deletion. Do not just echo the lookup key. Use null for absence, unavailable or incomplete state. Reject multiple hits, conflicting observations and unknown flags at the source. A non-unique snapshot is also rejected locally. The snapshot retains only immutable key and scalar values. No credentials, principals or authorization grants cross this boundary.

The host owns a nonnegative Int64 per incarnation. Advance it strictly and atomically with every relevant credential, activation, verification, deletion or other security change, including reversals. Never wrap, recycle or reset it. Zero and Int64.MaxValue can match exactly. At exhaustion block any change requiring advancement until safe recovery invalidates previous proofs. On rollback, restore or uncertainty withhold resolution until durable reconciliation prevents old evidence becoming valid again. Never reassign an incarnation. Reuse of an identifier requires a new incarnation and later a separate security subject without inherited privileges.

SharpAccess compares the entire immutable key and requires the exact previous nonnegative revision, unique, active, verified and undeleted state. Reject both revision advances and regressions. A newer revision cannot validate an older proof. Return false for malformed expectations, unavailable resolver, missing or inconsistent answers and resolver errors, including timeout or cancellation independent of the caller. Do not log or return exception data. Check caller cancellation before dispatch, forward the same token and check it again after success or failure. Propagate cancellation with the caller token. Resolvers must bound work and honor cancellation. Cancellation after the final check cannot undo a completed observation.

## Limits and consequences

True means only that the observed lifecycle matches. It authenticates nobody and grants no permission. Equality cannot detect a dishonest resolver, stale replica, prior rollback to the same value, or a missed revision increment. Neither time-based caching nor eventual events prove freshness. Synthetic tests and critical mutations exercise the comparison, ownership and failure contract only.

Before integration, require authoritative reads on protected validation and a transaction-bound read with appropriate isolation through issuance or rotation commit, or a separately proven equivalent durable revision fence. A second unprotected read leaves a race. Do not enlist a host unit of work or assume cross-owner atomicity. Independently check subject, security and authorization revisions and active tenant membership. Keep provider mutations and mandatory audit atomic, with bounded cleanup and reconciliation of ambiguous commits. Prove these guarantees with real concurrency, outage and recovery tests before enabling integration.

No public API, credential flow, provider, storage or wire change. Removing the unused contract and its tests requires no data migration. Subject mapping, concrete authority selection and fencing remain separate decisions.
