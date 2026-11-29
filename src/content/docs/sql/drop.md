---
title: DROP
description: Delete a table, index, view or procedure.
sidebar:
  order: 15
  badge: { text: Access, variant: default }
---

Deletes a table, an index, a view or a stored procedure.

**Access SQL.** ACE accepts this statement as written here.

## Syntax

```sql
DROP TABLE table_name

DROP INDEX index_name ON table_name

DROP VIEW view_name

DROP PROCEDURE procedure_name
```

## Arguments

#### *table_name*

The table to delete, or with `DROP INDEX`, the table the index is on.

#### *index_name*

The index to delete.

#### *view_name*, *procedure_name*

The stored query to delete.

## Remarks

Each statement deletes one object.

`DROP TABLE` deletes the table's rows, indexes and long values along with its definition, and frees every page
the table owned for reuse.

## Examples

These follow on from the examples on the [`CREATE INDEX`](../create-index/) page.

```sql
DROP INDEX ixCustomerDate ON Orders
```

```sql
DROP TABLE Offices
```

## See also

- [`CREATE INDEX`](../create-index/)
