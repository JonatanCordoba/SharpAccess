# 0025 · Scope server authentication to a single candidate operation

**Internal G2 candidate. No deployment or promotion decision.**

An authoritative lookup can identify a host account without proving credential control. The host can also change that account after verification. A boolean result or an unbound snapshot is insufficient.

## Ownership and decision

- The host owns credentials, versioned peppers, account lifecycle and all writer paths. Trusted composition pins one installation, realm, issuer, audience and explicit mode. Host verification must be bounded, rate limited, cancellation aware and return the state actually authenticated. Local verification consumes a compatible Argon2id observation and never writes it. Neither mode falls back to another.
- Core preserves the complete [0022 identity](0022-host-identity-key.md), [0023 eligibility and exact revision](0023-authoritative-host-lifecycle.md) and [0024 subject lifetime](0024-security-subject-association.md). Associate independent epoch, host, security and authorization generations with each candidate. Explicitly distinguish tenant scope from absence. Overflow requires denial and recovery.
- A trusted credential result is bound to one challenge, actor, target, purpose, nonce, correlation, state and short lifetime. Preserve a monotonic admission deadline across waits. Require a new authoritative observation and sufficient commit time. A proof comparison does not consume the nonce. Do not release anything based on it alone.
- The selected provider must lock current authoritative dependencies through commit, enforce a unique spend, exact historical mapping and current pointer, and commit effects, receipt and mandatory audit together. No host enlistment. A subject returned by a lookup cannot prove currency. Uncertain delivery requires independent reconciliation and invalidation. A terminal observation must be authenticated and ordered before any retirement.
- Only the server holds the full access context. Use an independent bounded random reference. Reject alternate encodings, wrong purpose, expired state and stale tuples. Require current authorization independently at every protected use.

## Consequences

The isolated candidate changes no RC1 routes, package identities, public contracts or persisted state. Keep it unreachable from the legacy composition. A provider without writer-conflict, replay, independent recovery and startup evidence must remain unavailable. Verify independent vectors and mutations before integration, then real concurrent transactions, denied privileges, failure recovery and fresh readback. A rollback before integration can remove the candidate with its test and mutation registrations. No conversion or rights transfer is implied.
