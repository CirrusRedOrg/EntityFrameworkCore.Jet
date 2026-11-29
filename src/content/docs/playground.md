---
title: Playground
description: Run SQL against a sample Access database with LibRed, in your browser.
---

The playground runs LibRed's engine in your browser, on a copy of the Northwind sample database. It's the same
`LibRed.Ado` package you'd reference from an application, compiled to WebAssembly. No server is involved: the
database file, the SQL parser and the query engine all run on your machine.

**[Open the playground](../play/)**. The first visit downloads about 5 MB.

Things to try:

- Any query from the [SQL reference](../sql/). DDL and DML work too, and **Reset database** puts the sample back.
- The extensions ACE doesn't have: `OFFSET … FETCH`, window functions such as `ROW_NUMBER() OVER (…)`,
  `FULL OUTER JOIN`.
- Access's own: `TRANSFORM … PIVOT` crosstabs, VBA functions such as `Format`, `IIf` and `DateAdd`, and
  `#date#` literals.

Changes last until you reset or reload the page. Nothing is saved.
