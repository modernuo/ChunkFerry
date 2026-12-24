# Hosting on Cloudflare R2

Cloudflare R2 is the reference host for ChunkFerry: an S3-compatible bucket that `chunkferry publish` uploads to, served
to players through Cloudflare's CDN on a domain you own. Players' launchers only ever read from the public URL; they
never need bucket credentials.

What a published channel looks like in the bucket (one folder per channel):

```
prod/channel.json                              current version pointer (signed)
prod/channel.json.sig
prod/versions/1.0.1/manifest.json.zst          file list (signed)
prod/versions/1.0.1/manifest.json.zst.sig
prod/versions/1.0.1/chunks.bin.zst             chunk table
prod/versions/1.0.1/bundles/0000.cfb           compressed chunks, read with range requests
```

## 1. Bucket and public URL

1. In the Cloudflare dashboard, create an R2 bucket (for example `my-shard`).
2. Give the bucket a public URL by connecting a **custom domain** on a zone you have in Cloudflare (for example
   `patch.example.com`). Cache rules and purging apply to that custom domain. The `r2.dev` development URL is not
   behind your zone's cache rules, so do not give it to players.
3. Create an **R2 API token** with object read and write access to this bucket. Cloudflare shows an *Access Key ID*
   and a *Secret Access Key* once: these are the credentials `chunkferry publish` needs.
4. Note your account id: the S3 endpoint is `https://<account-id>.r2.cloudflarestorage.com`.

## 2. CLI profile values

| Option | Value |
|---|---|
| `--endpoint` | `https://<account-id>.r2.cloudflarestorage.com` |
| `--bucket` | The bucket name, for example `my-shard`. |
| `--region` | `auto` (the default, so you can leave it out). |
| `--public-url` | The custom domain, for example `https://patch.example.com`. |
| `--prefix` | Optional: a folder inside the bucket. The public URL must then point at that folder. |

```bash
chunkferry init --endpoint https://<account-id>.r2.cloudflarestorage.com --bucket my-shard --public-url https://patch.example.com
```

(or the same options on `init --quickstart`, see the [quickstart](shard-owner-quickstart.md#publish-to-your-cdn)).
Credentials: `CHUNKFERRY_S3_ACCESS_KEY` / `CHUNKFERRY_S3_SECRET_KEY`, or the prompt in `publish`
([credentials](shard-owner-quickstart.md#credentials)). The launcher's channel URL is then
`https://patch.example.com/prod/`.

## 3. CORS

Not required. Launchers are native programs, not web pages, and CORS only applies to browsers. Leave the bucket's
CORS policy empty unless something else needs it.

## 4. Cache rules

`publish` sets a `Cache-Control` header on every object it uploads:

| Objects | `Cache-Control` | Why |
|---|---|---|
| `bundles/*.cfb`, `chunks.bin.zst`, `versions/<v>/manifest.json.zst` | `public, max-age=31536000, immutable` (one year) | A published version never changes; a new build is a new version folder. |
| `channel.json`, `channel.json.sig`, `manifest.json.zst.sig` | `no-cache` | `channel.json` is the pointer that moves on every publish and rollback; signatures can be replaced when you rotate keys. |

Make sure your zone respects these headers for the custom domain: do not add a Cache Rule or Page Rule that forces a
long edge TTL on `channel.json` or the `.sig` files, or players keep seeing the old version after a publish.

**Optional purge.** Because `channel.json` is `no-cache`, no purge is needed. If you do override its cache time, add
a `cdn` section to the publish profile in `chunkferry.workspace.json` and set `CLOUDFLARE_API_TOKEN` (a token allowed
to purge the zone's cache); `publish` then purges `channel.json` after every publish:

```json
"publishProfiles": {
  "prod-cdn": {
    "...": "...",
    "cdn": { "provider": "cloudflare", "zoneId": "<zone id>", "autoPurge": true }
  }
}
```

A missing token or a failed purge is a warning (`cdn.purgeSkipped`, `cdn.purgeFailed`), never a failed publish.

## 5. Range requests

What ChunkFerry requires (enforced by the client and covered by its tests):

- Each bundle read is an HTTP `GET` with one `Range: bytes=<from>-<to>` header.
- The answer must be `206 Partial Content` with a `Content-Range` that names exactly the requested bytes, a matching
  length, and no `Content-Encoding`. A `200` with the whole file, any other range, or a compressed body is refused
  with `network.cdnError` (exit 5) after retries.
- Multi-range requests (several ranges in one request, answered as `multipart/byteranges`) are used only when the
  launcher enables them with `new HttpStorageProvider(uri, supportsMultiRange: true)` (CLI: `--multi-range`). The
  default is one range per request, which is what R2 is expected to need.

R2-specific behaviour is **unverified: measure it with a test patch before relying on it.** The design assumes that R2
behind a custom domain answers single ranges with `206` and does not support multi-range requests, so launchers keep
the default `supportsMultiRange: false`. No measurement of R2 is recorded for 1.0. To check your setup, publish a
version and patch an empty folder from the public URL:

```bash
chunkferry patch --url https://patch.example.com/prod/ --install ./r2-test --trusted-key chunkferry-signing.key.pub.pem
```

It succeeds only if every range was answered exactly. If you try `--multi-range` and the host does not honour it,
the patch still succeeds and reports `multirange-unsupported`; keep multi-range off in that case.

## 6. Never compress `bundles/`

Do not enable on-the-fly compression or content optimisation (Compression Rules, Polish, minification, Workers that
rewrite bodies) for `bundles/` or `chunks.bin.zst`. Bundles are already zstd-compressed, and a compressed range response
no longer matches the byte offsets the manifest records, so ChunkFerry refuses it (`network.cdnError`). Do not let
anything rewrite `channel.json`, `manifest.json.zst` or the `.sig` files either: any byte change breaks the signature.

## 7. Cost notes

R2 bills for stored data and for operations; Cloudflare advertises no egress fees for R2. A ChunkFerry release is mostly
large bundles that rarely change, and a player's update makes a small number of range requests, so storage and
request counts are what to watch. Old versions stay in the bucket until you delete them (`rollback` needs them).
Check Cloudflare's current pricing; this guide does not quote numbers.

See also: [signing and keys](signing-and-keys.md), [troubleshooting](troubleshooting.md#server-ignores-ranges).
