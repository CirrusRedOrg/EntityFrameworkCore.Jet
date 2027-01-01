// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// The site is served from https://cirrusredorg.github.io/EntityFrameworkCore.Jet/ — the gh-pages branch of the
// main repository, which also serves the ACE installers CI downloads. Those stay at the root; see README.md.
export default defineConfig({
  site: 'https://cirrusredorg.github.io',
  base: '/EntityFrameworkCore.Jet',
  integrations: [
    starlight({
      title: 'CirrusRed',
      description:
        'Entity Framework Core providers and a fully managed engine for Microsoft Access (.mdb/.accdb) databases.',
      favicon: '/favicon.svg',
      // The picture shown when a page is shared. It has to be a full address.
      head: [
        {
          tag: 'meta',
          attrs: { property: 'og:image', content: 'https://cirrusredorg.github.io/EntityFrameworkCore.Jet/social.png' },
        },
      ],
      social: [
        { icon: 'github', label: 'GitHub', href: 'https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet' },
      ],
      editLink: { baseUrl: 'https://github.com/CirrusRedOrg/EntityFrameworkCore.Jet/edit/website/' },
      lastUpdated: true,
      customCss: ['./src/styles/custom.css', './src/styles/landing.css'],
      components: {
        SiteTitle: './src/components/SiteTitle.astro',
        Hero: './src/components/Hero.astro',
        Footer: './src/components/Footer.astro',
      },
      // Code blocks: the dark green panel the landing pages use, in both themes.
      expressiveCode: {
        themes: ['github-dark'],
        styleOverrides: {
          borderRadius: '0',
          borderColor: '#45554b',
          codeBackground: '#202c27',
          frames: {
            frameBoxShadowCssValue: 'none',
            editorTabBarBackground: '#1a2420',
            terminalTitlebarBackground: '#1a2420',
            terminalBackground: '#202c27',
          },
        },
      },
      // The navigation lives here and nowhere else. A page in an `autogenerate` directory appears on its own;
      // order within one is by `sidebar.order` in its frontmatter, then by filename.
      sidebar: [
        { label: 'Which one do I need?', slug: 'choose' },
        { label: "What's new in 11.0", slug: 'whats-new' },
        { label: 'EF Core, both providers', items: ['type-mappings', 'migrations'] },
        {
          label: 'EntityFrameworkCore.Jet',
          items: [{ autogenerate: { directory: 'jet' } }],
        },
        {
          label: 'LibRed',
          items: [{ autogenerate: { directory: 'libred' } }],
        },
        {
          label: 'LibRed SQL reference',
          items: [{ autogenerate: { directory: 'sql' } }],
        },
        { label: 'Playground', slug: 'playground' },
      ],
    }),
  ],
});
