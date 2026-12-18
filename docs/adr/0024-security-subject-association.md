# 0024 · Bind an internal subject to one account lifetime

**Accepted for association invariants only, 2026-12-18.** Implementation covers a pure value and its terminal transition.

## Context and choice

A host can reuse a local account identifier. A subject derived from that identifier, a lookup result or an email match could attach an earlier account's rights to its successor. Using the incarnation alone also discards realm, scope and typed identity. Keep the security identifier independent.

- **D1.** Generate a nonzero random GUID for a candidate. Keep it and the complete incarnation-bearing [0022 key](0022-host-identity-key.md) immutable. Reject permanent non-reuse mode. Compare both identifiers exactly. Within an installation the registry must eventually enforce unique subjects and unique complete keys across all history, with at most one current subject per locator. An epoch change cannot reopen an old key.
- **D5.** Only trusted terminal evidence for the exact pair may cause retirement. Preserve the pair in a terminal value and tolerate duplicate delivery. Absence, outage and inconsistent reads cannot establish deletion. Block unresolved reuse. A later incarnation needs independent admission and a fresh subject. Never transfer grants or ownership implicitly.
- **D3.** Require the authoritative writer conflict in the same database through issuance and refresh commit. Every relevant writer must participate. A second read cannot close the race. SharpAccess owns its transaction.
- **D7 and D8.** Require current epoch, exact host revision, independent security revision and complete authorization versions on protected use. Keep [0023 revalidation](0023-authoritative-host-lifecycle.md) separate from pair consistency. Require atomic audit, durable outcome receipts, discoverable intent and independent recovery authority. Withhold uncertain results pending reconciliation.

## Boundaries and consequences

A candidate has no rights. Multiple candidates can exist for the same key. A value cannot check registry history, select the current row, authenticate an event or invalidate another holder's old immutable copy. Future admission and reads must enforce those checks under isolation. A retired pair cannot match, including when the locator is reused. Test both directions of mismatch and delayed retirement independently.

**Conditional directions.** D2 requires named proof authorities and binding, expiry and replay rules. D4 needs provider-specific privileges, writer participation and lock evidence, including SQLite file risk and a safe PostgreSQL lock boundary. D6 requires a reviewed retention and disposal policy. Terminal event ordering and owner recovery, version representation, revocation scope, receipt storage, recovery infrastructure and limits remain open. Future provider work requires bounded parameterized native SQL, explicit isolation, verified plans, rollback and ambiguous-commit recovery.

**D9 requires separate approval.** No legacy reinterpretation or automatic migration. This increment changes no public API, credentials, token flow, provider or stored state. Rollback can remove the isolated model with its tests and mutation registrations as a unit before integration.
