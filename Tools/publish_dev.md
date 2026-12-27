# Local dev release publishing

The existing VS Code task **publish: dev (GitHub)** preserves the GitHub rolling `dev` release
and `dev-<commit count>` snapshots. Matching existing snapshot assets are reused; conflicting
versioned assets are never overwritten. The existing GitHub-only retention remains (default 10).

## One-time Google Drive setup (Windows)

This is optional; the GitHub-only task needs no Drive configuration.

1. Install the official rclone executable from [rclone downloads](https://rclone.org/downloads/)
   and follow [Windows installation](https://rclone.org/install/). Make it available as
   `rclone.exe` on PATH, or put it in `%LOCALAPPDATA%\Programs\rclone\rclone.exe`.
2. Follow [rclone Google Drive configuration](https://rclone.org/drive/#making-your-own-client-id)
   to create your own Desktop OAuth client with the Google Drive API enabled.
   The shared rclone Drive OAuth client is being retired during 2026 per rclone's documentation.
   Run `rclone config` (or `& "$env:LOCALAPPDATA\Programs\rclone\rclone.exe" config` if using the portable path),
   create a named Google Drive remote (e.g. `lmpdrive`),
   provide your own Desktop client information locally in rclone, and choose the
   `drive.file` scope (files/folders created by that app only). Complete the Google authorization
   in your browser yourself. Do not copy tokens, credentials, or the rclone config into LMP,
   its Git repository, task arguments, screenshots, or chat.
3. Under the same remote/client ID, create a dedicated folder with rclone, for example:

   ```powershell
   # If rclone is on PATH, use rclone directly instead.
   & "$env:LOCALAPPDATA\Programs\rclone\rclone.exe" mkdir lmpdrive:LMP-Releases
   [Environment]::SetEnvironmentVariable("LMP_DRIVE_DEST", "lmpdrive:LMP-Releases", "User")
   ```

   Restart VS Code after setting the user environment variable. For immediate CLI use in the
   current terminal, set `$env:LMP_DRIVE_DEST = "lmpdrive:LMP-Releases"` as well.
   Use your own folder name. With [the drive.file scope](https://rclone.org/drive/#drivefile),
   folders made via the Drive website or another OAuth client may be invisible to rclone:
   create this one using your configured remote, not via a different app. The destination
   is a named remote and folder, never a secret or an OAuth connection string. The publisher
   checks that it is a configured Google Drive backend, not a local drive or alias.
   The owner-approved folder ID must match the dedicated folder (authenticated Drive
   stat): LMP keeps the approved `folder_id` in the protected local
   `%LOCALAPPDATA%\LMP-Publisher\drive-update-source.json`. The publisher reads that
   field only; it does not use or print the API key from the local setup.

## One-time update signing setup

Dual publication and Drive-only retry require Git for Windows (its bundled OpenSSL) and the
owner's persistent, protected ECDSA P-256 PEM key at
`%LOCALAPPDATA%\LMP-Publisher\update-signing.pem` (or another absolute key-file path
within that same protected directory via `LMP_UPDATE_SIGNING_KEY`). Do not create a
replacement key for every release.
The publisher never reads or exports the private key contents; it invokes OpenSSL locally
and checks its derived public SPKI against the shared tracked public key
`Core/Integrations/Updates/DriveUpdatePublicKey.spki`. Missing, wrong, or unavailable
keys fail before publication. Keep the publisher folder and private key backed up securely
with restrictive Windows ACLs (only the owner, SYSTEM and administrators should have access);
a different filename in that folder must have the same protection. The public SPKI is safe to
commit, but the private PEM and OAuth credentials must never be
committed, uploaded, or sent in chat.

## Publish from VS Code

- **publish: dev (GitHub + Drive)** (`python Tools/publish_dev.py --drive`):
  run the existing Native AOT build/test and archive steps once, then publish the same
  Release archive bytes to both destinations. Signed dual publication requires a clean
  committed Git working tree and a fresh build; a dirty tree, changed HEAD or
  `--drive --skip-build` is refused. The publisher checks the current Windows runtime
  file set, ZIP/7z integrity, the 512 MiB maximum per Release archive, and embedded
   executable version against HEAD. The existing
  optional Debug package is published only on GitHub (not the public update mirror).
  Unlike the GitHub-only task, dual publishing
  does not prune history on either destination.
- **publish: retry Drive (no build)** (`python Tools/publish_dev.py --drive-only`):
  retry Drive using the exact saved `publish-dev/manifest.json`, its local detached signature
  `publish-dev/manifest.json.sig`, and versioned archives from a previously verified clean dual
  build. The fresh build creates this local attestation before either destination is published;
  its signed bytes are `b"LMP package manifest v1\0"` followed by the exact manifest bytes.
  Drive-only retries verify it against the pinned key before accepting archive hashes and never
  sign a new local attestation. Missing, modified, or old unsigned/GitHub-only package sets cannot
  be promoted to a signed update, even if unsigned archive hashes were recalculated. No build,
  GitHub changes, or new local archive generation. The attestation remains local; it is not the
  public signed update envelope. Conflicting snapshots or a newer Drive pointer also fail closed.
- Run publish tasks sequentially (one publisher at a time; no cross-publisher atomic compare-and-swap).
  Do not rerun the full build
  over the same version to repair a failed mirror; use the retry task rather than destroying
  the saved package set. Every publish prints separate destination results and a nonzero
  exit status for a requested destination that did not complete.

Drive layout within the dedicated folder:

```text
latest.signed.json                # authenticated updater entry point at folder root
dev/
  latest.json                     # legacy unsigned human-readable metadata
  versions/<commit count>-<short SHA>/
    LMP-Release-v<version>.zip
    LMP-Release-v<version>.7z
    manifest.json
    manifest.signed.json         # immutable signed Release manifest
```

Versioned Drive files use `rclone copyto --immutable --checksum`; existing content is not
clobbered. SHA-256 and size for every archive are checked against the local manifest using
remote metadata (or a readback hash if unavailable). The immutable version manifest is uploaded
after archive verification. Each Release file's authenticated `rclone lsjson --stat`
object ID, size and SHA-256 are checked again before signing. Debug archives are neither
uploaded to Drive nor included in its manifests. The immutable `manifest.signed.json` is uploaded and authenticated
by reading it back. The legacy `dev/latest.json` is updated next, and the root
`latest.signed.json` is the final publication step and is also read back and verified.
An older or conflicting same-commit manifest is rejected. Retries reuse an already valid
immutable signed envelope rather than overwriting it with a new nondeterministic ECDSA
signature. The script never uses sync/delete to rotate Drive builds or change sharing
permissions. The old GitHub release links/aliases remain separate and unchanged in shape.

### Signed wire contract (schema 1)

The UTF-8 envelope is JSON containing exactly two Base64 strings:

```json
{"payload":"<Base64 of the exact UTF-8 payload bytes>","signature":"<Base64 DER ECDSA-P256-SHA256 signature>"}
```

The decoded payload is JSON with snake_case fields:

```json
{
  "schema": 1,
  "channel": "dev",
  "commit_count": 497,
  "commit_sha": "<40 lowercase hex digits>",
  "version": "497-abcdef0",
  "created_utc": "2026-12-27T00:00:00Z",
  "assets": [
    {"name":"LMP-Release-v497-abcdef0.zip","size":1,"sha256":"<64 lowercase hex digits>","drive_id":"<Drive file ID>","resource_key":null},
    {"name":"LMP-Release-v497-abcdef0.7z","size":1,"sha256":"<64 lowercase hex digits>","drive_id":"<Drive file ID>","resource_key":null}
  ]
}
```

Example IDs, sizes and hashes above are placeholders, not actual release metadata.
The verifier must check the signature against the exact decoded payload bytes (never
re-serialize the payload for verification), using the pinned public key and DER
signature format. The signed payload contains opaque Drive file IDs, not generated
download URLs, OAuth tokens or API keys. Each Release archive is limited to 512 MiB.
Drive IDs must have 10–200 characters, optional resource keys 1–200 characters, using
only ASCII letters, digits, hyphens and underscores; the key is null if rclone does not supply it. The legacy `dev/latest.json` remains
unsigned metadata, not authorization for unattended installation.

If you choose to share releases, deliberately configure read access to only the dedicated
release folder/files (never your entire Drive). The publisher does not make any file public
or create share links. A public read endpoint and verification/install integration in LMP
are required for the automatic updater; publishing a signed manifest alone neither enables
public access nor proves that the public route works for every user.

## Offline publisher tests

`python -B Tools/test_publish_dev.py` exercises fake GH/Drive subprocesses and temporary
fixtures, plus real local OpenSSL with a generated ephemeral **test-only** key. It never uses
the production signing key, builds LMP, contacts GitHub or Drive, or changes sharing settings.
