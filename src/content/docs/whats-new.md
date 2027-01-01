---
title: What's new in 11.0
description: The main changes in EntityFrameworkCore.Jet 11.0 and the first stable release of LibRed.
---

11.0 is the release for .NET 11 and EF Core 11, and the first stable release of LibRed.

## LibRed

[LibRed](../libred/) is new. It's an engine for Access files written entirely in .NET: it reads, writes and creates
`.mdb` and `.accdb` files itself, on Windows, Linux and macOS, with no Access driver to install. Use it through its
[EF Core provider](../libred/efcore/), through [ADO.NET](../libred/ado-net/) or through
[linq2db](../libred/linq2db/).

It also runs SQL that Access has no syntax for, such as window functions, `OFFSET`/`FETCH` paging, `APPLY` and
`FULL OUTER JOIN`. Try it in the [playground](../playground/).

Before you choose it, read [what it can't do yet](../libred/limitations/). In particular, only one process may
write to a file at a time.

## EntityFrameworkCore.Jet

- **Databases made by Access work without a helper table.** A query with no table of its own, such as a top-level
  `Any()`, needed a table named `#Dual`, which only databases created by the provider have.
- **Long text and binary values save over ODBC.** A string over 255 characters, or a binary value over 510 bytes, was
  refused by the Access ODBC driver.
- **Changing a column keeps its indexes.** Migrations no longer drop and recreate them around it.
- **Migrations can rename an index.**
- **`HasMaxLength(-1)`** gives Long Text or OLE Object. It gave a type Access doesn't have.

## Upgrading from 10.0

Target `net11.0`, and update the packages to `11.0.0`:

```powershell
dotnet add package EntityFrameworkCore.Jet.OleDb --version 11.0.0
```

The services both EF Core providers share moved into a new package, `EntityFrameworkCore.Jet.Common`. It is installed
for you.

EF Core 11 has changes of its own. See
[EF Core's list of breaking changes](https://learn.microsoft.com/ef/core/what-is-new/ef-core-11.0/breaking-changes).

## Every change

The notes for each release are on
[GitHub](https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet/releases), from `11.0.0-alpha.1` to `11.0.0`.
