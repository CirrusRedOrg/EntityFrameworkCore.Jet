# EntityFrameworkCore.Jet & LibRed website

The source of https://cirrusredorg.github.io/EntityFrameworkCore.Jet/. It lives on this `website` branch, which
shares no history with `master`, so the site never touches the code.

- **Docs**: [Astro Starlight](https://starlight.astro.build/), Markdown in `src/content/docs/`.
- **Playground**: `playground/`, a Blazor WebAssembly app over `LibRed.Ado`, served at `/play/`.
- **Deploy**: `.github/workflows/deploy.yml` builds both on every push to this branch (and weekly, to pick up
  LibRed changes) and publishes into `gh-pages`.

## Editing

| To | Do |
| --- | --- |
| Change a page | Edit its `.md` file under `src/content/docs/`. |
| Add a page | Add a `.md` file to the right folder. Pages in `jet/`, `libred/` and `sql/` appear in the sidebar on their own, ordered by `sidebar.order` in the frontmatter, then by filename. |
| Change the sidebar's sections | `astro.config.mjs`, the `sidebar` array. The landing pages have no sidebar; their links are in `src/components/LandingNav.astro`. |
| Add a playground sample | `playground/Pages/Home.razor`, the `Samples` array. |
| Change a version number | `src/data/site.json`. The landing pages read it; nothing else repeats it. |
| Change a landing page | `src/content/docs/index.mdx` (home) and `libred/index.mdx`. Their layout classes are in `src/styles/landing.css`. |
| Change the theme | `src/styles/custom.css`: fonts, the paper/ink palette, and LibRed's green accent on its pages. |
| Change the "Try it" links on SQL examples | `src/components/TryIt.astro`. It adds one to every example under a SQL page's Examples heading. |
| Change the picture shown when a page is shared | `public/social.png`, 1200 × 630. |
| Change the header title or footer | `src/components/SiteTitle.astro`, `src/components/Footer.astro`. |

Links between pages are relative (`../sql/create-index/`), because the site is served under
`/EntityFrameworkCore.Jet/`.

### SQL reference pages

One page per statement in `src/content/docs/sql/`, in the shape of `create-index.md`:

1. Title and a one-sentence purpose.
2. **Access SQL** or **LibRed extension**: does ACE accept it too? Say so in the page. An extension also gets a
   badge in the frontmatter: `sidebar: { badge: { text: Extension, variant: success } }`.
3. **Syntax**, using the conventions on the reference's overview page.
4. **Arguments**, one `####` heading each.
5. **Remarks**, including where LibRed differs from ACE.
6. **Examples** that run against Northwind. Run them before publishing: paste them into the playground.
7. **See also**.

Then link the statement from the table in `sql/index.md`.

Write only what the grammar (`src/LibRed/LibRed.Sql/Grammar/AccessSql.g4` on master) and the engine's tests
show. Where LibRed and ACE differ, the source is the test that compares them.

## Running locally

Needs Node.js 22.23.4 or later (Astro 7's minimum; CI uses 24) and the .NET SDK from master's `global.json`.

```powershell
npm install
npm run dev
```

The playground, with `LibRedSource` pointing at a checkout of master:

```powershell
dotnet run --project playground -p:LibRedSource=D:\path\to\EntityFrameworkCore.Jet
```

## gh-pages

`gh-pages` also serves the ACE installers that the main repository's CI downloads
(`AccessDatabaseEngine_2010_x64.exe` and the others, at the site root). The deploy keeps existing files, so
they're never removed. Don't add a page whose path would collide with them.
