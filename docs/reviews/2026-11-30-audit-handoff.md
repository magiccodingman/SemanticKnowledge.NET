# Audit remediation and follow-up validation

This branch follows the November 30, 2026 review of main commit
`0e6e36317903abe17bdf8163b1befc3b09f167f2`.
The original report is **SemanticKnowledge.NET-Review-2026-11-30.pdf**.
This document records the implementation, migration implications, and remaining work so a follow-up agent can proceed without the original chat.

- Main remediation: [SemanticKnowledge.NET PR #14](https://github.com/magiccodingman/SemanticKnowledge.NET/pull/14).
- Narrow SQLite candidate query: [OnnxTextEmbeddings.NET PR #16](https://github.com/magiccodingman/OnnxTextEmbeddings.NET/pull/16).
- Broader upstream work: [OnnxTextEmbeddings.NET PR #15](https://github.com/magiccodingman/OnnxTextEmbeddings.NET/pull/15). Preserve its dialect-aware filters and empty-field handling when combining it with #16.
- Current validation results and exact tested commit are recorded in PR #14's description/checks. The audit's original 29 passing tests are a baseline, not the result for these changes.

## Findings and implemented behavior

| ID | Implementation | Primary regression coverage |
|---|---|---|
| F01 | Snapshot Begin captures a durable external-document baseline. Stage/publish/direct writes share collection locks; publication rejects conflicting external changes. Current local documents and their lexical rows survive. New IDs cannot overwrite local/foreign documents, including competing publications. | SnapshotAuditTests on all three providers; local writes, conflicts, duplicate IDs, payload pages. |
| F02 | Each document header/tags/values read uses a consistent database transaction. SQL Server coordinates reads with publication through collection locks. Metadata projection uses the same coherent path. | StorageAuditRegressionTests, concurrent readers/publications. Full multi-hit/export revision coherence remains a follow-up boundary below. |
| F03 | Hash v2 uses an unambiguous typed binary representation, invariant numeric formatting, complete UTC timestamp precision, namespace/schema identity, and schema revision/field configuration. Writes and both sync modes share normalization. | SourceHashAuditTests and SyncAuditTests. |
| F04 | Built-in document writes/deletes commit canonical, semantic, and lexical rows together. Index readiness is durable and completed only after replay. Replay verifies the complete current canonical record under lock before replacing lexical rows; changed records are re-read. Decorated/third-party providers retain their SPI and unchanged sync explicitly repairs lexical state. | Injected SQLite index failure rollback; stale document/collection replay; interrupted initialization replay; decorated-provider retry. |
| F05 | Explicit HTTP wire naming, case-insensitive response compatibility, required token count, invalid token/vector checks, terminal/transient retry separation, Retry-After bounds, and unsuccessful response disposal. | HttpAuditTests with controlled HTTP handlers. |
| F06 | SQLite/SQL Server canonical decimals use exact invariant text plus an ordinal numeric key. PostgreSQL retains native numeric. Snapshot writers use the same representation. | Decimal min/max/28-scale ordering, write/read/reopen/filter, legacy migration and all-provider snapshot tests. |
| F07 | SQL Server canonical text becomes nvarchar(max); existing schema migration handles its old text index. | Legacy-schema fixture and 100,000-character body. |
| F08 | Explicit missing/empty collection scopes cannot turn into global search. Scope remains limited to the requested knowledge base during hydration. Unscoped Smart no-route fallback retains its existing behavior. | SearchAuditTests and StorageAuditRegressionTests. |
| F09 | Built-in reset removes known owned canonical, lexical, snapshot/baseline, and generated-vector state in one database transaction. PostgreSQL/SQL Server keep the schema and unrelated objects. Automatic version reset uses the same route; custom external reset hooks remain invoked. | Sentinel-preservation reset, staged-state cleanup, version reset and SQL Server FTS fixtures. |
| F10 | Canonical writes validate collection ownership; collection changes reject cross-KB parent links, cycles, and unsupported collection ownership moves under database locks. Traversal is defensive against cycles. | CatalogAuditTests and provider storage/snapshot tests. |
| F11 | Missing fields, typed nulls, mixed types, empty IN and negation use a shared truth table. Explicit folding/collation stabilizes ASCII text behavior; SQL Server GUID ranges use canonical GUID order. | Core truth table and real-provider prefilter/postfilter matrices, Turkish-collation and reversed-GUID fixtures. |
| F12 | Each lexical stage caps its fused document list after combining fields. Final Top remains a separate limit. | Disjoint per-field winners with Candidates(1). |
| F13 | PostgreSQL writes and filter parameters normalize DateTimeOffset to UTC. | Non-UTC values/filters, including snapshot payloads. |
| F14 | Import preflights the complete archive, counts, identifiers, typed values, required fields, references and hierarchy before imported writes; validated JSONL is spooled and replayed. Operational failure remains an explicit partial, idempotent merge. | Invalid manifest/count/type/reference/cycle archives; normal archive/provider round trips. |
| F15 | GetOrCreate lookup/create is serialized in the database. Existing collections return persisted parent and tags. SQL Server external-identity uniqueness is migrated with duplicate/length preflight. | Concurrent natural-identity callers, existing tagged children and server migration cases. |

## Optimizations

| Priority | Implemented groundwork | Remaining measurement/work |
|---|---|---|
| O1 | Upstream PR #16 adds an opt-in narrow exact scan: choose row IDs/distances before fetching JSON payloads. FP32/INT8 tests compare eligibility, scores, payloads, strict winners and boundary ties. | Merge with #15, publish a compatible dependency or use an explicit source-reference experiment, then test real workload latency before changing defaults. |
| O2 | Synchronization requests one collection's canonical headers/source hashes in one SELECT. It does not hydrate all KB documents or their tags/values before comparison. | Measure 10k/100k/1M-document syncs and changed fractions. Schema-version changes intentionally invalidate hashes. |
| O3 | Search paths that do not need custom values use coherent metadata-only reads, avoiding Body/value hydration. | Batched multi-document metadata/tag reads and a full search revision boundary remain future work. |
| O4 | Store-scoped bounded LRU reuse avoids repeated inference for unchanged field text, including collection routing text. Serialized cached embeddings isolate mutable vector instances. | Measure hit rate and serialization overhead; durable field-level reuse across process restarts is not implemented. |
| O5 | Snapshot publication reads changed payloads in keyset pages of at most 128. | Stress peak memory, transaction duration and long-document corpora; staging/DDL/write-batch tuning needs workload evidence. |
| O6 | PostgreSQL/SQL Server add scalar maintenance indexes for vector item identity; SQL Server indexes canonical semantic-source maintenance predicates. | Measure update/delete throughput and index write amplification. SQLite vec0 is not given unsupported ordinary indexes. |
| O7 | The experiment and acceptance matrix below is prepared; correctness work preserves existing default retrieval budgets. | A judged real-model benchmark is still required; this PR makes no retrieval-quality improvement claim. |

The review's **554.046 ms versus 173.319 ms (~3.20x)** measurement belongs to one synthetic SQLite SQL step: 20,000 chunks, 64 dimensions, 8 KB payloads, one warmup and five alternating timed runs. It does not establish complete-search speedup. The consumer remains on its published dependency until the upstream change is released or deliberately tested through a source reference.

## Migration and compatibility decisions

### Hashes and schemas

New hashes have a `v2:` prefix and 64 hex characters. SQL Server canonical and staging hash columns accommodate this. Existing unversioned hashes intentionally compare different; the next sync refreshes affected documents/indexes. Input normalization trims/deduplicates tags and normalizes value keys; whitespace-only ExternalId becomes null, while nonblank external IDs retain their exact text.

Schema identity, revision and indexing-relevant field configuration participate in stored hashes. After changing a schema, synchronize/reindex its corpus so existing derived data reflects that definition. Merely persisting a new schema definition does not synchronously rebuild all its existing documents.

### Exact decimals and text

**Stop old binaries and writers before upgrading SQLite or SQL Server.** New-format writes use the exact decimal columns and leave the legacy numeric column null. Mixed-version readers/writers are unsupported; compatibility means opening and upgrading existing data with the new library. A binary downgrade alone does not undo this data-format change.

Internal provider upgrades add exact decimal text and sort-key columns. Existing approximate SQLite values can only migrate to the numeric value recoverable from their current representation; lost original precision cannot be reconstructed. A legacy value outside .NET decimal range fails with a diagnostic instead of being silently discarded or rounded into a new range. Resolve that source row from authoritative data before retrying.

SQL Server text migrates to nvarchar(max). SQL Server indexed external identities are limited to **842 UTF-16 code units** for the composite knowledge-base/external-ID index. Migration preflights both duplicate and overlong existing IDs; resolve them explicitly before retrying. No automatic truncation, identity merge or duplicate deletion is performed.

### Concurrency and recovery

Atomic snapshots use optimistic conflict detection for external documents and preserve live locals. A conflict fails the publication; retry the complete source revision after resolving or allowing the competing mutation to finish. Two snapshots attempting to introduce the same document ID cannot steal each other's record.

Built-in document/index writes are atomic at the database-row level. SQL Server's native full-text population still has its own asynchronous visibility behavior. The tests poll that engine where appropriate; do not equate a committed source row with synchronous FTS population.

Archive validation failures apply no imported records. After preflight, cancellation, a model error, or a storage error may leave an applied prefix. Retry the same stable-ID archive as an idempotent merge and inspect the error. A large import is not one database-wide atomic transaction.

Custom providers can keep the original interfaces. Implement the optional transaction/replay capabilities only when the provider can honor their physical-state and locking contracts. A decorator that intentionally keeps the fallback path should forward readiness/reset hooks for its own storage. Built-in reset ownership does not suppress unrelated custom reset hooks.

SQL Server's coherent canonical reads currently serialize with writers at the collection row. Benchmark contention on busy collections when evaluating this correctness-first locking choice.

### Embedding reuse

`Embeddings.DocumentCacheSizeBytes` defaults to 8 MiB; zero disables reuse. The budget counts serialized UTF-16 payloads and conservative entry overhead. Cache keys include embedding-space identity, output dimensions, and input text. Cache hits return newly deserialized records. Failed requests are not cached, and reset clears the cache. This is bounded reuse within a configured store instance; it does not deduplicate all simultaneous misses or persist embeddings across restarts.

## Explicit remaining correctness boundaries

These are concrete follow-up items, not claims covered by the current tests:

1. **A complete multi-stage search, multi-hit result, content-evidence response, or archive export does not yet share one provider snapshot across every internal query.** Individual canonical documents are coherent, and KB/scope checks prevent known hydration widening, but a publication between candidate selection and hydration can still change ranking/evidence or the revisions represented by different results. Add a shared read transaction or publication-version/retry contract before promising one revision for a complete response/export.
2. **Normal collection catalog publication still spans canonical, semantic and lexical transactions.** Model work is prepared before canonical mutation and hierarchy constraints are enforced, but concurrent catalog writers can interleave derived publication. Add conditional/atomic collection publication and failure recovery before relying on that stronger contract.
3. **Embedding-generation and logical migration operations require writers to be quiescent.** Generation rebuilding currently reads canonical documents, computes embeddings, and writes through provider methods; concurrent processes can race those records and per-instance vector-generation pointers. An online generation transition needs generation leases/version checks, conditional vector-only rebuild writes and multi-instance regression tests.
4. **Unicode text equivalence remains database dependent.** The conformance fixtures establish ASCII case behavior and explicit null/type semantics. Database case folding outside ASCII is not a universal implementation of .NET OrdinalIgnoreCase.
5. **Provider migrations need realistic copied databases.** The suite covers legacy shapes and representative values. Expand to large stores, interrupted upgrades, preexisting duplicate identities/cycles, missing derived state and custom schema dependencies.

## Next-agent execution plan

Start from the PR branch and compare its head with the PR's recorded tested commit.

1. Run the complete solution build and core/SQLite suites. Run actual PostgreSQL and SQL Server integration environments; a skipped server test is not server validation.
2. Add deterministic barriers around snapshot read/stage/publish and direct update/delete/move operations across multiple service providers/processes. Include source-hash null/legacy states and failures before/after every index commit boundary.
3. Exercise migration on copied old SQLite, PostgreSQL and SQL Server databases. Verify full decimal bounds, legacy rounding diagnostics, long bodies, external-identity length/duplicates, unrelated schema sentinels and custom reset hooks.
4. Close the explicit whole-response, catalog-publication and online-generation boundaries above, or retain the stated operating constraints with evidence.
5. Measure each optimization independently. Capture raw timings, p50/p95, command counts, managed allocations/peak memory, temporary I/O and returned/ranked result equivalence.
6. Run the managed Native AOT lifecycle and standalone C ABI smoke on Linux, Windows and macOS. Expand the C ABI fixture to a full deterministic application lifecycle beyond its current allocation/initialization coverage.
7. Return a reviewable follow-up commit, migration notes, exact test environment/results, measurements and evidence for any rejected finding.

Useful local commands:

```sh
dotnet restore SemanticKnowledge.NET.slnx
dotnet build SemanticKnowledge.NET.slnx -c Release --no-restore
dotnet test tests/SemanticKnowledge.NET.Tests/SemanticKnowledge.NET.Tests.csproj -c Release --no-build
dotnet test tests/SemanticKnowledge.NET.Sqlite.Tests/SemanticKnowledge.NET.Sqlite.Tests.csproj -c Release --no-build
dotnet test tests/SemanticKnowledge.NET.PostgreSql.Tests/SemanticKnowledge.NET.PostgreSql.Tests.csproj -c Release --no-build
dotnet test tests/SemanticKnowledge.NET.SqlServer.Tests/SemanticKnowledge.NET.SqlServer.Tests.csproj -c Release --no-build
```

Server connection variables and full-text/vector setup are defined in the corresponding GitHub workflows. The main CI now runs the complete SQLite suite, so future test classes are included automatically.

## Retrieval-quality experiment matrix

Keep a fixed judged evaluation split with exact terms, IDs, rare names, paraphrases, multi-field questions, long-document competitors, near duplicates, restrictive metadata filters and misleading collection labels. Record relevant document IDs and supporting evidence passages.

Compare:

- semantic, lexical and hybrid plans;
- Smart versus global routing;
- current versus smaller/larger stage and raw-chunk budgets;
- per-document candidate quotas and long-document competition;
- field weights, whole-field versus chunked modes;
- FP32/INT8 and configured dimensions;
- optional reranking as a separately measured stage.

Report Recall@10, nDCG@10, query-pass coverage and whether required evidence is present, alongside latency and memory. Independently assert no out-of-scope results, filter conformance, valid embedding spaces and coherent canonical records. Tune on one split and reserve another for the final decision.
