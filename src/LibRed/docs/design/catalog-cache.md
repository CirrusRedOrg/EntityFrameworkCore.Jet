# LibRed catalog cache

Status: **accepted direction** · Date: 2026-10-21

## Decision

`JetCatalog` caches a table's **DDL** across requests: its columns, indexes, relationships, defaults, CHECK
constraints and validation rules. Real workloads are overwhelmingly INSERT, UPDATE and DELETE. Tables, columns
and relationships change rarely, and almost never from several connections at once, so the DDL side of the
catalog is effectively constant and re-reading it per statement only costs time. (Reading it per request made a
primary-key SELECT about 4× slower and DML 2–3× slower; that is the cost this cache removes.)

## Cached vs live

The TDEF page holds both kinds of state, and only one of them is cached:

| Cached (DDL) | Read live, every time (table state) |
| --- | --- |
| Column descriptors, index definitions, logical indexes | Row count (`0x10`) |
| Long-value map pointers | AutoNumber high-water (`0x14`) |
| Defaults, `Required`, `AllowZeroLength`, CHECKs, validation rule (from `LvProp`) | Complex-id high-water (`0x1C`) |
| Relationships (`MSysRelationships`) | Each real index's total and unique entry counts |

The counters are shared state every insert advances, so a cached copy is wrong by definition rather than merely
stale. An insert reads the definition page **once**, draws its AutoNumber and complex ids from that copy, advances
the row and index counters in the same copy and writes it back (`RowInserter.Insert`). `TableDefinition.DdlMetadata`
is the decoded DDL kept apart from any table-state snapshot; a definition rebuilt from it reads the counters from
the current page.

## Invalidation

- **Row writes** (ours or ACE's) change only the counters, so they leave the cached DDL valid. A TDEF whose bytes
  differ only in the counters reuses its decoded DDL.
- **Schema changes** are rare, so they only have to be correct, not fast. LibRed's own DDL publishes a schema
  change (`JetCatalog.Invalidate` → `PageChannel.MarkSchemaChanged`). The current implementation then revalidates
  each entry against its catalog-row and TDEF page images; the accepted direction is the simpler rule of dropping
  the DDL cache wholesale on any schema change.
- **Another process's writes** are seen through page 0's commit slots (`0xE00`): every user ends each batch of
  page writes by moving its own slot. A registered LibRed user (Windows) has a page cache of its own, reads
  MSysObjects whole as it connects, and reads the slot table every 5 seconds from its open, as ACE's does; when a
  slot other than its own has moved it drops every cached page image and marks the schema changed — coarse, since
  a slot says that a user wrote, not what — so the DDL cache revalidates against fresh pages
  ([locking.md §9](../format/locking.md#9-seeing-other-users-commits)). Until then it has the catalog as it read it: a table another connection
  creates is not found, and one it drops is still named, its definition page — read from the file under each newly
  taken table lock — no longer a table's (ACE's 3011). An exclusive handle does not look, having nobody to look
  for; handles that are no Jet user (off Windows) share one cache and see each other's changes at once.

## Locking (future)

LibRed writes its commit slot, watches the others', and takes ACE's page write lock on each page it writes — the
definition page included, from its first write of it until the batch that writes it ends. It takes ACE's table
locks — the table a statement opens is the one its definition page, read from the file under the lock, says it is —
and an insert into a table with an AutoNumber locks the definition page *before* it reads the counters, and reads
them from the file under the lock ([locking.md §6.2](../format/locking.md#62-page-write-locks-region-2)). See [transactions.md](transactions.md).
