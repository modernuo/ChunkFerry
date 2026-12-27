<script setup lang="ts">
import { withBase } from 'vitepress'

const github = 'https://github.com/modernuo/ChunkFerry'

/**
 * Downloads include the manifest and the chunk lists. docs/game-updates.md, except the Classic UO client:
 * docs/contributing/benchmarks.md (wire + chunks.bin). `percent` is the download as a share of the changed files' size.
 */
const updates = [
  { name: 'YARG, one nightly build to the next', download: '0.2 MB', percent: 1, note: '37 MB of files changed. Made with Unity.' },
  { name: 'OpenRA, one playtest build to the next', download: '4.7 MB', percent: 6, note: '83 MB of files changed.' },
  { name: 'YARG, new version on a new engine', download: '32 MB', percent: 6, note: '499 MB of files changed, almost the whole game.' },
  { name: 'ModernUO client pack, small fix', download: '0.06 MB', percent: 2, note: '3 MB of files changed, in a 1.1 GB client.' },
  { name: 'Classic UO client, old to new', download: '676 MB', percent: 40, note: '1.7 GB of files changed, in a 2.8 GB client. Measured without update packs.' },
  { name: 'Bomber, compressed Unreal archives', download: '361 MB', percent: 13, note: '2.8 GB of files changed. Compressed assets that changed are downloaded again, so patches help little here.' },
]

const guides = [
  { href: '/quickstart', title: 'You run a game or shard', text: 'Go from a folder of game files to a signed update channel, first on your own machine, then on your CDN.', cta: 'Read the quickstart' },
  { href: '/sdk-integration', title: 'You build a launcher', text: 'Add the .NET SDK: patch, repair, verify, show progress, cancel and resume.', cta: 'Read the SDK guide' },
  { href: '/preparing-assets', title: 'You make the game files', text: 'Smaller textures, sound and models for a small first download, and files packed so that updates stay small.', cta: 'Prepare your assets' },
]
const hosts = [
  { href: '/hosting-cloudflare-r2', name: 'Cloudflare R2' },
  { href: '/hosting-aws-s3-cloudfront', name: 'AWS S3 + CloudFront' },
  { href: '/hosting-bunny', name: 'Bunny' },
]

const size = 26
const step = size + 4
/** A stack of chunks: '#' changed, 'o' unchanged, '.' nothing. */
const stack = (rows: string[], x: number, bottom: number) =>
  rows.flatMap((row, r) =>
    [...row].flatMap((c, i) => (c === '.' ? [] : [{ x: x + i * step, y: bottom - (rows.length - r) * step, changed: c === '#' }])),
  )
const chunks = [
  ...stack(['..oo..', '.oo#o.', 'oooooo', 'o#oooo', 'oooo#o'], 40, 304),
  ...stack(['.#.', '#.#'], 556, 262),
  ...stack(['..oo..', '.oo.o.', 'oooooo', 'o.oooo', 'oooo.o'], 990, 304),
]
</script>

