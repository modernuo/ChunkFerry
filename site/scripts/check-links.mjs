// Fails the build when a page of the built site links to a page or heading that is not there.
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const dist = resolve(dirname(fileURLToPath(import.meta.url)), '../.vitepress/dist')
const files = readdirSync(dist, { recursive: true })
  .map((f) => f.replaceAll('\\', '/'))
  .filter((f) => f.endsWith('.html') && f !== '404.html')
const html = new Map(files.map((f) => [f, readFileSync(join(dist, f), 'utf8')]))
const ids = new Map([...html].map(([f, text]) => [f, new Set([...text.matchAll(/\sid="([^"]+)"/g)].map((m) => m[1]))]))

const broken = []
let checked = 0
for (const [file, text] of html) {
  for (const [, raw] of text.matchAll(/<a\s[^>]*?href="([^"]*)"/g)) {
    const url = new URL(raw.replaceAll('&amp;', '&'), `https://chunkferry.dev/${file}`)
    if (url.host !== 'chunkferry.dev') continue
    checked++
    const path = url.pathname.replace(/\/$/, '/index.html').slice(1)
    const target = html.has(path) ? path : `${path}.html`
    if (!html.has(target)) {
      if (!existsSync(join(dist, path))) broken.push(`${file}: ${raw} (no such page)`)
    } else if (url.hash && !ids.get(target).has(decodeURIComponent(url.hash.slice(1)))) {
      broken.push(`${file}: ${raw} (no such heading)`)
    }
  }
}
if (broken.length > 0) {
  console.error(`${broken.length} broken links:\n${[...new Set(broken)].join('\n')}`)
  process.exit(1)
}
console.log(`${checked} internal links checked`)
