---
title: Limitations
description: What Jet SQL and ACE cannot do, and how the provider works around it.
sidebar:
  order: 3
---

The provider generates SQL that ACE accepts, so ACE's own limits shape what a LINQ query turns into. Most are
handled for you. Some show up as a query that can't be translated.

| Jet/ACE limit | What the provider does |
| --- | --- |
| No `OFFSET` | Emulates `Skip` with nested `TOP` subqueries. |
| `SELECT TOP n` takes a literal only, not a parameter | Rewrites the parameter into the SQL text at command level. |
| Scalar subqueries in the `SELECT` list are limited | Some projections can't be translated. |
| No parallel transactions (OLE DB) | Only one transaction at a time per connection. |
| No millisecond precision in `Date/Time` | Fractional seconds are lost. |
| `CROSS JOIN` and mixed `JOIN`/comma syntax must be ordered a particular way | The SQL generator orders them. |
| Booleans are stored as `-1`/`0` | Mapped to `bool`. Note that `True` is `-1`. |
| No type that keeps a time zone offset | A `DateTimeOffset` is stored as its UTC time in a `Date/Time` column. The offset is lost. |
| No `rowversion`, no nullable Yes/No column | Not supported. |

Tests in the provider's own suite that need a feature Jet doesn't support are skipped, with the reason given.

If you need any of the missing features, [LibRed](../../libred/) supports several of them in its extended SQL
mode: `OFFSET`/`FETCH`, parameterised `TOP`, window functions and `APPLY`.
