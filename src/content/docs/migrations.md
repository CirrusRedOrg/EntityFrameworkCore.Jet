---
title: Migrations and scaffolding
description: Create a database from a model, or a model from an Access database, with EntityFrameworkCore.Jet or LibRed.
---

Both EF Core providers work with EF Core's command-line tools. You need the tools, and the design package in your
project:

```powershell
dotnet tool install --global dotnet-ef
dotnet add package Microsoft.EntityFrameworkCore.Design
```

## Create a database from your model

Add a migration, then apply it:

```powershell
dotnet ef migrations add Initial
dotnet ef database update
```

`database update` creates the `.accdb` file if it doesn't exist. Applied migrations are recorded in a table named
`__EFMigrationsHistory`. While one is running, a second run waits for it, using a table named `__EFMigrationsLock`.

To apply migrations when your application starts instead, call `context.Database.Migrate()`.

### What to expect

- Access has no sequences, so a model that uses one fails with "JET does not support sequences".
- A column can't be turned into an AutoNumber, or back, after it is created. Create a new column instead.
- Access has no SQL for renaming. The Jet provider renames through Access's own COM libraries (DAO or ADOX); LibRed
  has [its own syntax](../sql/alter-table/).

## Create a model from an existing database

With LibRed:

```powershell
dotnet add package EntityFrameworkCore.LibRed
dotnet ef dbcontext scaffold "Data Source=C:\Data\Northwind.accdb" EntityFrameworkCore.LibRed -o Models
```

With EntityFrameworkCore.Jet, add the package for OLE DB or ODBC, but name `EntityFrameworkCore.Jet` as the provider:

```powershell
dotnet add package EntityFrameworkCore.Jet.OleDb
dotnet ef dbcontext scaffold "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=C:\Data\Northwind.accdb" EntityFrameworkCore.Jet -o Models
```

Each table becomes an entity class. So does each saved select query, as a view with no key, which you can read but not
save to. Foreign keys become navigation properties.

The tools run your project, so for the Jet provider it must be x86 or x64 to match the installed Access driver. LibRed
needs no driver.

The command writes the connection string into the generated context. Move it out of your source code if it holds a
password.

## See also

- [Type mappings](../type-mappings/)
- [EntityFrameworkCore.Jet: getting started](../jet/getting-started/)
- [LibRed's EF Core provider](../libred/efcore/)
