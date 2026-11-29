---
title: linq2db and LINQPad
description: linq2db 6.6.0 and later include LibRed as an Access provider, and its LINQPad driver can use it.
sidebar:
  order: 5
---

[linq2db](https://github.com/linq2db/linq2db) added LibRed as an Access provider in **6.6.0**. It runs on
Windows, Linux and macOS, needs no Access Database Engine, and gives linq2db a richer SQL dialect for Access:
window functions, paging in subqueries, `APPLY`, `INTERSECT` and `EXCEPT`. It requires .NET 10 or later.

## linq2db

Add linq2db **and** the LibRed ADO.NET driver:

```powershell
dotnet add package linq2db
dotnet add package LibRed.Ado --prerelease
```

`LibRed.Ado` isn't a dependency of the linq2db package. linq2db loads each database's ADO.NET driver at run
time rather than referencing every driver for everyone, so you add the driver for the database you use. Without
`LibRed.Ado`, the LibRed provider can't load.

Then select the LibRed provider, either with `AccessProvider.LibRed`:

```csharp
var options = new DataOptions().UseAccess(@"Data Source=C:\Data\Northwind.accdb", AccessProvider.LibRed);
```

or by the provider name `ProviderName.AccessLibRed` (`"Access.LibRed"`). A plain `Data Source=<file>`
connection string on its own still resolves to linq2db's classic OLE DB and ODBC providers, so name LibRed
explicitly.

`AccessTools.CreateDatabase` and `AccessTools.DropDatabase` also have overloads that take an `AccessProvider`.

### Scaffolding

The linq2db CLI has an `AccessLibRed` scaffold provider. It scaffolds Access databases on any OS, with no
driver installed, because the tool ships `LibRed.Ado` itself.

## LINQPad

The [LINQ to DB LINQPad driver](https://www.nuget.org/packages/linq2db.LINQPad/) (6.6.0 and later) gives
Access connections a provider selector with OLE DB, ODBC and LibRed. On a non-Windows host LibRed is the
default and the only choice. The driver needs LINQPad 8 or later, and LibRed isn't in the LINQPad 5 `.lpx`
plugin.

1. In LINQPad, click **Add connection**.
2. In **Choose Data Context**, click **View more drivers…**, find the LINQ To DB driver and click **Install**.
3. Select the **LINQ to DB** driver and click **Next**.
4. Choose Microsoft Access, pick LibRed as the provider, and give the path to your `.mdb` or `.accdb` file.

:::caution
LibRed keeps no `.ldb`/`.laccdb` lock file. Don't open the same file from LINQPad and another process that
writes to it at the same time. See [Concurrency](../concurrency/).
:::

For everything else about linq2db, see the [linq2db documentation](https://linq2db.github.io/) and the
[6.6.0 release notes](https://github.com/linq2db/linq2db/wiki/releases-and-roadmap).