<template>
  <div class="landing">
    <header>
      <div class="wide">
        <h1>Players download only what changed</h1>
        <p class="lede">
          ChunkFerry updates game clients straight from a plain CDN or bucket. There is no patch server to run, and every
          release is signed with your key. It works with
          any game's files, with extra support for Ultima Online.
        </p>
        <p class="actions">
          <a class="main" :href="withBase('/quickstart')">Start the quickstart</a>
          <a :href="github">View on GitHub</a>
        </p>
      </div>

      <svg viewBox="0 0 1210 400" role="img" aria-labelledby="ferry-title" preserveAspectRatio="xMidYMax slice">
        <title id="ferry-title">A ferry carries three changed chunks from the CDN to a player's PC, which already has the rest.</title>
        <path class="hill" d="M0 250Q160 170 340 226T700 196t300 26 210-44v160H0z" />
        <path class="quay" d="M0 304h262l14 14v90H0zM1210 304H948l-14 14v90h276z" />
        <path class="quay-edge" d="M0 304h262l14 14H0zM1210 304H948l-14 14h276z" />
        <g class="ferry">
          <path class="mast" d="M716 124h6v44h-6z" />
          <path class="cabin" d="M668 168h92l12 94H668z" />
          <path class="shade" d="M740 168h20l12 94h-32z" />
          <path class="funnel" d="M686 128h26v40h-26z" />
          <path class="window" d="M678 184h14v16h-14zM699 184h14v16h-14zM720 184h14v16h-14zM678 214h14v16h-14zM699 214h14v16h-14zM720 214h14v16h-14z" />
          <path class="hull" d="M410 262h404l-34 78H452z" />
          <path class="stripe" d="M410 262h404l-6 14H418z" />
          <path class="shade" d="M436 308h358l-14 32H452z" />
        </g>
        <g>
          <rect v-for="(c, i) in chunks" :key="i" :class="{ changed: c.changed }" class="chunk" :x="c.x" :y="c.y" :width="size" :height="size" rx="3" />
        </g>
        <path class="wave far" d="M276 330q33-14 66 0t66 0 66 0 66 0 66 0 66 0 66 0 66 0 66 0 64 0v70H276z" />
        <path class="wave" d="M0 356q38-16 76 0t76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0 76 0v60H0z" />
        <g class="label">
          <text x="128" y="138">Your CDN</text>
          <text x="604" y="184">3 chunks</text>
          <text x="1078" y="138">Player's PC</text>
        </g>
      </svg>
    </header>

    <section class="wide">
      <h2>Small updates stay small</h2>
      <p>
        Files are cut into chunks. Players download small patches for the chunks that changed, or the whole chunk when a patch does
        not fit. These are real updates.
        Each bar compares the download with sending every changed file whole.
      </p>
      <ul class="updates">
        <li v-for="u in updates" :key="u.name">
          <h3>{{ u.name }}</h3>
          <p class="figure"><strong>{{ u.download }}</strong> downloaded</p>
          <div class="bar"><span :style="{ width: `${u.percent}%` }" /></div>
          <p class="note">{{ u.note }}</p>
        </li>
      </ul>
      <p>
        How your game packs its assets decides how small updates get. <code>chunkferry analyze</code> compares two versions of your
        game and lists the files that cost players most. <a :href="withBase('/packaging-game-files')">How to pack game files</a>
      </p>
      <p class="source">Measured in December 2026 with real game files, including release metadata. <a :href="withBase('/game-updates')">Game results</a>, <a :href="withBase('/contributing/benchmarks')">Ultima Online results</a></p>
    </section>

    <section class="start">
      <div class="wide">
        <div>
          <h2>See it work on your own machine first</h2>
          <p>
            One command creates a signing key, builds your game files into a first version and publishes it to a local folder.
            When you are happy with it, point it at your bucket.
          </p>
          <p class="hosts">
            Hosting guides:
            <template v-for="(h, i) in hosts" :key="h.href"><a :href="withBase(h.href)">{{ h.name }}</a>{{ i < hosts.length - 1 ? ', ' : '' }}</template>
          </p>
        </div>
        <pre tabindex="0"><code>chunkferry init shard --quickstart \
  --source ./game --target dir:./cdn

chunkferry patch --url ./cdn/prod --install ./install \
  --trusted-key shard/chunkferry-signing.key.pub.pem</code></pre>
      </div>
    </section>

    <section class="wide">
      <h2>Built for updates that go wrong</h2>
      <dl>
        <div><dt>A hacked bucket</dt><dd>Launchers refuse anything not signed with a key they were built to trust. <a :href="withBase('/signing-and-keys')">How signing works</a></dd></div>
        <div><dt>A bad release</dt><dd>Publish the files of an earlier version again as a new one. Players download only what differs. <a :href="withBase('/quickstart#go-back-to-an-earlier-version')">How to take back a release</a></dd></div>
        <div><dt>An old release served again</dt><dd>A game that updates from your channel only goes forward, even when the old release has a valid signature.</dd></div>
        <div><dt>A dropped connection or a crash</dt><dd>The next run carries on from the last checkpoint. The installed game is not touched until everything is downloaded and checked, and an interrupted last step is finished on the next run.</dd></div>
        <div><dt>A damaged install</dt><dd>Repair checks every file in the release and downloads only what is missing or wrong.</dd></div>
        <div><dt>A player's own files</dt><dd>Settings, profiles and screenshots outside the release are never changed or deleted. Files you stop shipping are removed, unless the player edited them.</dd></div>
      </dl>
    </section>

    <section class="wide guides">
      <a v-for="g in guides" :key="g.href" :href="withBase(g.href)">
        <h2>{{ g.title }}</h2>
        <p>{{ g.text }}</p>
        <span>{{ g.cta }}</span>
      </a>
    </section>

    <footer>
      <div class="wide">
        <p>
          <strong>ChunkFerry 1.0 is in final testing.</strong> Downloads will appear on
          <a :href="`${github}/releases`">GitHub Releases</a>. Until then you can
          <a :href="`${github}#building-from-source`">build it from source</a>.
        </p>
        <p>
          <a :href="withBase('/troubleshooting')">Troubleshooting</a>
          <a :href="withBase('/changelog')">Changelog</a>
          <a :href="`${github}/blob/main/SECURITY.md`">Report a security issue</a>
          <a :href="`${github}/blob/main/LICENSE`">License</a>
        </p>
      </div>
    </footer>
  </div>
</template>

