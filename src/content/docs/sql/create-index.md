---
title: CREATE INDEX
description: Create an index on an existing table.
sidebar:
  order: 12
  badge: { text: Access, variant: default }
---

Creates an index on one or more columns of an existing table.

**Access SQL.** ACE accepts this statement as written here.

## Syntax

```sql
CREATE [ UNIQUE ] INDEX index_name
    ON table_name ( column_name [ ASC | DESC ] [ , … ] )
    [ WITH { PRIMARY | DISALLOW NULL | IGNORE NULL } ]
```

## Arguments

#### `UNIQUE`

No two rows may have the same key. A key with a Null in any of its columns is never a duplicate, so
`(1, Null)` can appear twice.

#### *index_name*

The name of the index. It must be unique among the table's indexes.

#### *table_name*

The table to index.

#### *column_name* [ `ASC` | `DESC` ]

A column in the key, and its sort direction. `ASC` is the default. A key can have several columns, each with
its own direction.

#### `WITH PRIMARY`

Makes the index the table's primary key. A primary key is unique, and every key column must have a value. The
statement fails if a row already in the table has a Null in a key column.

#### `WITH DISALLOW NULL`

Every key column must have a value. The statement fails if a row already in the table has a Null in a key
column, and so does any later `INSERT` or `UPDATE` that would put one there.

#### `WITH IGNORE NULL`

Rows whose key is entirely Null are left out of the index. A row with a Null in only some key columns is still
indexed.

## Remarks

`WITH` takes one option.

To create a primary key, unique constraint or foreign key as part of the table definition, use the
`CONSTRAINT` clause of `CREATE TABLE` or `ALTER TABLE` instead.

`CLUSTERED` and `NONCLUSTERED` are not accepted here, as in ACE.

## Examples

These run against the Northwind sample database, as in the [playground](../../playground/).

Create an index on two columns, the second descending:

```sql
CREATE INDEX ixCustomerDate ON Orders (CustomerID, OrderDate DESC)
```

Create a unique index that leaves out rows with no region:

```sql
CREATE TABLE Offices (Id LONG, City TEXT(50), Region TEXT(20))
```

```sql
CREATE UNIQUE INDEX ixRegion ON Offices (Region) WITH IGNORE NULL
```

Make an existing column the primary key:

```sql
CREATE INDEX pkOffices ON Offices (Id) WITH PRIMARY
```

## See also

- [`DROP INDEX`](../drop/)
