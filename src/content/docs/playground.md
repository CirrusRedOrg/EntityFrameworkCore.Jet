---
title: Playground
description: Run SQL against a sample Access database with LibRed, in your browser.
---

The playground runs LibRed's engine in your browser, on a copy of the Northwind sample database or of
[your own](#use-your-own-database). It's the same
`LibRed.Ado` package you'd reference from an application, compiled to WebAssembly. No server is involved: the
database file, the SQL parser and the query engine all run on your machine.

**[Open the playground](../play/)**. The first visit downloads about 5 MB.

Things to try:

- Any example in the [SQL reference](../sql/): each has a **Try it** link that opens it here. They share one tab, so
  examples that follow on from each other work. **Reset database** puts the sample back.
- A statement with parameters, such as `SELECT TOP @n ProductName FROM Products`. The playground asks for the value.
- Transactions: `BEGIN`, some changes, then `ROLLBACK`.
- The extensions ACE doesn't have: `OFFSET … FETCH`, window functions such as `ROW_NUMBER() OVER (…)`,
  `FULL OUTER JOIN`.
- Access's own: `TRANSFORM … PIVOT` crosstabs, VBA functions such as `Format`, `IIf` and `DateAdd`, and
  `#date#` literals.

Changes last until you reset or reload the page. Nothing is saved.

## Use your own database

**Open your own database** opens an `.accdb` or `.mdb` file from your computer, up to 100 MB. The file isn't uploaded
anywhere, and the original isn't changed: the page reads it into your browser's memory and works on that copy.

The page lists the file's tables and queries; pick one to see its rows. **Reset database** goes back to the file as you
opened it, and **Download a copy** saves it with your changes, to open in Access.

Some files won't open, or won't show everything:

- **A file with a password set in Access 2010 or later.** It is encrypted with AES, which .NET can't read inside a
  browser. LibRed opens these in an ordinary application. To try one here, make a copy and remove its password first.
- **Linked tables.** LibRed doesn't follow them. Open the file they point to instead.
- **Access 97 files.** See [what LibRed can't do yet](../libred/limitations/).
