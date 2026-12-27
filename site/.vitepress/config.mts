import { defineConfig } from 'vitepress'

const github = 'https://github.com/modernuo/ChunkFerry'
const description =
  'Update game clients from a plain CDN or bucket. Players download only what changed, and every release is signed with your key.'

/** GitHub's heading ids, so the anchors in docs/ work both there and here. */
const slugify = (text: string) =>
  text.trim().toLowerCase().replace(/[^\p{L}\p{N}\p{M}\p{Pc}\- ]/gu, '').replaceAll(' ', '-')

export default defineConfig({
  srcDir: 'content',
  lang: 'en',
  title: 'ChunkFerry',
  description,
  cleanUrls: true,
  sitemap: { hostname: 'https://chunkferry.dev' },
  markdown: { anchor: { slugify }, toc: { slugify } },
  head: [
    ['link', { rel: 'icon', href: '/favicon.svg', type: 'image/svg+xml' }],
    ['meta', { name: 'theme-color', content: '#0a4a55' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:site_name', content: 'ChunkFerry' }],
    ['meta', { property: 'og:image', content: 'https://chunkferry.dev/social.png' }],
    ['meta', { name: 'twitter:card', content: 'summary_large_image' }],
  ],
  transformPageData(page) {
    const title = page.relativePath === 'index.md' ? 'ChunkFerry' : page.title
    page.frontmatter.head = [
      ['meta', { property: 'og:title', content: title }],
      ['meta', { property: 'og:description', content: page.description || description }],
    ]
  },
  themeConfig: {
    logo: '/favicon.svg',
    nav: [
      { text: 'Quickstart', link: '/quickstart' },
      { text: 'SDK', link: '/sdk-integration' },
      { text: 'CLI', link: '/cli-reference' },
    ],
    sidebar: [
      {
        text: 'Start here',
        items: [
          { text: 'Quickstart', link: '/quickstart' },
          { text: 'SDK integration', link: '/sdk-integration' },
          { text: 'Packaging game files', link: '/packaging-game-files' },
          { text: 'Preparing assets', link: '/preparing-assets' },
        ],
      },
      {
        text: 'Hosting',
        items: [
          { text: 'Cloudflare R2', link: '/hosting-cloudflare-r2' },
          { text: 'AWS S3 + CloudFront', link: '/hosting-aws-s3-cloudfront' },
          { text: 'Bunny', link: '/hosting-bunny' },
        ],
      },
      {
        text: 'Reference',
        items: [
          { text: 'Signing and keys', link: '/signing-and-keys' },
          { text: 'CLI reference', link: '/cli-reference' },
          { text: 'Troubleshooting', link: '/troubleshooting' },
          { text: 'Release format', link: '/release-format' },
          { text: 'Format plugins', link: '/format-plugins' },
          { text: 'Game updates', link: '/game-updates' },
          { text: 'Changelog', link: '/changelog' },
        ],
      },
      {
        text: 'Contributing',
        collapsed: true,
        items: [
          { text: 'Getting started', link: '/contributing/' },
          { text: 'Design', link: '/contributing/design' },
          { text: 'Architecture', link: '/contributing/architecture' },
          { text: 'Testing', link: '/contributing/testing' },
          { text: 'Benchmarks', link: '/contributing/benchmarks' },
        ],
      },
    ],
    outline: [2, 3],
    search: { provider: 'local' },
    socialLinks: [{ icon: 'github', link: github }],
    editLink: {
      // Runs in the browser from its source text, so it cannot use `github`.
      pattern: ({ relativePath }) =>
        'https://github.com/modernuo/ChunkFerry/edit/main/' +
        (relativePath === 'changelog.md' ? 'CHANGELOG.md' : `docs/${relativePath.replace(/index\.md$/, 'README.md')}`),
      text: 'Edit this page on GitHub',
    },
  },
})
