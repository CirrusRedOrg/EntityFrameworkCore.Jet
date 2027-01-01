---
title: What LibRed can't do yet
description: What Microsoft's Access Database Engine does that LibRed doesn't.
sidebar:
  order: 8
---

These are things Microsoft's engines (Jet and ACE) do and LibRed doesn't. If you depend on one of them, use
[EntityFrameworkCore.Jet](../../jet/), or Microsoft's engine directly. Where both do something but differently, see
[Differences from ACE](../differences-from-ace/).

| What Microsoft's engine does | In LibRed |
| --- | --- |
| Lets several processes, and people using Access, write to one file at the same time | One process may write at a time. See [Concurrency](../concurrency/). |
| Follows linked tables (tables that live in another file or database) | Not followed. If the other file is an Access one, open it directly or name it with `IN`. |
| Opens Access 97 (Jet 3) `.mdb` files, through the 32-bit Jet 4.0 driver rather than ACE | Refused. The oldest format LibRed opens is Jet 4 (Access 2000). |
| Runs pass-through queries against a server over ODBC | Refused. |
| Reads text, Excel and dBASE files with `IN` | Only other Access databases. |
| Takes positional parameters (`?`), and treats a name it doesn't know as a parameter | Parameters are named: write `@name`, or declare the name with [`PARAMETERS`](../../sql/parameters/). |
| Adds a foreign key without an index to an existing table (`ALTER TABLE … ADD … FOREIGN KEY NO INDEX`) | Refused. `CREATE TABLE` takes `NO INDEX`. |
| Sets a validation rule, or makes a memo append-only, through DAO | Follows both where a file already has them, but can't set them. |
| Compacts and repairs a database, through DAO | No equivalent. |
| User-level security with a workgroup file (`CREATE USER`, `GRANT` …) | Refused. |
