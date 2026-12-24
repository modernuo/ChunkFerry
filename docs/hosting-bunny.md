# Hosting on Bunny

[Bunny](https://bunny.net) can serve ChunkFerry releases through a **pull zone**. `chunkferry publish` uploads over the
S3 API (or to a local folder), so the pull zone needs an origin that `publish` can write to. Two setups:

- **A. Pull zone in front of an S3-compatible bucket** (for example Cloudflare R2 or AWS S3). `publish` uploads to the
  bucket exactly as in the [R2](hosting-cloudflare-r2.md) or [S3](hosting-aws-s3-cloudfront.md) guide, and Bunny
  serves it. Publishing works exactly as it does for that bucket.
- **B. Bunny Storage as the origin.** Whether `chunkferry publish`'s S3 client works against Bunny Storage is
  **unverified**. Without that, publish to a local folder (`--target dir:<folder>`) and upload that folder to the
  storage zone yourself (see [upload by hand](#upload-by-hand)).

What a published channel looks like at the origin (one folder per channel):

```
prod/channel.json                              current version pointer (signed)
prod/channel.json.sig
prod/versions/1.0.1/manifest.json.zst          file list (signed)
prod/versions/1.0.1/manifest.json.zst.sig
prod/versions/1.0.1/chunks.bin.zst             chunk table
prod/versions/1.0.1/bundles/0000.cfb           compressed chunks, read with range requests
```

## 1. Bucket and public URL

1. Set up the origin: a bucket as in the R2 or S3 guide (setup A), or a Bunny Storage zone (setup B).
2. Create a pull zone with that origin. Its hostname (`<name>.b-cdn.net`) or a custom hostname you add to it is the
   public URL players use.

## 2. CLI profile values

Setup A uses the bucket's values; the only difference is the public URL:

| Option | Value |
|---|---|
| `--endpoint` | The bucket's S3 endpoint (R2: `https://<account-id>.r2.cloudflarestorage.com`; S3: `https://s3.<region>.amazonaws.com`). |
| `--bucket` | The bucket name. |
| `--region` | `auto` for R2, the bucket's region for S3. |
| `--public-url` | The pull zone URL, for example `https://my-shard.b-cdn.net` or your custom hostname. |
| `--prefix` | Optional: a folder inside the bucket. The public URL must then point at that folder. |

```bash
chunkferry init --endpoint https://<account-id>.r2.cloudflarestorage.com --bucket my-shard --public-url https://my-shard.b-cdn.net
```

Setup B: `chunkferry publish --target dir:<folder>` writes the same tree into a local folder; there is no profile.
Credentials for setup A: `CHUNKFERRY_S3_ACCESS_KEY` / `CHUNKFERRY_S3_SECRET_KEY`, or the prompt in `publish`
([credentials](shard-owner-quickstart.md#credentials)). The launcher's channel URL is `<public-url>/prod/`.

### Upload by hand

If you upload the tree yourself (setup B), keep the order `publish` uses, so players never see a `channel.json` that
points at files that are not there yet: bundles and `chunks.bin.zst`, then `manifest.json.zst`, then `manifest.json.zst.sig`,
then `channel.json.sig`, and `channel.json` last ([upload order](signing-and-keys.md#3-upload-order)). Upload the
files byte for byte: any change to a `.json` file breaks its signature. Files written to a folder carry no
`Cache-Control` header, so set the cache times in the pull zone instead (next section).

## 3. CORS

Not required. Launchers are native programs, not web pages, and CORS only applies to browsers.

## 4. Cache rules

| Objects | Cache | Why |
|---|---|---|
| `bundles/*.cfb`, `chunks.bin.zst`, `versions/<v>/manifest.json.zst` | One year, immutable | A published version never changes; a new build is a new version folder. |
| `channel.json`, `channel.json.sig`, `manifest.json.zst.sig` | Short, or revalidate every time | `channel.json` is the pointer that moves on every publish and rollback; signatures can be replaced when you rotate keys. |

In setup A, `publish` already sets these as `Cache-Control` headers on the objects (`public, max-age=31536000,
immutable` and `no-cache`); configure the pull zone to respect the origin's cache headers. In setup B, or if you set a
fixed cache time on the pull zone, add edge rules that give `channel.json` and the `.sig` files a short cache time,
and purge `channel.json` in the Bunny dashboard after each publish and rollback. `chunkferry` only purges Cloudflare,
never Bunny.

## 5. Range requests

What ChunkFerry requires (enforced by the client and covered by its tests):

- Each bundle read is an HTTP `GET` with one `Range: bytes=<from>-<to>` header.
- The answer must be `206 Partial Content` with a `Content-Range` that names exactly the requested bytes, a matching
  length, and no `Content-Encoding`. A `200` with the whole file, any other range, or a compressed body is refused
  with `network.cdnError` (exit 5) after retries.
- Multi-range requests (several ranges in one request, answered as `multipart/byteranges`) are used only when the
  launcher enables them with `new HttpStorageProvider(uri, supportsMultiRange: true)` (CLI: `--multi-range`). The
  default is one range per request.

Bunny behaviour is **unverified: measure it with a test patch before relying on it.** No measurement of single-range
or multi-range behaviour through a Bunny pull zone is recorded for 1.0, so keep the default
`supportsMultiRange: false` unless your own test shows multi-range works. To check your setup, publish a version and
patch an empty folder from the public URL:

```bash
chunkferry patch --url https://my-shard.b-cdn.net/prod/ --install ./bunny-test --trusted-key chunkferry-signing.key.pub.pem
```

It succeeds only if every range was answered exactly. Then try `--multi-range` into another empty folder: if the host
does not honour it, the patch still succeeds and reports `multirange-unsupported`, and you keep multi-range off.

## 6. Never compress `bundles/`

Do not enable compression or image and content optimisation (for example Bunny Optimizer, or edge rules that change
bodies) for `bundles/` or `chunks.bin.zst`. Bundles are already zstd-compressed, and a compressed range response no
longer matches the byte offsets the manifest records, so ChunkFerry refuses it (`network.cdnError`). Nothing may
rewrite `channel.json`, `manifest.json.zst` or the `.sig` files either: any byte change breaks the signature.

## 7. Cost notes

The pull zone bills for data delivered to players, and the origin bills for storage (and, in setup A, for its own
requests and egress to Bunny). Published versions never change, so they can stay cached at Bunny's edge for as long
as Bunny keeps them, and cache hits do not reach the origin. Old versions stay at the origin until you
delete them (`rollback` needs them). Check current pricing; this guide does not quote numbers.

See also: [signing and keys](signing-and-keys.md), [troubleshooting](troubleshooting.md#server-ignores-ranges).
