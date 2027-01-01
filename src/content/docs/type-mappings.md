---
title: Type mappings
description: Which Access column type each .NET type gets in EntityFrameworkCore.Jet and LibRed.
---

EntityFrameworkCore.Jet and LibRed's EF Core provider map .NET types the same way, so a model moves between them
without changing its columns. These are the types `EnsureCreated` and migrations give a property by default.

| .NET type | Column type | In Access | Notes |
| --- | --- | --- | --- |
| `bool`, `bool?` | `smallint` | Integer | `-1` for true, `0` for false. Not Yes/No: see [below](#bool-and-yesno). |
| `byte` | `byte` | Byte | |
| `sbyte`, `short` | `smallint` | Integer | |
| `ushort`, `int` | `integer` | Long Integer | |
| `uint`, `long`, `ulong` | `decimal(20,0)` | Decimal | See [below](#64-bit-integers). |
| `float` | `single` | Single | |
| `double` | `double` | Double | |
| `decimal` | `decimal(18,2)` | Decimal | Use `HasPrecision` for another size, or `HasColumnType("currency")`. |
| `char` | `varchar(1)` | Short Text | |
| `string` | `longchar` | Long Text | A key, or a length up to 255, gives Short Text: see [below](#strings). |
| `DateTime` | `datetime` | Date/Time | |
| `DateTimeOffset` | `datetime` | Date/Time | Stored as UTC. The offset is lost. |
| `DateOnly` | `date` | Date/Time | |
| `TimeOnly` | `time` | Date/Time | |
| `TimeSpan` | `datetime` | Date/Time | Stored as the time since 1899-12-30, Access's day zero. |
| `Guid` | `uniqueidentifier` | Replication ID | |
| `byte[]` | `longbinary` | OLE Object | A length up to 510 gives `varbinary(n)`. |
| An enum | As its underlying type | | `integer` for an ordinary enum. |
| A list, such as `List<int>` | `longchar` | Long Text | Stored as JSON. Access has no JSON functions, so a query can't look inside it. |

An `int` key that the database generates is a `counter`, which Access shows as an AutoNumber. Access's AutoNumber is
a Long Integer, so a `long` key can't be one.

## bool and Yes/No

A Yes/No column can't hold a Null, so both providers store a `bool` as a number, which can. To create a Yes/No column,
or to use one an existing database has, give its type:

```csharp
modelBuilder.Entity<Product>()
    .Property(p => p.Discontinued)
    .HasColumnType("yesno");
```

Scaffolding an existing database does this for you: a Yes/No column becomes a `bool` with the type `bit`, another name
for the same thing.

## Strings

A `string` with no length is Long Text, which holds far more than 255 characters but which ACE can't join on. Give
a length of up to 255 to get Short Text:

```csharp
modelBuilder.Entity<Customer>()
    .Property(c => c.Name)
    .HasMaxLength(100);     // varchar(100)
```

To make Short Text the default for every string without a length, turn it on in the provider's options:

```csharp
optionsBuilder.UseLibRed(connectionString, o => o.UseShortTextForSystemString());
```

`UseJetOleDb` and `UseJetOdbc` take the same option.

## 64-bit integers

Access gained a 64-bit Large Number type in Access 2016, and a file that uses it can't be opened by anything older.
So both providers store a `long` as `decimal(20,0)`, which every version reads.

## Dates

A Date/Time column holds dates from the year 100 to 9999. ACE works in whole seconds, so the Jet provider loses fractions
of a second. LibRed keeps milliseconds.
