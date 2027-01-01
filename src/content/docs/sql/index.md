---
title: SQL reference
description: The DDL and DML statements LibRed's engine accepts.
sidebar:
  order: 0
  label: Overview
---

This reference covers the SQL that LibRed's engine runs, whether it arrives through EF Core, ADO.NET,
linq2db or the [playground](../playground/). The engine accepts the same SQL whichever
[EF Core SQL mode](../libred/efcore/#sql-modes) you use, because the mode only changes what EF Core generates.

LibRed's SQL is Access SQL (Jet SQL) with extensions. Each page marks what is an extension:

- **Access SQL**: ACE accepts it too.
- **LibRed extension**: ACE has no syntax for it, so a statement that uses it runs on LibRed only.

## Conventions

| Convention | Meaning |
| --- | --- |
| `UPPERCASE` | A keyword. Keywords aren't case-sensitive. |
| *italic* or `lowercase` | A name or value you supply. |
| `[ … ]` | Optional. |
| `{ a \| b }` | Choose one. |
| `…` | The preceding item may repeat. |

A name that is a reserved word, or that contains a space, goes in square brackets or backticks:
`[Order Details]`, `` `Order Details` ``.

A statement may end with a `;`. A command runs one statement.

## Wildcards

LibRed's SQL is ANSI-92, the mode ACE's OLE DB provider uses, so `LIKE` takes the ANSI wildcards:

| Wildcard | Matches |
| --- | --- |
| `%` | Any run of characters, including none. |
| `_` | Any single character. |

A calculated column's expression is the exception. It is evaluated by the Access expression service's ANSI-89
rules, where the wildcards are `*` and `?`. See [`CREATE TABLE`](create-table/).

## Statements

### Data definition (DDL)

| Statement | Purpose |
| --- | --- |
| [`CREATE TABLE`](create-table/) | Create a table, with its columns and constraints. Also lists the data types. |
| [`ALTER TABLE`](alter-table/) | Add, change, drop or rename a column, constraint or index. |
| [`CREATE INDEX`](create-index/) | Create an index on an existing table. |
| [`CREATE VIEW`](create-view/) | Create a stored select query. |
| [`CREATE PROCEDURE`](create-procedure/) | Create a stored parameterised query. |
| [`DROP`](drop/) | Delete a table, index, view or procedure. |

### Data manipulation (DML)

| Statement | Purpose |
| --- | --- |
| [`SELECT`](select/) | Query rows. |
| [`SELECT … INTO`](select-into/) | Create a table from a query (a make-table query). |
| [`INSERT`](insert/) | Add rows (an append query). |
| [`UPDATE`](update/) | Change rows. |
| [`DELETE`](delete/) | Remove rows. |
| [`TRANSFORM … PIVOT`](transform/) | A crosstab query. |

### Other

| Statement | Purpose |
| --- | --- |
| [`PARAMETERS`](parameters/) | Declare a query's parameters. |
| [`EXECUTE`](execute/) | Run a stored procedure. |
| [`IF [NOT] EXISTS … THEN`](if-exists/) | Run a statement only if a query returns rows. |
| [`BEGIN`, `COMMIT`, `ROLLBACK`](transactions/) | Transactions. |
| [`SELECT @@IDENTITY`](system-variables/) | Read a system variable. |

### Functions

[Functions](functions/) lists the ones you can call: Access's own, and those LibRed adds.
