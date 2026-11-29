---
title: Version compatibility
description: Which EntityFrameworkCore.Jet version goes with which EF Core and .NET.
sidebar:
  order: 4
---

The provider's major version matches the major version of EF Core it works with. EntityFrameworkCore.Jet
`9.x` goes with EF Core `9.x`, for example.

<!-- Update this table when a new major ships. It is the only copy on the site. -->

| EntityFrameworkCore.Jet | EF Core | .NET | Notes |
| --- | --- | --- | --- |
| 11.0.x | 11.0.x | 11.0+ | Current development line |
| 10.0.x | 10.0.x | 10.0+ | Supported |
| 9.0.x | 9.0.x | 9.0+ | Supported |
| 8.0.x | 8.0.x | 8.0+ | Alpha 2 onwards is compatible with EF Core RTM |
| 7.0.x | 7.0.x | 6.0+ | |
| 6.0.x | 6.0.x | 6.0+ | |

## CI builds

There is no CI package feed. Every build of `master`, of a `*-servicing` or `*-wip` branch, and of a release
tag attaches its packages to the workflow run as the `nupkgs` artifact. You can download that from the run's
page on GitHub and restore from a local folder. The artifact holds both `Release` and `Debug` packages, with
PDBs, and every package uses SourceLink.
