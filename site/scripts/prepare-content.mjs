// Copies the guides from docs/ into content/ (generated, gitignored), so docs/ stays the only copy to edit.
// Links between guides keep working; links to anything the site does not publish go to the file on GitHub.
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { dirname, posix, relative, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const site = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const repo = resolve(site, '..')
const content = resolve(site, 'content')
const github = 'https://github.com/modernuo/ChunkFerry'

// Repository path -> page. The checklist is for maintainers; docs/README.md is the sidebar here.
const unpublished = new Set(['docs/README.md', 'docs/contributing/release-checklist.md'])
const pages = new Map(
  readdirSync(resolve(repo, 'docs'), { recursive: true })
    .map((f) => f.replaceAll('\\', '/'))
    .filter((f) => f.endsWith('.md') && !unpublished.has(`docs/${f}`))
    .map((f) => [`docs/${f}`, f.replace(/README\.md$/, 'index.md')]),
)
pages.set('CHANGELOG.md', 'changelog.md')

function rewrite(link, from) {
  if (/^([a-z]+:|#|\/)/i.test(link)) return link
  const [path, hash] = link.split('#')
  const target = posix.normalize(posix.join(posix.dirname(from), path))
  const anchor = hash === undefined ? '' : `#${hash}`
  if (pages.has(target)) {
    const path = posix.relative(posix.dirname(pages.get(from)), pages.get(target))
    return `${path.startsWith('.') ? '' : './'}${path}${anchor}`
  }
  if (target === 'docs/README.md') return '/'
  const file = resolve(repo, target)
  if (!existsSync(file)) throw new Error(`${from}: link to missing file ${link}`)
  return `${github}/${statSync(file).isDirectory() ? 'tree' : 'blob'}/main/${target.replace(/\/$/, '')}${anchor}`
}

rmSync(content, { recursive: true, force: true })
mkdirSync(content)
for (const [source, page] of pages) {
  let fenced = false
  const text = readFileSync(resolve(repo, source), 'utf8')
    .replaceAll('\r\n', '\n')
    .split('\n')
    .map((line) => {
      if (/^\s*(```|~~~)/.test(line)) fenced = !fenced
      return fenced ? line : line.replace(/\]\(([^)\s]+)\)/g, (_, link) => `](${rewrite(link, source)})`)
    })
    .join('\n')
  mkdirSync(dirname(resolve(content, page)), { recursive: true })
  writeFileSync(resolve(content, page), text)
}
cpSync(resolve(site, 'index.md'), resolve(content, 'index.md'))
cpSync(resolve(site, 'public'), resolve(content, 'public'), { recursive: true })
console.log(`${pages.size} pages copied to ${relative(repo, content)}`)