<style scoped>
.landing {
  --sky: #bfe3e0; --hill: #93cbc9; --sea: #0b6573; --deep: #0a4a55; --quay: #3d5a5e; --edge: #64858a; --hull: #fff; --cabin: #f3faf9;
  --chunk: #f3faf9; --chunk-line: #5b9a9c; --on-sky: #08333b;
  font-size: 17px; line-height: 1.6; color: var(--vp-c-text-1); overflow-x: clip;
}
.dark .landing {
  --mast: #7fa3a6;
  --sky: #123f4a; --hill: #0f5561; --sea: #0a3a45; --deep: #072a32; --quay: #24393d; --edge: #3b575c; --hull: #e4efee; --cabin: #cfe0df;
  --chunk: #9fc6c6; --chunk-line: #3f7376; --on-sky: #e9f6f5;
}
.wide { max-width: 1180px; margin-inline: auto; padding-inline: clamp(20px, 4vw, 40px); }
h1, h2, h3 { font-weight: 800; letter-spacing: -0.015em; text-wrap: balance; }
h1 { font-size: clamp(36px, 5.6vw, 64px); line-height: 1.04; max-width: 17ch; }
h2 { font-size: clamp(26px, 3.2vw, 36px); line-height: 1.12; margin-bottom: 14px; }
h3 { font-size: 18px; line-height: 1.3; }
section p { max-width: 66ch; }
a { color: var(--vp-c-brand-1); text-decoration: underline; text-underline-offset: 3px; }
a:focus-visible, pre:focus-visible { outline: 3px solid var(--ferry); outline-offset: 3px; }

header { background: var(--sky); color: var(--on-sky); padding-top: clamp(36px, 5vw, 72px); }
.lede { font-size: clamp(18px, 1.7vw, 21px); line-height: 1.5; max-width: 54ch; margin-top: 18px; }
.actions { display: flex; flex-wrap: wrap; gap: 12px; margin-top: 26px; }
.actions a { padding: 11px 20px 9px; border-radius: 6px; border: 2px solid currentColor; color: inherit; font-weight: 700; text-decoration: none; }
.actions .main { background: var(--ferry); border-color: var(--ferry); color: #2a0f04; }
.actions a:hover { filter: brightness(1.08); }

svg { display: block; width: 100%; height: min(33.06vw, 640px); margin-top: clamp(-90px, -5vw, 0px); }
.hill { fill: var(--hill); } .quay { fill: var(--quay); } .quay-edge { fill: var(--edge); }
.hull { fill: var(--hull); } .stripe, .funnel { fill: var(--ferry); } .cabin { fill: var(--cabin); }
.mast { fill: var(--mast, var(--quay)); } .window { fill: var(--sea); } .shade { fill: #06323b; opacity: .16; }
.chunk { fill: var(--chunk); stroke: var(--chunk-line); stroke-width: 1.5; } .chunk.changed { fill: var(--ferry); stroke: #b8400f; }
.wave { fill: var(--deep); } .wave.far { fill: var(--sea); }
.label text { font: 700 21px var(--vp-font-family-base); fill: var(--on-sky); text-anchor: middle; }

section { padding-block: clamp(44px, 6vw, 84px); }
.updates { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 32px 40px; margin-block: 30px 22px; }
.updates .figure strong { font-size: clamp(34px, 4vw, 48px); font-weight: 800; letter-spacing: -.02em; line-height: 1.1; display: block; margin-top: 8px; }
.bar { height: 14px; margin-block: 14px 10px; border-radius: 3px; background: var(--vp-c-brand-soft); overflow: hidden; }
.bar span { display: block; height: 100%; background: var(--ferry); }
section .source { max-width: none; margin-top: 16px; }
.note, .source { font-size: 15px; color: var(--vp-c-text-2); }

.start { background: var(--deep); color: #eef8f7; }
.start .wide { display: grid; grid-template-columns: minmax(0, 5fr) minmax(0, 7fr); gap: 32px 56px; align-items: center; }
.start a { color: #bfe3e0; }
.start .hosts { margin-top: 16px; }
.start pre { margin: 0; padding: 22px 24px; border-radius: 8px; overflow-x: auto; background: #06262d; font: 15px/1.7 var(--vp-font-family-mono); }

dl { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 26px 56px; margin-top: 26px; }
dt { font-size: 20px; font-weight: 800; } dd { margin: 4px 0 0; max-width: 54ch; }

.guides { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 24px; padding-top: 0; }
.guides h2 { font-size: clamp(24px, 2.4vw, 28px); }
.guides a { padding: clamp(24px, 3vw, 36px); border-radius: 10px; background: var(--sky); color: var(--on-sky); text-decoration: none; }
.guides span { display: inline-block; margin-top: 14px; font-weight: 700; text-decoration: underline; text-underline-offset: 3px; }

footer { background: var(--deep); color: #d9ecea; padding-block: 34px; font-size: 16px; }
footer a { color: #fff; } footer p + p { display: flex; flex-wrap: wrap; gap: 6px 24px; margin-top: 14px; }

@media (max-width: 760px) {
  .updates, .start .wide, dl, .guides { grid-template-columns: minmax(0, 1fr); }
  .label text { font-size: 36px; }
  svg { margin-top: 20px; }
}
</style>
