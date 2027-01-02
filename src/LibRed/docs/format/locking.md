# Locking — the lock file and the locking protocol

> Part of the [LibRed Jet / ACE file-format reference](README.md). A cross-cutting topic: the side file ACE keeps
> beside a database, the byte-range locks taken on it, and how users write and notice each other's pages. The
> page-0 commit-slot table it works with is [page-00 §2.2](page-00-database.md#22-the-user-commit-byte-table-0xe00-0xfff).

§1–§10 are ACE's behaviour, **measured** against ACE 16 (`Microsoft.ACE.OLEDB.16.0`, x64) over OLE DB and DAO.
What LibRed does is in [§11](#11-libred), and every place it differs from ACE in
[§11.3](#113-where-libred-differs-from-ace). What is not known is in [§12](#12-not-known) and
`verification-backlog.md`.

## Contents

1. [Overview and terms](#1-overview-and-terms)
2. [The lock file](#2-the-lock-file)
3. [Lock offsets and shapes](#3-lock-offsets-and-shapes)
4. [Retries and errors](#4-retries-and-errors)
5. [Users](#5-users)
6. [Lock kinds](#6-lock-kinds)
7. [Statements](#7-statements)
8. [Writing pages](#8-writing-pages)
9. [Seeing other users' commits](#9-seeing-other-users-commits)
10. [DAO](#10-dao)
11. [LibRed](#11-libred)
12. [Not known](#12-not-known)

## 1. Overview and terms

A database opened **shared** or read-only is shared by **users**. Each user registers in a lock file beside the
database (§2) and coordinates with the others through operating-system byte-range locks on that file (§3), never
on the database file, and through its own **commit slot** on page 0, which it moves each time it writes pages
(§8). Users do not tell each other what they changed: each keeps a page cache and drops it when its periodic read
of the commit slots shows that another user has written (§9).

An **exclusive** open takes part in none of this: it holds the database file with no sharing, creates no lock
file, takes no lock and writes slot 0.

| Term | Meaning |
| --- | --- |
| **user** | one registration in the lock file: a number `n` (1–255), a 64-byte record, the user bytes of region 1, and commit slot `n`. Every OLE DB connection is a user of its own, two in one process included; every DAO `Database` of one process is one user (§10) |
| **region** | the top nibble of a lock offset: the kind of lock (§3) |
| **window** | the 512 offsets of one page in one region; a page's locks are bytes of its window |
| **shared byte** | the one byte of a window at the user's number |
| **exclusive lock** | the range of a window from byte 1, `256 + n` long, covering every user's shared byte |
| **round** | 21 attempts at a refused lock, about 108 ms apart: about 2.2 s (§4) |
| **batch** | the page writes a user makes between its commit-slot writes (§8) |
| **waiting batch** | what a statement on its own changed, left unwritten with its locks held until about 500 ms after it returns (§8.2) |
| **the poll** | a user's read of the commit-slot table every 5 seconds (§9) |
| **the probe** | a user's attempt to lock every other user's group-0 byte, to learn whether it is alone (§5.5) |
| **a look** | a user's visit to the global usage maps on page 1 to give back pages it freed (§5.6) |
| **statement on its own** | an autocommit statement: ACE's implicit transaction |

## 2. The lock file

Every byte-range lock is on the lock file. None is on the database file.

### 2.1 Name

The database's name with its last extension replaced by the **format's** — or the format's extension added, when
the name has none: `.laccdb` for a file in an ACE format, `.ldb` for one in a Jet format, whatever the database's
own extension is. A name with two extensions loses only the last. Registration, the record and every lock shape
are the same in an `.ldb` as in a `.laccdb`.

An open the database file refuses names the lock file by the database's extension instead (§4.3).

### 2.2 Opening it

| | |
| --- | --- |
| Database file | opened first: read/write (read-only for `Mode=Read`), share mode Read\|Write |
| Lock file | opened next, by every connection: open-or-create, read/write, share mode Read\|Write, `FILE_FLAG_RANDOM_ACCESS \| FILE_FLAG_OPEN_NO_RECALL`; that handle is closed at once and the file opened again as it stands, with the same access and sharing. It is never shared for deleting |
| Content | one 64-byte record per user, at offset `(n − 1) × 64`. Nothing of the file is read at a connect |

An exclusive open (`Mode=Share Exclusive`) opens the database file with share mode None, creates no lock file,
takes no byte-range lock, and writes commit slot 0 (`0xE00`).

### 2.3 The record

A user writes its record right after taking its user locks (§5.2), in one 64-byte write, on every connect,
whatever the number's last user left there. Records of other numbers are untouched. A read-only user writes the
same record.

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 32 | **Computer name**: single-byte text, ended by a `00` and padded with spaces (`20`) |
| `0x20` | 32 | **Security name**: the same form |

- **Computer name** is what `GetComputerNameA` returns — the NetBIOS name in the machine's ANSI code page — asked
  for into a 32-byte buffer and written byte for byte. A name of 31 bytes fills the field, its `00` last. A name
  the buffer cannot hold fails the open with 3043 (§4.3); a NetBIOS name is 15 characters at most, so Windows
  gives none.
- **Security name** is `Admin` for a database opened over OLE DB without a workgroup file (DAO writes `admin`,
  §10.1). With a workgroup file it is the user's name in the ANSI code page, a character the code page lacks
  written as `3F`. A user name is 20 characters at most, so it always fits.

The **first** record's names are what an open the database file refuses reports (3704, §4.3), read in the ANSI
code page.

### 2.4 Lifecycle

- The first shared user creates the lock file.
- Every user that closes cleanly closes its handle on the file and then deletes it, whoever else is connected,
  with no probe first. Windows refuses the delete while any other handle is open on the file, since no user
  shares it for deleting, so only the last user's delete goes through. The database handle is closed before the
  user's bytes are let go.
- A user killed without closing loses its locks with the process, and the lock file stays. The next user reuses
  it, and the last clean closer deletes it.
- A user's number is reused by the next user to connect, and its record overwritten. The file grows by one record
  for each number first used and is not shortened when a user closes.
- A process that looks in the lock file for an open the database refused (§4.3) creates the file when it is
  missing and deletes it the same way.

### 2.5 A lock file that cannot be opened

The database is open by then, read/write and shared Read\|Write. What follows goes by how Windows refuses the
lock file, and is what a connection with **no `Mode`** does (`JetOpenMode.Default`). A writable shared open made
as asked — `Mode=ReadWrite`, `Mode=Share Deny None`, DAO's `OpenDatabase` with neither option
(`JetOpenMode.ReadWrite`) — takes none of these ways out and is refused instead, as given at the end.

**Access denied** — the file has the read-only attribute, its permissions deny the user, the directory's deny
creating it, or a directory has its name. The open succeeds and the database is **read-only for every user**:

- a data write is refused at once with 3073 (`INSERT`, `UPDATE`) or 3086 (`DELETE`), and a design change with
  **3370** *"Cannot modify the design of table '\<name\>'. It is in a read-only database."*; a `SELECT` reads;
- a second process opens the database, reads it, and is refused the same;
- the user holds no group-0, group-1 or group-5 byte and no page-1 lock, and makes no lock call in its
  statements;
- it holds the database file open for reading, sharing it for reading only: another handle's read/write open is
  refused, a read-only one is not;
- the lock file is left as it was, and none is created.

ACE gets there by reopening the database for reading, shared Read\|Write, trying the lock file once more, and
then reopening the database for reading, shared for reading only. When that last open is refused too — another
user has the database open for writing — the open fails as one the database file refuses (§4.3).

**A sharing violation** — another process holds the lock file open sharing nothing, or sharing it for reading
only. The open succeeds **as an exclusive one**: the database file is reopened read/write with no sharing, its
writes are counted in commit slot 0, the user slots are untouched, and the lock file is left as it was. Another
process's open then fails with 3045 (§4.3). When the exclusive reopen is itself refused — another program has the
database open — ACE tries the lock file once more and then opens the database read-only, for reading and shared
for reading only, as no user. Refused that too, the open fails as one the database file refuses.

**Not found at the second open** — another user's close deleted the file between the two opens. As a sharing
violation: the open is an exclusive one. This does not arise between the connections of one process.

A **read-only** open (`Mode=Read`) refused its lock file in any of these ways fails with 3050.

A **writable shared open made as asked** is refused where the connection with no `Mode` takes one of the ways
above (verified, ACE 16, OLE DB and DAO alike):

| Refused by | Error |
|---|---|
| the lock file, access denied | **3051** *"The Microsoft Access database engine cannot open or write to the file '\<lock file\>'. It is already opened exclusively by another user, or you need permission to view and write its data."* |
| the lock file, a sharing violation | **3050** *"Could not lock file."* |
| the database file, which will not share for writing | as §4.3, after one look in the lock file: 3045, or 3704 naming the lock file's first record |

## 3. Lock offsets and shapes

Every lock is an operating-system **exclusive** lock taken **fail-immediately**. No OS-shared lock is ever taken:
Jet's "shared" and "exclusive" are different byte ranges, not different lock modes. The locks lie far past the end
of the lock file, so they lock no data.

```
offset = (region << 28) | (page << 9) | byteInWindow
```

`(region << 28) | (page << 9)` is the page's **window**. Byte 0 of a window is unused. The `<< 9` is not the page
size.

| Region | Kind | Target |
| --- | --- | --- |
| `1` | User | not page-based: groups of 256 bytes (§5). Group 0 is the users, group 1 the users in row-level locking mode, group 5 connection control, group 6 tried when connection control refuses |
| `2` | Page write / read | data, index, long-value, usage-map and TDEF pages, page 1 and page 0 |
| `4` | Table read | the table's TDEF page |
| `5` | Table write | the table's TDEF page |
| `6` | Table deny-write | the table's TDEF page |

Region `3` is Jet 2.x's read / commit region. ACE 16 takes no lock in it.

### 3.1 Shapes on a window

For user number `n`:

| Shape | Bytes |
| --- | --- |
| **Shared** | one byte, at `window + n` |
| **Exclusive** | from `window + 1`, `256 + n` bytes long. It covers every user's shared byte, and where it ends names the holder |
| **Upgrade** — a user making the shared byte it holds exclusive | two more locks: first the range above its byte, from `window + n + 1`, always 255 bytes; then the range below it, from `window + 1`, `n − 1` bytes (none for user 1). They are let go in that order, and the user's own byte after them. With its byte they cover bytes 1 to `n + 255`, one fewer than its exclusive range |

For example, page 394's region-2 window is `0x20031400`:

| User | Shared | Exclusive | Upgrade |
| --- | --- | --- | --- |
| 1 | `0x20031401`, 1 byte | `0x20031401`, 257 bytes | `0x20031402`, 255 bytes |
| 2 | `0x20031402`, 1 byte | `0x20031401`, 258 bytes | `0x20031403`, 255 bytes; then `0x20031401`, 1 byte |
| 5 | `0x20031405`, 1 byte | `0x20031401`, 261 bytes | `0x20031406`, 255 bytes; then `0x20031401`, 4 bytes |

User 255's exclusive range is 511 bytes.

### 3.2 Which shape a user takes

Windows refuses a handle an exclusive range that overlaps a byte the same handle holds, so the shape goes by what
the user already holds:

- A page a statement writes is locked with the exclusive range, unless the user holds its shared byte on it: then
  it is upgraded (§6.3, §6.4, §6.5).
- A design change takes the table's region-4 window exclusive in one call, with no shared byte taken first. It is
  the change's first lock of the table. No upgrade is made in region 4.
- A shared lock asked for on a window the user holds exclusively is no lock call at all: a child row whose parent
  the transaction has just inserted locks nothing on the parent's index page, and the `COMMIT` lets the range go in
  one call, taking no byte.

## 4. Retries and errors

### 4.1 Retries

A refused lock is retried: **21 attempts in all, about 108 ms apart — one round, about 2.2 s** — and then the
statement fails. The counts are the engine settings `LockRetry` and `LockDelay`. A lock let go meanwhile is taken
within about 110 ms.

Some operations make more than one round:

- a table opened for reading is opened twice by a `SELECT`, `UPDATE` and `DELETE`, so its refused read byte costs
  two rounds (§6.1);
- a refused look at the global maps is asked again at several points of a statement (§5.6);
- an OLE DB reader's fetch makes a refused long-value read two or three times (§6.5).

A statement refused a page lock keeps the page locks it has already taken through the whole round, and lets its
data and index pages go as it fails, the last taken first. An `UPDATE`'s lock on an old chain's first page stays
about 500 ms more (§8.2). So two statements that each hold a page the other needs refuse each other a round at a
time, and when both run again after one fixed pause they can stay in step round after round: a lock let go for
less than the 108 ms between two attempts can be missed every time. A user that lets a lock go and takes it again
for its next statement within a millisecond can win every round against another user's retries (§7.1).

In **page-level mode** (§5.1) a user refused a lock tries, after its 21 attempts, one byte at offset 256 of the
window and one at 256 plus its own number, for table and page locks alike. In row-level mode it tries neither.
What those two bytes are for is not known.

A refused page write lock gives no holder's name, and the lock-file record is not read.

### 4.2 Statement errors

| Situation | Outcome |
| --- | --- |
| `INSERT`, or `UPDATE` moving a row, whose data page with room another user holds | no error, at once: the row goes on another page (§6.2) |
| `UPDATE`, `DELETE` or `INSERT` needing a page another user holds exclusively — the row's own data page, an index page | **3218** *"Could not update; currently locked."*, after one round. During the retries a user that has pages to give back tries the holder's group-0 byte (§5.6) |
| Reading a chained long value whose first page another user holds exclusively | **3624** *"Could not read the record; currently locked by another user."* for that value's read, after one round. Over OLE DB the fetch of the row makes two rounds and leaves the column unavailable, and `ExecuteScalar` of the value fails after three (§6.5). An `UPDATE` naming the column fails with it after one round |
| `UPDATE` replacing a chained long value whose first page another user holds the shared byte on, `SET Notes = Notes` included | **3202** *"Could not save; currently locked by another user."*, after one round |
| `DELETE` of a row whose chained long value another user holds the shared byte on | no error: after one round the row is deleted and the chain left allocated (§6.5) |
| `INSERT` into a table with an AutoNumber whose TDEF page another user holds | **3218** after one round, nothing written (§6.2) |
| `DELETE` (row by row or emptying the table), `UPDATE` naming a column of an index whose total is not 0, or `INSERT` into a table with no AutoNumber, whose TDEF page another user holds | no error, at once: one attempt, and the counts are left unwritten for good (§6.2) |
| A statement giving back a chain alone, page 1 held — a `DELETE`, or an `UPDATE` replacing the chain with a run in hand | no error: after one round the statement goes on, its batch without page 1; the chain waits for the session's next look that is granted (§5.6) |
| Any statement on its own begun while a look is due, page 1 held | no error: two rounds as it begins and one more before each table it opened is closed, and the statement runs (§5.6) |
| A statement that needs a new run of pages, page 1 held, in a session that has reserved no run — an `INSERT … SELECT` that fills the table's data page, an `UPDATE` replacing a chained long value | **3218** after one round. The `INSERT … SELECT` keeps the AutoNumbers it drew and the rows it counted before the refusal (the counter one ahead of the row count, since the refused row drew its number); its rows are gone, the slot is two higher, page 1 untouched. The `UPDATE` writes nothing and no slot |
| The same `INSERT … SELECT`, page 1 held, in a session that holds a run of its own it has partly used | **3218** after three rounds: the statement's own 21 attempts for the run, and the two looks its failure makes for the pages its undone rows took — the probe and 21 attempts each, one before its source table is closed and one after the definition page of the counts it keeps (§5.6). The AutoNumbers and counted rows are kept as above — the counter at return, the row count about 2 s after, the slot one higher each time — and its rows are gone. The pages the undone rows took are in neither global map: a later look with page 1 free, or the close, gives them to the free map; a close with page 1 still held, its three rounds spent, leaves them in neither |
| A close with pages to give back, page 1 held | no error. Alone: three rounds when pages wait for a look (two looks under the probe, then the lock without it), one round with only a run to give back. With another user connected: one round. Then it closes writing nothing of page 1, the pages in neither map (§5.7) |
| `ALTER TABLE`, `CREATE INDEX` or `DROP TABLE` on a table another user holds — its open reader, its transaction | **3211** *"The database engine could not lock table '\<name\>' because it is already in use by another person or process."*, after one round. Once the other user lets go the same statement succeeds |
| A design change of a table the connection itself has in use — its own open reader, or its open transaction having written it | **3211** at once, no retries; on an exclusive open too (§6.1) |
| `SELECT`, `UPDATE` or `DELETE` of a table another user holds for a design change | **3008** *"The table '\<name\>' is already opened exclusively by another user, or it is already open through the user interface and cannot be manipulated programmatically."*, after two rounds at the shared table-read byte and nothing else. An `INSERT` into it, which opens the table once: 3008 after one round |
| A write of a table whose region-5 or region-6 window another user holds | after one round: an `INSERT` **3008** beside region 5 and **3211** beside region 6; an `UPDATE` **3073** *"Operation must use an updateable query."* and a `DELETE` **3086** *"Could not delete from specified tables."* beside either. A read-only user's are refused the same. A `SELECT` is refused by neither |
| A read-only user's `UPDATE`, `DELETE` or `INSERT` | **3073**, **3086**, **3073**, once the table is open for writing (§6.1) |
| A `DELETE` of a parent row, or an `UPDATE` naming its referenced key — with a cascade or none, a child there or not — beside another user's hold of a child table's window | after one round: region 4 and region 5 **3008**; region 6 **3009** *"You tried to lock table '' while opening it, but the table cannot be locked because it is currently in use. Wait a moment, and then try the operation again."* The table's name is empty in each |
| `CREATE TABLE` beside another user's hold of MSysComplexColumns' window | after one round: region 6 **3211**, regions 5 and 4 **3008**, naming the table being created |
| An `UPDATE` through a join whose `SET` reads the other table, beside another user's hold of that table | its region 5 or region 6: no error — one round, then the statement goes on and succeeds (§7.2). Its region 4: **3008** naming it, after two rounds. The joined row's page there: **3218** after one round |
| `DELETE` of a parent row, or `INSERT` of one, whose key is on an index page another user's foreign-key check holds | **3218** after one round. Once that user has committed, the `DELETE` fails with **3200** *"The record cannot be deleted or changed because table '\<child\>' includes related records."* |
| `INSERT` of a child row, or `UPDATE` of its foreign key, with a page of the parent's index on the seek's way held exclusively by another user | **3624** after one round |
| `INSERT` of a child row, or `UPDATE` of its foreign key, beside another user's design lock on the parent | **3008**, the name empty, after one round |
| An index node held exclusively by another user, met by an `INSERT` or `DELETE` | **3624** after one round, the pages locked so far let go (§6.3) |
| An SQL `UPDATE` of a row another user deleted since the connection's poll | **3197** *"The Microsoft Access database engine stopped the process because you and another user are attempting to change the same data at the same time."*, at once. A `DELETE` of it reports the row deleted and no error — or **3167** *"Record is deleted."* when the connection has the data page as it now is and the index page as it was (§9.3) |
| A statement on a table another user created, dropped or indexed since the connection's poll | created: **3078** (`SELECT`), **3192** (`INSERT`), **3010** (`CREATE TABLE` of the name). Dropped: **3011**. A new index: **3159** *"Not a valid bookmark."* A new column and an `INSERT` with the old number of values: **3346** (§9.2) |
| A page write the database file refuses | **3046** *"Could not save; currently locked by another user."* (§8.6) |
| DAO | §10.3 |

### 4.3 Open errors

**An open the database file itself refuses** — a sharing violation: a shared or read-only open while a user, or
another program, holds the file with no sharing; an exclusive open while anyone has it open. ACE then **looks in
the lock file**: it opens it as a connecting user does (§2.2), creating it when missing, reads the first record
(64 bytes at offset 0), takes no lock, closes it and deletes it, which another handle on it refuses.

- A first record there: **3704** *"You attempted to open a database that is already opened by user '\<security
  name\>' on machine '\<computer name\>'. Try again when the database is available."*, naming that record — a
  record a user long gone left, when that is what the file starts with — whoever is connected. Over OLE DB the
  number is the error's `SQLState`.
- No record — the file empty, or not to be opened: **3045** *"Could not use '\<path\>'; file already in use."*
- A writable shared open then tries the database for reading, shared for reading only. Granted — the holder only
  reads it — it is a read-only open with no lock file and no user. Refused, it looks in the lock file again and
  reports that second look.
- Not having read the database, ACE names the lock file it looks in by the database's extension: `.laccdb` for
  `.accdb`, `.accde`, `.accdr` and `.accdt` in any case, `.ldb` for every other name.
- The 3045 text carries the path only for those four extensions in lower case. For any other name it reads
  *"Could not use ''; file already in use."*

| Situation | Error |
| --- | --- |
| An exclusive open while the process has a shared connection open | **3704**, as from another process |
| Any open while the process has an exclusive connection open — one database handle, no lock file | **3045** |
| A read-only open whose lock file cannot be opened (§2.5) | **3050** *"Could not lock file."* |
| An open with all 255 user numbers taken (§5.2) | **3239** *"Too many active users."*, after about 1.5 s |
| An open on a machine whose computer name does not fit 31 bytes (§2.3) | **3043** *"Your network access was interrupted. To continue, close the database, and then open it again."* |
| A shared or read-only open while a user bars new connections (§5.4) | **3734** *"The database has been placed in a state by user '\<security name\>' on machine '\<computer name\>' that prevents it from being opened or locked."*, the names read from that user's lock-file record |
| A shared or read-only open while group 5 is held and no user is found (§5.4) | **3733** *"The database has been placed in a state by an unknown user that prevents it from being opened or locked."*, after ten rounds of the check |
| An open finding a commit slot at `01 00`, or at `00 00` with its user not connected (§8.7) | **3343** *"Unrecognized database format '\<path\>'."* |

## 5. Users

Region 1 is in 256-byte groups: `0x10000000 + group × 256 + byte`. User `n` holds, for its whole session:

- byte `0x10000000 + n` (group 0), and
- byte `0x10000100 + (n − 1)` (group 1), while the database is in row-level locking mode.

### 5.1 Row-level and page-level mode

**Group 1 marks row-level locking mode**, which the database's first user decides for all.

- `Jet OLEDB:Database Locking Mode` 1, row-level, is the default of an OLE DB connection opened for writing. A
  connection opened with 0, a read-only connection (`Mode=Read`) and DAO do not ask for it.
- While the users connected hold their group-1 bytes the database is in row-level mode and every newcomer takes
  one. While they hold none it is in page-level mode and no newcomer takes one, whatever it asked for.
- Inside one process the mode asked for is the first connection's: a later connection's own `Database Locking
  Mode` is ignored. A read-only one still does not ask, whichever came first.

The lock shapes of §3 are the same in both modes, and so are SQL's locks: an `UPDATE` or `INSERT` locks the whole
page exclusively, and another user's `UPDATE` of a different row on the same page is refused. Only a DAO
recordset's edit differs (§10.2), and a refused user's two extra bytes are tried in page-level mode alone (§4.1).

### 5.2 Connecting

**Mode.** What a user tries first goes by what it asks for:

- *Asking for row-level locking*, it tries the whole of group 0 (`0x10000001`, length 255). Granted — it is
  alone — it releases it and is in row-level mode. Refused, it tries the whole of group 1 (`0x10000100`,
  length 255): refused, the database is in row-level mode; granted, it releases it and is in page-level mode with
  the users already there.
- *Not asking for it*, it tries the whole of group 1 first and no whole of group 0: granted, it releases it and is
  in page-level mode; refused, it is in row-level mode.

**Number.** It then takes the lowest number it can, trying each from 1 in turn. A number whose commit slot on
page 0 holds less than `00 01` (256) is passed over with no lock call, the slot left as it was. In row-level mode
it tries the number's group-1 byte and then its group-0 byte — both, whatever the first got — and has the number
when it got both. In page-level mode it tries the group-0 byte alone.

It then writes the number's record (§2.3), looks at the commit slots for a user that died inside a batch (§8.7),
and makes the connection-control check (§5.4).

**The byte of a number not taken.** A user that gets one of a number's two bytes and is refused the other does
not let the one go. It holds it until it closes the lock file, and its close does not unlock it: closing the file
frees it.

**Every number taken.** Numbers run from 1 to **255**. With all 255 taken the newcomer walks the numbers again
and again, with no pause between passes, for about 1.5 s, and the open fails with **3239**, no record written.

### 5.3 Each connection is a user

Each OLE DB connection — in one process or several, read-only included — opens a handle of its own on the
database and on the lock file, and takes a user number, a record and a commit slot of its own. Each writes only
its own slot. With OLE DB session pooling on, a closed connection lets its handles and its number go the same.

So two connections of one process meet each other's locks exactly as two processes do. Each has a page cache of
its own too, and reads another connection's commit only at its poll (§9). DAO is the exception: every `Database`
of one process is one user (§10.1).

### 5.4 Connection control (groups 5 and 6)

**The check.** Once it has its number and has written its record, every user — a read-only one too — tries the
whole of group 5 (`0x10000500`, length 256). Granted, it releases it and is connected. Refused, it looks for the
user barring connections, in rounds. Each round:

1. It tries the whole of group 5. Granted, it releases it and is connected.
2. Refused, it takes the lock file's length: the file has a **record** for each 64 bytes, the newcomer's own, just
   written, among them.
3. It tries byte 0 of **group 6**, `0x10000600`.
   - *Granted*: it releases it and tries the group-5 byte of every record's number **but its own**, from 1 up,
     whether or not a user is connected under that number, releasing each one granted at once. The first refused
     is the user barring connections.
   - *Refused*: it tries no group-5 byte. It tries the group-6 byte of every record's number from the highest down
     to 1, **its own included**, releasing each one granted at once. A refused byte of another number is the user
     barring connections; its own byte refused ends the round with no user found.
4. *A user found*: the newcomer reads that number's record, releases its own group-1 byte and then its group-0
   byte (its record is left as written), closes the lock file and deletes it as a closing user does (§2.4) — which
   the user barring connections, having the file open, refuses — and the open fails with **3734** naming the
   record's security and computer names.
5. *No user found*: the next round, from step 1. After **10 rounds** it releases its bytes, closes and deletes the
   lock file the same way, and the open fails with **3733**. No round waits for the next: an open refused after
   ten rounds takes no longer than an ordinary open.

So a bar is found whichever user holds it, one whose number is above the newcomer's as one below; and a held
group-5 byte of a number that has a record names that record, though nobody is connected under it.

- A held byte of a number with no record, or of the newcomer's own number, is never tried: ten rounds, then 3733.
- With `0x10000600` held from outside, a user's group-5 byte is not found (3733 after ten rounds) unless that
  user's group-6 byte is held too (3734 naming it). `0x10000600` and the newcomer's own group-6 byte held give ten
  rounds of three tries, then 3733.
- Group-6 bytes held with byte 0 free change nothing, and byte 0 of group 6 held alone bars nothing: group 5 is
  granted and group 6 never tried.

**Barring new connections.** A user `n` sets `Jet OLEDB:Connection Control` to 1 on its session ("passive
shutdown"). While it does not hold its byte, that runs **one round** of the check:

- *Granted the whole of group 5*, it releases it and takes its own byte (`0x10000500 + n`), which it then holds.
  That byte refused — another user's lock landing on it between the two calls — it stops, holding nothing.
- *Refused the whole group*, it walks group 5 or group 6 as a newcomer does (steps 2 and 3). A user found, it
  reads that record and stops. No user found, it stops after that one round.

In every case but the first it takes and holds nothing and raises no error, and the property reads back 1. Only
the first setter bars connections. The property:

- takes 1 and 2 only, and is 2 on a new connection. 0, 3 or −1 is refused with OLE DB's `DB_E_ERRORSOCCURRED`
  (`0x80040E21`, "Property value is invalid"), and the value stays as it was;
- reads as the value last set, whatever is held: a second setter's reads 1 while it holds nothing, and setting it
  to 1 again once the first setter has let its bar go takes the setter's own byte;
- set to 1 again while the user holds its byte, makes no lock-file call and counts: the byte is held until the
  property has been set to 2 as many times, although it reads 2 after the first. A 1 that took nothing is not
  counted. Set to 2 while the user holds nothing, it does nothing;
- is untouched by the user's statements and transactions: the byte stays held across an `UPDATE`, a transaction
  and its rollback. Set inside a transaction it takes or lets go of the byte at once, and the transaction's
  rollback or commit does not undo it;
- works the same on a read-only connection;
- on a connection that is no user — an exclusive one, or one made read-only by its lock file (§2.5) — takes 1 and
  2 and reads them back, with no error and no lock-file call: it holds nothing.

Closing the connection lets the byte go however many times it was set, before the group-1 and group-0 bytes, so
the bar never outlives the user that set it. A connected user's statements run as before while any user, itself
included, holds a group-5 byte.

**In one process the checks are made one at a time.** Connections of one process setting connection control at
the same moment, or connecting at the same moment, never have a call of one's check fall inside another's: of
those setting it, exactly one is granted the whole group and holds its byte, and every other finds that user.
Between processes nothing keeps two checks apart: a user's momentary lock of the whole group refuses another's,
which then finds no user — a newcomer's next round, a setter holding nothing.

**Who else holds groups 5 and 6.** `DBEngine.CompactDatabase` registers on the source as a user, makes the check
and holds no byte of either group. An exclusive open refused takes no lock. No ACE call measured holds a byte of
group 6.

### 5.5 Is anyone else connected? — the probe

A user asks by trying to lock every *other* user's group-0 byte, fail-immediately: the bytes below its own as one
range (`0x10000001`, length `n − 1`), then those above as another (`0x10000000 + n + 1`, length `255 − n`). User 1
has no range below. Refused the first range, it tries nothing more; refused the second, it lets the first go.
Granted, the ranges are held until the probe is let go. The probe is made only to give pages back (§5.6, §5.7).

### 5.6 The look at the global maps

A session keeps the pages it has given back and not yet put in a map, and *looks* for them:

1. the probe;
2. granted, page 1 locked exclusively and read under the lock, and the probe let go;
3. the pages that are to go to the free map set in it;
4. page 1 written with the batch the look belongs to, and let go after it.

A look with nothing to set locks and reads page 1 and writes nothing. With another user connected nothing a
statement frees reaches the free map ([page-05 §9.1](page-05-usage-maps.md)).

**What waits for a look**

- Set in the free map by the look: the pages the undone writes of a `ROLLBACK`, of a nested transaction's rollback
  or of a failed statement had taken from the session's run; a chained long value's pages a `DELETE` or a replacing
  `UPDATE` gave back, with the page such an `UPDATE` took unwritten; a rewritten definition's old continuation
  pages.
- Held to close: a dropped index's or table's pages, a data page a `DELETE` emptied. They stay held; freeing them
  makes the next look due all the same.

**When ACE looks**

- **As a statement on its own begins** — a `SELECT` included, and SQL's `BEGIN TRANSACTION`, which is such a
  statement; not the OLE DB transaction API's begin — when pages have been given back since the last look. It
  comes before the statement's first table lock, with page 1 and the slot in a batch of the look's own.
- **As an `INSERT`, `UPDATE` or `DELETE` on its own that gave pages back ends**: after the table's definition page,
  with page 1 in the statement's batch. An `UPDATE` that reserved a run holds page 1 already, and only probes. A
  design change does not look as it ends: its pages are looked for as the next statement begins.
- **As an `UPDATE` on its own frees a long value a row replaces**, when the statement has given pages back since
  it last looked: a packed value's before its page is changed, a chain's once its pages are read and the
  column's usage-map page is locked. So the look for the page one row's old value emptied comes in the next row
  that replaces a value, and the page an `UPDATE` took unwritten, given back ahead of the old chain, is looked
  for as that chain is freed and the chain as the statement ends. A `DELETE` looks only as it ends.
- **As a statement on its own fails**, for the pages its undone writes took. Granted, page 1 is written with the
  counts the failure keeps (§8.5). Refused, it asks once for each table the statement has open, the last after the
  definition pages of those counts.
- **At a `COMMIT`**, when a look is due from before the transaction's own statements — a rollback's pages, an
  earlier statement's: after the definition pages, with page 1 in the `COMMIT`'s batch. What the transaction's own
  statements gave back is not looked for by its `COMMIT`, which locks and writes no page 1 for it; it waits for the
  next look.
- **Never** as a statement inside a transaction begins or ends, and never at a `ROLLBACK`, which locks and writes
  nothing.
- **At close** (§5.7).

**A look refused** — the probe refused, another user being connected; or the probe granted and page 1 held by
another lock holder for one round, the probe then let go — gives nothing back and raises nothing. The statement
goes on and succeeds, its batch without page 1, and every page goes on waiting. The session asks again at each
point it looks, and at more while a look stays refused:

- twice as a statement begins;
- again before each table it opened is closed;
- twice after it locks page 1 to reserve a run;
- before and after its definition page.

So a `SELECT` of one table with page 1 held throughout makes four rounds, and two users inserting at once probe
each other's byte at those points (§7.1). The first look granted sets the pages in the free map.

### 5.7 Closing

A session with nothing to give back — no run of pages, no page freed, no pages in the released map that it knows
of — closes the database file, releases its group-1 byte (when it holds one) and its group-0 byte, closes the lock
file and deletes it (§2.4). It takes no page lock and makes no probe.

One with something to give back makes these calls, in order:

1. A session whose look is due looks. Granted, the waiting pages are set in the free map. Refused, it looks once
   more — after MSysObjects' definition page, in a session that locks it (§7.5). An idle session that knows of
   pages in the released map looks once: granted, it merges them; refused, it does nothing more.
2. A session that has not been granted a look, and has a run of pages or held pages to give back, locks page 1
   with no probe, one round. Refused, it closes writing nothing of page 1: the pages it held, and what is left of
   its run, are in neither map, unusable until a compact. The last user's close after it reads pages 1 and 0 and
   writes nothing.
3. Holding page 1, it probes once when it has a run to give back or its look was refused, and once more when it
   holds pages for close or its look was refused. The run goes to the free map whoever is connected. The last
   answer decides the rest: granted, every held and waiting page and every page of the released map goes to the
   free map and the released map is cleared; refused, the held and waiting pages are set in the released map and
   the pages already there stay.

| Close | Calls |
| --- | --- |
| Alone, with only a run | page 1 locked, one probe |
| Alone, after a `ROLLBACK` | a probe around page 1's lock, and one more |
| Alone, after a `DROP TABLE` in a session that reserved a run | a look, and two more probes |
| Beside another user, with pages waiting | four refused probes: two before page 1's lock and two after |
| Beside another user, with only a run | one refused probe |
| Alone with pages waiting, page 1 held throughout by another lock holder | three rounds: two looks and the lock. Granted page 1 in the third round, it probes twice and writes page 1 with the pages in the free map |
| Alone with only a run, page 1 held throughout | one round |

A session that has written a system table's rows also locks MSysACEs' definition page before all this and
MSysObjects' after its first look, and writes them with page 1 in one batch (§7.5).

**A close and the poll.** A session decides whether it has a released map to merge from page 1 as it has it — read
again only once its poll (§9) has seen another user's slot move. An idle session that closes sooner than that
after another user's close set pages in the released map does not look, and the pages stay in the released map
for a later last user. One whose poll has seen the slot move looks, and merges them.

As it closes, a user also reads page 0 and tries the group-0 byte of each slot at `00 00` once (§8.7).

## 6. Lock kinds

| Operation | Locks taken |
| --- | --- |
| Reading data or index pages | **none**: a `SELECT` reads a data page another user holds exclusively, and is not refused |
| Opening a table for reading | the shared byte in region 4 on the table's TDEF page (§6.1) |
| Opening a table for writing | additionally the exclusive region-6 lock, the shared byte in region 5, then the region-6 lock released at once (§6.1) |
| A design change | first the exclusive region-4 window of the table (§6.1, §7.4) |
| Writing a page | the exclusive region-2 lock on that page — data, index, long-value, usage-map, page 1, page 0 and TDEF pages alike (§6.2) |
| Adding, removing or writing again an index entry | region 2 on every page of the index from the root down to the entry's leaf (§6.3) |
| `INSERT` of a child row; `UPDATE` naming its foreign-key column | the parent's region-4 byte, and the shared byte on each page of the parent's index down to the leaf (§6.4) |
| Reading a long value | for a **chained** value, the shared byte in region 2 on the chain's **first page** only (§6.5) |
| `UPDATE` replacing, `DELETE` removing a chained long value | additionally the upgrade of that byte (§6.5) |

### 6.1 Table locks (regions 4, 5 and 6)

**Opening a table.**

- For reading: the shared byte in region 4 on the table's TDEF page — taken, released and taken again at
  statement start, so a `SELECT`, `UPDATE` and `DELETE` open the table **twice**.
- For writing: that, then the exclusive region-6 lock, the shared byte in region 5, and the region-6 lock released
  at once.
- An `INSERT` opens its table **once**, for writing.

The table bytes of a statement on its own go as it returns (§8.2). ACE reads the table's TDEF page again under
the read byte at every statement, whatever the commit slots say (§9.2).

**A query's open reader** holds that shared byte from `ExecuteReader` until the reader is closed — whether no
row, some or every row has been fetched, through the connection's later statements, and inside a transaction too,
where it goes at the close, not at `COMMIT`. A reader that is never closed holds its locks until it is finalized.
A query read to its end at once (`ExecuteScalar`) lets the table byte go at once.

**One set of locks per table per connection.** A connection holds a table's locks while anything of it has the
table open — a reader, or a transaction that wrote it — and lets them go, the region-4 byte and then the region-5
byte, when the last of them goes.

- With a reader open on a table, an `UPDATE` of that table adds the table-write byte (under the momentary region-6
  lock) and its page locks. A second `UPDATE`, or a second `SELECT`, of the table makes no table lock call.
- The `UPDATE`'s end — the statement's own, or its transaction's `COMMIT` — lets go of the page locks only, and the
  reader's close then lets go of the region-4 byte and the region-5 byte.
- A `COMMIT` of a transaction that wrote nothing lets go of nothing, and one that wrote another table lets go of
  that table's locks.

**A `ROLLBACK` closes every reader opened inside the transaction it rolls back.** Their table bytes go at the
rollback, with the transaction's own — the region-4 byte of a reader's table, and the region-5 byte when the
transaction wrote it. The reader's next `Read` fails (over OLE DB with `E_UNEXPECTED`, *"Catastrophic failure"*),
and its close lets go of nothing. A reader opened **before** the transaction began is left open by its rollback,
reads on, and keeps the table's bytes — the region-5 byte of the rolled-back `UPDATE` included — to its close. So
is a reader opened in an outer transaction by the rollback of a nested one.

**Tables a transaction holds.** A table an explicit transaction has written — the target of its `UPDATE`,
`INSERT` or `DELETE`, one that matched no row or changed nothing included — is held, its region-4 and region-5
bytes, until the outer transaction ends: after a statement on it that failed, and after a nested transaction that
wrote it was rolled back, another connection's `ALTER TABLE` is still refused with 3211. A table a statement only
read is not held past the statement: the source of an `INSERT … SELECT`, and a `SELECT`'s table once its reader is
closed, are another connection's to alter at once.

**A design change** takes the table's region-4 window exclusively in one call (§3) — its first lock of the
table — and no region-5 or region-6 lock.

- On its own it lets everything go inside the statement, the region-4 window last.
- Inside a transaction it holds the window until `COMMIT` or `ROLLBACK`: `ALTER TABLE … ADD COLUMN` (one that
  failed with 3380 included), `CREATE INDEX` (one on a missing column, 3409, included), `ADD CONSTRAINT … FOREIGN
  KEY` on both its tables, `CREATE TABLE … REFERENCES` on the referenced table, and every other design change of an
  existing table that fails (§7.4).
- Meanwhile another connection's `ALTER TABLE` is refused with 3211, and its `SELECT`, `UPDATE`, `DELETE` and
  `INSERT` of the table with **3008** after trying only their shared table-read byte: two rounds for the statements
  that open the table twice, one for the `INSERT`.
- A `DROP TABLE` of a table that does not exist (3376) holds nothing: another connection creates a table of that
  name meanwhile.
- A reader the connection opens on the table inside the transaction, after its design change, takes no lock: it
  joins the exclusive range the connection holds. At `COMMIT` with that reader still open the range is not
  released; it is released, in one call, when the reader is closed, the connection never taking its shared byte.

**A connection's own design change.** `ALTER TABLE`, `CREATE INDEX`, `DROP INDEX`, `DROP TABLE`, a DAO rename and
a DAO `TableDef` change are refused **at once, with 3211 and no retries** — no lock call is made — when the
connection itself has the table in use. This holds on an exclusive open as on a shared one, so it is not a lock
that refuses it. The table is in use when:

- a reader of the connection's own is open on it — nothing read yet, partly read, or read to its end — inside a
  transaction or not, until the reader is closed. The connection's own `INSERT`, `UPDATE` and `SELECT` of the table
  go ahead beside the reader, and so does a design change of another table. Through DAO: a recordset of the same
  `Database` open on the table — read-only, snapshot or updatable — until it is closed;
- its open transaction has written the table in an earlier statement: an `UPDATE` (one matching no row included),
  an `INSERT`, a `DELETE`, one that failed, and one made and rolled back in a nested transaction. A foreign key's
  referenced table counts: after an `INSERT` into the parent, `CREATE TABLE … REFERENCES` it and `ALTER TABLE … ADD
  CONSTRAINT … REFERENCES` it are refused, naming the parent. Through DAO: inside a workspace transaction, after a
  recordset's `AddNew` and `Update` on the table, with the recordset still open or closed.

It is not refused after a `SELECT` whose reader is closed, when the table was only the source of an
`INSERT … SELECT`, after an autocommit write, on a table the transaction created, or once the transaction has
itself changed the table's design — it then writes the table and changes its design again freely. Through DAO it
goes ahead after `CommitTrans`, and inside a transaction in which the table was only read by a recordset since
closed.

**A read-only user's** `SELECT`, open reader and long-value reads take exactly the locks a read-write user's
take, with the same lifetimes. Its `UPDATE`, `DELETE` and `INSERT` open their target as a read-write user's do —
the read byte (twice for an `UPDATE` and a `DELETE`), the region-6 lock and the region-5 byte — and then fail, with
**3073**, **3086** and **3073**, letting the bytes go, inside a transaction at its end. Beside another user's hold
of the table's region-6 or region-5 window the `UPDATE` and the `DELETE` fail the same after one round, and beside
its region-4 window with 3008 after two. Its `INSERT` beside a held window fails as a read-write user's does, after
one round: **3211** beside region 6, **3008** beside region 5 and beside region 4.

### 6.2 Page write locks (region 2)

A statement takes the exclusive region-2 lock on every existing page it writes — data, index, long-value,
usage-map, page 1, page 0 and TDEF pages alike — and holds it until the batch that writes the page has ended with
its slot write (§8): on its own, the waiting batch's write about 500 ms after it (§8.2); in an explicit
transaction, `COMMIT` or `ROLLBACK`. A page the global map has just given the user — appended past the end of the
file, or a free page inside it — is written with **no lock**, and another user's lock on it is not met.

**Lock, read again, change.** After taking a page's exclusive write lock ACE reads that page from the file again
before it changes it — page 1, a table's TDEF page, index pages and catalog data pages alike — and goes on from the
page as read. Reads alone take no page lock.

**A data page with room another user holds.** An `INSERT` does not wait for it: it puts the row on the next page
of the table's free-space map that has room, in page order, and with every such page held, on a page it appends,
reserving a run of pages as an `INSERT` that fills the table's last page does. An `UPDATE` that grows a row out of
its page moves the row the same way. Either goes ahead at once, with no error, its slot one higher and no
AutoNumber lost. The held page's bit stays set in the free-space map ([page-05](page-05-usage-maps.md)), and once
the page is let go the next `INSERT` goes to it.

A row's own page cannot be passed over: an `UPDATE` in place and a `DELETE` of a row whose data page another user
holds are refused with 3218 after one round, writing nothing, the slot unchanged.

**The TDEF page.** Every statement that changes a table's counts locks its definition page.

- **An `INSERT` into a table with an AutoNumber** — the value drawn, or named explicitly above the counter or below
  it — locks the TDEF page **first**, before any data, index or map page, and reads its counters under the lock
  (§7.1). Held by another user, it is refused for one round and fails with 3218, having written nothing. This
  includes a **random** AutoNumber (`DEFAULT GenUniqueID()`): its row takes a random value, and the counter at
  `0x14` moves on by the increment for each id drawn all the same ([system-catalog](system-catalog.md)). It also
  includes a table with a **complex column**, whose rows draw their complex id from the counter at `0x1C`.
- **A table whose key is a replication id** — a `GUID` column filled by `GenGUID()`, as ADOX makes with
  `Jet OLEDB:AutoGenerate` — draws from no counter: its `INSERT` locks the definition page last, tries it once and
  goes ahead, as a table with no AutoNumber does.
- **Every other statement that changes the table's counts** — a `DELETE` of a row, a `DELETE` with no `WHERE` that
  empties the table at once, an `UPDATE` naming a column of an index whose total count is not 0 (the key changed or
  set to the value it has), an `INSERT` into a table with no AutoNumber — locks it **once, last**, after its other
  pages, and tries it **once**. Refused, it goes on and succeeds at once with its batch written without the TDEF
  page: a `DELETE`'s row, index and long-value pages written and the chain given back; an emptying `DELETE`'s
  usage-map page written, the row count left at the rows it had over none.
- **Counts left unwritten are never written.** ACE keeps nothing of them for later: a `DELETE` leaves the row count
  one too high, and each index's total with it; an `INSERT` one too low. Neither the session's close, which writes
  nothing, nor a later statement, which counts on from the file's value, puts it right, another user's included. The
  row count is a hint: `SELECT COUNT(*)` counts the rows whatever the definition page says, and a compact writes
  the table's true count.
- **A statement with no count to change does not try the page**: an `UPDATE` naming only columns with no index, or
  only columns of indexes whose total reads 0, locks its data and index pages and not the TDEF page.
- **With the TDEF page free**, a `DELETE` writes it with the statement's batch — or, when the statement spent its
  retries on page 1 (§5.6), in a batch of its own about 500 ms after. An `UPDATE` that counts a key moved writes it
  with the statement's waiting batch, between 0.3 and 1.8 s after it, with no later statement needed.
- **Inside an explicit transaction** no statement locks a definition page for its counts: the `COMMIT` does
  (§8.4) — but for an AutoNumber `INSERT`'s, which is written early (§8.3).

**Page 1** (the global maps) is write-locked, and read under the lock, by every change to the global maps:
reserving a run — an `INSERT`'s, an `INSERT … SELECT`'s part-way through its pages, an `UPDATE`'s replacing a
chain, a `CREATE TABLE`'s first of all — and giving pages back at a look (§5.6) or at close. A page taken from the
run the user already holds takes no lock, so page 1 is not locked on every `INSERT`, and is locked more often when
two users insert at once than when one inserts alone. Each user appends into a run of its own: two users inserting
at once append into separate runs, with unwritten pages between them. A run is reserved by a read-modify-write of
page 1 under its lock ([page-05 §9.1](page-05-usage-maps.md)).

**Page 0** is locked by a statement that raises the format version (§7.4).

### 6.3 Index paths

A statement that adds, removes or writes again an index entry — an `INSERT`, a `DELETE`, an `UPDATE` naming one of
the index's columns — locks **every page of that index from the root down to the leaf** the entry is on, each read
under its lock, and holds them all as it holds the leaf: to the waiting batch's write, or to `COMMIT`.

- The **root and the leaf are locked exclusively**. A **node between them takes the user's shared byte**. This is
  so for an `INSERT`, a `DELETE` and each end of an `UPDATE` moving the key. An index of one page, its root the
  leaf, has that page alone.
- The leaf is written. A page above it is written only when the statement changes it. A node it changes — a leaf
  below it split, or the node itself — takes the exclusive lock on top of the shared byte (the upgrade of §3), the
  new leaf or node locked before it.
- The shared bytes are let go after the pages, as a foreign key's are (§6.4).
- Another user's exclusive lock on a node refuses the `INSERT` and the `DELETE` after one round with **3624**
  *"Could not read the record; currently locked by another user."*, the pages locked so far let go. Beside another
  user's shared byte on the node they go ahead.
- With another user holding the root of a two-level index, an `UPDATE … SET A = A`, an `INSERT` and a `DELETE` of
  a row of the table are each refused with 3218 after one round, and an `UPDATE` naming no column of that index
  goes ahead.

### 6.4 Foreign keys

**The child's check.** A child row's check of its parent is made at the relationship's index, as the row's key is
about to go into it. For each relationship whose foreign key is not Null, the user takes the **parent's shared
byte in region 4**, then its **shared byte in region 2 on every page of the parent's index from the root down to
the leaf** the seek of the referenced key reaches, then lets the region-4 byte go at once.

*Where it comes.*

- An `INSERT` locks the row's data page and then takes its indexes in the table's index order. At a relationship's
  index, before that index's own pages are locked, it makes the lookup. The table's definition page comes last (a
  table with no AutoNumber).
- An `UPDATE` locks the row's data page and the path of every index its `SET` names first, and then makes the
  lookups of the relationships it names, in index order — only those. A `SET` naming no foreign-key column, and one
  setting the foreign key to Null, look up none. One setting it to the value it has looks it up.

*Which pages.*

- The seek goes down as a seek of the key with the lowest row pointer does, and the bytes are on the pages it goes
  down, not on the page the key is then found on. A parent key that is the first entry of the leaf after the one
  the seek reaches is found, and that next leaf takes no byte; with the leaf the seek reaches held exclusively by
  another user, the child's `INSERT` fails with 3624 though the key is on the next leaf.
- The index's depth and kind change nothing: every level is locked, and a unique index that is not the primary key
  is locked as a primary key is.
- A foreign key that is Null looks nothing up.
- A row whose **parent is missing** has taken the bytes down to where the key would be before it is refused with
  **3201** *"You cannot add or change a record because a related record is required in table '…'."*

*Repeats.*

- A statement checking several rows takes the parent's table-read byte, and lets it go, once for each row, and the
  shared byte of a page once. A page's byte is taken once in a transaction.
- When the connection holds the parent's table-read byte already — the statement reads the parent, or the parent is
  the table itself — no table-read call is made.
- No call is made for a shared byte on a page the connection holds exclusively: a self-referencing table's `INSERT`
  has put the row's own key into the primary key before the relationship's turn, and takes nothing more.

*`FOREIGN KEY NO INDEX`* — which has an index on the child all the same — is checked under the parent's table-read
byte and **no page lock**: its `INSERT`, its `UPDATE` and a row it refuses (3201) take and let go of the table-read
byte, and with the root of the parent's index held exclusively by another user its `INSERT` goes ahead at once.

**Which rule refuses first.** A statement fails at the first index, in index order, that refuses its row: a
duplicate primary key is refused (3022) before a missing parent is looked for, and a missing parent (3201) before
a duplicate in a unique index that follows the relationship's. A `CHECK` (3316) and a value too long (3163) are
refused before any index — an `INSERT`'s before its data page is locked, an `UPDATE`'s after it — and no parent is
looked up.

**How long the bytes are held.** To the end of the transaction, and through everything short of it.

- On its own, a statement's go with its waiting batch (§8.2). An `INSERT` that fails — at the check, at a later
  relationship, or after the check at a unique index that follows the relationship's — lets go of everything as it
  fails, the bytes after the pages. An `UPDATE` that fails lets go of its pages as it fails and of the bytes about
  500 ms after.
- Inside an explicit transaction a statement that fails lets go of the pages it locked and **keeps the bytes**,
  those of a lookup that found no parent included. The rollback of a nested transaction lets go of the pages that
  transaction first locked and keeps the bytes its statements took, as it keeps their table locks. A nested
  `COMMIT` lets go of nothing.
- The outer `COMMIT` lets go of the pages written, then the bytes, newest first, then the table locks. The outer
  `ROLLBACK` lets go of the table locks, the pages, then the bytes.

**Refused.**

- The parent's table-read byte, beside another user's design lock on the parent: one round, then **3008** with the
  table's name empty — *"The table '' is already opened exclusively by another user, or it is already open through
  the user interface and cannot be manipulated programmatically."* — an `INSERT`'s and an `UPDATE`'s alike.
- A shared byte, beside another user's exclusive lock on the page, the root or the leaf: one round, then **3624**.

**What the bytes hold off.** Another user's `DELETE` or `INSERT` of a parent row locks every page of the parent's
index from the root down exclusively (§6.3). So while a child's transaction holds the root's byte, **every** such
statement on the parent is refused, whichever leaf its key is on.

- The `DELETE` locks the parent's data page, is refused the root for one round, lets the data page go and fails
  with **3218**. An `INSERT` of a parent row fails the same.
- An `UPDATE` of the parent naming no column of that index, or only columns of another index, goes ahead.
- All go ahead once the child's transaction has ended. After the child's `COMMIT` the `DELETE` gets the index pages,
  opens the child table for writing, finds the related row and fails with **3200**.
- Beside an autocommit child `INSERT` the `DELETE` waits for the child's waiting batch (§8.2) and then fails the
  same.
- The other way round, a child `INSERT` beside another user's open transaction that has deleted a parent row is
  refused its shared byte on the root — whichever parent it references — and fails with **3624** after one round.
  Once the `DELETE` has committed, a child of a parent that is left goes in.

**The parent's side.** A statement that deletes a parent row, or names its referenced key in a `SET`, locks its
own pages first — the row's data page and the paths of its index entries — and then opens **each child table for
writing** (its region-4 byte, the momentary region-6 lock, the region-5 byte), in turn, one for each relationship
whose key the statement removes or names, to look for the row's children. It takes no page lock there to look, and
reads the child's index as cached (§9.3).

- With no child found it goes on: a `DELETE` to its definition page, an `UPDATE` of the key to the new entry's
  leaf.
- With a child found and no cascade it fails with **3200** *"The record cannot be deleted or changed because table
  '…' includes related records."* at the first such table, the tables after it not opened. An `UPDATE` with no
  cascade fails so too, `SET Id = Id` of a row that has a child included; of a row with none it goes ahead.
- The child tables' locks go with the statement on its own, and inside a transaction stay to its end, after a
  statement that failed too.
- A child table's lock refused ends the statement after one round, nothing written and the parent's pages let go —
  a `DELETE` and an `UPDATE` of the key, with a cascade or none, a child there or not: beside another user's hold of
  the child's region-4 or region-5 window with **3008**, and of its region-6 window with **3009**, the table's name
  **empty** in both.
- An `UPDATE` of a parent naming no referenced key opens no child table.

**A cascade** writes the children it finds, parent first and then down.

- A cascading `UPDATE` of a key (`ON UPDATE CASCADE`, the key set to the value it has or to another) locks the
  parent's data page and index path, opens the child for writing, and locks the child's data page and the path of
  the child's foreign-key index. It locks no other index of the child, takes no byte on the parent's index (the
  statement holds those pages exclusively) and makes no table-read call for the parent. A child that is itself a
  parent has its own children's table opened and written the same.
- A cascading `DELETE` locks the parent's data page and index paths, then the child's data page and every index of
  the child, then the grandchild's, then the definition pages — the child's, the grandchild's, MSysObjects' in a
  session that has written a system table — then lets the table locks of both go, and locks the parent's definition
  page last.
- Several parent rows go one after another, each followed by its own children before the next parent row's pages
  are locked.

### 6.5 Long values

**Reads.** A chained value is read under the user's shared byte on the chain's **first page**. None is taken on
its other pages, on the page of a value stored on a single page, or for a value stored in its row. A read-only
user takes the same byte, and another user's shared byte on the page stops no read.

| Reader | Takes the byte | Lets it go |
| --- | --- | --- |
| A statement that reads the value itself — a predicate or an expression over the column, an `UPDATE` naming the column | for each row as it reads it | about 500 ms after the statement, or at the connection's next statement; inside an explicit transaction too, not held to `COMMIT` (§8.2) |
| An OLE DB reader | at `ExecuteReader`, of each chained value of row 1 that the query names; then at the first fetch of any column of a row — a column that is not a long value too — of every chained value of that row the query names. `Read()` takes none and reads nothing of a long value. A row no column of which is fetched takes none; a query naming no long-value column takes none, and one naming one of two takes that one's | about 0.5 s after `Read()` moves to the next row, or after the reader is closed; held meanwhile through the connection's other statements |
| A DAO recordset | §10.2 | |

**A refused read** — another user holds the chain's first page exclusively — is one round, then **3624** for
**that value's read alone**, and no byte is left held. A statement that reads the value itself fails with 3624
after the one round. Over OLE DB the provider makes the read more than once:

- `Read()` returns at once;
- the first fetch of a column of the row makes the read twice, then returns the row's other columns — its other
  long value included — and leaves that column unavailable, each later fetch of it failing at once;
- `ExecuteReader`'s fetch of a first row whose value is held makes it once, and succeeds;
- so `ExecuteScalar` of the value fails after three rounds back to back.

**Refused in the first round and granted in the second, the provider returns the wrong value, with no error**:
the row's own length, filled with the long value the reader read last. Let go within the first round, the value is
the right one; held through both, the column is unavailable. The file is not affected, and the same query again
gives the right value.

**Writes.** An `UPDATE` naming a column that holds a chained value — set to text in the row, to another chain or
to Null, set to itself included — and a `DELETE` of a row holding one, lock the chain's first page exclusively as
an **upgrade** (§3): the user's **shared byte first, then the bytes of the other users on top of it**, whether or
not the statement read the value first.

- **Order.** After the row's data page (and a `DELETE`'s index pages) and before the column's usage-map page, the
  TDEF page and page 1.
- **Release.** The upgrade and then the byte, about 500 ms after the statement: with the pages it wrote after a
  statement on its own; inside an explicit transaction too, where the data and usage-map pages it wrote are held to
  `COMMIT`. While the transaction's next statement is being refused a lock they stay, and go as it fails.
- The new chain's first page, appended, is not locked.

**An `UPDATE` naming no long-value column** takes no lock on the row's chains, reads none, and goes ahead beside
either lock on a chain — with an index on the column, with the column `NOT NULL`, with a calculated column reading
it and with a `CHECK` that does not name it too. It reads the value, under the shared byte held about 500 ms after
the statement, only where it needs it:

- for a `CHECK` that names the column, evaluated for every row written. Refused by another user's exclusive lock,
  after one round: **3802** *"Error evaluating \<name\> CHECK constraint. \<name\>"*, naming the first `CHECK` that
  names the column;
- to key again the entry of an index that has the column and a column the `SET` names. Refused the same way:
  **3709** *"The search key was not found in any record."*

**A `DELETE`** of a row whose memo an index has fails with 3709 the same, the row left. A `DELETE` reads no long
value for a rule: with a `CHECK` that names the memo, with the memo `NOT NULL`, with a calculated column reading
it and with a `CHECK` reading the table in a subquery, it waits the one round of the chain's own lock, deletes the
row and leaves the chain, as below.

**Refused.**

- Against another user's **exclusive** lock on the first page the shared byte is refused, one round, and no upgrade
  is tried. The `UPDATE` fails with **3624**. The `DELETE` waits the round, deletes the row and leaves that chain,
  giving back the row's other chains as usual.
- Against another user's **shared byte** there, the user's own byte is granted and the upgrade refused, one round.
  The `UPDATE` replacing that chained value is refused with **3202** *"Could not save; currently locked by another
  user."* Its `UPDATE` of a value on a single page is refused with 3218, the page being one it writes. Its `DELETE`
  of the row waits the round and then deletes it, keeping its shared byte with the pages it wrote and leaving the
  chain where it is: its pages stay taken in the global free map and owned in the column's long-value usage map,
  and their bytes are not touched.
- A `DELETE` with no `WHERE` takes no lock that another user's shared byte on a chain's first page refuses: it
  succeeds at once beside one, and the chains' pages reach neither global map until the close, which sets them in
  the free map.

How an `UPDATE` writes a long value it names is in §7.2.

## 7. Statements

The order in which each statement takes the locks of §6.

### 7.1 `INSERT`

**Order.** After the table-open locks (regions 4, 6, 5):

- into a table with an **AutoNumber**: the table's TDEF page first — locked, read again — then the data page, then
  the indexes in index order (§6.4 for a relationship's);
- into a table with **no AutoNumber**: the data and index pages, MSysObjects' definition page (§7.5), and the TDEF
  page **last**.

The TDEF page is written by every `INSERT` that gets it (its counters).

**Several rows** (`INSERT … SELECT`) lock MSysObjects' definition page, and the definition page of a table with no
AutoNumber, **once, after the last row's pages**: the table's usage-map page, its index pages, page 1 as a run is
reserved part-way, then page 2, then the definition page. Into a table with an AutoNumber the definition page
comes first, and page 2 once, last. Inside an explicit transaction neither is locked by the statement: the
`COMMIT` locks them (§8.4).

**A table with a complex column**, the column not named, also has MSysComplexColumns opened for writing six times,
let go each time, and the column's flat table once, held to the statement's end. No page of either is locked.

**Two users inserting into one table at once.** Every `INSERT` succeeds, and the AutoNumber values are distinct
and contiguous.

- The only lock ever refused is the table's TDEF page write lock — page 1, index pages and data pages are not — so
  the TDEF lock serialises inserts into a table.
- The holder lets the TDEF page go and takes it again within a millisecond for its next statement, so a waiting
  user can lose several rounds before it is granted.
- A user whose `INSERT` has been refused once also tries the other user's group-0 byte — once after letting its
  page locks go and taking the TDEF lock, and then at the points of each later statement — and is refused each
  time: its look at the global maps for the pages the refused `INSERT`'s undone writes took (§5.6). A user with no
  pages given back makes none: an `UPDATE` refused a held data page makes its round on the page and tries no user
  byte.

**A refused `INSERT`** — refused a page another user holds, once the retries are spent — still writes the table's
TDEF page and its own commit slot before it fails, so the AutoNumber it drew is not issued again (§8.5).

**A rolled-back `INSERT`** into an AutoNumber table leaves the file as it was but for the table's AutoNumber
counter (`0x14` on the TDEF page, the id drawn) and the user's commit slot, one higher — whether the `ROLLBACK`
follows at once or later. The row count, page 1 and the table's other pages are as before.

### 7.2 `UPDATE`

**What it locks follows the columns its `SET` names, not the values that change.** For each row it matches, in
the order it matches them:

1. the row's data page;
2. the long-value pages of a long-value column the `SET` names (below);
3. for each index on a column the `SET` names — one column of a two-column index is enough — in the table's
   index order, whatever order the `SET` has, the path to the row's entry (§6.3);
4. where a key changes, the path to each entry's new place, after every old entry's path;
5. the long-value column's usage-map page;
6. the lookups of the relationships it names (§6.4).

The TDEF page comes **once, last**, after every row's pages, when an index it names counts a key moved (below).
It writes the data pages and those leaves with its batch, in the shape §8.1 gives for their number, about 500 ms
after a statement on its own and at `COMMIT` in a transaction — on an exclusive open too, with slot 0. An `UPDATE` that matches no row takes its table
locks and nothing else, and writes nothing.

So a `SET` of a column to the value it has writes what a `SET` to another value writes: the row's data page, and
the leaf of each index on the column, the slot moved by one though no byte of a page changes. Another user holding
a page refuses exactly the statements that name what is on it:

- the row's data page: every `UPDATE` of the row, 3218 after one round;
- the leaf of an index: those naming a column of that index, the column set to itself included; one naming no
  column of it goes ahead.

For example, on a table with primary key `Id`, an index on `A` and an unindexed column `V`:

| `SET` | Writes | Refused by another user holding |
| --- | --- | --- |
| `V = V` | the data page | the data page |
| `A = A` | the data page and the leaf of the index on `A`, as `A = 5` does | the data page, or that leaf |
| `Id = Id` | the data page and the primary key's leaf | the data page, or the primary key's leaf |
| `V = 8, A = A` | what `A = A` does | what `A = A` is |

A row absent from a `WITH IGNORE NULL` index — its key Null — has no page of that index locked when the `SET`
names the column to its own value; set to a value, the leaf it goes on is locked and written. A calculated column
that reads a column set changes none of this.

**Counting.** An index on a column the `SET` names **counts a key moved** in the table's definition page, whether
or not the key changed: its total one lower for each row, its unique count held to no more than the total (`SET
A = A` of one row takes an index on `A` at total 1024 and unique count 1024 to 1023 and 1023; of two rows, to
1022). An
index whose total reads 0 is left alone, and so is one the row was absent from. With every index named at total 0
the TDEF page is neither locked nor written. Which it is is read off the page as the file has it at the statement
— ACE reads the TDEF page at every statement's table open — not kept from an earlier one.

**A long-value column the `SET` names** is written again, set to itself as to another value:

- a chained value's first page takes the shared byte (the `SET`'s read of it) and then the upgrade (§6.5); a new
  chain is written and the old one given back, with page 1 and the column's usage-map page locked and written;
- a value on one page has that page locked exclusively and is written again as a new row of it, the map page
  locked and written with it;
- a value in its row, and a Null, write the data page alone.

Beside another user's shared byte on a chain's first page it is refused with 3202 after one round, beside its
exclusive lock there with 3624, and beside one holding the single page with 3218.

**A relationship.** A child's foreign-key column the `SET` names is checked against its parent though it is set
to the value it has (§6.4). A parent's referenced key the `SET` names is held to the relationship's rule the same
(§6.4, *The parent's side*). A `SET` naming another column of the parent does none of this.

**Through a join.** An `UPDATE` through a join locks and writes the rows of the table it sets as an `UPDATE` of
that table alone does. Of the other table:

- when its `SET` reads no column of it, it takes that table's read byte only;
- when it does (`SET G.V = H.X`), the other table is opened for writing too (regions 6 and 5), and for each joined
  row its data page there is locked exclusively and read, the set table's row page locked, and the other table's
  page let go again inside the statement. It is not written. In a transaction the page is let go the same, and the
  set table's page and both tables' region-4 and region-5 bytes stay to `COMMIT`;
- beside another user's hold of the other table's region-5 or region-6 window the statement waits one round and
  then **goes on and succeeds**, the other table open for reading and no page of it locked; beside its region-4
  window it fails with 3008 naming that table after two rounds; beside another user's lock on the joined row's
  page there — exclusive, or one byte — with 3218 after one round;
- setting columns of both tables locks and writes both rows' pages.

**A row moved out of its page.**

- An `UPDATE` that grows a row out of its page moves it as an `INSERT` places a row (§6.2), and writes the page
  holding the row's pointer with the page the row is on.
- An `UPDATE` of a relocated row locks the pointer's page and reads it, then locks the page the row was moved to
  and reads it, and writes both. It also locks a second data page with room that it does not use, and the table's
  usage-map page, which it does not write.
- An `UPDATE` from a connection that has both pages cached keeps a change another user made to the row where it
  was moved to, the pointer's page left as it was: the `SET` is written on the row as read under the lock (§9.3).
- An `UPDATE` that passes a relocated row over — the row as read under the lock no longer matching — lets go of the
  pointer's page and then of the page the row was moved to, inside the statement, in a transaction too.

### 7.3 `DELETE`

**Row by row**, one after another:

1. the row's data page — a relocated row's pointer page, then the page it was moved to, each read under its lock —
   and the table's usage-map page when the page's free-space bit changes;
2. the path of each index, in the table's index order;
3. the first page of each chained long value (the shared byte, then the upgrade, §6.5), the column's usage-map
   page, and the page of a long value stored on one page.

A parent row's children are looked for and a cascade written as §6.4 says. Then, once, after the last row:
MSysObjects' definition page (a session that has written a system table, §7.5) and the table's definition page,
for one row or many; and last, when the statement gives pages back — a chain's, or a data page it emptied — the look (§5.6). Emptied
data pages are not given back by that statement's batch, which leaves page 1 unwritten; they go at close
([page-05 §9.1](page-05-usage-maps.md)).

**With no `WHERE`**, a `DELETE` that empties the table at once writes the table's usage-map page and its
definition page. It takes no lock another user's shared byte on a chain refuses (§6.5).

Its table locks are not a `DELETE`'s: having opened the table to read, it lets the read byte go and takes the
table-read region's whole range (`+257`), as a design change does (§6.1), and no deny-write lock or write byte;
the range is let go as the statement returns, ahead of its pages. Refused the range — another user has the table
open — it tries one round (§4.1), raises nothing, opens the table as any `DELETE` does (the read byte, the
deny-write lock, the write byte) and deletes row by row: the data page, each index and the definition page are
written, the usage-map page is not, and the statement makes no look.

### 7.4 Design changes

**Every design change** of a table — `CREATE` and `DROP INDEX`, `ALTER TABLE` in each form, `CREATE` and `DROP
TABLE`, DAO adding a calculated column to a table with rows — takes the table's region-4 window exclusively in one
call (§3) with no shared byte first, and no region-5 or region-6 lock of it. `CREATE TABLE` takes it on the new
table's TDEF page and opens `MSysComplexColumns` for writing. `ALTER TABLE … ADD CONSTRAINT` and `CREATE TABLE …
REFERENCES` take it on the referenced table too. On its own the batch goes out inside the statement and every
lock is let go before it returns, the region-4 window last.

**Region-2 order.** It locks the pages of the rows it writes first — the catalog row's, a table's data, index and
usage-map pages — and the **definition pages last**: the table's, and those of the catalog tables it adds rows to
or removes them from. In the table below:

| Letter | Page |
| --- | --- |
| T | the table's definition page |
| C | its catalog row's page |
| M | the table's usage-map page |
| O | MSysObjects' index pages |
| A | MSysACEs' data and index pages |
| R | MSysRelationships' data and index pages |
| Q | MSysQueries' data and index pages |
| 2, 3, 4, 5 | the definition pages of MSysObjects, MSysACEs, MSysQueries and MSysRelationships (page 2 as §7.5 has it) |

| Statement | Region-2 locks, in order |
| --- | --- |
| `CREATE INDEX`, `ADD CONSTRAINT … PRIMARY KEY` / `UNIQUE` | M, C, T, 2 |
| `DROP INDEX`, `DROP CONSTRAINT` of a primary key or unique constraint | C, M, T, 2 |
| `ADD COLUMN` | C, T |
| `ADD COLUMN … NOT NULL` | C, T, 2 |
| `ADD COLUMN` with a `DEFAULT` whose blob goes on a long-value page | C, that page, T, 2 |
| `ADD COLUMN` of a table's first `MEMO` | M, C, T |
| `ADD COLUMN` to a table that has a `MEMO` (ACE 12 file) | C, 2, T |
| `ADD COLUMN … COUNTER` to a table with rows | the data page, T, C |
| `ALTER COLUMN` laying the rows again (a text widened, a type changed) | C, the rows' data pages, M when an index is rebuilt, T, 2. Of a table with a `MEMO` (ACE 12 file): C, data, M, 2, T |
| `ALTER COLUMN` to what the column is | 2 alone, written and then the slot |
| `ALTER COLUMN … COUNTER(seed, increment)` | T, 2 |
| `ALTER COLUMN … SET DEFAULT`, `DROP DEFAULT` | C, [the long-value page of the table's properties], 2 |
| `DROP COLUMN` | C, T, 2 |
| `CREATE TABLE` | [page 1], C, O, then MSysComplexColumns opened for writing (regions 4, 6, 5), A, 2, 3 |
| `CREATE TABLE` with a `FOREIGN KEY` | C, O, MSysComplexColumns, A, R, the parent's region-4 window, 5, 3, 2, the parent's definition page |
| `DROP TABLE` | M, T, C, O, A, 3, 2 |
| `DROP TABLE` of a relationship's child | both tables' region-4 windows first, then C, M, T, O, A, R, 5, 3, the parent's definition page, 2 |
| `ADD CONSTRAINT … FOREIGN KEY` | C, O, MSysComplexColumns opened for writing, A, R, M, the parent's region-4 window, 5, 3, 2, T, the parent's definition page |
| `DROP CONSTRAINT` of a relationship | C, O, A, R, the parent's region-4 window, 5, 2, 3, M, T, the parent's definition page |
| `ADD CONSTRAINT … CHECK` | C, the long-value page of the table's properties, O, 2 |
| `DROP CONSTRAINT` of a `CHECK` | C, O, the long-value page, MSysObjects' usage-map page, 3, 2 |
| `CREATE VIEW` | the source table's read byte taken and let go, C, O, Q, MSysComplexColumns opened for writing, A, 4, 3, 2 |
| `CREATE PROCEDURE` | as `CREATE VIEW`, the source's read byte after A |
| `DROP VIEW`, `DROP PROCEDURE` | C, O, A, Q, 4, 2, 3 |
| A rename (DAO's `TableDef.Name`) | C, O, T — T written with them, byte for byte as it was |

The pages are let go in the reverse of the order they were locked — a catalog table's data page before its index
pages, page 1 and page 0 first — then MSysComplexColumns' table locks, the region-4 windows last. The appended
pages are written before the first slot write, and the existing pages between the two slot writes in the order of
§8.1: the same set goes out in a different order for `ADD` and for `DROP CONSTRAINT` of one relationship, whose
catalog data pages gain rows in the one and lose them in the other.

**The table's first row.** Right after the region-4 window, `ALTER TABLE` in every form, `CREATE INDEX` and `DROP
INDEX` — one that then fails too — take the user's shared region-2 byte on the first page of each chained long
value of the table's **first row**. None is taken for a table with no row, or whose first row's long values are in
the row or on a single page, though a later row's is chained. `DROP TABLE` takes none, and none is taken for a
relationship's parent. The byte is let go first, before the statement's pages — after the region-4 window when the
statement fails; inside a transaction about 500 ms after the statement. An `ALTER COLUMN` that lays every row
again takes no byte for the other rows' values.

**Inside a transaction** the statement takes the region-4 window and the row, index and usage-map pages above,
and **no definition page** — not the table's, not a catalog table's. The `COMMIT` locks them, in an order that
follows no rule found:

| Statement | Definition pages the `COMMIT` locks, in order |
| --- | --- |
| `CREATE INDEX` | 2, T |
| `ADD COLUMN` | T |
| `DROP COLUMN` | T, 2 |
| `ALTER COLUMN` | 2, T |
| `CREATE TABLE` | 2, 3 |
| `DROP TABLE` | 3, 2 |
| `ADD CONSTRAINT … FOREIGN KEY` | 3, 2, T, the parent's, 5 |
| `CREATE VIEW` | 3, 2, 4 |
| `DROP VIEW` | 4, 2, 3 |

A `DROP INDEX`'s usage-map page is the `COMMIT`'s too; a `DROP TABLE`'s M and T are the statement's. Every design
change in a transaction writes nothing before `COMMIT`. A later statement of the transaction on a table whose
design it has changed takes no table lock of it: an `INSERT` after a `CREATE INDEX` on its table locks its data
and index pages alone.

**A `ROLLBACK`** lets the region-4 window go first, then the pages, and writes nothing. The counts of MSysObjects
and MSysACEs the rolled-back statement keeps go with the session's next write of each page:

- a rolled-back `CREATE TABLE` keeps MSysObjects' row count and index counts one higher and MSysACEs' two higher;
  a rolled-back `DROP TABLE` one and two lower; a rolled-back `CREATE VIEW` one and two higher;
- page 2's count goes with the next statement that rewrites it (§7.5) or the next `COMMIT` that writes it; page
  3's with the next `COMMIT` that writes it; either at the close. An `INSERT` after the `ROLLBACK` writes page 2's
  and leaves page 3's to the close; an `UPDATE` in place leaves both to the close;
- the counts of several rollbacks add up: after two rolled-back `CREATE TABLE`s, a third one's `COMMIT` writes
  page 2's count three higher and page 3's six;
- a nested transaction's rollback of a `CREATE TABLE` writes nothing either: the outer `COMMIT` writes both counts,
  and an outer `ROLLBACK` leaves them to the next write of each page;
- page 2 held by another user when a statement would write it is left out (§7.5) and its count stays for the next
  write, the close's included. Held at the close, the count is lost, page 3's written; page 3 held at the close
  loses its count the same way, page 2's written;
- an exclusive connection keeps and writes the counts as a shared one does.

**A design change that fails**, inside a transaction, keeps the region-4 window of every existing table it named
to the `COMMIT`:

- `ALTER COLUMN` (no such column, a relationship's column, a value that does not convert);
- `DROP COLUMN` (no such column, a column of an index);
- `DROP INDEX` and `DROP CONSTRAINT` (no such, a relationship's key);
- `ADD CONSTRAINT` (a primary key where one exists, a unique constraint over duplicates, a foreign key over rows
  with no parent — both tables' windows and MSysComplexColumns' table locks — or to a missing table);
- `DROP TABLE` of a referenced table;
- `ADD COLUMN` of an existing name;
- `CREATE INDEX` (a name taken, no such column, duplicates).

A statement naming a missing table holds nothing. A `CREATE TABLE` or `CREATE VIEW` of a name in use lets go at
the failure of what it took.

What the `COMMIT` then writes:

| Failed statement | The `COMMIT` |
| --- | --- |
| `ALTER COLUMN`, `DROP INDEX`, `ADD CONSTRAINT … PRIMARY KEY`, `CREATE INDEX`, `CREATE VIEW` | rewrites MSysObjects' definition page |
| `DROP COLUMN`, `DROP CONSTRAINT`, `DROP TABLE`, `ADD COLUMN` | writes nothing |
| `ADD CONSTRAINT … FOREIGN KEY` | the statement has written its catalog rows by then and leaves their counts on pages 2, 3 and 5; both tables' definition pages are written |
| A unique index refused over duplicates | writes the table's definition page as it was, with page 1 (the look, for the pages the index took), in a session that has written no system table too |
| `ALTER COLUMN` refused at a value | writes the table's definition page with its column-id high-water (offset `0x29`) one higher, the only byte of the file that changes, in a session that has written no system table too |

The last two statements failing on their own, or in a transaction then rolled back, write no definition page and
leave the high-water as it was.

**Beside another user holding one of its pages** (the other user's byte in the page's region-2 window):

- *The table's definition page*, a statement on its own — `CREATE INDEX`, `ADD COLUMN`, `DROP COLUMN`, through OLE
  DB and through DAO's `Execute`: the page is tried for one round; then the statement lets go of everything it
  took, writes nothing, and **returns with no error**. The change is not made. DAO's `TableDef.Fields.Append`
  there fails with **3218** after about 10.9 s.
- *The table's definition page at a `COMMIT`* (a `CREATE INDEX` in the transaction): one round, then the `COMMIT`
  fails with **3218** and the transaction stays open. Once the page is let go a second `COMMIT` goes through.
- *The catalog row's page*: a change that stores nothing in the row but its date (`CREATE INDEX`, an `ADD COLUMN`
  with no property) tries it for one round and then **goes on without it** — the definition page, MSysObjects'
  definition page and the new pages are written, the catalog row's page is not — and succeeds. A change that
  stores a property in the row (`ADD COLUMN … DEFAULT`, `ADD COLUMN … NOT NULL`) fails with **3218** after two
  rounds, nothing changed.
- *A catalog table's definition page* — MSysObjects' at a statement, MSysACEs' at the `COMMIT` of a `CREATE
  TABLE`: tried once; the statement or the `COMMIT` goes on at once, its batch without the page.

**Raising the format version.** `CREATE TABLE` with a `BIGINT` column, `ALTER COLUMN` to `BIGINT` and `ADD COLUMN
… BIGINT` — of a plain table and of a table with a `MEMO` column — each raise an ACE 12 file's version byte
([page-00](page-00-database.md)) and lock **page 0** exclusively in region 2, reading it before and after taking
the lock. Page 0 is written in the statement's batch and let go inside the statement.

- Right before page 0 each locks, in this order, a long-value page of MSysObjects' `LvProp` column and the page
  holding that column's usage-map records (and MSysObjects' own maps). Those two pages are the table's **version
  properties** being written ([system-catalog §11](system-catalog.md)): a table that gains a `BIGINT` or
  `DATETIME2` column declares the build it needs in three properties, each written on its own, the blob stored
  again and the one before freed. So they are locked by every such statement — one that raises nothing in a file
  already at the version included (then without page 0) — and by none whose table already declares a build as
  high. The long-value page is written with the batch; the map page is locked, and written only when a bit of it
  changes.
- Page 0 comes before MSysObjects' definition page and before the table's own definition and data pages. Before
  the three, `ALTER COLUMN` and `ADD COLUMN` lock the table's region-4 window and then the catalog row's page;
  `CREATE TABLE` locks page 1, the new table's region-4 window, the catalog pages it writes and
  `MSysComplexColumns`' table locks first.
- `ALTER COLUMN` and `ADD COLUMN` write page 0 first after the leading slot write, and let it go first, then the
  other pages in the reverse of the order they were locked, the region-4 window last. `CREATE TABLE` writes it
  after two of the pages it locked before it, and lets go of page 1 and then page 0 first.
- Inside a transaction the statement locks page 0 where it does on its own, writes it alone about 500 ms after,
  and lets it go.
- An `ADD COLUMN … BIGINT` of a table with a `MEMO` column in an ACE 12 file locks MSysObjects' definition page
  by the rule of the file as the statement found it: after page 0 and before the table's definition page (§7.5).

**Another user's `CREATE INDEX`.** A user reading a table after another user's `CREATE INDEX` on it is refused
with **3159** until its poll (§9.2).

### 7.5 MSysObjects' definition page once a session has written a system table

A session that has added or removed a row of a system table treats MSysObjects' definition page (page 0's catalog
pointer: page 2 in a file ACE creates) differently for the rest of its life.

- **Such a session:** one that has run `CREATE TABLE` (one rolled back too), `DROP TABLE`, `CREATE VIEW`, `CREATE
  PROCEDURE`, `DROP VIEW`, `SELECT … INTO`, or `ALTER TABLE … ADD CONSTRAINT` or `DROP CONSTRAINT` of a foreign key
  or a `CHECK`.
- **Not such a session:** one whose `CREATE TABLE` failed (3010), or that has only run `CREATE INDEX`, `DROP
  INDEX`, `ALTER TABLE … ADD COLUMN` (with a `DEFAULT`, or of type `BIT`, too), `ALTER COLUMN`, `DROP COLUMN`, an
  `EXECUTE` of a stored `INSERT`, and `INSERT`, `UPDATE` and `DELETE` statements. What an earlier session did does
  not count.

**Statements on their own** then take the exclusive page lock on page 2, read it and write it in their batch,
**though no byte of it changes**, when they:

- add or remove a row — an `INSERT` of one row or more, from `VALUES` or a `SELECT`, a `SELECT … INTO`, an
  `EXECUTE` of an action query; a `DELETE` going row by row, one with a `WHERE` or one with none on a table that is
  a relationship's parent or has a `CHECK`;
- update through a join (writing one of its tables or both), or cascade to another table and write a child row;
- make a catalog design change — `CREATE`/`DROP` of a table, view, procedure or index, `ADD`/`DROP CONSTRAINT`,
  `ALTER COLUMN`, `DROP COLUMN`, and an `ADD COLUMN` with a `DEFAULT` or `NOT NULL`, or as the version rule below
  has it. One that changes nothing, an `ALTER COLUMN` to the column's own type, does too: no page differs after it
  but the slot is one higher, where the same statement in a session that has written no system table writes
  nothing.

They do not when the statement is:

- an `INSERT` or a `DELETE` that touches no row, or an `INSERT` refused at a unique index;
- an `UPDATE` in place, its primary key changed included;
- an `UPDATE` that reads another table — in a subquery, or the parent its foreign key's check reads — which takes
  that table's read byte only;
- an `UPDATE` of a referenced key that finds no child, with no cascade and with `ON UPDATE CASCADE` alike;
- an `UPDATE` through a join, or an `INSERT … SELECT`, matching no row;
- a `DELETE` with no `WHERE` of a table with no relationship or `CHECK`;
- an `ADD COLUMN` with no `DEFAULT` and no `NOT NULL` that the version rule does not select, whatever type it
  adds.

An `UPDATE` through a join takes the same table locks as one with a subquery — the written table's read byte,
region 6 and region 5, the other table's read byte — so it is the join itself that rewrites, not a lock.

**Where it falls.**

| Statement | Page 2 is locked |
| --- | --- |
| `INSERT` | after the table's data and index pages; the write and the unlock come with the statement's waiting batch |
| `UPDATE` through a join | after the rows' data, index, map and page-1 locks, just before its last lock of the TDEF page |
| A cascading `UPDATE`, and one through a join setting columns of both tables | after both tables' data and index pages, its last lock — a cascading `UPDATE` after the first parent row's children are written and before the next parent row |
| `DELETE` going row by row | once, after every row's data and index pages and the locks of the table a relationship reaches, just before its one lock of the table's TDEF page |
| A design change: `CREATE` and `DROP INDEX`, `DROP COLUMN`, `ADD COLUMN … NOT NULL`, an `ALTER COLUMN` of a table with no `MEMO` column, an `ADD COLUMN` in a version-3 file | after the definition page, last. The catalog row's page is locked before the definition page |
| An `ADD COLUMN` or an `ALTER COLUMN` of a table that has a `MEMO` column in a version-2 file | after the catalog row's page (and an `ALTER COLUMN`'s data pages) and before the definition page |

A design change writes page 2 and lets it go inside the statement.

**The version rule.** Whether an `ADD COLUMN` that stores no property rewrites page 2 depends on the file's
format version (page 0, offset `0x14`) once the statement has raised it, whatever column is added. An `ADD COLUMN …
BIGINT` of a table with no `MEMO` column in a version-2 file raises the byte to 5, and so locks page 2 last and
writes it.

| Version byte | File | Plain table | OLE-only table | Table with a `MEMO` column |
|---|---|---|---|---|
| 1 | Jet 4 `.mdb` | no | no | no |
| 2 | ACE 12 `.accdb` | no | no | yes |
| 3, 5, 6 | ACE 14, 16, 17 (a file raised by a calculated, `BIGINT` or `DATETIME2` column) | yes | yes | yes |

- In a version-2 file a table with only `TEXT` columns, one with an OLE column beside a `TEXT` column, and one
  that once had a `MEMO`, OLE or `LONG` column dropped do not rewrite it. Adding the first `MEMO` to a table does
  not; once it has gained one the next `ADD COLUMN` does. Another table's `ADD COLUMN` after a `MEMO` table's is
  unaffected.
- In a version-3 file every table rewrites it: a table just created, a calculated-column table, a hyperlink
  column's table, a `MEMO WITH COMPRESSION` and a table whose `MEMO` was dropped included.
- Rows, a primary key, a prior `ALTER COLUMN`, an existing column with a `DEFAULT`, and whether the table was
  created in the session are not factors.
- A column that stores a property (`NOT NULL`, `DEFAULT`) rewrites it in a version-2 file and in a version-1 file
  alike. In the version-1 file, on a table with no `MEMO` column, a plain `ADD COLUMN … LONG` does not, and `CREATE
  INDEX`, `DROP COLUMN`, an `INSERT` and the close do.
- In a version-2 file the lock falls after the catalog row's data page is locked and read, before the table's TDEF
  page is write-locked — an `ADD COLUMN … BIGINT` of a `MEMO` table that raises the file to 5 included. In a
  version-3 file it falls after the TDEF page, a `MEMO` table's included. Either way the batch writes page 2, the
  catalog row's page and the TDEF page.
- The catalog row of a table with a `MEMO` column changes in `DateUpdate` alone across the statement, as that of a
  table with none does, and its `LvProp` blob is unchanged, so the rewrite is not a property write. Why the format
  version and a `MEMO` column decide it is not known.

**Inside an explicit transaction** the statements do not lock page 2. The `COMMIT` locks, reads and writes it
with the transaction's other pages, and lets it go with them — after **any** statement that opened a table, not
only those above: an `UPDATE` in place, of a key, with a subquery, through a join, of a child's foreign key; an
`INSERT`, one refused at a unique index or by a missing parent too; a `DELETE`, one matching no row or refused by a
relationship too; a `SELECT` alone. Where the transaction wrote nothing else the `COMMIT`'s batch is page 2 and
then the slot. A `COMMIT` with no statement run in the transaction, and a `ROLLBACK`, do neither.

**The close** locks page 3 (MSysACEs' definition page, page 0's ACEs pointer), page 2 and page 1 in that order,
reading each, probes the other users' group-0 bytes (§5.5), and writes pages 1, 2 and 3 in one batch between two
slot writes. Its slot moves by one though nothing else changed, so another user sees a commit. Pages 2 and 3 are
written unchanged; page 1 carries the bits of the session's unused shared-reservation pages back into the free
map ([page-05](page-05-usage-maps.md)), its only change, so a session that has created a table changes it.

- A session with nothing to give back — one that only created a view, or created a view, updated rows and dropped
  the view — locks pages 3 and 2 only, with no lock of page 1 and no probe, and writes
  pages 2 and 3 between the two slot writes.
- A session that never wrote a system table writes neither page 2 nor page 3 at close. One that only read, updated
  rows in place or inserted into pages it had makes the two unlocks of §5.7 and nothing else, its slot unmoved. One
  that reserved a run locks page 1, probes, and writes page 1 and then the slot.

**Another user holding page 2** — its shared byte, or the whole window — refuses none of this: the statement, the
`COMMIT` and the close go on at once, without the retries of §4 and with no error, and the batch goes out without
page 2.

- An `INSERT` tries page 2 once, is refused, and writes its batch without it. Nothing of it is kept for later: the
  session's next `UPDATE` in place writes its data page alone, and its next `INSERT` locks page 2 as any does.
- The close tries page 2 once and, refused, writes pages 1 and 3 without it.
- Page 1 held at close, by contrast, is tried for one round with no probe, after which the close writes pages 2
  and 3 without it. A session that wrote no system table and has a run to give back tries page 1 the same one
  round and then writes nothing.

## 8. Writing pages

### 8.1 Commit slots and batches

A user writes only **its own** 2-byte slot ([page-00 §2.2](page-00-database.md#22-the-user-commit-byte-table-0xe00-0xfff)):
`0xE00 + 2n` when shared user `n`, `0xE00` when exclusive. Each batch of page writes reaches the file in one of
two shapes, by how many *existing* pages it holds:

| Existing pages in the batch | Writes, in order |
| --- | --- |
| One | the page, then the slot (counter + 1). `00 00` never appears |
| Two or more | the slot (`00 00`), the pages, the slot (counter + 1). The slot reads `00 00` for exactly as long as the pages are being written |

**The existing pages** are written by what the batch does to each, in six groups, the pages of a group in page
order:

| Order | Pages |
| --- | --- |
| 1 | long-value pages (owner `LVAL`) that gain a value — one that also loses a value included |
| 2 | a table's data pages that gain a row — one that also loses a row, or has one updated, included |
| 3 | every page that is in no other group: page 0, page 1, definition pages, usage-map pages, a data page whose rows are only updated, a data page a row is moved out of |
| 4 | a table's data pages that lose a row and gain none: emptied ones (type `0x0109`), the page of a deleted row's pointer and the page that row was moved to included |
| 5 | index pages |
| 6 | long-value pages that lose a value, are emptied, or have a value written again in place |

The order does not follow the order the pages were locked or changed in, nor the statements' order in a
transaction: two `INSERT`s into two tables write the same sequence whichever came first. A usage-map page that
gains or loses a map record is in group 3: `CREATE INDEX` writes page 1, the definition page, the catalog row's
page and the table's map page in page order, and `DROP TABLE` the dropped table's map page among the definition
pages, before the catalog's data pages (group 4) and index pages.

| Statement | Existing pages written, in order (D a data page, T a definition page, M a map page, I an index page, L a long-value page) |
| --- | --- |
| `INSERT` (AutoNumber) | D, T, I, I |
| `INSERT` with a value on a shared long-value page | L, D, T, I, I |
| `DELETE` | T, D, I — with a chained value freed: page 1, T, M, D, I, I; with a value on a shared page: T, D, I, I, L |
| `UPDATE` of a key | D, I — with a value written again on its shared page: D, I, L; with the value put on another shared page: that L, D, the old L |
| `ALTER TABLE … ADD COLUMN … BIGINT` raising the version | page 0, the catalog row's D, T, MSysObjects' L |
| A transaction's `UPDATE` of one table, `DELETE` from a second and `INSERT` into the first | the first's D (the row gained), both T, the second's D (the row lost), both I |
| A transaction's `DELETE` of a row and `INSERT` of another, their values on one shared long-value page | L, D, T, I, I |

**New pages** — taken from the free map or from a run the user reserved, past the end of the file or inside it —
are written first, before the leading slot write: **one byte, `00`, at the last byte of the highest new page**,
then each new page in full, ascending.

- The one-byte write is made wherever the file ends. Past its end it is what grows the file; inside the file (a
  reused free page; a page of the user's run that another user's append has since grown the file past) it is made
  all the same.
- A batch written by a `COMMIT`, or by a design change inside its statement, makes the one-byte write **twice**. A
  batch written after a statement on its own returned, pushed out by the next statement, or at close, makes it
  once.
- No page is written only to fill the file: a user appending past another user's reserved, unwritten pages writes
  its own pages and leaves those to the file system's zeros.

**The closing write.** Every batch ends with a slot write storing the user's commit counter plus one
(little-endian 16-bit). The batch's page locks are released after it. This holds for a lone statement, an explicit
transaction's commit and closing the connection (a one-page batch: counter + 1 only).

- The counter rises by exactly one per batch. The other users' slots and slot 0 are untouched. After `FF FF` comes
  `00 01`: the slot reads `FE FF`, `FF FF`, `00 01`, `01 01`.
- **The counter is the user's own**, taken from its slot as it connects and kept in memory: a slot overwritten
  from outside while its user is connected is written next with that user's own count plus one.
- **The exclusive holder writes slot 0 by the same rules.** Slot 1 is untouched. An exclusive open that finds
  slot 0 below `00 01` other than `00 00` and `01 00` writes its first one-page batch's page and no slot, and its
  next statement fails with **3001** *"Invalid argument."*; from `FF 00` it counts on to `00 01`.
- A session that only opens, reads and closes writes nothing.

### 8.2 The waiting batch

A statement on its own — ACE's implicit transaction — ends with its pages unwritten and their write locks held.
What it changed **waits to be written**, and ACE writes it as one batch (§8.1), on a thread of its own, and lets
the locks go:

- **when the wait is over**: about 510 ms after the statement returned, by default. An exclusive connection waits
  the same;
- or sooner, **as the connection's next statement on its own begins** — of any kind: an `UPDATE`, a `SELECT`, a
  `SELECT` of no table, one of a missing table that then fails, a reader opened, a design change, SQL's `BEGIN
  TRANSACTION` — before that statement takes its first lock, in a batch of its own;
- or at the connection's **`COMMIT`**, in the `COMMIT`'s own batch with the transaction's pages (one pair of slot
  writes), an empty transaction's `COMMIT` included; at its **`ROLLBACK`**, after the transaction's own locks have
  gone; and at its **close**, before its user bytes go.

It is **not** written by the OLE DB API's `BeginTransaction`, by a statement inside a transaction (the batch goes
out when its wait is over, the transaction still open), by a nested transaction's rollback, or by another
connection of the process, which has a wait of its own.

**The wait is an engine setting.**

| Setting | Effect |
| --- | --- |
| `FlushTransactionTimeout` (500 ms; session property `Jet OLEDB:Flush Transaction Timeout`) | the wait. Set to 1500, the batch goes out about 1511 ms after |
| `SharedAsyncDelay` (50 ms) | the wait when `FlushTransactionTimeout` is 0: about 60 ms after; set to 1000, about 1013 ms after |
| `ImplicitCommitSync` (`Jet OLEDB:Implicit Commit Sync`) on | nothing waits: the page and the slot are written inside the statement, before its table locks go |

**The wait starts again** each time a page joins what waits: an autocommit `UPDATE`, and a transaction's `INSERT`
whose early write (§8.3) joins it while it waits, go out as one batch about 500 ms after the `INSERT`. A statement
that adds no page — a transaction's `UPDATE`, whose pages are held to `COMMIT`, or an `INSERT` drawing from a
definition page that already waits — does not start it again. A lock that only waits to be let go (below) starts
it when nothing waits and never again.

**A transaction and a page that waits.**

- A transaction that changes a page which waits makes no lock call for it. When the wait is over the page is
  written **as the statement on its own left it**, without the transaction's change; its lock stays, the
  transaction's now, to `COMMIT` or `ROLLBACK`.
- A transaction's `UPDATE` of a row on a page the waiting batch is still to append locks that page though the file
  does not reach it yet. The batch then appends it, the lock held, and the `COMMIT` writes it again.

**What waits with it.**

- The long-value locks of a statement: the shared byte a read took on a chain's first page, an `UPDATE`'s or
  `DELETE`'s shared byte and upgrade on the old chain's. In a transaction too, where `COMMIT` and `ROLLBACK` let
  them go at once when they come first.
- The byte of the row an open reader has moved off or closed on.
- A foreign key's shared bytes of a statement on its own — an `UPDATE` that failed included (its pages go at once,
  the byte about 500 ms after), but not an `INSERT` that failed (at once).
- The early write of a transaction (§8.3).

The table bytes never wait: they go as the statement returns.

**A large statement on its own** does not wait to its end: an `UPDATE` or an `INSERT … SELECT` of many pages
writes several batches while it runs, each locked, written between its slot writes and let go, and only the last
about 500 ms after it returns. Inside a transaction nothing is written before `COMMIT`.

**Not every wait ends.** Some statements' batches are not written when their wait is over: they stay, locks held,
until the connection's next statement, `COMMIT` or close writes them, another user refused 3218 meanwhile. Only a
statement begun less than a second after the connection's last deferred write went out can stay — about half of
those do — and one begun a second or more after it does not. No call ACE makes differs before one that stays, and
it does not depend on another user's commit, on the poll, or on which thread writes. What decides it is not
known.

**A kill while a batch waits** has written nothing of it: the statement is lost, the file is not left suspect,
and later opens succeed.

**Lifetimes**

| Lock | When it is released |
| --- | --- |
| Statement on its own: page locks | with the waiting batch, after its slot write |
| Statement on its own: table bytes (regions 4 and 5) | as it returns |
| Long-value read byte | a statement's: about 500 ms after it, or at the connection's next statement — inside an explicit transaction too, not held to `COMMIT`. An open reader's or recordset's, on the row it has fetched: about 0.5 s after it moves to the next row or is closed (§6.5) |
| An `UPDATE`'s or `DELETE`'s lock on the old chain's first page | about 500 ms after the statement, on its own — an `UPDATE` refused a later page included — or inside an explicit transaction, where the data and usage-map pages it wrote are held to `COMMIT` |
| A query's table-read byte | when its reader is closed — not before, though every row has been fetched or none; inside a transaction too, not held to `COMMIT`, and with it the table-write byte of an `UPDATE` of the table made while the reader was open; at the `ROLLBACK` of a transaction the reader was opened inside (§6.1) |
| A foreign key's shared bytes | on its own, with the waiting batch — at once when an `INSERT` fails, about 500 ms after an `UPDATE` that fails. In an explicit transaction at the outer `COMMIT` or `ROLLBACK`, kept through a failed statement and a nested rollback. The parent's table-read byte goes at once, inside the statement, after each row's lookup (§6.4) |
| Explicit transaction | data and index page locks and the table bytes of the tables it writes are held until `COMMIT` or `ROLLBACK`; it is the data and index page locks that refuse another user's `INSERT` into the table meanwhile. An `INSERT`'s locks on the table's TDEF page and on page 1 go about 500 ms after the `INSERT`, with the early write (§8.3), and the TDEF page is locked again briefly at commit. A `DELETE`'s TDEF page is not held either: another user's `DELETE` beside it writes the page |
| Design change | on its own, every lock inside the statement; inside a transaction, to `COMMIT` or `ROLLBACK` (§7.4) |
| DAO recordsets | §10.2 |
| Idle | no locks are taken or refreshed |

### 8.3 The early write inside an explicit transaction

About 500 ms after an `INSERT` into an AutoNumber table inside an explicit transaction, while the transaction is
still open, ACE writes one batch:

- the table's TDEF page, carrying **only the AutoNumber counter** (`0x14`, the id drawn — a random AutoNumber's
  count too) and, for a table with a complex column, **the complex id** (`0x1C`). The row count (`0x10`) and the
  index entry counts are not written until `COMMIT`;
- page 1, when the statement reserved a run (its bits cleared) or grew the free map's record, and not otherwise;
- its slot, one higher (`00 00` around a two-page batch, §8.1).

It then lets the TDEF page and page 1 go. No data, index, long-value or usage-map page is written early, and no
page is appended.

- `INSERT`s about 2 s apart are written one batch each. Several back to back are written in one batch, carrying
  the counter as the last left it, about 500 ms after the first: an `INSERT` made while the definition page still
  waits takes no lock and does not start the wait again.
- A `COMMIT` that comes before the wait is over writes the definition page and page 1 in its own batch, and a
  `ROLLBACK` writes them at once.
- An `INSERT` that fails inside the transaction — a value too long for its column — writes the same about 500 ms
  after it: the TDEF page with the AutoNumber it drew, the page let go. One that names its AutoNumber value and
  fails at the primary key writes that value as the counter.
- A row that names its AutoNumber's value is written as one that draws it: the definition page early with the
  counter, let go, and locked again by the `COMMIT`; a `ROLLBACK` leaves the counter written.
- A transaction that only `UPDATE`s writes nothing early, one moving a key of a counting index too: its statement
  locks the data page and the index path, no definition page, and the `COMMIT` locks the definition page and
  writes it. An `INSERT` into a table with no AutoNumber, and a `DELETE` with no `WHERE`, lock theirs at `COMMIT`
  the same.
- A statement refused inside the transaction that is no `INSERT` into an AutoNumber table writes nothing early. A
  `DELETE` refused by a relationship at its first row and an `UPDATE` refused by a duplicate key let their pages
  go and leave nothing for the `COMMIT`. A `DELETE` refused at a later row leaves the counts it keeps (§8.5), which
  the `COMMIT` writes on the definition page.
- A `DELETE` writes no TDEF page early, nor holds it. A `DELETE` that reserved a run writes page 1 alone, about
  500 ms after it, and the pages it frees are given back at close ([page-05 §9.1](page-05-usage-maps.md)).
- A statement that raises the format version writes page 0 alone about 500 ms after it (§7.4), and lets page 0
  go. A `COMMIT` that comes before the wait is over writes page 0 in its own batch, first of its existing pages; a
  `ROLLBACK` that comes before it writes page 0 alone, at once. The raise stays either way: a `ROLLBACK`, and a
  statement that fails after raising it, leave the file at the raised version ([page-00](page-00-database.md)).

### 8.4 `COMMIT` and `ROLLBACK`

**`COMMIT`** writes one batch: the pages appended first, then the TDEF page's row count and index counts, the
data, index and usage-map pages, and the slot.

- It writes **every page the transaction changed**, a page a later statement put back as it was included.
- It locks each definition page it counts on and writes it as the file has it then: an AutoNumber another user
  drew meanwhile stays, and the transaction's row count change is **added** to the count the file then has,
  another user's `DELETE` beside the open transaction included.
- Another user holding the definition page of an AutoNumber table the transaction inserted into, its early write
  (§8.3) made, does not stop the `COMMIT`: the page is tried once, and the `COMMIT` goes on at once without it and
  succeeds, the rows there, the row and index counts left as the file has them.

**`ROLLBACK`** writes nothing and locks nothing.

- What is left of the run stays taken in page 1 until close.
- The pages the undone writes took are in no map until the session's next look gives them to the free map (§5.6):
  the next statement on its own, the next `COMMIT`, or the close.
- The file is left as it was but for the AutoNumbers drawn (the transaction's, and another user's meanwhile) and
  the slot (§7.1).
- A transaction that reserved a run and rolled back writes one batch inside the transaction — page 1 with the run
  reserved, about 500 ms after the statement that reserved it — none at the `ROLLBACK`, and one at close, page 1
  with the run given back. Every page ends as before the session, the slot two higher.

**Another user beside the open transaction** (after the early write):

- its `INSERT` into the same table is refused with 3218 after one round, having drawn the next AutoNumber, which
  its refused batch writes with the TDEF page and the run it reserved in page 1;
- its `DELETE` of a row elsewhere in the table is refused with 3218 too where the table has an index;
- on a table with no index, its `DELETE` of a row on a page the transaction has not written goes ahead, writing
  the TDEF page's row count, beside a transaction that has inserted a row or deleted one;
- its `UPDATE` of an unindexed column of a row on a page the transaction has not written goes ahead.

**Another connection in the same process** behaves as another process does:

- Two connections, each in a transaction, inserting into one AutoNumber table with a unique index, the second
  straight after the first: the second's `INSERT` draws the id after the first's and is refused with 3218 after
  the retries — one round, or a little more when the first's waiting batch falls inside them. The first commits;
  the second, rolled back or committed with nothing, draws the next id again. An autocommit `INSERT` beside the
  open transaction is refused the same.
- Two transactions updating different rows of one data page, moving keys in one index leaf, or updating one row:
  the second's `UPDATE` is refused with 3218 after one round, and goes ahead once the first has committed. Updating
  rows on different pages of a table, an unindexed column, both go ahead and both commit.
- A page a nested transaction wrote and rolled back is let go at that rollback — another connection's `UPDATE` of
  it goes ahead — while a page the outer transaction wrote stays held.
- Two transactions each creating a table: the second's `CREATE TABLE` is refused with 3218.
- Another connection's `DELETE` of a parent row whose child the open transaction inserted is refused with 3218
  after one round, by the child's shared byte on the parent's index page (§6.4).
- Two connections writing in turn with no transaction wait for each other's waiting batch and go ahead.
- While one connection waits out its retries, a `COMMIT` of the holding connection issued from another thread
  does not run: it returns only when the waiting statement has failed. The waiting statement does not go ahead on
  it.

### 8.5 A failed statement

A failed statement on its own moves the slot only by the batches it still writes:

| Statement | Batches | What they write |
| --- | --- | --- |
| `UPDATE` refused at its first row (a unique index) | none | — |
| Multi-row `UPDATE` refused at a later row — at a unique index, a `CHECK`, a text value too long | one, after the statement returned | **the rows before the refused one, updated**: their data page, the leaf of each index whose key they moved. With a large memo set: first the new long-value pages, then `00 00`, page 1, the table's usage-map page, the data and index pages |
| `INSERT` into an AutoNumber table refused at a unique index | two: one before the statement returned, one about 500 ms after | the TDEF page: the first with the AutoNumber drawn (`0x14`), the second adding an index count |
| `INSERT` into an AutoNumber table refused by a `CHECK` | one, before the statement returned | the TDEF page, the AutoNumber drawn (`0x14`) |
| `INSERT … SELECT` of several rows into an AutoNumber table, refused at a later row at a unique index, the rows before it on the table's data page | two, as the single-row `INSERT` | the TDEF page twice; no data or index page: none of its rows stays |
| The same, after it reserved a run | two | the first: the TDEF page, the AutoNumbers drawn. The second, about 500 ms after: `00 00`, page 1 (the run reserved), the TDEF page. None of the pages its rows took is written, and the file is no longer |
| Multi-row `DELETE` refused at a later row by a foreign key | one, after the statement returned | the TDEF page, locked once the statement's pages are let go: every row is still there, the row count (`0x10`) lower by the rows deleted before the refused one, and each index's counts lower by one more than that — the refused row's entries had gone before its children were looked for (rows 1 to 3 deleted, row 4 refused: the row count 5 to 2, the total and unique count of an index whose total counts 5 to 1). An index whose total reads 0 is left alone. A cascade's child table keeps its counts. The row count stops at 0 |
| `DELETE` refused at its first row | none | — |
| `INSERT … SELECT` into a table with no AutoNumber, refused at a later row at the primary key | one, after the statement returned | the TDEF page, locked once the statement's pages are let go: no row stays, the row count higher by the rows before the refused one, and each index's unique count higher by their new keys |
| The same, refused at its first row | none | — |

**A failed `UPDATE` is not undone.** Over OLE DB an `UPDATE` refused at one of its rows raises its error and
keeps every row it updated before that one: `UPDATE t SET amt = amt - 10` over rows 100 and 5 under `CHECK (amt >
0)` fails on the second row and leaves the first at 90. The batch above is those rows' commit; inside a transaction they are
written by its `COMMIT` and undone by its `ROLLBACK`. A failed `INSERT … SELECT` and a failed `DELETE` leave no
row changed. A failed statement's look for the pages its undone writes took is §5.6.

### 8.6 A page write the file refuses

Another program's byte-range lock on the page's bytes of the database itself refuses the write
(`ERROR_LOCK_VIOLATION`). ACE's error is **3046** *"Could not save; currently locked by another user."*,
whichever write it is.

**The waiting batch** of a statement on its own is tried once when its wait is over, and not again while the
connection idles, its 5-second ticks included. The page's lock stays held and no slot is written.

- Every statement on its own that follows — a `SELECT`, a `SELECT` of no table and an `UPDATE` alike — tries the
  page as it begins, once or twice, and fails with 3046 at once, taking no lock.
- The API's begin of a transaction tries nothing. A `COMMIT` and a `ROLLBACK` try it and fail with 3046, and after
  such a `ROLLBACK` the transaction is over: the statements that follow run on their own.
- A statement inside a transaction fails with 3046 without trying when it is the first thing after the timer's
  attempt, and goes ahead when two statements had failed before the transaction began.
- Once the file takes the write, the next statement on its own writes the page and its slot first and goes ahead,
  nothing lost.
- The byte that grows the file, refused in place of a page, is the same.
- A page that joins what waits starts the wait again, and the timer then writes the refused page and the new one
  in one batch.

**Another connection of the process** is told nothing and goes on: statements that do not read the page run while
it stands refused. A statement of its that reads the page meets the refusal itself — the file refuses the read as
it refuses the write — and fails with 3046 at once, taking no page lock. Once the range is let go it reads the
page as the file has it, the first connection's change not in it, and its `UPDATE` of a row on the page waits out
the page lock's round and fails with 3218, for as long as the first connection idles: that connection's attempt
is not made again on another's account.

**The commit slot refused** does not stop the batch. A batch of one page has written its page and is refused its
closing slot write; a batch of several pages is refused its `00 00`, writes its pages and makes no closing write.
The pages stay written and are not written again, the slot keeps the value it had, and the batch is over: the
next statement fails with 3046 without trying anything and lets the pages' locks go, and the one after it goes
ahead. The user's next batch writes the slot two higher than the last value written after a refused closing
write, one higher after a refused `00 00`. A close in place of that next statement lets the locks go and reports
nothing.

**A `COMMIT`** that meets a refused page — its own, or one that waited — has written its slot `00 00` and the
pages before it by then, and stops: the pages stay written, the slot stays `00 00`, its locks stay held and the
transaction stays open. A second `COMMIT`, the file taking the write, writes the whole batch again and ends it
with the slot.

**The close** tries what waits as it begins.

- In a session that made only that statement: twice, and then it closes the database, lets the user's bytes go,
  closes the lock file and deletes it, the file as it was before the statement.
- In a session that has a close batch of its own (§7.5): once, then it writes that batch with the waiting page in
  it — refused again, the batch's pages before it written and its slot left at `00 00`.
- The close of a connection with a transaction open tries a third time, first, as the transaction is rolled back.

Each way it reports nothing, and the statement is lost.

### 8.7 A slot below `00 01`

A slot below `00 01` is not a count: `00 00` says its user is inside a multi-page batch, `01 00` that a corrupted
page was met ([page-00 §2.2](page-00-database.md#22-the-user-commit-byte-table-0xe00-0xfff)). A connecting user
passes over such numbers when it takes its own (§5.2), and, once it has written its record and before the
connection-control check, goes through the slots from slot 0 up:

- a slot at `01 00` — any slot — refuses the open at once with **3343** *"Unrecognized database format
  '\<path\>'."*;
- for a slot at `00 00` it tries, fail-immediately, the group-0 byte of that number (`0x10000000 + n`; slot 0:
  byte 0). **Refused** — that user is connected, and writing — it goes on with the next slot and the open
  succeeds; its statements read and write as usual. **Granted**, it reads page 0 again and lets the byte go, and
  does the same once more; the slot still `00 00`, the open is refused with 3343. The first such slot decides; no
  later one is tried.

A refused open lets go of its own bytes and closes the lock file, which it leaves there. So a user killed between
the leading and the closing slot write of a batch leaves a file no shared open, read-only included, will open. An
exclusive open, with no lock file to ask, is refused with 3343 by any slot at `00 00` or `01 00`.

A user already connected does nothing about a slot that turns `00 00`: its poll takes it as any changed slot (§9)
and takes no lock, and no statement waits or fails for it. As it closes, the user reads page 0 and tries the
group-0 byte of each slot at `00 00` once, reading page 0 again and letting the byte go when it is granted.
Nothing is written and nothing follows from it.

### 8.8 `FlushFileBuffers`

A connection ticks every 5 seconds from its open (a shared user's poll is on the same tick; an exclusive holder
ticks too). A tick that finds pages written since the last flush, the last batch at least 2 seconds old, calls
`FlushFileBuffers` on the database file; a tick sooner after the last batch leaves it to the next one. A
statement that only reads between the batch and the tick changes nothing. Nothing else flushes: not a statement,
not a `COMMIT`, not the close. A session closed before such a tick never flushes.

### 8.9 The order locks are let go in

A lock held past the statement that took it is let go with the batch it waits for (§8.2), or by the `COMMIT` or
`ROLLBACK` that ends its transaction. The order follows from where each lock stands among its statement's.

**A page lock's place** is where its page is first changed, not where it is locked; a page locked and never
changed keeps the place of its lock. A long-value page a new value is tried on and has no room for has its
place there, whatever changes it later: the page of a row's old value, tried for the new one and then freed of
the old, stands ahead of the pages the row changed in between. A row's pages are changed in this order:

| Statement | Order its pages are changed in |
| --- | --- |
| `INSERT` | the column's usage-map page for a long value that takes a new single page, the table's usage-map page for a new data page, the data page, each index, the column's usage-map page for a chained long value |
| `UPDATE` | the page a new single-page long value goes on, and the column's usage-map page when that page is a new one; the data page — a relocated row's pointer page before the page it was moved to; each index; the column's usage-map page for a chained value written or given back; the page the old single-page value leaves, and then the column's usage-map page, locked though it is left as it was |
| `DELETE` | the data page — a relocated row's pointer page before the page it was moved to — the table's usage-map page, each index, the column's usage-map page |

**Levels.** A level's locks are let go the newest place first. A level that ends inside another hands its locks to
it one at a time from the newest, so they lie there the other way round:

| Level | Ends |
| --- | --- |
| A row an `INSERT` adds — a catalog table's row as any other | as the row is written |
| A catalog row a design change rewrites | as the row is written; its pages stay among the statement's |
| A row an `UPDATE` rewrites, with the rows a cascade of it writes; the rows of a joined row together | as the statement comes to its next row, or ends |
| The rows of an `UPDATE`, together | as the statement ends |
| A statement inside a transaction | as the statement ends |
| What a commit itself locks — the definition pages it counts on, page 1 for its look | with the commit |

A `DELETE`'s rows are no level. So a statement on its own lets its page locks go: an `INSERT`'s rows the newest
first and each row's pages the oldest first; an `UPDATE`'s rows the oldest first and each row's pages the newest
first; a `DELETE`'s pages the newest first. A `COMMIT` lets go first of what it locked itself, then of its
statements' pages, the newest statement first — an `INSERT`'s pages the newest first; an `UPDATE`'s rows the
newest first and each row's pages the oldest first; a `DELETE`'s pages the oldest first.

**Locks let go early.** A statement on its own is done with some locks before it ends. They wait for its batch
all the same, and are let go first, in the order the statement was done with them:

| Lock | Done with |
| --- | --- |
| The definition page of a table with an AutoNumber | as the AutoNumber is drawn |
| Page 1, locked to take pages — the free-pages map's page; the released-pages map's, where it is another page, keeps its place | as the pages are taken |
| The exclusive lock on a chained long value's first page, then the shared byte under it | as the chain is given back |

**A page a statement takes new** is written with no lock (§6.2) and has its place all the same. An `UPDATE` on
its own lets it go with the row that took it, and locks it when a later row comes to it again — to put a row or
a long value on it, or to try one — where it then lies among the locks let go. A page no later row comes to is
never locked; nor is any inside a transaction, or one an `INSERT` takes.

**Definition pages counted on.** A statement on its own locks the definition pages of the tables a cascade
reached as it ends, the table reached last first, among its own page locks and before it closes its child
tables; its own table's after they are closed, with the commit. A `COMMIT` locks them one statement at a time,
the statement that first opened its tables last going first: the tables a cascade of it reached, in the order it
reached them, and then its own — a table with an AutoNumber in its turn among them, whose definition page was
written early (§8.3) and is locked again.

An `UPDATE`'s row goes among them as the row ends, so its pages follow the locks its row let go early and precede
the next row's. After them come the page locks, as above, then the referenced keys' bytes (§6.4), and last what
the commit locked. A design change, written inside the statement, lets go right after its batch: page 1 first,
then the shared byte of a long value it read, then its pages. Page 0, locked by a statement that raises the
format version, has its place with the commit, after the definition pages: it is changed there.

**Tables.** A table is closed its read byte first, then its write byte.

| When | Order |
| --- | --- |
| A statement on its own returns | the newest opened first |
| An `UPDATE` through a join, on its own | in its plan's order: the table it scans first, then each table it looks up through an index, in the order it joins them — whatever order the `FROM` and the `SET` name them in (`P ⋈ C` and `C ⋈ P`, C scanned and P looked up by its primary key: C, P; `(P ⋈ C) ⋈ W`, P scanned: P, C, W) |
| An `INSERT … SELECT` on its own | the tables it read its rows from, in the order opened, then those its subqueries read — all before it locks its target's definition page to count; the target after its batch is left waiting |
| A `DELETE` on its own of a row that is a relationship's parent | the child tables, the newest first, before it locks its own definition page to count; a child table a cascade wrote is counted before they close |
| An `UPDATE` on its own that changes a referenced key | the child tables are opened and closed for each row |
| `COMMIT` | after its pages and the referenced keys' bytes, those the newest first: from the highest of the session's table handles down. A table takes the lowest free handle as it is opened. A statement that opens its table twice (§6.1) leaves the first handle free once the second is taken. Of the child tables a statement opens for a row's relationships, the last two keep the two lowest free handles, in the order opened, and each one before them moves to the next handle up as the one after next is opened. So a statement that opens its table T twice and then child tables c1 to c6 closes c4, c3, c2, c1, c6, T, c5; with one child table, T and then c1; and a later statement's tables close before an earlier one's |
| `ROLLBACK` | before its pages |

A statement's subquery tables are opened before the tables its `FROM` names, and stay open to its end.

**A statement that fails on its own** lets its pages go at once, the newest first — but for the definition page
whose AutoNumber it drew or named, which is written first (§8.5) and let go as that batch ends — then, an
`INSERT`'s, the referenced keys' bytes; it then locks the definition page of the counts it keeps, that of an
AutoNumber again, and closes its tables. That definition page is let go with its batch, about 500 ms later, and
so are an `UPDATE`'s referenced keys' bytes. A `DELETE` refused at its first row locks no definition page.

**A statement that fails inside a transaction** lets its pages go at once, the newest first, and locks no
definition page: the page of the counts it keeps is locked by the `COMMIT`, ahead of the pages the `COMMIT`
counts on besides.

**The close** lets the pages of its own batch go in the order it locked them, page 1 first when it locked it
under its look (§5.7).

## 9. Seeing other users' commits

### 9.1 The poll

Each connection — in one process or several — keeps a cache of pages of its own, and a statement reads a page it
has cached from there, whatever the file holds. A shared user reads the whole 512-byte commit table at `0xE00` on
its **poll**, and not at the start of a statement: no statement reads it. An idle user takes and refreshes no
lock.

- **Period.** The engine setting `PageTimeout`, 5 s (`Jet OLEDB:Page Timeout` on an OLE DB session, `dbPageTimeout`
  through DAO's `SetOption`), counted from the user's own connect. A period set on a session after it connected
  leaves its first poll at 5 s and governs those after it.
- **What it compares.** Every slot but the user's own with what it last read there.
- **A slot that moved** — another user's batch, or bytes written into any slot from outside, slot 0 and a number
  nobody holds included — **drops the whole cache**: the next statement reads the catalog pages again (MSysObjects'
  data pages and index pages) and every page it uses.
- **The user's own slot does not count**: its own batches drop nothing, and neither does its slot overwritten from
  outside.
- **No slot moved**: nothing changes, and the next statement reads the TDEF page alone.
- A page the user holds locked for its open transaction stays as it has it.
- DAO's `DBEngine.Idle dbRefreshCache` makes the read at once, with the same consequence. A plain `Idle` reads
  nothing.

A connection therefore reads another connection's commit — in the same process too — up to 5 s after it, an
autocommit `INSERT`'s as an explicit `COMMIT`'s.

### 9.2 Between another user's commit and the poll

A statement reads the table's TDEF page from the file — every statement reads it again under its table-read byte,
whatever the slots say — and, of every other page, only those it has not cached. So its view can be part old and
part new:

- a table it has read comes back as it was; a table it has not read comes back as the other user left it;
- a seek through a cached index page to one not cached reads the new page: with a cached root over leaves another
  user emptied, a row deleted meanwhile is not found, and a count over the index can come back as neither the old
  nor the new number;
- **a table created meanwhile** is not found: a `SELECT` fails with **3078**, an `INSERT` with **3192** *"Could
  not find output table '\<name\>'."*, both with no file I/O. A `CREATE TABLE` of the same name reads the catalog's
  index under its lock and fails with **3010** *"Table '\<name\>' already exists."*;
- **a table dropped meanwhile**: every statement on it reads its TDEF page under the read byte and fails with
  **3011** *"… could not find the object '\<name\>'. …"* (3078 once the connection has read the catalog again under
  a lock of its own);
- **a column added meanwhile** is there on the next statement — `SELECT *` returns it — and an `INSERT` with the
  old number of values fails with **3346**;
- **a table the connection has read, which another user then gives a real index** — a `CREATE INDEX`, or a
  relationship on its child table — fails every `SELECT`, `UPDATE` and `DELETE` with **3159** *"Not a valid
  bookmark."* until the poll, whichever way the statement reads the table. An `INSERT` goes ahead, writes the new
  index's entry with the others and is held to the new relationship. Not refused: a table the connection had not
  read, a relationship's parent (which gains no real index), a table that lost an index or gained a column. The
  connection's own `CREATE TABLE` leaves the table refused; its own `CREATE INDEX` on that table ends the refusal;
- **after an index dropped meanwhile**, a seek through its cached pages still answers, and writes maintain the
  indexes that are left.

### 9.3 Writing on a cache that is behind

ACE runs no statement again and compares no page with what it had: **a page is read from the file when its lock
is taken** — an exclusive page lock's and the shared byte's alike — the page read replaces the cached one, and the
statement goes on from it, row by row. For a row an `UPDATE` or a `DELETE` found through its cache:

| The row, in the page as read under the lock | `UPDATE` | `DELETE` |
| --- | --- | --- |
| as another user changed it, still matching the `WHERE` | the `SET` is evaluated on the row as read (`SET A = A + 5` over another user's 21 gives 26; `SET N = N & '!'` over another user's `'bbb'` gives `'bbb!'`), and the index entries move from the key as read | deleted |
| changed so that the `WHERE` no longer matches (the column changed, or the key the seek used) | passed over: the page let go at once, nothing written, 0 records. A later row on the page that still matches locks it again; a page the statement has already written a row of stays held, to the batch that writes it | deleted all the same, 1 record: a `DELETE` does not ask again |
| deleted by another user | **3197**; the page let go | no error: the statement reports the row deleted (1 record) and writes nothing |
| deleted, the data page already read again by an earlier statement and the index page still the cached one | **3197**, with no page lock taken | **3167** *"Record is deleted."* |

**A lock refused.** A page another user holds against a statement's write lock (3218 after the retries) is read
from the file by the refused connection from then on, before its poll: a change the holder had committed to the
page before it took the lock is in the connection's next `SELECT`, and the holder's uncommitted change is not.

**Rows reached through a cached index.** With the data page read again and the index pages still the cached
ones, a statement that reaches a row another user deleted through its index entry fails: a `SELECT` and a
`DELETE` with 3167, an `UPDATE` with 3197, or with 3167 when its `WHERE` has a further condition that needs the
row.

- *Statements that go through the index:* an equality, a range or a `BETWEEN`, an `IN` list and an `OR` of
  equalities on an indexed column, of a primary key, a unique index or a plain one; an `UPDATE` with no `WHERE` on
  a table that has any index.
- *Statements that read the data pages and meet no such row:* a condition on a column with no index, a `SELECT` or
  `DELETE` with no `WHERE`, and an `ORDER BY`.
- *Statements answered from the index alone:* a `COUNT(*)` with no `WHERE`, or with conditions on one indexed
  column only, and a `COUNT` of the primary key's column. The count is that of the cached index, the deleted rows
  included, with no error.

A row another user's commit made match, which the cache does not show, is not found (0 records, no lock). The
same holds for a statement that waited out its retries on a page another user's transaction held: granted the
lock after that user's `COMMIT`, it reads the page and evaluates on the row as committed.

**`INSERT` and unique keys.** An `INSERT` reads the data page, every index page on its way down and the TDEF page
under their locks: a key another user inserted meanwhile is a duplicate (3022), a key another user deleted can be
inserted, the AutoNumber follows the other user's, and the index created meanwhile is written. An `UPDATE` of a
unique key is the same. A child row's check finds its parent deleted meanwhile (3201).

**A page another user emptied and gave back** is no place for a row, though the cached free-pages map offers it.

- An `INSERT` locks the page, finds it released ([page-09](page-09-released-data.md)) as read under the lock,
  leaves it unwritten, its lock held to the batch, and puts the row on a page it appends. A Memo value bound for a
  shared long-value page does the same.
- An `INSERT` whose row does not fit an earlier page of the map clears that page's bit, reading the map under its
  lock, and goes on from the map as read: the released page is not in it and is not locked.
- A row a cached index leads to on such a page is a deleted row, as in the table above, and a scan whose cached
  map still names the page finds no row there.

**A row whose pages are of two times.** A row can name a Memo, or the page it was moved to, that is not where the
cached pages say. For a `SELECT`, an `UPDATE` and a `DELETE`, in a transaction and out of one, ACE goes through
these steps:

1. *A Memo missing from its cached single long-value page:* the shared byte on that page, the page read from the
   file under it, and the Memo looked for again. That page alone is refreshed. Another user holding the page
   exclusively is waited for one round; a row being fetched is then read from the file with no lock, and a Memo a
   `WHERE` or a `SET` reads fails with **3624**.
2. *Still missing, or a moved row missing from the page it was moved to:* the row itself is old. The whole cache is
   dropped there and then, inside the statement, the commit slots not read; the row's page is read from the file
   with no lock and the statement goes on from it. The next statement reads the catalog again. A moved row comes
   back whole; of a row with a Memo only the Memo is replaced, beside the columns already read of the old row.
3. *The row gone from its page:* the page is read ten times, and the statement fails with **3167**.

A chained Memo reached from an old row whose chain another user has since replaced comes back as it was, whole:
nothing frees its pages for use while a second user is connected (§5.6), and the slot of a deleted Memo is not
used again.

**A connection's own row can be missing from its scans.** An `INSERT` can put its row on a page another user has
added to the table since the poll: where the table's free-pages map is in reference form its bitmap page is read
again under its lock and leads to the page, while the owned-pages map, inline on a page of its own, stays the
cached one. A scan and a `COUNT(*)` that reads the data pages then leave the row out until the poll, though an
index finds it.

**A parent's look for its children reads the cache.** A `DELETE` of a parent row, and an `UPDATE` of its
referenced key, open the child table for writing and read its definition page, and look for the children with no
page lock (§6.4), in the child's index as cached. A child row another user committed since the poll is not found:
the parent row is deleted, or re-keyed, and the child is left referencing no parent, between two processes and
between two connections of one.

**An `UPDATE` of a table another user emptied.** A `DELETE` with no `WHERE` leaves the data page's bytes as they
were. An `UPDATE` of every row of such a table from a cache that is behind locks, reads and writes that page and
reports its rows updated, on a page the table no longer owns.

In each of these the file's structure stays whole: every index holds one entry for each row of its table. Nothing
another user freed is taken again while a second user is connected (§5.6), so no page read from a cache that is
behind has become another table's.

## 10. DAO

### 10.1 One user per process

Every DAO `Database` a process opens on the file — a second in the same workspace, one in a second workspace,
one through a second `DBEngine` object, which is the same engine object — belongs to **one** Jet user: one record
in the lock file, one registration at the first `OpenDatabase`, and no lock-file call for the later opens.

- **Registration.** It registers as a connection that does not ask for row-level locking (§5.2).
  - Alone on the file, it tries `0x10000100`, length 255 (the whole of group 1), lets it go, takes its group-0
    byte and writes its record. It holds **no group-1 byte**.
  - Beside an OLE DB user in row-level mode it is refused the whole of group 1 and takes both bytes of its number.
  - An OLE DB connection opened beside a DAO user alone is refused the whole of group 0, granted the whole of
    group 1, and takes its group-0 byte alone, as does a third.
  - The security name in its record is `admin`, in lower case.
  - Either way it makes the connection-control check (§5.4).
- **Close.** It lets go of the group-0 byte and nothing else: no page-1 lock, no probe of the other users' bytes.
- **Workspaces.** A second database opened in the same workspace shares the first's transaction: its `UPDATE` of
  a row the open transaction changed goes ahead, taking no lock. Between workspaces ACE arbitrates in memory, with
  no lock-file call and no retry: an `UPDATE` of a row another workspace's transaction, or its pessimistic
  recordset edit, holds is refused at once with **3188**. The workspaces being one user, they hold one byte of a
  table's region-4 and region-5 windows between them: a statement of the second workspace refused 3188 lets go of
  the table bytes the first workspace's open transaction held on the table, and the next statement of that
  transaction's workspace takes them again.

### 10.2 Recordsets

A recordset opens its table **once**.

- A read-only table-type recordset, a snapshot and a forward-only recordset take the table's region-4 byte at
  `OpenRecordset` and hold it to `Close`.
- An updatable table-type recordset and a dynaset take the table's locks for writing at the open — the read byte,
  then the region-6 exclusive, the region-5 byte, the region-6 lock released — and hold the region-4 and region-5
  bytes until they are closed. Their `Close` locks the table's definition page for the counts of the rows they
  added or removed, lets the region-4 and region-5 bytes go, and writes and lets go of the definition page with the
  waiting batch (§8.2).

**Edits in page-level mode.**

- A pessimistic `Edit` (`LockEdits` true, the default) takes the exclusive page write lock on the row's data page
  at the `Edit`, reading the page, and holds it until `Update` has written the page and the slot, letting it go
  with the waiting batch.
- An optimistic `Edit` takes nothing. Its `Update` takes the page's exclusive lock, reads the page, and — the page
  having changed since the `Edit` — fails with **3197** and lets the lock go.
- `AddNew` takes nothing. Its `Update` locks the data page the row goes on and its index pages, and no definition
  page. `Delete` locks the row's data page and its index pages.
- A Memo field's **assignment** inside an `Edit` — not the `Update` — takes the user's shared byte on the old
  chain's first page and then the upgrade (§3), and page 1 for the new chain's run. The `Update` locks the column's
  usage-map page. All go with the waiting batch after the `Update`, and inside a workspace transaction the chain's
  lock still goes about 500 ms after the `Update`, not at `CommitTrans`.
- Inside a workspace transaction (`BeginTrans`) the pages an `Update` or `Delete` locks are held to `CommitTrans`,
  which locks the definition page, writes, and lets go of the pages and then the table's region-4 and region-5
  bytes. A recordset's `Close` inside the transaction, after it wrote, lets go of nothing.
- **`Rollback` closes every recordset opened inside the transaction it rolls back**, read-only and updatable
  alike: their table bytes go at the rollback, and their next move fails with **3420** *"Object invalid or no
  longer set."* A recordset opened before `BeginTrans` is left open, moves on and keeps its byte to its `Close`.

**Edits in row-level mode** (§5.1).

- An `Edit` or `Update` of a row locks **one byte** of the data page's region-2 window: **the row's index on its
  page plus one** — the row at index 1 of page 394 is `0x20031402`, at index 0 `0x20031401`. It is taken
  pessimistically at the `Edit` and held to the `Update`, or optimistically at the
  `Update` and let go with the waiting batch.
- The `Update` writes **the row's bytes alone**, not the page, then its slot once.
- `Delete` takes the row's byte and each index page exclusively, and writes the row's two-byte offset entry and
  the index pages.
- `AddNew`'s `Update` locks the data page and the index pages **exclusively**, whole, as in page-level mode, and
  lets them go at once.
- The table locks are those of page-level mode, and no group-1 call is made for an edit.
- A row's byte is refused by another user's exclusive lock on the page (3218 after one round), and refuses one:
  another connection's SQL `UPDATE` of a different row of the page, which locks the whole page, fails with 3218
  while a recordset's `Edit` holds a row of it.

This is measured for rows at indexes 0 to 5.

**Long-value reads.** A Memo field's read takes the chain's shared byte (§6.5), held while the recordset stays on
the row and let go after `MoveNext` or `Close`, with the waiting batch. A snapshot, a forward-only and an
updatable table-type recordset take the first row's at `OpenRecordset`; a read-only table-type recordset takes
none until a field is read. Refused, the recordset moves to the row at once and reads its other fields; each read
of the field fails with 3624 after one round, every time it is read; the row's other long value reads; `MoveNext`
and the next row's field read as usual.

**The waiting batch.** A recordset's `Update` or `Delete` with no workspace transaction waits as a statement on
its own does (§8.2). A `MoveNext` or a field read does not write it. A second recordset's `Update` joins it — one
batch, the wait started again — and so do `AddNew`/`Update` in a row. `OpenRecordset` and `Database.Execute`
write it first, as a statement on its own does. `CommitTrans` writes it in its batch.

### 10.3 Errors

Each refusal is one round.

| Situation | Error |
| --- | --- |
| `OpenRecordset` beside another user's design lock (the region-4 window) | **3008** naming the table, after one round, where a SQL `SELECT`, which opens the table twice, makes two |
| An updatable table-type recordset's open beside another user's region-6 window | **3009** *"You tried to lock table '\<name\>' while opening it, but the table cannot be locked because it is currently in use. Wait a moment, and then try the operation again."* |
| The same beside its region-5 window | **3008** |
| A dynaset refused region 6 or 5 | no error: it opens read-only after the round. A read-only recordset meets neither; another user's region-5 byte refuses nothing |
| A pessimistic `Edit`, an optimistic `Update` or a `Delete` of a row whose data page another user holds | **3218** |
| An `AddNew`'s `Update` whose data page another user holds | no error: it tries the page once and puts the row on another page (§6.2) |
| A Memo field's assignment beside another user's shared byte on the chain's first page | **3202**, and the `Edit` is over |
| A Memo field's assignment beside another user's exclusive lock on the chain's first page | **3624**, and the `Edit` is over |
| A move of a recordset opened inside a workspace transaction since rolled back | **3420**, at once |
| An `UPDATE` of a row another workspace of the same process holds | **3188** *"Could not update; currently locked by another session on this machine."*, at once: no lock-file call, no retry |
| An optimistic `Update` of a row whose page changed since its `Edit` | **3197**, at once |
| `TableDef.Fields.Append` with the table's definition page held | **3218** after about 10.9 s (§7.4) |

## 11. LibRed

### 11.1 Scope

On **Windows**, every shared or read-only open — every connection, two in one process included — is a Jet user of
its own (one per `PageChannel`, each with its own lock-file handle and its own `PageCache`) and does what §1–§9
describe, except where §11.3 says otherwise. Locking lives in `LibRed.Core` alone; the Engine, ADO and EF layers
hold none of it.

- **An exclusive open** takes part as ACE's does: share mode None, no lock file, no range lock, slot 0.
- **Off Windows** LibRed uses no lock file and takes no lock: it is a single-writer engine there, and two
  processes writing one file corrupt it.
- **Connections that are no Jet user** — off Windows, or a file opened with no lock file — share one page cache
  for each file, see each other's commits at once, write each commit as it is made (no waiting batch), and are kept
  apart by the commit-time comparison of each page with the image it was derived from: a stale writer fails its
  commit with a write-conflict error. A reference a transaction relied on is recorded (`PageChannel.DependOn`) and
  checked again at commit.
- **A connection's own design change of a table it has in use** is refused with 3211 on every open, exclusive and
  off Windows included, from the same record of what its statements, transaction and results hold.

| Concern | Where |
| --- | --- |
| Lock offsets and shapes | `JetLockLayout` (the one copy of the layout; `UserRecord`, `UpgradeRanges`) |
| The OS range-lock primitive | `JetLockFile` |
| Registration, user locks, connection control, the probe | `JetUserRegistration` (`Connect`, `TakeUserNumber`, `PassConnectionControl`, `SetConnectionControl`, `TryLockOthers`, `Lock`, `RefusedOpen`) |
| Opening the database by how the lock file answered | `PageChannel.Open` |
| Which owner holds each lock | `LockLedger` (`Take`, `Move`, `MoveAll`, `Release`, `ReleaseAll`): the owners are the statement, the transaction, each of its frames, the rows a statement considers, the waiting batch, a result and its row, and a lock held across one call |
| What a connection's table, key and long-value locks are taken for, and a result's | `ConnectionLocks` (`LockPage`, `LockTable`, `ReadLongValue`, `KeepForRow`, `StatementBegins`, `TransactionEnded`, `RolledBack`, `ResultReading`), `TableUse`, `JetLockPurpose` |
| The running statement | `StatementScope` |
| Page locks and reads under them | `PageChannel.LockForUpdate`, `LockOnTheWay`, `LockForRow`, `LetGoUnwritten`, `ReadUnderLock`, `LockThenRead`, `LockAtCommit`; the transaction's pages, `TransactionState` |
| Batches, slots, the waiting batch | `BatchPublisher.PublishBatch` (every batch and its slot writes), `PublishLater`, `WriteWaiting`, `UnlockLater`; `PageChannel.PublishAheadOfCommit` |
| The poll | `PageCache.Poll`, `BatchPublisher` (the tick), `PageChannel.Poll` |
| Counters | `TdefCounters`, `PageChannel.CountAtStatementEnd`, `WriteCounts`, `KeepCountsOfFailure`, `RestoreKeptCounters` |
| The look at the global maps | `PageAllocator.Look`, `ReturnReleasedPages`, `RollBackTo`; `PageChannel.WhileAlone`, `LookBeforeStatement`, `LookAtCommit` |
| MSysObjects' definition page rewrite | `CatalogRewrite` (`RowAddedOrRemoved`, `UpdateThroughJoin`, `TableLocked`, `Close`) |
| ACE's engine settings | `JetEngineSettings` (`LockRetry`, `LockDelay`, `FlushTransactionTimeout`, `SharedAsyncDelay`, `PageTimeout`, …) |
| The in-process seam | `ILockManager` / `MonitorLockManager` |

### 11.2 What it does

**Lock file and registration (§2, §5).**

- The same record (`GetComputerNameA`'s bytes, and `Admin`) and the same opens, with `FILE_FLAG_RANDOM_ACCESS` but
  not `FILE_FLAG_OPEN_NO_RECALL`, which .NET's file API does not pass.
- Access denied makes a writable shared open a read-only open registered as no user. A sharing violation, or the
  file gone at its second open, makes it an exclusive open — and, the database being open elsewhere, a read-only
  one; a read-only open is refused with ACE's 3050. Any other failure of the lock file refuses the open with the
  operating system's exception.
- A connecting user's two opens of the lock file and a closing user's delete are made one at a time in the
  process.
- LibRed has no DAO surface and no locking-mode setting. A connection opened for writing registers as ACE's
  default OLE DB connection does, asking for row-level locking, and a read-only one as `Mode=Read` does, not
  asking — so beside a DAO or read-only user a writable connection holds its group-0 byte alone.
- It keeps the byte it got of a number it did not take, walks the numbers for 1.5 s when all are taken (3239),
  passes over the numbers whose slot is below `00 01`, and makes the slot check of §8.7 (refusing with ACE's 3343
  text as an `InvalidDataException`) and the connection-control check call for call.
- Every refused open is an `IOException` with ACE's text, its group-1 and group-0 bytes released first, the lock
  file closed and its delete tried.
- Connection control is `JetDatabase.BarsNewConnections` — true for ACE's 1, false for 2 — set by the setter's one
  round, counted, let go at close before the user bytes. An open that is no Jet user takes the value and holds
  nothing. A process's connections make the check one at a time.

**The probe, the look and the close (§5.5–§5.7).** The same calls:

- a look as a statement on its own begins (asked twice when refused), as one that gave pages back ends, at a
  `COMMIT`, as a statement on its own fails (once for each table it has open), and at close with the close's
  calls;
- a `ROLLBACK` locks and writes nothing;
- a connection that is no Jet user takes no probe and counts as alone;
- deregistration makes no probe;
- an idle close decides from page 1 as it has it cached, which another user's close changes only through its
  poll.

**Table locks (§6.1).** Every table a statement opens for its rows — not the catalog tables LibRed reads for
itself — takes its read byte once, with one round of retries: LibRed opens a table once where ACE opens the
table a `SELECT`, `UPDATE` or `DELETE` reads twice (§11.3).
Every table it writes (an `UPDATE`'s and a `DELETE`'s target before a row is read) takes the write locks too,
held as ACE holds them. The table's TDEF page is read from the file under each newly taken table lock, so the
table a statement opens is the one that page then says it is (`JetDatabase.OpenTable`): a column another user
added is there, and a table another user dropped, which the catalog still names until the poll, is refused with
3011.

- **A query's read bytes belong to its result** (`JetDatabase.HandBackResult`, reported by the engine's
  `ResultSet.HandedBack`) until the enumeration reading its rows is disposed — an ADO reader's close — through the
  connection's later statements. Rows enumerated more than once are held until the last enumeration is disposed
  (`OpenResult.BeginReading`). When a transaction that wrote the result's table ends, the table-write byte stays
  with the result. A rollback closes the results handed back inside the transaction it rolls back.
  `ExecuteNonQuery` of a query keeps none, and closing the database lets every one go.
- **The Core API outside a statement is DAO's recordset.**
  - A read, an index seek or a scan, in a transaction or not, and a query's rows read again after their result let
    go, is a read-only recordset opened for that read and closed as it ends: the region-4 byte from its first row
    to its end or disposal (`Table.LockForRead`), refused with 3008 after one round.
  - A rollback closes an enumeration begun inside the transaction (its next row fails with 3420) and leaves one
    begun before it open.
  - A row written through it (`Table.Insert`, `Update`, `Delete` on a table opened by `JetDatabase.OpenTable`) is
    an updatable table-type recordset opened for the write — the table's write locks, held for the write or to the
    end of the caller's transaction; refused, 3008, 3009, 3008 naming the table (`TableUse.Write`) — and waits to
    be written as a recordset's `Update` does.
  - `JetDatabase.BeginInsert`, `Table.BeginUpdate` and `Table.BeginDelete` are not recordset calls: they are the
    opens of an `INSERT`, `UPDATE` and `DELETE` statement.
  - A read made while a result whose reading has begun holds the table's byte is covered by that result
    (`ConnectionLocks.ResultReading`).
- **Design changes** take region 4 exclusively in one call, as ACE's. A calculated column added to a table with
  rows is validated against the catalog's definition and its rows computed under the design lock. A table the
  transaction holds the design lock of takes no further table lock (`ConnectionLocks.LockTable`). A design change
  made through the Core API outside every statement and transaction makes the own-use check and takes no design
  lock: it runs in no transaction that could own one.
- **A read-only user** opens the target of an `UPDATE`, `DELETE` and `INSERT` and is refused then, as ACE's
  (`Table.BeginUpdate`, `Table.BeginDelete`, `JetDatabase.BeginInsert`).
- Within one connection the lock table counts its holders — its statement, its transaction, a result being read —
  and takes one OS lock per window.

**Page locks (§6.2).** A registered user that is not read-only locks every existing page it writes; none on a
page the global map has just given it.

- **It locks a page before it reads the bytes it changes**, and reads it from the file as the lock is newly taken
  (`PageChannel.ReadUnderLock`), whatever it had cached. Where ACE takes no lock on a page it leaves as it is, it
  looks first and then locks and reads again before changing it.
- A row an `UPDATE` or `DELETE` read before its page was locked is read again under the lock when the page differs
  (`Table.LockRow`), and the engine evaluates the `WHERE` and `SET` on it, as §9.3. No statement is run again.
- For a relocated row the page it was moved to is locked too, after the pointer's page, before anything of the row
  is read, and read under that lock (`DataPage.ResolveRelocation`, for the row's `UPDATE` and `DELETE`).
  `Table.LockRow` reads the row again when either page differs, as ACE locks and reads them (§7.2, §7.3).
- The row's page is held for each row the statement locked it for (`PageChannel.LockForRow`), to the statement's
  end. A row passed over, or found gone (§9.3), has its page let go once the statement holds it for no other row
  (`PageChannel.LetGoUnwritten`); a relocated row's page it was moved to is kept (not measured, §12; §11.3).
- Inside a transaction the lock is taken when the page is first joined — written, or locked before it is read —
  before its committed image is read as the commit's baseline. It is held until the commit's batch has ended — for
  a statement on its own, until the waiting batch is written — or until the transaction, or the savepoint frame
  that first locked it, is rolled back. A page whose image survives that rollback, written by a frame outside it,
  stays held.
- A page refused by one connection's lock is refused to another connection of the same process at the statement,
  with 3218, not at `COMMIT`.
- A refused lock is retried as §4 says (`JetLockPurpose`), sleeping 100 ms between attempts and holding the
  statement's publish gate meanwhile, so the process's other statements on the file wait with it (only its
  writers, when the waiting statement only reads) — the holder's `COMMIT` on another thread among them, as ACE's
  waits.
- The data page with room a row is to go on (`RowInserter.FindPageWithRoom`) is tried once
  (`JetLockPurpose.RowPlacement`) and passed over, its free-space bit left set.
- A page whose write lock is refused is let go from the cache (`PageChannel.LockThenRead`).

LibRed has **no row-level mode**. It locks a page it writes exclusively, a range that covers the bytes of the rows
at indexes 0 to 255 and more — so it is refused the page while a DAO recordset holds a row of it, and refuses a
recordset's row byte while it holds the page — and it reads the page again under its lock before it changes it,
so the row bytes another user wrote meanwhile are in what it writes back. It takes no byte of its own on a data
page: its shared bytes are on a chain's first page and on index pages.

**Index paths and foreign keys (§6.3, §6.4).**

- `IndexTree.Descend` locks root and leaf exclusively (`PageChannel.LockOnTheWay`: a root above the leaf joins the
  transaction as the file has it and no batch writes it) and a node with the shared byte
  (`JetLockPurpose.IndexNode`, held as a referenced key's byte).
- The row's check of a relationship is the engine's, passed to `Table.Insert` and `Table.Update` as their
  `reference`. Core runs it at the relationship's index (`RowInserter.UpdateIndexes`,
  `RowInserter.CheckReferences` → `PageChannel.CheckReference`), then asks a unique index for a duplicate, then
  adds the entry.
- The parent is opened with no lock (`JetDatabase.OpenReferenced`). The seek (`Table.SeekRowsWithIds`,
  `IndexTree.Seek`) takes the parent's region-4 byte for the seek alone (`TableUse.Reference`) and the shared byte
  on each page it goes down (`JetLockPurpose.ReferencedKey`), none for a `NO INDEX` relationship. A reference held
  under these bytes is not checked again at `COMMIT`.
- On the parent's side the engine announces a child search (`Table.BeginChildSearch`, from its `FindChildRows`)
  and Core opens the child table for writing (`TableUse.Children`). A table opened so and not written does not
  count as a table the statement wrote.
- A cascade's child rows are written after the parent row's own write, each parent row's children before the next
  parent row (`CascadeDelete`).

**Long values (§6.5).**

- A chained value is read under its shared byte (`ConnectionLocks.ReadLongValue`), the first page read from the
  file as the byte is newly taken and its later pages as cached until the poll.
- Inside a statement the byte is held through the statement and let go with what waits
  (`PageChannel.UnlockLater`). Outside every scope it is the row's: a result's reading holds it until it moves to
  its next row or is disposed, a Core API enumeration the same, a single read until it returns
  (`ConnectionLocks.KeepForRow`; `OpenResult.NextRow`, which costs a registered user's row with no such byte one
  field read).
- Refused: 3624 after one round for a statement's read and a Core API read (`JetLockPurpose.LongValueRead`); after
  three rounds for a result's first row read after the statement returned and two for a later one
  (`LongValueFirstRow`, `LongValueLaterRow`).
- An `UPDATE` replacing and a `DELETE` removing a chain take the shared byte and then the upgrade
  (`ConnectionLocks.LockPage`) before reading the chain. Refused, 3624 or 3202, and the `DELETE` leaves the chain
  as ACE's does.
- An `UPDATE` reads the long values its `SET` names and no other, and a `DELETE` none (`Table.ReadToWrite`), where
  nothing else of the row's rules reads the column.

**Statements (§7).**

- *`UPDATE`.* It is told the columns its `SET` names (the engine passes them to `Table.Update`, and a Core API
  caller the same way), and locks and writes what ACE's does for each matched row: the data page written though the
  row comes out as it was (`RowInserter.Update`), each index's leaf on a column set rewritten
  (`IndexTree.RewriteEntry`), a key counted as moved (`RowInserter.CountKeyMoved`). After the same `UPDATE`s the
  file is ACE's byte for byte, on an exclusive open and off Windows too.
- *Counting.* An `INSERT` into an AutoNumber table locks the TDEF page first. The other counting statements lock it
  where they count, once, tried once (`JetLockPurpose.DefinitionCounts`), counting rows in one write as the
  statement ends (`PageChannel.CountAtStatementEnd`); refused, the counts are left as the file has them. Inside an
  explicit transaction the counting stays with the transaction, and the `COMMIT` locks each definition page and
  counts on it as the file then has it. The row count stops at 0.
- *Design changes.* They write the catalog row before the definition page (`SchemaEditor.WriteTdef`); lock the
  definition pages as the statement ends, and inside a transaction at `COMMIT` (`PageChannel.LockAtCommit`); read
  the table's first row under the design lock (`SchemaEditor.DesignTable`); lock page 2 between the catalog row's
  page and the definition page for a `MEMO` table in a version-2 file
  (`SchemaEditor.LocksCatalogBeforeDefinition`); and write the table's version properties
  (`SchemaEditor.DeclareMinimumVersion`), locking page 0 after their pages (`PageChannel.RaiseFormatVersion` leaves
  the lock to the caller, or to the commit). An `ADD COLUMN` of a `MEMO` or OLE column writes the table's usage-map
  page before the catalog row's page and the definition page, as ACE's.
- *A rename* (`ALTER TABLE … RENAME TO`, which ACE's SQL does not have) locks and writes what DAO's rename does
  (`SchemaEditor.RenameTable`).
- *MSysObjects' definition page* is rewritten by the same rule as §7.5, from the session's first row added to or
  removed from a system table (`RowInserter` → `CatalogRewrite.RowAddedOrRemoved`; a write lock on two tables in
  one statement's frame, `PageChannel.LockTable`; an update through a join as it ends,
  `CatalogRewrite.UpdateThroughJoin`; inside a transaction after any statement that opened a table,
  `CatalogRewrite.TableLocked`), each lock tried once (`JetLockPurpose.CatalogRewrite`). Its close writes
  MSysACEs' and MSysObjects' definition pages with whatever it gives back of page 1 (`CatalogRewrite.Close`).
  Page 2's lock and a statement's lock for its counts are each tried once, so their order between two users makes
  neither wait. A statement refused page 2 keeps nothing of it for a later batch. The close locks and writes
  page 1 only when it has pages to give back or a released map to merge.
- *`DELETE`.* It takes each row's data page, and the usage-map page its free bit is on, before the row's index
  entries and those before its long values (`RowInserter.Delete`). The tables a cascade reached are counted first,
  in the order it reached them, then page 2 is locked, then the statement's own table is counted
  (`PageChannel.WriteCounts`), as ACE's.

**Own-use refusals (§6.1).** Beyond ACE's cases:

- a statement that has opened a table to read it and then asks for its design lock has the table in use and is
  refused 3211: there is no upgrade in region 4;
- a result counts from its statement until its reading is disposed, or, never read, until the connection's next
  statement begins;
- on a connection that is no Jet user an enumeration of a table's rows counts while it is open, the read of one
  row or a seek not (it takes nothing and is over as it returns);
- a write made through the Core API inside a transaction counts on every connection until the transaction ends,
  whether or not a statement has run in it;
- a complex column's flat table, written by a statement, is opened as a recordset opens it.

**Writing pages (§8).**

- *A batch* is one publication — a transaction's commit, or a page write outside a transaction — written as §8.1:
  new pages first after the one-byte write (twice for a `COMMIT` and a transaction that changed the design), then
  `00 00` before two or more existing pages, the existing pages in ACE's six groups (`BatchPublisher.WritePlace`,
  by what the last write of each page did to its rows, `BatchPublisher.RowChange`), and the slot. A page past the end of the
  file that holds nothing — one the allocator stepped over — is never written; the file is grown over another
  user's run by the one-byte write. The counter is the channel's own, read from its slot at its first batch.
- *Page 0* is written whole, as ACE writes it, with the commit table read from the file as the page is written:
  a page-0 write leaves every other user's slot as the file had it then. The commit-time conflict check ignores a
  difference confined to the table.
- *The order locks are let go in* (§8.9) follows from when the calls are made, with no list of pages kept for it.
  A page's lock takes its place among its frame's at the page's first write (`PageChannel.WritePage`). A row's
  level ends in `PageChannel.EndLevel` — an inserted row's in `RowInserter.Insert`, an updated row's as the
  statement comes to its next row or ends (`PageChannel.BeginRow`, begun by `Table.LockRow`) — and a statement's
  in `ReleaseSavepoint`; the commit's own locks are a frame of their own. What a statement on its own lets go
  early goes to `LockLedger.LetGoEarly` at the call that is done with it (`PageChannel.LetGo` from
  `PageAllocator.Allocate` and the AutoNumber draw, `ConnectionLocks.UnlockPage` for a chain, `EndLevel` for an
  `UPDATE`'s row) and waits with the batch ahead of its page locks (`BatchPublisher`'s `Later`, let go in the
  order they came; its other locks the newest first). The close's own batch lets its pages go in the order it
  locked them. Tables are closed by `ConnectionLocks.CloseTables` and
  `CloseSources` — an `UPDATE`'s row's child tables as the row ends, a `DELETE`'s and an `INSERT … SELECT`'s
  sources before the statement counts (`PageChannel.WriteCounts`) — and a failed statement's locks in
  `RollbackTransaction`. The engine writes an `UPDATE`'s and a `DELETE`'s rows one at a time, opens a subquery's
  tables before the statement's own (`JetDatabase.OpenSubquerySource`), and asks for the whole table before it
  empties it (`Table.BeginEmptying`, `TableUse.Empty`).
- *Nothing changed.* A page nothing changed is not written, a batch left with none writes nothing, and a write
  outside a transaction that changes nothing takes no page lock.
- *The waiting batch*, its 500 ms, its restarts and what waits with it are ACE's (`JetEngineSettings`). A write
  through the Core API with no transaction open waits as DAO's `Update` does, and a Core API read writes what
  waits first. Another connection of the process whose statement waits for a lock the batch holds has the batch
  written inside its retries once the wait is over — by its own thread when it holds the process's publish gate.
  A statement on its own's pages wait with the connection, which reads them, their write locks held, and no other
  connection of the process or user reads them. A transaction that changes a page which waits derives its change
  from the image that waits, and that image is what the wait's end writes.
- *The early write* is `PageChannel.PublishAheadOfCommit`. A statement in a transaction that changed the maps only
  by taking pages leaves them to be written about 500 ms after it, and every TDEF page changed only in its
  counters leaves its AutoNumbers (`0x14`, `0x1C`) to be written; their next lock and the `COMMIT` read the page
  again and put the transaction's counting on top. A later `INSERT` that comes while the TDEF page waits finds it
  held and changes the image that waits. A rollback writes nothing of the AutoNumbers written early. Held to
  `COMMIT` instead: a TDEF page changed in more than its counters (a design change), a catalog table's, maps the
  transaction freed a page in, grew or converted, and the maps after a statement that failed until the
  transaction's next statement that succeeds.
- *An open transaction* keeps its own pages, locked since it changed them, and its `COMMIT` writes them as it has
  them.
- *A refused `INSERT`'s AutoNumber* is written by the statement's rollback, in a batch of its own inside the
  statement. What else ACE's `INSERT` refused a locked page writes on that page is not measured; LibRed takes the
  row count back.
- *A failed statement* is undone whole and writes only what the rollback must keep, in at most two batches: the
  AutoNumbers drawn, then the maps put right and the counting a failure keeps. A `DELETE` or `INSERT` refused at a
  later row counts the rows it had finished with, and of a row a relationship refused the index entries alone; the
  engine says which rows stand (`JetDatabase.AcceptCounters`).
- *A `ROLLBACK`* writes the AutoNumbers drawn and no count. What it keeps of MSysObjects' and MSysACEs' counts is
  carried to the session's next batch that writes each page (`TdefCounters.Carry`, §7.4), and is lost, as ACE's
  is, with a session whose close is refused the page.
- *The flush* is made when ACE makes it: at the first of the channel's 5-second ticks that comes 2 seconds or more
  after its last batch.

**A write the file refuses (§8.6)** is tried once with nobody to tell — by the timer, or by another connection
while it waits for a lock — and then by each statement on its own, `COMMIT` and `ROLLBACK`, failing with ACE's
3046 text (`InvalidOperationException`). The close tries twice and reports nothing, letting go of the file, its
locks and its registration whatever each step meets. A page read the file refuses is 3046 as well. A write that
fails for any other reason reports the operating system's `IOException` from the call that made it.

**A failed publication** is undone: every page written put back, the file cut back to where it ended (only while
no other user has grown it further), and the slot put back to its value before the batch. A page that cannot be
put back leaves the slot as the batch left it — `00 00` after two or more existing pages — which refuses every
later open, as a user killed inside a batch does.

**The poll (§9).**

- Each registered connection reads MSysObjects whole as it connects (`JetCatalog.ReadAtConnect`) and reads the
  512-byte table on its tick, every `PageTimeout` (5 s) from its open, on a thread of its own, inside a running
  statement as between two, and at no statement, lock or commit.
- When a slot other than its own has moved it drops every cached page image and parse at once, measures the
  file's length again and marks the schema changed, so the catalog and the format version are re-read and the DDL
  cache revalidates. The file's length is measured again with every page read from the file.
- `PageChannel.Poll` makes the read at once, as `Idle dbRefreshCache` does.
- An exclusive channel, and one that is no Jet user, does not poll.
- Until the poll a statement runs on its cache as §9.2 says: a table created meanwhile not found (3078, 3192) and
  its name refused to a `CREATE TABLE` (3010, asked of the catalog's index under the row's locks,
  `JetCatalog.InsertObjectRow`), a new column counted by an `INSERT` with no column list (3346), a dropped table
  3011, a renamed one read under its old name, a table another user indexed refused 3159 until the poll or the
  connection's own design change of it (`JetCatalog.Opening`). A unique key is looked for in the index as read
  under the write's locks (`IndexTree.KeyExists`), and a design change is made to the table as its definition page
  has it under the design lock.
- A row whose pages are of two times is read again by §9.3's steps — the Memo's page in
  `LongValueStore.ResolveWithPages`, the dropped cache and the row in `Table.ReadAgain`, a scan going on from the
  page as read again — and a row that still cannot be read is reported as damage.
- The cache is dropped the same way when a row is put on a page the cached owned-pages map does not have, and
  before a data, index or long-value page the cached map does not have is given back (`UsageMap.CatchUpWith`):
  looked at as cached, the map would seem to have let the page go, and the page would be in the owner's map and
  free at once.

### 11.3 Where LibRed differs from ACE

Each row is listed, with what would settle or match it, in `verification-backlog.md`.

| Area | ACE | LibRed |
| --- | --- | --- |
| Lock file | opened with `FILE_FLAG_OPEN_NO_RECALL` | without it (no other user can observe the flag) |
| A table a `SELECT`, `UPDATE` or `DELETE` reads | opened twice: the read byte taken, let go and taken again; refused, 3008 after two rounds | opened once: the byte taken once; refused, 3008 after one round — by its owner's choice |
| A refused lock in page-level mode | tries the two bytes at offset 256 and 256 + n (§4.1) | tries neither |
| A refused user with pages to give back | tries the holder's group-0 byte during its retries | does not |
| A look that stays refused | asked again before each table a statement opened is closed, twice after locking page 1 for a run, before and after the definition page — a `SELECT` with page 1 held waits four rounds | asked as a statement begins (twice), as one that gave pages back ends, and once per table a failing statement has open — two rounds for that `SELECT` |
| A Core API write in a transaction with no savepoint | — (no such caller) | counts as a statement on its own, and looks as the transaction commits |
| A result never read | its reader holds the table byte to its close, through the connection's later statements | lets it go as the connection's next statement begins (a result has no close for its caller to call) |
| A Core API enumeration under a rollback | DAO recordset under a workspace rollback: not measured | a rollback does not close one begun inside the transaction while an older enumeration of the table is open |
| Long-value bytes of a result's row | taken at the first fetch of a column of the row; `ExecuteReader` takes the first row's | taken as the row is read (a row carries its values); a query that sorts, groups or joins reads its long values as it reads its table |
| A refused long-value read | the row is returned with that column failing, and reading goes on | the read of the row fails (3624) and the enumeration ends; a predicate evaluated as rows are read is retried as a row's fetch |
| `UPDATE` through a join whose `SET` reads the other table | opens it for writing and locks each joined row's page there | takes its read byte alone |
| An `UPDATE` of a referenced key | looks for the children before the new entry is placed | after |
| A row failing two rules | refused by the first index in index order; a `CHECK` before any index | the same, but for a `CHECK` holding a subquery, which is evaluated after the row is written, its parents' bytes taken first |
| An `INSERT` whose row does not fit a page of the free-pages map | locks the page before it clears the page's bit | clears the bit with no lock on the page |
| A relocated row's `UPDATE` | locks a second data page with room and the usage-map page, writing neither | locks neither |
| An `INSERT` naming a value for an AutoNumber at or below its counter | writes the definition page early as for a value drawn (§8.3, §8.5), the counter set to the value named | writes no definition page for it: its counter does not move (last row) |
| Tables closed by an `UPDATE` through a join | its plan's order (§8.9) | the newest opened first, by its owner's choice |
| Tables closed by a `COMMIT` | from its highest table handle down (§8.9) | the newest opened first: LibRed keeps no handles, by its owner's choice |
| A page-0 write (a format-version raise) | the whole page, the commit table as ACE read it under the page's lock | the whole page, the commit table as the file has it at the write |
| The close's batch, page 1 locked under its look (§8.9) | lets page 1 go first | lets its pages go in the order it locked them |
| Design change: order of the catalog tables' definition pages at the end and at `COMMIT` | follows no rule found | the order it first wrote a row of each |
| Design change: a relationship's parent's design lock | after the catalog rows (at once for `DROP TABLE`) | before them |
| Design change: a view or relationship | read byte of a view's source; MSysComplexColumns opened | neither |
| `ADD COLUMN … COUNTER` to a table with rows | data page, definition page, catalog row | the catalog row's page first |
| `ALTER COLUMN` | takes the first row's chain bytes | reads every row's long values, taking each chain's byte |
| `ALTER COLUMN` from `COUNTER` to `LONG`; to `COUNTER` with rows | lays the rows again and rebuilds the index; refuses (3259) | does neither; goes ahead — the promotion by design, as a change ACE cannot make (`SchemaEditor.AlterColumn`) |
| `DROP INDEX` in a transaction | locks the usage-map page at `COMMIT` | at the statement |
| `ADD`/`DROP CONSTRAINT … CHECK` | — | leaves the check's catalog row's bytes elsewhere in the data page's free space, and locks the property page and the catalog row in the other order |
| `DROP TABLE` in a transaction | leaves the dropped table's usage-map records (three bytes `40`) | clears them |
| A failed design change's `COMMIT` | a failed `DROP CONSTRAINT` writes nothing; a failed `ADD CONSTRAINT … FOREIGN KEY` has written its catalog rows (counts on pages 2, 3, 5 stay, both definition pages written); a unique index refused over duplicates and an `ALTER COLUMN` refused at a value write the definition page and page 1; a `CREATE TABLE`/`VIEW` of a name in use takes and lets go of locks | a failed `DROP CONSTRAINT` writes nothing, as ACE's; the others write nothing either, the foreign key refused before its rows are written; the name in use takes nothing |
| A design change on its own refused the table's definition page | returns with no error, nothing changed | 3218 after its round |
| A design change refused the catalog row's page | goes on without it, or (storing a property) fails after two rounds | 3218 after one round |
| Cascading `UPDATE` and page 2 | locks it after the first parent row's children | as the statement ends |
| A `DELETE` giving pages back | locks page 1 once, after the definition page | as each row's chain goes |
| A large statement on its own | written in several batches while it runs | one batch |
| A wait that does not end | about half of the statements begun less than a second after the last deferred write are left to the next statement, `COMMIT`, `ROLLBACK` or close | every wait ends |
| A free map's record grown inside a transaction | written early, about 500 ms after the statement | held to `COMMIT` |
| Format-version raise in a transaction | MSysObjects' usage-map page locked by the statement | not locked |
| A multi-row `UPDATE` refused at a later row | keeps the rows before it | undoes the whole statement (statement semantics the engine owns) |
| A refused page of a waiting batch, seen by another connection of the process | its `SELECT` fails 3046; its `UPDATE` fails 3046 at once | reads the page from the shared cache: the `SELECT` runs; the `UPDATE` fails 3218 after the retries |
| A batch that meets a refused page | the pages before it stay written and the slot at `00 00` until a later `COMMIT` writes the batch again | undone: pages and slot put back |
| A refused commit slot | the batch is over: its pages written, 3046 reported once | the batch is taken back and still waits; each statement on its own fails with 3046 until the slot is free |
| A statement inside a transaction after the timer's failed attempt | fails 3046 untried, when first | reports nothing |
| A failed statement's second and later tries of a refused page | twice | once |
| A cache whose index is behind its rows | follows the index's entries: 3167, 3197, or the index's count | passes over an entry whose row is gone and reads data pages wherever its plan scans: the rows the file has |
| A row whose Memo another user replaced (§9.3) | the new Memo beside the old row's other columns | the row as the file has it, whole, by its owner's choice |
| A connection's own row on a page another user added (§9.3) | left out of its scans until the poll | in its scans at once, by its owner's choice |
| A refused long value granted in the second round of an OLE DB fetch (§6.5) | another row's value | the row's own |
| `UserCommitSync`, `ExclusiveAsyncDelay`, settings as per-connection properties | present | not there |
| Closing user's read of page 0 before its tries of `00 00` slots | read after a poll had seen a slot change; not in a session shorter than 5 s | always read |
| An `INSERT` naming a value for a sequential AutoNumber | sets the counter to that value, a lower one included (named 50, then 7: the next id drawn is 8) | moves the counter only on in its increment's direction, by its owner's choice, so that the next id drawn does not repeat a row's |

A random AutoNumber's counter moves up to a named value and never down, in both (named 5 after 1 gives 5; named
−7 after 6 leaves 6).

## 12. Not known

Unmeasured, and so not stated as fact above:

- **Slots.** The occasions on which ACE writes `01 00` beyond those in page-00 §2.2.
- **Batches (§8.1).** Whether a batch of new pages and exactly one
  existing page shows `00 00`; whether the closing user always reads page 0 before its tries of the slots at
  `00 00`; which connection's tick flushes the file when a process has several.
- **Region 1.** What group 6 is for, and what holds its byte 0 or its per-user bytes: nothing ACE does through OLE
  DB or DAO has been seen to hold one, and what the Access program itself holds of groups 5 and 6 (its compact and
  repair, a design saved, an exclusive open's attempt) is not measured. What the two bytes a refused user tries in
  page-level mode are for (§4.1).
- **The lock file.** A lock file Windows fails in a way other than those of §2.5 (a path too long, a device
  error). The lock file's name, when ACE cannot open the database, for extensions other than those of §4.3.
- **Registration.** What a connection does whose two tries of a number are split between two other users'
  momentary holds, beyond keeping the byte it got (§5.2); the two unlocks of bytes it does not hold that ACE makes
  before failing with 3239; a Jet 3 file's lock file.
- **DAO.** DAO between processes; row-level locking for an ADO cursor's edits, and what the row-level byte of a
  row at an index above 255 on its page is; DAO deny-read and deny-write table opens; a recordset left open across
  `CommitTrans`.
- **A cache that is behind (§9).** What an `INSERT` or a row-moving `UPDATE` does when the page read under the
  lock is still the table's and no longer has the room its cached image had; what an `UPDATE` finds through a
  cached index page that another user has since split; whether OLE DB offers the refresh DAO's `Idle
  dbRefreshCache` makes (JRO's `RefreshCache` is not registered beside a 64-bit ACE 16); what a poll does that
  falls inside a statement.
- **Allocation.** Index page splits and an `UPDATE` moving a row beside another user's `INSERT` (alone, each takes
  page 1 where it reserves a run, as an `INSERT` does); what gives back the pages of an owner's group a statement
  took and did not use; whether ACE locks page 1 when it changes a reference-form global map's bitmap page.
- **The look (§5.6).** Every point at which a refused look is asked again inside a statement other than those
  listed; whether a look granted at one of them writes page 1 in a batch of its own; what a `DELETE` with no
  `WHERE` and a cascade give back, and when.
- **The order locks are let go in (§8.9).** Which table ACE's plan for a join scans first; which table handle a
  table read as a statement's source takes, and a cascade's child table written; where a `COMMIT` counts on a
  table an earlier statement opened when three or more statements have opened tables; whether a data page a row
  is tried on and has no room for has its place there, as a long-value page has; what an `UPDATE` does whose
  look as it frees a long value is refused; where
  a statement's own long-value bytes are let go by a statement that is not a design change; a `DELETE` with no
  `WHERE` while the connection itself has a reader of the table open; a statement refused inside a transaction
  that had drawn an AutoNumber; nested cascades.
- **Inside an explicit transaction.** Whether `COMMIT` adds the index counts to the page as the file has it as it
  adds the row count (no other user's statement that changed an index count succeeded beside the open
  transaction); which lock refuses another user's `DELETE` elsewhere in a table with an index; where the catalog
  tables' definition pages stand among those a `COMMIT` counts on (§8.9).
- **Foreign keys.** What a row with some columns of a several-column foreign key Null looks up; what a `DELETE`
  cascading to rows of several child tables locks and in what order; why, inside a transaction, a `DELETE` after
  one that failed took the roots of the parent's indexes with its shared byte and the leaves exclusively.
- **Long values.** Whether a statement reading one chain twice takes its byte once; which rows' bytes a reader of
  a query that sorts or joins holds; whether an `UPDATE` reads a long value its `SET` does not name when a field's
  or the table's validation rule reads the column, or to compute again a calculated column that reads it and a
  column the `SET` names; what an `UPDATE` replacing a chained value does with its other pages, and what an
  `UPDATE` refused 3202 leaves; what a read meets when another user's `DELETE` or `UPDATE` has freed the chain and
  the pages have been reused; what an `UPDATE` that recomputes a calculated column whose result is a chained long
  value locks, and what it does beside another user's byte on the chain's first page.
- **MSysObjects' definition page (§7.5).** Why the format version and a `MEMO` column decide whether an `ADD
  COLUMN` rewrites it; whether a `DELETE` or `INSERT` refused at a page lock (rather than by a rule) rewrites it;
  what a design change refused page 2 — or a catalog table's definition page — at its end or at `COMMIT` does with
  the counts it had for it.
- **Design changes.** What orders the definition pages among a statement's last locks and a `COMMIT`'s; a rename
  of a relationship's table (the pages of MSysRelationships it locks); what a design change does beside another
  user holding a data, index or usage-map page of the table, or MSysObjects' index page; whether a second user that
  is merely connected, or has the table's rows open, changes a design change's locks or their order.
- **An index of more than two levels.** Whether a node's shared byte is kept, inside a transaction, through a
  statement that fails; what a root that splits is locked with.
- **A row moved out of its page.** Why its `UPDATE` locks a second data page with room that it does not use, and
  the table's usage-map page that it does not write.
- **An `INSERT`'s definition page.** Whether another user's byte on an `INSERT`'s own definition page stops an
  `INSERT` into a table with an AutoNumber when held from a handle registered as another user number (one held so
  did not stop an `INSERT` whose table's AutoNumber was not recorded).
- **The waiting batch (§8.2).** What decides that a statement's batch is not written when its wait is over and
  stays to the connection's next statement, and for how long an idle connection would hold it; what decides how
  much of a large statement on its own each batch written while it runs carries; what ACE does when the write of a
  waiting batch fails for a reason other than a refused range; `ExclusiveAsyncDelay` (an exclusive connection with
  `FlushTransactionTimeout` 0); whether a recordset's `Update` made while a batch waits is written by the
  connection's next SQL statement in every case.
- **Table locks.** What a user's region-6 exclusive attempt does when it collides with another user's momentary
  one or a DAO deny-write holder; table locks under DAO deny-read and deny-write opens; what a statement's write of
  a complex column's flat table reports beside a held region 5 or 6; which other statements probe the other users'
  bytes; what an `INSERT` into a table with a complex column takes of MSysComplexColumns and the flat table against
  LibRed's.
