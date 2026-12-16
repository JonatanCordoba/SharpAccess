# ADR 0022 — Canonical host identity key

Accepted 2026-12-16 for the internal value and codec only.

## Context

Two accounts may share the same textual identifier across identifier types, hosts, tenants or successive account incarnations. Converting an identifier to display text loses those distinctions. A hash alone can collide. Use the complete bounded byte sequence as the value and keep the independent random security subject separate.

## Format 01

Concatenate the following fields without padding. Every UUID is nonzero and uses the 16 bytes of its RFC network representation. Tags are single bytes in hexadecimal.

1. Version 01 and the immutable realm UUID.
2. Scope 00 for global or 01 followed by the tenant UUID.
3. Type 01 for UUID, 02 for Int32, 03 for Int64 or 04 for opaque text.
4. Unsigned two-byte big-endian payload length and exactly that many bytes. A UUID uses 16 bytes. Integers use four or eight big-endian two's-complement bytes, including negative values and zero. Text uses 1–256 bytes of strict UTF-8. Reject NUL and malformed Unicode. Preserve case, whitespace, combining sequences and literal U+FEFF without adding a preamble or normalizing.
5. Incarnation 01 followed by its UUID. Only a caller with independently established permanent non-reuse may explicitly select mode 00 without a UUID. Decoding must match the selected policy. No host has received an exemption.

Require 23–310 bytes. Reject all unsupported tags, wrong lengths, truncation, surplus data and noncanonical encodings. Compare every byte and keep inputs and outputs independent. A hash serves only in-memory collection lookup.

## Independent vectors

Spaces separate wire fields. Realm 00112233-4455-6677-8899-aabbccddeeff, tenant 10213243-5465-7687-98a9-bacbdcedfe0f and incarnation fedcba98-7654-3210-0123-456789abcdef use their written hexadecimal order. The negative integer vectors use fixed-width signed arithmetic.

```text
01 00112233445566778899aabbccddeeff 00 01 0010 112233445566778899aabbccddeeff00 01 fedcba98765432100123456789abcdef
01 00112233445566778899aabbccddeeff 00 02 0004 fffffffe 00
01 00112233445566778899aabbccddeeff 00 03 0008 8000000000000000 01 fedcba98765432100123456789abcdef
01 00112233445566778899aabbccddeeff 01 102132435465768798a9bacbdcedfe0f 04 0002 c3a9 01 fedcba98765432100123456789abcdef
```

## Consequences

The key conveys no permission. Never choose policy from incoming bytes. Keep account linking, lifecycle decisions, authorization and storage outside this codec. Reject future versions until an explicit migration accounts for collisions and existing links. Rollback can remove the unused internal codec without schema or RC1 changes. Unit tests pin the independent vectors, malformed input behavior and ownership. Critical mutations check the distinctions above.
