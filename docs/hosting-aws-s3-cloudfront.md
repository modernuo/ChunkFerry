# Hosting on AWS S3 + CloudFront

`chunkferry publish` uploads to an S3 bucket, and players download through a CloudFront distribution in front of it.
Players' launchers only read from the CloudFront URL; they never need AWS credentials.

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

1. Create an S3 bucket (for example `my-shard`) in the region you want. It can stay private: block public access and
   let CloudFront read it through an origin access control.
2. Create a CloudFront distribution with the bucket as its origin. Its domain (`dxxxxxxxx.cloudfront.net`) or a custom
   domain you attach to it is the public URL.
3. Create an IAM user (or role) for publishing and give it access to this bucket only: `s3:PutObject`, `s3:GetObject`
   and `s3:AbortMultipartUpload` on `arn:aws:s3:::my-shard/*`, and `s3:ListBucket` on `arn:aws:s3:::my-shard`.
   `publish` reads back what is already uploaded (to skip it and to detect a conflicting build), and without
   `s3:ListBucket` S3 answers a missing object with `403` instead of `404`. Create an access key for it: these are
   the credentials `chunkferry publish` needs.
4. Add a [lifecycle rule](https://docs.aws.amazon.com/AmazonS3/latest/userguide/mpu-abort-incomplete-mpu-lifecycle-config.html) with
   **Delete incomplete multipart uploads** after 7 days. `publish` removes the parts of an upload that fails, but cannot when
   the connection or the credentials are gone.

## 2. CLI profile values

| Option | Value |
|---|---|
| `--endpoint` | `https://s3.<region>.amazonaws.com`, for example `https://s3.eu-central-1.amazonaws.com` |
| `--bucket` | The bucket name, for example `my-shard`. |
| `--region` | The bucket's region, for example `eu-central-1` (the default `auto` is for R2; set it for S3). |
| `--public-url` | The CloudFront URL, for example `https://dxxxxxxxx.cloudfront.net` or your custom domain. |
| `--prefix` | Optional: a folder inside the bucket. The public URL must then point at that folder. |

```bash
chunkferry init --endpoint https://s3.eu-central-1.amazonaws.com --bucket my-shard --region eu-central-1 \
  --public-url https://patch.example.com
```

(or the same options on `init --quickstart`, see the [quickstart](quickstart.md#publish-to-your-cdn)).
Credentials: `CHUNKFERRY_S3_ACCESS_KEY` / `CHUNKFERRY_S3_SECRET_KEY`, or the prompt in `publish`
([credentials](quickstart.md#credentials)). The launcher's channel URL is then
`https://patch.example.com/prod/`.

### Temporary credentials

Temporary credentials (an assumed role, AWS SSO, a GitHub Actions role) have three parts. Set all three:
`CHUNKFERRY_S3_ACCESS_KEY`, `CHUNKFERRY_S3_SECRET_KEY` and `CHUNKFERRY_S3_SESSION_TOKEN`. The prompt in `publish` does
not ask for a session token, and `chunkferry` does not read the `AWS_*` variables. Treat the token like the secret key.

In GitHub Actions a role means you store no AWS keys. Create an IAM role that trusts GitHub's OIDC provider for your
repository, give it the permissions from step 1, and pass its credentials to `publish`:

```yaml
permissions:
  id-token: write   # lets the job ask for the role
  contents: read

steps:
  # ... check out, restore the workspace, build the version ...
  - id: aws
    uses: aws-actions/configure-aws-credentials@v6
    with:
      role-to-assume: arn:aws:iam::123456789012:role/publish-my-shard
      aws-region: eu-central-1
      output-credentials: true
  - run: chunkferry publish --version "$VERSION" --json
    env:
      CHUNKFERRY_S3_ACCESS_KEY: ${{ steps.aws.outputs.aws-access-key-id }}
      CHUNKFERRY_S3_SECRET_KEY: ${{ steps.aws.outputs.aws-secret-access-key }}
      CHUNKFERRY_S3_SESSION_TOKEN: ${{ steps.aws.outputs.aws-session-token }}
      CHUNKFERRY_SIGNING_KEY: ${{ secrets.CHUNKFERRY_SIGNING_KEY }}
```

The credentials last one hour by default. If they expire during a publish, it stops, and players keep the previous
version. Get new credentials and run the same command: files that are already uploaded are skipped. For a long first
upload, set `role-duration-seconds` (the role's maximum session duration must allow it).

## 3. CORS

Not required. Launchers are native programs, not web pages, and CORS only applies to browsers. No CORS configuration
is needed on the bucket or the distribution.

## 4. Cache rules

`publish` sets a `Cache-Control` header on every object it uploads, and S3 serves it back to CloudFront:

| Objects | `Cache-Control` | Why |
|---|---|---|
| `bundles/*.cfb`, `chunks.bin.zst`, `versions/<v>/manifest.json.zst` | `public, max-age=31536000, immutable` (one year) | A published version never changes; a new build is a new version folder. |
| `channel.json`, `channel.json.sig`, `manifest.json.zst.sig` | `no-cache` | `channel.json` is the pointer that moves on every publish; signatures can be replaced when you rotate keys. |

Use a CloudFront cache policy that honours the origin's `Cache-Control` headers. Do not use a policy whose minimum
TTL forces caching of `channel.json` or the `.sig` files, or players keep seeing the old version after a publish.
`chunkferry` does not create CloudFront invalidations; if you ever cache `channel.json` anyway, invalidate it by hand
after each publish.

## 5. Range requests

What ChunkFerry requires (enforced by the client and covered by its tests):

- Each bundle read is an HTTP `GET` with one `Range: bytes=<from>-<to>` header.
- The answer must be `206 Partial Content` with a `Content-Range` that names exactly the requested bytes, a matching
  length, and no `Content-Encoding`. A `200` with the whole file, any other range, or a compressed body is refused
  with `network.cdnError` (exit 5) after retries.
- Multi-range requests (several ranges in one request, answered as `multipart/byteranges`) are used only when the
  launcher enables them with `new HttpStorageProvider(uri, supportsMultiRange: true)` (CLI: `--multi-range`). The
  default is one range per request.

S3 + CloudFront behaviour is **unverified: measure it with a test patch before relying on it.** No measurement of
single-range or multi-range behaviour through CloudFront is recorded for 1.0, so keep the default
`supportsMultiRange: false` unless your own test shows multi-range works. To check your setup, publish a version and
patch an empty folder from the public URL:

```bash
chunkferry patch --url https://patch.example.com/prod/ --install ./cf-test --trusted-key chunkferry-signing.key.pub.pem
```

It succeeds only if every range was answered exactly. Then try `--multi-range` into another empty folder: if the host
does not honour it, the patch still succeeds and reports `multirange-unsupported`, and you keep multi-range off.

## 6. Never compress `bundles/`

Turn off **Compress objects automatically** for the cache behaviour that serves `bundles/` and `chunks.bin.zst` (or for
the whole distribution), and do not attach functions that rewrite response bodies. Bundles are already
zstd-compressed, and a compressed range response no longer matches the byte offsets the manifest records, so
ChunkFerry refuses it (`network.cdnError`). Nothing may rewrite `channel.json`, `manifest.json.zst` or the `.sig` files
either: any byte change breaks the signature.

## 7. Cost notes

S3 bills for storage and requests, and CloudFront for data transferred to players and for requests. A player's update
is a small number of range requests over large, rarely changing bundles, so transfer out grows with your player count.
Old versions stay in the bucket until you delete them (`republish` copies their bundles). Check AWS's current pricing; this guide
does not quote numbers.

See also: [signing and keys](signing-and-keys.md), [troubleshooting](troubleshooting.md#server-ignores-ranges).
