---
title: Overview
description: EntityFrameworkCore.Jet, the EF Core provider for Microsoft Access over ACE.
sidebar:
  order: 1
---

`EntityFrameworkCore.Jet` is an Entity Framework Core provider for Microsoft Jet/ACE databases, the
Microsoft Access `.mdb` and `.accdb` file formats. It runs your queries through Microsoft's own Access Database
Engine (ACE), reached through either ODBC or OLE DB.

## Requirements

- Windows.
- A Microsoft Access Database Engine driver or provider, for ODBC or for OLE DB.
- A process architecture (`x86` or `x64`) that matches the installed driver.

None of these apply to [LibRed](../libred/).

## Packages

| Package | What it is |
| --- | --- |
| [`EntityFrameworkCore.Jet`](https://www.nuget.org/packages/EntityFrameworkCore.Jet/) | The EF Core provider. |
| [`EntityFrameworkCore.Jet.Data`](https://www.nuget.org/packages/EntityFrameworkCore.Jet.Data/) | The ADO.NET-style data access layer the provider packages use. |
| [`EntityFrameworkCore.Jet.Odbc`](https://www.nuget.org/packages/EntityFrameworkCore.Jet.Odbc/) | ODBC support, including `UseJetOdbc`. |
| [`EntityFrameworkCore.Jet.OleDb`](https://www.nuget.org/packages/EntityFrameworkCore.Jet.OleDb/) | OLE DB support, including `UseJetOleDb`. |
| `EntityFrameworkCore.Jet.Common` | The Jet-dialect EF Core services both providers share: query translation, migrations SQL, conventions. Cross-platform. |
