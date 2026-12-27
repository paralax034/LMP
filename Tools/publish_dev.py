#!/usr/bin/env python3
# -*- coding: utf-8 -*-

"""
LMP Standalone Dev Build & Release Publisher.
Publishes the existing GitHub dev rolling release and versioned snapshots.
Optional Google Drive publishing reuses the same built archives via a locally configured rclone remote.
"""

import sys
import os
import re
import shutil
import subprocess
import zipfile
import json
import argparse
import hashlib
import base64
from dataclasses import dataclass
import tempfile
from pathlib import Path
from datetime import datetime, timezone

tools_dir = Path(__file__).resolve().parent
if str(tools_dir) not in sys.path:
    sys.path.insert(0, str(tools_dir))

from common import Color, get_project_root, print_banner

def resolve_7zip() -> str:
    candidates = [
        shutil.which("7z"),
        r"C:\Program Files\7-Zip\7z.exe",
        os.path.expandvars(r"%ProgramFiles%\7-Zip\7z.exe"),
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\7-Zip\7z.exe"),
        r"C:\Program Files (x86)\7-Zip\7z.exe"
    ]
    for c in candidates:
        if c and os.path.isfile(c):
            return c
    print(f"{Color.RED}[ERROR] 7-Zip executable (7z.exe) not found. Please install 7-Zip or add it to PATH.{Color.RESET}")
    sys.exit(1)

def resolve_gh() -> str:
    gh_cmd = shutil.which("gh")
    if gh_cmd:
        return gh_cmd

    local_gh = Path(os.path.expandvars(r"%LOCALAPPDATA%\Programs\gh\gh.exe"))
    if local_gh.is_file():
        return str(local_gh)

    raise PublishError("GitHub CLI (gh) is required. Install it from https://cli.github.com/ first.")

def run_cmd(cmd: list, cwd: Path, error_msg: str):
    res = subprocess.run(cmd, cwd=str(cwd))
    if res.returncode != 0:
        raise PublishError(f"{error_msg} (exit code {res.returncode})")



class PublishError(RuntimeError):
    """A failed publish stage; local artifacts remain available for retry."""


DRIVE_DEST_ENV = "LMP_DRIVE_DEST"
MANIFEST_NAME = "manifest.json"
LOCAL_ATTESTATION_NAME = "manifest.json.sig"
LOCAL_ATTESTATION_DOMAIN = b"LMP package manifest v1\0"
DRIVE_LATEST_NAME = "latest.json"
# Match the updater's UpdateManifest.cs contract.
MAX_RELEASE_ARCHIVE_SIZE = 512 * 1024 * 1024
DRIVE_ID_PATTERN = r"[A-Za-z0-9_-]{10,200}"
RESOURCE_KEY_PATTERN = r"[A-Za-z0-9_-]{1,200}"


def resolve_rclone() -> str:
    candidates = [
        shutil.which("rclone"),
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\rclone\rclone.exe"),
    ]
    for candidate in candidates:
        if candidate and os.path.isfile(candidate):
            return candidate
    raise PublishError("rclone is not installed or on PATH. See https://rclone.org/install/")


def drive_destination() -> str:
    # Only a configured named remote and a dedicated folder, not a local path,
    # URL, remote root, or inline rclone connection string.
    destination = os.environ.get(DRIVE_DEST_ENV, "").strip()
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]+:[^:\\\r\n]+", destination):
        raise PublishError(f"Set {DRIVE_DEST_ENV} to a named rclone remote/folder (e.g. lmpdrive:LMP-Releases).")
    folder = destination.split(":", 1)[1]
    if any(part in ("", ".", "..") or part != part.strip() or any(ch in part for ch in "*?[]{}")
           for part in folder.split("/")):
        raise PublishError(f"{DRIVE_DEST_ENV} must name a dedicated folder, not a root, glob or relative traversal.")
    return destination + "/dev"


def capture_cmd(cmd: list, cwd: Path, error_msg: str, env: dict | None = None,
                input_data: bytes | None = None) -> bytes:
    result = subprocess.run(cmd, cwd=str(cwd), capture_output=True, env=env, input=input_data)
    if result.returncode:
        # Never echo arbitrary command output (it may contain credential details).
        raise PublishError(f"{error_msg} (exit code {result.returncode})")
    return result.stdout


def verify_drive_remote(rclone: str, root: Path, destination: str) -> None:
    name = destination.split(":", 1)[0] + ":"
    # Exact backend filter returns only configured Drive remote names. No config dump.
    remotes = capture_cmd([rclone, "listremotes", "--type", "drive", "--exact"], root,
                          "Could not enumerate configured Google Drive remotes").decode("utf-8").splitlines()
    if name not in remotes:
        raise PublishError("The chosen destination must be a configured Google Drive (drive) remote.")


REQUIRED_RUNTIME_FILES = (
    "LMP.exe", "quickjs_bridge.dll", "opus.dll", "av_libglesv2.dll",
    "e_sqlite3.dll", "libHarfBuzzSharp.dll", "libSkiaSharp.dll",
)


def verify_publish_output(root: Path, directory: Path, commit_count: str, short_hash: str, commit_sha: str) -> None:
    for name in REQUIRED_RUNTIME_FILES:
        path = directory / name
        if directory.is_symlink() or path.is_symlink() or not path.is_file() or path.stat().st_size <= 0:
            raise PublishError(f"Native publish output is missing or empty: {directory.name}/{name}")
    # Windows version resource is read without launching the binary. The current build
    # enables Git version information, including the full SourceRevisionId.
    version = capture_cmd(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
         "(Get-Item -LiteralPath $env:LMP_PUBLISH_EXE).VersionInfo.ProductVersion"],
        root, "Could not read the Native AOT executable's version resource",
        env={**os.environ, "LMP_PUBLISH_EXE": str(directory / "LMP.exe")}).decode("ascii").strip()
    if not version.endswith(f".{commit_count}+{short_hash}.{commit_sha}"):
        raise PublishError(f"Native publish output does not match HEAD: {directory.name}. Build the intended commit first.")


def verify_release_zip(path: Path) -> None:
    try:
        with zipfile.ZipFile(path, "r") as archive:
            names = archive.namelist()
            if len(names) != len(set(names)):
                raise PublishError("Release ZIP contains duplicate file names.")
            for name in REQUIRED_RUNTIME_FILES:
                if name not in names or archive.getinfo(name).is_dir() or archive.getinfo(name).file_size <= 0:
                    raise PublishError(f"Release ZIP is missing required file: {name}")
            if archive.testzip() is not None:
                raise PublishError("Release ZIP failed integrity verification.")
    except (OSError, zipfile.BadZipFile) as ex:
        raise PublishError("Release ZIP cannot be read.") from ex


def file_metadata(path: Path) -> dict:
    if path.is_symlink() or not path.is_file():
        raise PublishError(f"Missing regular artifact: {path.name}")
    digest = hashlib.sha256()
    size = 0
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            size += len(chunk)
            digest.update(chunk)
    return {"size": size, "sha256": digest.hexdigest()}


def build_manifest(repo_slug: str, commit_count: int, commit_sha: str, full_version: str,
                   artifacts: list[Path], manifest_path: Path, signed_build: bool = False) -> dict:
    manifest = {
        "schemaVersion": 1,
        "channel": "dev",
        "repository": repo_slug,
        "version": full_version,
        "commitCount": commit_count,
        "commitSha": commit_sha,
        "architecture": "win-x64",
        "signedBuild": signed_build,
        "artifacts": [
            {
                "name": path.name,
                "path": f"versions/{full_version}/{path.name}",
                **file_metadata(path),
            }
            for path in artifacts
        ],
    }
    # Deterministic metadata: retries and identical builds have the same manifest.
    validate_manifest(manifest)
    manifest_path.write_bytes((json.dumps(manifest, indent=2, ensure_ascii=True) + "\n").encode("utf-8"))
    return manifest


def validate_manifest(manifest: dict) -> None:
    if not isinstance(manifest, dict):
        raise PublishError("Invalid release manifest.")
    version = manifest.get("version")
    commit_count = manifest.get("commitCount")
    commit_sha = manifest.get("commitSha")
    if (manifest.get("schemaVersion") != 1 or manifest.get("channel") != "dev"
            or manifest.get("architecture") != "win-x64"
            or not re.fullmatch(r"[A-Za-z0-9._-]+/[A-Za-z0-9._-]+", str(manifest.get("repository", "")))
            or type(commit_count) is not int or commit_count < 1
            or not isinstance(version, str) or not re.fullmatch(r"[1-9][0-9]*-[0-9a-f]{7,64}", version)
            or not isinstance(commit_sha, str) or not re.fullmatch(r"[0-9a-f]{40,64}", commit_sha)
            or version.split("-", 1)[0] != str(commit_count)
            or not commit_sha.startswith(version.split("-", 1)[1])):
        raise PublishError("Invalid release manifest identity.")

    required = {f"LMP-Release-v{version}.7z", f"LMP-Release-v{version}.zip"}
    allowed = required | {f"LMP-Debug-v{version}.7z"}
    entries = manifest.get("artifacts")
    if not isinstance(entries, list):
        raise PublishError("Missing versioned artifacts in manifest.")
    names = set()
    for entry in entries:
        if not isinstance(entry, dict):
            raise PublishError("Invalid artifact in manifest.")
        name = entry.get("name")
        if (not isinstance(name, str) or name not in allowed or name in names
                or entry.get("path") != f"versions/{version}/{name}"
                or type(entry.get("size")) is not int or entry["size"] <= 0
                or not re.fullmatch(r"[0-9a-f]{64}", str(entry.get("sha256", "")))):
            raise PublishError("Invalid artifact name, size, or SHA-256 in manifest.")
        if name in required and entry["size"] > MAX_RELEASE_ARCHIVE_SIZE:
            raise PublishError(f"Release archive exceeds the updater's 512 MiB limit: {name}")
        names.add(name)
    if not required <= names:
        raise PublishError("The Release ZIP and 7z are both required.")


def read_manifest(raw: bytes) -> dict:
    try:
        manifest = json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeError) as ex:
        raise PublishError("Invalid release manifest JSON.") from ex
    validate_manifest(manifest)
    return manifest


def verify_local_artifacts(artifacts_dir: Path, manifest: dict) -> None:
    for entry in manifest["artifacts"]:
        actual = file_metadata(artifacts_dir / entry["name"])
        if actual["size"] != entry["size"] or actual["sha256"] != entry["sha256"]:
            raise PublishError(f"Artifact changed since packaging: {entry['name']}. Rebuild deliberately; do not mirror.")


def drive_listing(rclone: str, root: Path, directory: str, hashes: bool = False) -> dict:
    args = [rclone, "lsjson", directory]
    if hashes:
        args += ["--hash", "--hash-type", "sha256"]
    try:
        entries = json.loads(capture_cmd(args, root, "Could not list dedicated Drive release folder"))
        result = {}
        for entry in entries:
            name = entry["Name"]
            if name in result:
                raise PublishError(f"Duplicate Drive entry '{name}'. Resolve manually; no automatic deletion.")
            result[name] = entry
        return result
    except (ValueError, TypeError, KeyError) as ex:
        raise PublishError("Invalid Drive directory listing.") from ex


def verify_drive_file(rclone: str, root: Path, directory: str, name: str,
                      listed: dict, expected: dict) -> None:
    entry = listed.get(name, {})
    if entry.get("IsDir") or entry.get("Size") != expected["size"]:
        raise PublishError(f"Drive verification failed (missing file or size mismatch): {name}")
    hashes = entry.get("Hashes") or {}
    sha = next((v for k, v in hashes.items()
                if k.casefold().replace("-", "") == "sha256" and v), None)
    if sha is None:
        # Google Drive usually supplies SHA-256; if missing, verify downloaded bytes.
        output = capture_cmd([rclone, "hashsum", "sha256", f"{directory}/{name}", "--download"],
                             root, f"Could not verify Drive SHA-256 for {name}").decode("utf-8")
        lines = output.splitlines()
        sha = lines[0].split()[0] if len(lines) == 1 and lines[0].split() else None
    if not isinstance(sha, str) or sha.casefold() != expected["sha256"]:
        raise PublishError(f"Drive verification failed (SHA-256 mismatch): {name}")


def check_drive_latest(rclone: str, root: Path, destination: str, manifest: dict) -> None:
    latest = drive_listing(rclone, root, destination).get(DRIVE_LATEST_NAME)
    if latest is None:
        return
    if latest.get("IsDir"):
        raise PublishError("Drive latest.json is not a file. Refusing to overwrite it.")
    existing = read_manifest(capture_cmd([rclone, "cat", f"{destination}/{DRIVE_LATEST_NAME}"], root,
                                         "Could not read the previous Drive manifest"))
    if existing["repository"] != manifest["repository"]:
        raise PublishError("Drive folder belongs to a different repository.")
    if (existing["commitCount"] > manifest["commitCount"]
            or (existing["commitCount"] == manifest["commitCount"] and existing != manifest)):
        raise PublishError("Drive latest.json already points to a newer or conflicting version; refusing rollback.")



def resolve_openssl() -> str:
    # Git for Windows includes OpenSSL. Do not select an arbitrary openssl.exe
    # earlier on PATH or download additional signing tools from the publisher.
    git = shutil.which("git")
    candidates = [
        Path(git).parent.parent / "usr" / "bin" / "openssl.exe" if git else None,
        Path(os.path.expandvars(r"%ProgramFiles%\Git\usr\bin\openssl.exe")),
        Path(os.path.expandvars(r"%LOCALAPPDATA%\Programs\Git\usr\bin\openssl.exe")),
    ]
    for candidate in candidates:
        if candidate and candidate.is_file():
            return str(candidate)
    raise PublishError("Git for Windows OpenSSL is required to sign the Drive update manifest.")


@dataclass(frozen=True)
class SigningKey:
    openssl: str
    private_path: Path
    public_der: bytes


def load_signing_key(root: Path, openssl: str, private_path: Path, expected_public: bytes) -> SigningKey:
    # Only public SPKI bytes are returned by OpenSSL. Never read the private key
    # into Python, print it, or copy it into a release artifact.
    try:
        private_path = private_path.resolve(strict=True)
        if private_path.is_relative_to(root.resolve()) or not private_path.is_file():
            raise PublishError("Signing key must be a regular file outside the repository.")
    except OSError as ex:
        raise PublishError("Missing or unavailable local update signing key.") from ex

    public_der = capture_cmd([openssl, "pkey", "-in", str(private_path), "-passin", "pass:",
                              "-pubout", "-outform", "DER"], root, "Could not derive signing public key")
    # Standard uncompressed prime256v1 (P-256) SubjectPublicKeyInfo.
    p256_spki_prefix = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d03010703420004")
    if len(public_der) != 91 or not public_der.startswith(p256_spki_prefix):
        raise PublishError("The update signing key must be ECDSA P-256.")
    if public_der != expected_public:
        raise PublishError("Signing key does not match the repository's pinned update public key.")
    return SigningKey(openssl, private_path, public_der)


def publisher_folder() -> Path:
    return Path(os.path.expandvars(r"%LOCALAPPDATA%\LMP-Publisher")).resolve()


def prepare_signing(root: Path) -> SigningKey:
    public_path = root / "Core" / "Integrations" / "Updates" / "DriveUpdatePublicKey.spki"
    try:
        expected = base64.b64decode(public_path.read_text(encoding="ascii").strip(), validate=True)
    except (OSError, ValueError, UnicodeError) as ex:
        raise PublishError("Missing or invalid pinned Drive update public key.") from ex
    private_path = Path(os.path.expandvars(os.environ.get(
        "LMP_UPDATE_SIGNING_KEY", r"%LOCALAPPDATA%\LMP-Publisher\update-signing.pem"))).expanduser()
    if (not private_path.is_absolute() or private_path.is_symlink()
            or private_path.resolve().parent != publisher_folder()):
        raise PublishError("The signing key must be within the protected local LMP-Publisher folder.")
    return load_signing_key(root, resolve_openssl(), private_path, expected)


def sign_payload(root: Path, signer: SigningKey, payload: bytes) -> bytes:
    signature = capture_cmd([signer.openssl, "dgst", "-sha256", "-sign", str(signer.private_path),
                             "-passin", "pass:", "-binary"], root, "Could not sign update manifest",
                            input_data=payload)
    # ECDSA DSASignature (DER SEQUENCE of two INTEGERs), not IEEE-P1363.
    if not signature.startswith(b"\x30") or len(signature) > 80:
        raise PublishError("OpenSSL returned an invalid ECDSA DER signature.")
    return signature


def verify_signature(root: Path, signer: SigningKey, payload: bytes, signature: bytes) -> None:
    with tempfile.TemporaryDirectory(prefix="lmp-update-verify-") as directory:
        public_path = Path(directory) / "public.der"
        signature_path = Path(directory) / "signature.der"
        public_path.write_bytes(signer.public_der)
        signature_path.write_bytes(signature)
        capture_cmd([signer.openssl, "dgst", "-sha256", "-verify", str(public_path), "-keyform", "DER",
                     "-signature", str(signature_path)], root, "Update manifest signature verification failed",
                    input_data=payload)


def read_bounded_local_file(path: Path, limit: int) -> bytes:
    if path.is_symlink() or not path.is_file():
        raise PublishError(f"Missing or unsafe local package file: {path.name}. Run the dual publish task.")
    with path.open("rb") as stream:
        raw = stream.read(limit + 1)
    if not raw or len(raw) > limit:
        raise PublishError(f"Invalid local package file size: {path.name}.")
    return raw


def attest_local_manifest(root: Path, signer: SigningKey, artifacts_dir: Path, manifest: dict) -> None:
    # Only the fresh clean build stage calls this. Never sign a manifest loaded
    # from a retry directory; compare against the just-built in-memory metadata.
    raw = read_bounded_local_file(artifacts_dir / MANIFEST_NAME, MAX_SIGNED_MANIFEST_BYTES)
    if manifest.get("signedBuild") is not True or raw != (json.dumps(manifest, indent=2, ensure_ascii=True) + "\n").encode("utf-8"):
        raise PublishError("Local package manifest changed before attestation.")
    verify_local_artifacts(artifacts_dir, manifest)
    signature = sign_payload(root, signer, LOCAL_ATTESTATION_DOMAIN + raw)
    verify_signature(root, signer, LOCAL_ATTESTATION_DOMAIN + raw, signature)
    path = artifacts_dir / LOCAL_ATTESTATION_NAME
    if path.exists() or path.is_symlink():
        raise PublishError("Unexpected existing local package attestation; do not overwrite it.")
    with path.open("xb") as stream:
        stream.write(signature)


def read_attested_manifest(root: Path, signer: SigningKey, artifacts_dir: Path) -> dict:
    raw = read_bounded_local_file(artifacts_dir / MANIFEST_NAME, MAX_SIGNED_MANIFEST_BYTES)
    signature = read_bounded_local_file(artifacts_dir / LOCAL_ATTESTATION_NAME, 80)
    verify_signature(root, signer, LOCAL_ATTESTATION_DOMAIN + raw, signature)
    manifest = strict_json(raw)
    validate_manifest(manifest)
    if manifest.get("signedBuild") is not True:
        raise PublishError("Only a previously verified clean signed build may be mirrored. Run the dual publish task.")
    return manifest


SIGNED_VERSION_NAME = "manifest.signed.json"
SIGNED_LATEST_NAME = "latest.signed.json"
MAX_SIGNED_MANIFEST_BYTES = 96 * 1024
MAX_SIGNED_PAYLOAD_BYTES = 48 * 1024


def signed_payload_identity(payload: dict) -> dict:
    # Creation time is metadata, not asset identity. A valid existing version
    # envelope keeps its original time and nondeterministic ECDSA signature.
    identity = {key: value for key, value in payload.items() if key != "created_utc"}
    identity["assets"] = sorted(({**asset, "resource_key": asset.get("resource_key")}
                                  for asset in payload["assets"]), key=lambda asset: asset["name"])
    return identity


def strict_json(raw: bytes) -> dict:
    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError("Duplicate JSON property")
            result[key] = value
        return result

    def reject_constant(_):
        raise ValueError("Non-standard JSON constant")

    return json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object, parse_constant=reject_constant)


def validate_signed_payload(payload: dict) -> None:
    if not isinstance(payload, dict) or set(payload) != {
        "schema", "channel", "commit_count", "commit_sha", "version", "created_utc", "assets"
    }:
        raise PublishError("Invalid signed update manifest schema.")
    version = payload["version"]
    count = payload["commit_count"]
    sha = payload["commit_sha"]
    created = payload["created_utc"]
    if (type(payload["schema"]) is not int or payload["schema"] != 1 or payload["channel"] != "dev"
            or type(count) is not int or not 1 <= count <= 2_147_483_647
            or not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{40}", sha)
            or not isinstance(version, str) or not re.fullmatch(r"[1-9][0-9]*-[0-9a-f]{7,40}", version)
            or version.split("-", 1)[0] != str(count) or not sha.startswith(version.split("-", 1)[1])
            or not isinstance(created, str)
            or not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,6})?Z", created)):
        raise PublishError("Invalid signed update manifest identity.")
    try:
        datetime.fromisoformat(created)
    except ValueError as ex:
        raise PublishError("Invalid signed update creation time.") from ex

    expected = {f"LMP-Release-v{version}.zip", f"LMP-Release-v{version}.7z"}
    if not isinstance(payload["assets"], list) or len(payload["assets"]) != 2:
        raise PublishError("Signed manifest must contain exactly the versioned Release ZIP and 7z.")
    names, ids = set(), set()
    for asset in payload["assets"]:
        if not isinstance(asset, dict) or set(asset) not in (
            {"name", "size", "sha256", "drive_id"}, {"name", "size", "sha256", "drive_id", "resource_key"}
        ):
            raise PublishError("Invalid signed release asset schema.")
        name, file_id, resource_key = asset["name"], asset["drive_id"], asset.get("resource_key")
        if (not isinstance(name, str) or name not in expected or name in names
                or type(asset["size"]) is not int or not 0 < asset["size"] <= MAX_RELEASE_ARCHIVE_SIZE
                or not isinstance(asset["sha256"], str) or not re.fullmatch(r"[0-9a-f]{64}", asset["sha256"])
                or not isinstance(file_id, str) or not re.fullmatch(DRIVE_ID_PATTERN, file_id)
                or file_id in ids or (resource_key is not None and
                    (not isinstance(resource_key, str) or not re.fullmatch(RESOURCE_KEY_PATTERN, resource_key)))):
            raise PublishError("Invalid signed release asset metadata.")
        names.add(name)
        ids.add(file_id)


def encode_signed_envelope(root: Path, signer: SigningKey, payload: dict) -> bytes:
    validate_signed_payload(payload)
    # Sign the exact UTF-8 bytes that are embedded, not re-serialized JSON.
    data = json.dumps(payload, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode("utf-8")
    if not 0 < len(data) <= MAX_SIGNED_PAYLOAD_BYTES:
        raise PublishError("Signed update payload exceeds size limit.")
    signature = sign_payload(root, signer, data)
    verify_signature(root, signer, data, signature)
    return (json.dumps({"payload": base64.b64encode(data).decode("ascii"),
                        "signature": base64.b64encode(signature).decode("ascii")},
                       separators=(",", ":")) + "\n").encode("utf-8")


def decode_signed_envelope(root: Path, signer: SigningKey, raw: bytes) -> dict:
    if not 0 < len(raw) <= MAX_SIGNED_MANIFEST_BYTES:
        raise PublishError("Signed update manifest exceeds size limit.")
    try:
        envelope = strict_json(raw)
        if not isinstance(envelope, dict) or set(envelope) != {"payload", "signature"}:
            raise ValueError("Invalid signed envelope")
        payload_bytes = base64.b64decode(envelope["payload"], validate=True)
        signature = base64.b64decode(envelope["signature"], validate=True)
        if not signature.startswith(b"\x30") or len(signature) > 80 or not 0 < len(payload_bytes) <= MAX_SIGNED_PAYLOAD_BYTES:
            raise ValueError("Invalid ECDSA DER signature or payload size")
    except (TypeError, ValueError, UnicodeError) as ex:
        raise PublishError("Malformed signed update manifest.") from ex
    # Do not interpret untrusted payload JSON before authenticity is established.
    verify_signature(root, signer, payload_bytes, signature)
    try:
        payload = strict_json(payload_bytes)
    except (TypeError, ValueError, UnicodeError) as ex:
        raise PublishError("Malformed authenticated update payload.") from ex
    validate_signed_payload(payload)
    return payload


def read_drive_signed(rclone: str, root: Path, signer: SigningKey, directory: str,
                      name: str) -> tuple[bytes, dict] | None:
    entry = drive_listing(rclone, root, directory).get(name)
    if entry is None:
        return None
    if entry.get("IsDir") or type(entry.get("Size")) is not int or not 0 < entry["Size"] <= MAX_SIGNED_MANIFEST_BYTES:
        raise PublishError(f"Invalid Drive signed manifest object: {name}")
    raw = capture_cmd([rclone, "cat", f"{directory}/{name}", "--count", str(MAX_SIGNED_MANIFEST_BYTES + 1)],
                      root, f"Could not read Drive signed manifest: {name}")
    if len(raw) != entry["Size"]:
        raise PublishError(f"Signed Drive manifest size mismatch: {name}")
    return raw, decode_signed_envelope(root, signer, raw)


def check_signed_latest(rclone: str, root: Path, signer: SigningKey, dedicated_root: str,
                        manifest: dict, expected: dict | None = None) -> tuple[bytes, dict] | None:
    latest = read_drive_signed(rclone, root, signer, dedicated_root, SIGNED_LATEST_NAME)
    if latest is None:
        return None
    _, payload = latest
    if payload["commit_count"] > manifest["commitCount"]:
        raise PublishError("Signed Drive latest already points to a newer version; refusing rollback.")
    if payload["commit_count"] < manifest["commitCount"]:
        return None

    # Check same-version collisions before any uploads, then also bind precise object IDs.
    local_assets = {entry["name"]: (entry["size"], entry["sha256"])
                    for entry in manifest["artifacts"] if entry["name"].startswith("LMP-Release-")}
    remote_assets = {entry["name"]: (entry["size"], entry["sha256"]) for entry in payload["assets"]}
    if (payload["version"] != manifest["version"] or payload["commit_sha"] != manifest["commitSha"]
            or local_assets != remote_assets or
            (expected is not None and signed_payload_identity(payload) != signed_payload_identity(expected))):
        raise PublishError("Signed Drive latest contains a conflicting same-version release.")
    return latest


def build_signed_payload(rclone: str, root: Path, version_dir: str, manifest: dict) -> dict:
    assets = []
    for entry in manifest["artifacts"]:
        name = entry["name"]
        if not name.startswith("LMP-Release-"):
            continue
        try:
            stat = json.loads(capture_cmd(
                [rclone, "lsjson", f"{version_dir}/{name}", "--stat", "--hash", "--hash-type", "sha256"],
                root, f"Could not bind verified Drive object ID: {name}"))
        except (ValueError, TypeError) as ex:
            raise PublishError(f"Invalid Drive object metadata: {name}") from ex
        if not isinstance(stat, dict) or stat.get("Name") != name:
            raise PublishError(f"Unexpected Drive object identity: {name}")
        verify_drive_file(rclone, root, version_dir, name, {name: stat}, entry)
        if not stat.get("ID"):
            # Some backend stat responses omit IDs. Use one exact-name listing,
            # and verify the returned object rather than ever signing a missing ID.
            try:
                listed = strict_json(capture_cmd(
                    [rclone, "lsjson", version_dir, "--files-only", "--max-depth", "1",
                     "--include", name, "--hash", "--hash-type", "sha256"],
                    root, f"Could not bind Drive file ID from exact-name listing: {name}"))
            except (ValueError, UnicodeError) as ex:
                raise PublishError(f"Invalid Drive file ID listing: {name}") from ex
            if (not isinstance(listed, list) or len(listed) != 1 or not isinstance(listed[0], dict)
                    or listed[0].get("Name") != name):
                raise PublishError(f"Ambiguous Drive file ID listing: {name}")
            stat = listed[0]
            verify_drive_file(rclone, root, version_dir, name, {name: stat}, entry)
        # Optional resource key is included only if the backend supplies it explicitly.
        assets.append({"name": name, "size": entry["size"], "sha256": entry["sha256"],
                       "drive_id": stat.get("ID"), "resource_key": stat.get("ResourceKey")})
    payload = {"schema": 1, "channel": "dev", "commit_count": manifest["commitCount"],
               "commit_sha": manifest["commitSha"], "version": manifest["version"],
               "created_utc": datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z"),
               "assets": sorted(assets, key=lambda asset: asset["name"])}
    validate_signed_payload(payload)
    return payload


def prepare_signed_version(rclone: str, root: Path, signer: SigningKey, artifacts_dir: Path,
                           version_dir: str, dedicated_root: str, manifest: dict) -> tuple[Path, dict]:
    expected = build_signed_payload(rclone, root, version_dir, manifest)
    existing = read_drive_signed(rclone, root, signer, version_dir, SIGNED_VERSION_NAME)
    latest = check_signed_latest(rclone, root, signer, dedicated_root, manifest, expected)
    local_path = artifacts_dir / SIGNED_VERSION_NAME
    if local_path.is_symlink():
        raise PublishError("Unsafe local signed manifest path.")
    if existing is not None:
        raw, payload = existing
    elif latest is not None:
        raw, payload = latest
    elif local_path.is_file():
        raw = local_path.read_bytes()
        payload = decode_signed_envelope(root, signer, raw)
    else:
        raw = encode_signed_envelope(root, signer, expected)
        payload = expected
    if signed_payload_identity(payload) != signed_payload_identity(expected):
        raise PublishError("Existing signed version manifest conflicts with verified Drive assets.")

    # Only public bytes are saved inside the ignored package directory. Preserve
    # the exact existing remote envelope for idempotent mirror-only retries.
    local_path.write_bytes(raw)
    if existing is None:
        run_cmd([rclone, "copyto", str(local_path), f"{version_dir}/{SIGNED_VERSION_NAME}",
                 "--immutable", "--checksum"], root, "Drive signed version upload failed")
    readback = read_drive_signed(rclone, root, signer, version_dir, SIGNED_VERSION_NAME)
    if readback is None or readback[0] != raw:
        raise PublishError("Drive signed version read-back differs from verified envelope.")
    return local_path, payload


def publish_signed_latest(rclone: str, root: Path, signer: SigningKey, dedicated_root: str,
                          local_path: Path, payload: dict, manifest: dict) -> None:
    same_version = check_signed_latest(rclone, root, signer, dedicated_root, manifest, payload)
    if same_version is not None:
        return  # Authenticated exact release already published; do not rewrite a random DER signature.
    raw = local_path.read_bytes()
    if decode_signed_envelope(root, signer, raw) != payload:
        raise PublishError("Local signed envelope changed before rolling publish.")
    run_cmd([rclone, "copyto", str(local_path), f"{dedicated_root}/{SIGNED_LATEST_NAME}", "--checksum"],
            root, "Drive signed latest upload failed")
    readback = read_drive_signed(rclone, root, signer, dedicated_root, SIGNED_LATEST_NAME)
    if readback is None or readback[0] != raw:
        raise PublishError("Drive signed latest read-back differs from verified envelope.")


def read_approved_folder_id() -> str:
    path = publisher_folder() / "drive-update-source.json"

    def folder_id_only(pairs):
        values = [value for name, value in pairs if name == "folder_id"]
        if len(values) > 1:
            raise ValueError("Duplicate folder_id")
        # No other field (including API key) is retained or printed.
        return values[0] if values else None

    try:
        with path.open("r", encoding="utf-8-sig") as stream:
            folder_id = json.load(stream, object_pairs_hook=folder_id_only)
    except (ValueError, OSError, UnicodeError) as ex:
        raise PublishError("Missing or invalid local approved Drive folder configuration.") from ex
    if not isinstance(folder_id, str) or not re.fullmatch(DRIVE_ID_PATTERN, folder_id):
        raise PublishError("The approved Drive folder ID is missing or invalid.")
    return folder_id


def verify_approved_folder(rclone: str, root: Path, destination: str, approved_folder_id: str) -> None:
    if not isinstance(approved_folder_id, str) or not re.fullmatch(DRIVE_ID_PATTERN, approved_folder_id):
        raise PublishError("The approved Drive folder ID is missing or invalid.")
    dedicated_root = destination.rsplit("/", 1)[0]
    remote, path = dedicated_root.split(":", 1)
    parent, _, name = path.rpartition("/")
    # Drive lsjson --stat can omit directory IDs. Query exactly the folder name
    # in its parent; no sibling names are logged or selected.
    try:
        entries = strict_json(capture_cmd(
            [rclone, "lsjson", f"{remote}:{parent}", "--dirs-only", "--max-depth", "1",
             "--include", name + "/"], root, "Could not verify the dedicated Drive folder ID"))
    except (ValueError, UnicodeError) as ex:
        raise PublishError("Invalid dedicated Drive folder metadata.") from ex
    if (not isinstance(entries, list) or len(entries) != 1 or not isinstance(entries[0], dict)
            or entries[0].get("Name") != name or entries[0].get("IsDir") is not True
            or entries[0].get("ID") != approved_folder_id):
        raise PublishError("Selected Drive folder does not match the locally approved update folder ID.")


def publish_drive(rclone: str, root: Path, artifacts_dir: Path, destination: str, manifest: dict,
                  signer: SigningKey, approved_folder_id: str) -> None:
    if read_attested_manifest(root, signer, artifacts_dir) != manifest:
        raise PublishError("Local attested manifest changed during publication.")
    verify_local_artifacts(artifacts_dir, manifest)
    verify_drive_remote(rclone, root, destination)
    verify_approved_folder(rclone, root, destination, approved_folder_id)

    # Drive is the public update mirror: only Release packages. The existing
    # optional Debug package remains GitHub-only and is never sent here.
    manifest = {**manifest, "artifacts": [entry for entry in manifest["artifacts"]
                                         if entry["name"].startswith("LMP-Release-")]}
    validate_manifest(manifest)
    manifest_path = artifacts_dir / "drive-manifest.json"
    if manifest_path.is_symlink():
        raise PublishError("Unsafe local Drive manifest path.")
    manifest_path.write_bytes((json.dumps(manifest, indent=2, ensure_ascii=True) + "\n").encode("utf-8"))

    dedicated_root = destination.rsplit("/", 1)[0]
    run_cmd([rclone, "mkdir", destination], root, "Could not prepare dedicated Drive release folder")
    check_drive_latest(rclone, root, destination, manifest)
    check_signed_latest(rclone, root, signer, dedicated_root, manifest)

    version_dir = f"{destination}/versions/{manifest['version']}"
    for entry in manifest["artifacts"]:
        name = entry["name"]
        print(f">>> Drive snapshot: {name}")
        run_cmd([rclone, "copyto", str(artifacts_dir / name), f"{version_dir}/{name}",
                 "--immutable", "--checksum"], root, f"Drive versioned upload failed: {name}")

    listed = drive_listing(rclone, root, version_dir, hashes=True)
    for entry in manifest["artifacts"]:
        verify_drive_file(rclone, root, version_dir, entry["name"], listed, entry)

    # The immutable version manifest is committed only after its archive contents are verified.
    run_cmd([rclone, "copyto", str(manifest_path), f"{version_dir}/{MANIFEST_NAME}",
             "--immutable", "--checksum"], root, "Drive version manifest upload failed")
    verify_drive_file(rclone, root, version_dir, MANIFEST_NAME,
                      drive_listing(rclone, root, version_dir, hashes=True), file_metadata(manifest_path))

    signed_path, signed_payload = prepare_signed_version(
        rclone, root, signer, artifacts_dir, version_dir, dedicated_root, manifest)

    # Do not let a mirror-only retry for an older version move either rolling pointer backwards.
    check_drive_latest(rclone, root, destination, manifest)
    check_signed_latest(rclone, root, signer, dedicated_root, manifest, signed_payload)
    run_cmd([rclone, "copyto", str(manifest_path), f"{destination}/{DRIVE_LATEST_NAME}", "--checksum"],
            root, "Drive latest manifest upload failed")
    verify_drive_file(rclone, root, destination, DRIVE_LATEST_NAME,
                      drive_listing(rclone, root, destination, hashes=True), file_metadata(manifest_path))
    # Root signed pointer is the updater entry point and always the last publication step.
    publish_signed_latest(rclone, root, signer, dedicated_root, signed_path, signed_payload, manifest)


def github_json(gh: str, root: Path, endpoint: str, label: str, allow_missing: bool = False) -> dict | None:
    result = subprocess.run([gh, "api", "--include", endpoint], cwd=str(root), capture_output=True)
    # Distinguish an actually absent object from loss of auth/network/rate limits.
    data = result.stdout.replace(b"\r\n", b"\n")
    header, separator, body = data.partition(b"\n\n")
    status = re.match(rb"HTTP/\S+ (\d{3})\b", header)
    if allow_missing and status and status.group(1) == b"404":
        return None
    if result.returncode or not separator or not status or status.group(1) != b"200":
        raise PublishError(f"Could not query GitHub {label} (exit code {result.returncode}).")
    try:
        data = json.loads(body)
        if not isinstance(data, dict):
            raise ValueError("Expected object")
        return data
    except ValueError as ex:
        raise PublishError(f"Invalid GitHub metadata for {label}.") from ex


def github_release(gh: str, root: Path, repo_slug: str, tag: str) -> dict | None:
    release = github_json(gh, root, f"repos/{repo_slug}/releases/tags/{tag}", f"release '{tag}'", allow_missing=True)
    if release is not None and (release.get("tag_name") != tag or not isinstance(release.get("assets"), list)):
        raise PublishError(f"Invalid GitHub release metadata for '{tag}'.")
    return release


def github_tag_commit(gh: str, root: Path, repo_slug: str, tag: str) -> str | None:
    reference = github_json(gh, root, f"repos/{repo_slug}/git/ref/tags/{tag}",
                            f"tag '{tag}'", allow_missing=True)
    if reference is None:
        return None
    if reference.get("ref") != f"refs/tags/{tag}":
        raise PublishError(f"GitHub tag identity mismatch: {tag}")
    obj = reference.get("object")
    for _ in range(8):  # Lightweight tag, or a bounded chain of annotated tags.
        sha = obj.get("sha") if isinstance(obj, dict) else None
        if not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{40,64}", sha):
            break
        if obj.get("type") == "commit":
            return sha
        if obj.get("type") != "tag":
            break
        annotated = github_json(gh, root, f"repos/{repo_slug}/git/tags/{sha}", "annotated tag")
        if annotated.get("sha") != sha:
            break
        obj = annotated.get("object")
    raise PublishError(f"Could not establish the commit of GitHub tag '{tag}'.")


def verify_snapshot_tag(gh: str, root: Path, repo_slug: str, tag: str, commit_sha: str,
                        allow_creation: bool = False) -> None:
    target = github_tag_commit(gh, root, repo_slug, tag)
    if target is None and allow_creation:
        # Create the exact missing ref atomically; POST fails if it appeared meanwhile.
        # Never update or force an existing ref.
        capture_cmd([gh, "api", "--method", "POST", f"repos/{repo_slug}/git/refs",
                     "-f", f"ref=refs/tags/{tag}", "-f", f"sha={commit_sha}"],
                    root, f"Could not create GitHub snapshot tag '{tag}'")
        target = github_tag_commit(gh, root, repo_slug, tag)
    if target != commit_sha:
        raise PublishError(f"GitHub snapshot tag '{tag}' does not point to the exact build commit.")


def github_assets(release: dict) -> dict:
    assets = {}
    for entry in release["assets"]:
        name = entry["name"]
        if name in assets:
            raise PublishError(f"Duplicate GitHub release asset '{name}'.")
        assets[name] = entry
    return assets


def verify_github_asset(gh: str, root: Path, repo_slug: str, tag: str, path: Path,
                        uploaded: dict, expected: dict) -> None:
    if uploaded.get("size") != expected["size"]:
        raise PublishError(f"GitHub snapshot differs or is incomplete: {path.name} ({tag}).")
    digest = uploaded.get("digest")
    if digest:
        if digest.lower() != f"sha256:{expected['sha256']}":
            raise PublishError(f"GitHub snapshot SHA-256 mismatch: {path.name} ({tag}).")
        return
    # Older releases/API responses may not include a digest. Read back that one
    # public project artifact and compare bytes; never blindly overwrite it.
    with tempfile.TemporaryDirectory(prefix="lmp-release-verify-") as directory:
        run_cmd([gh, "release", "download", tag, "--repo", repo_slug, "--pattern", path.name,
                 "--dir", directory], root, f"Could not verify GitHub asset {path.name}")
        if file_metadata(Path(directory) / path.name) != expected:
            raise PublishError(f"GitHub snapshot SHA-256 mismatch: {path.name} ({tag}).")


def publish_github_release(gh: str, root: Path, repo_slug: str, tag: str, title: str, notes: str,
                           files: list[Path], commit_sha: str, immutable: bool,
                           expected_metadata: dict | None = None) -> None:
    actual = {path.name: file_metadata(path) for path in files}
    metadata = expected_metadata if expected_metadata is not None else actual
    if actual != metadata:
        raise PublishError(f"Local GitHub assets changed after packaging ({tag}).")
    existing = github_release(gh, root, repo_slug, tag)
    if immutable:
        verify_snapshot_tag(gh, root, repo_slug, tag, commit_sha, allow_creation=existing is None)
    if existing is None:
        command = [gh, "release", "create", tag, *map(str, files), "--repo", repo_slug,
                   "--target", commit_sha, "--title", title, "--prerelease", "--notes", notes]
        if immutable:
            command.append("--verify-tag")
        run_cmd(command, root, f"GitHub release creation failed: {tag}")
    else:
        assets = github_assets(existing)
        if immutable:
            # Commit counts can collide across unrelated histories. Do not touch
            # any versioned release already holding assets from a different build.
            if any(re.match(r"^LMP-(Release|Debug)-v", name) and name not in metadata
                   for name in assets):
                raise PublishError(f"GitHub snapshot tag '{tag}' already contains unrelated versioned assets.")
            if not any(path.name in assets for path in files) and existing.get("name") != title:
                raise PublishError(f"GitHub snapshot tag '{tag}' has no matching assets or build title; refusing to adopt it.")
            # Validate every existing member before uploading even a missing member.
            for path in files:
                if path.name in assets:
                    verify_github_asset(gh, root, repo_slug, tag, path, assets[path.name], metadata[path.name])
        for path in files:
            if immutable and path.name in assets:
                continue
            command = [gh, "release", "upload", tag, str(path), "--repo", repo_slug]
            if not immutable:
                command.append("--clobber")  # Only the existing rolling alias is intentionally mutable.
            run_cmd(command, root, f"GitHub asset upload failed: {path.name} ({tag})")
        run_cmd([gh, "release", "edit", tag, "--repo", repo_slug, "--title", title,
                 "--notes", notes, "--prerelease"], root, f"GitHub release edit failed: {tag}")

    verified = github_release(gh, root, repo_slug, tag)
    if verified is None:
        raise PublishError(f"GitHub release disappeared before verification: {tag}")
    assets = github_assets(verified)
    for path in files:
        verify_github_asset(gh, root, repo_slug, tag, path, assets.get(path.name, {}), metadata[path.name])
    if immutable:
        verify_snapshot_tag(gh, root, repo_slug, tag, commit_sha)


def prune_github_history(gh: str, root: Path, repo_slug: str, retention: int) -> None:
    # Legacy GitHub-only retention remains unchanged. Dual publishing never calls this.
    rel_list = json.loads(capture_cmd([gh, "release", "list", "--repo", repo_slug, "--limit", "100",
                                      "--json", "tagName"], root, "Could not list GitHub history"))
    snapshots = [r["tagName"] for r in rel_list if re.fullmatch(r"dev-\d+", r.get("tagName", ""))]
    for tag in snapshots[retention:]:
        print(f"{Color.YELLOW}>>> Pruning obsolete snapshot release: {tag}{Color.RESET}")
        run_cmd([gh, "release", "delete", tag, "--repo", repo_slug, "-y", "--cleanup-tag"],
                root, f"GitHub history pruning failed: {tag}")


def check_artifacts_dir(root: Path, artifacts_dir: Path) -> None:
    if artifacts_dir.resolve() != root.resolve() / "publish-dev" or artifacts_dir.is_symlink():
        raise PublishError("Unsafe local artifact directory.")


def clean_artifacts_dir(root: Path, artifacts_dir: Path) -> None:
    check_artifacts_dir(root, artifacts_dir)
    if artifacts_dir.exists():
        shutil.rmtree(artifacts_dir)
    artifacts_dir.mkdir(parents=True, exist_ok=True)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Publish local LMP dev build artifacts.")
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--release-only", action="store_true")
    parser.add_argument("--skip-tests", action="store_true")
    parser.add_argument("--retention", type=int, default=10, help="GitHub-only history retention")
    destinations = parser.add_mutually_exclusive_group()
    destinations.add_argument("--drive", action="store_true", help="Publish to GitHub and Google Drive")
    destinations.add_argument("--drive-only", action="store_true", help="Retry Drive using saved publish-dev manifest")
    args = parser.parse_args(argv)
    if args.retention < 0:
        parser.error("--retention must be non-negative")
    if args.drive_only and (args.skip_build or args.skip_tests or args.release_only):
        parser.error("--drive-only always reuses exactly the previous manifest and archives")
    if args.drive and args.skip_build:
        parser.error("A signed dual publication requires a fresh clean build; use --drive-only to retry the verified package.")

    root = get_project_root()
    artifacts_dir = root / "publish-dev"
    try:
        rclone = resolve_rclone() if args.drive or args.drive_only else None
        destination = drive_destination() if rclone else None
        signer = prepare_signing(root) if rclone else None
        approved_folder_id = read_approved_folder_id() if rclone else None
        if args.drive_only:
            check_artifacts_dir(root, artifacts_dir)
            manifest = read_attested_manifest(root, signer, artifacts_dir)
            print(f">>> Retrying Drive version {manifest['version']} from local archives; no build or GitHub changes.")
            publish_drive(rclone, root, artifacts_dir, destination, manifest, signer, approved_folder_id)
            print(f"{Color.GREEN}Google Drive: verified; GitHub: not attempted.{Color.RESET}")
            return 0
        if rclone:
            verify_drive_remote(rclone, root, destination)
            verify_approved_folder(rclone, root, destination, approved_folder_id)
        return publish_dev(args, root, artifacts_dir, rclone, destination, signer, approved_folder_id)
    except (PublishError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as ex:
        print(f"{Color.RED}[ERROR] {ex}{Color.RESET}")
        if args.drive_only:
            print("Google Drive: failed or incomplete; GitHub: not attempted. Local artifacts retained.")
        return 1


def verify_clean_signed_source(root: Path, expected_sha: str | None = None) -> None:
    status = capture_cmd(["git", "status", "--porcelain=v1", "--untracked-files=normal"], root,
                         "Could not verify clean Git working tree")
    if status.strip():
        raise PublishError("Signed release must be built from a clean Git working tree. Commit intended changes first.")
    if expected_sha is not None:
        actual = capture_cmd(["git", "rev-parse", "HEAD"], root, "Could not verify unchanged HEAD").decode("ascii").strip()
        if actual != expected_sha:
            raise PublishError("HEAD changed while preparing the signed release. Rebuild the intended commit.")


def publish_dev(args, root: Path, artifacts_dir: Path, rclone: str | None,
                destination: str | None, signer: SigningKey | None = None,
                approved_folder_id: str | None = None) -> int:
    # Even direct calls cannot begin a dual release without a validated signer and folder.
    if rclone:
        if signer is None or approved_folder_id is None:
            raise PublishError("Google Drive publication requires a validated signing key and approved folder.")
        if args.skip_build:
            raise PublishError("Signed dual publication requires a fresh clean build.")
        verify_clean_signed_source(root)
    skip_build = args.skip_build
    release_only = args.release_only
    skip_tests = args.skip_tests
    retention_count = args.retention

    seven_zip = resolve_7zip()
    gh = resolve_gh()
    auth_check = subprocess.run([gh, "auth", "status"], cwd=str(root), capture_output=True)
    if auth_check.returncode != 0:
        print(f"{Color.YELLOW}Authentication required. Running 'gh auth login'...{Color.RESET}")
        run_cmd([gh, "auth", "login"], root, "GitHub authentication failed")

    repo_data = json.loads(capture_cmd([gh, "repo", "view", "--json", "owner,name"], root,
                                      "Could not resolve current GitHub repository"))
    repo_slug = f"{repo_data['owner']['login']}/{repo_data['name']}"
    if not re.fullmatch(r"[A-Za-z0-9._-]+/[A-Za-z0-9._-]+", repo_slug):
        raise PublishError("Invalid GitHub repository identity.")
    commit_count = capture_cmd(["git", "rev-list", "--count", "HEAD"], root, "Could not resolve commit count").decode("ascii").strip()
    short_hash = capture_cmd(["git", "rev-parse", "--short=7", "HEAD"], root, "Could not resolve short commit hash").decode("ascii").strip()
    commit_sha = capture_cmd(["git", "rev-parse", "HEAD"], root, "Could not resolve commit hash").decode("ascii").strip()
    if (not re.fullmatch(r"[1-9][0-9]*", commit_count)
            or not re.fullmatch(r"[0-9a-f]{7,64}", short_hash)
            or not re.fullmatch(r"[0-9a-f]{40,64}", commit_sha)
            or not commit_sha.startswith(short_hash)):
        raise PublishError("Invalid Git commit identity.")
    if rclone:
        if len(commit_sha) != 40 or int(commit_count) > 2_147_483_647:
            raise PublishError("Git commit identity is outside the signed update manifest schema.")
        verify_clean_signed_source(root, commit_sha)
    full_version = f"{commit_count}-{short_hash}"
    history_tag = f"dev-{commit_count}"
    latest_tag = "dev"

    clean_artifacts_dir(root, artifacts_dir)
    print_banner(
        f"LMP Dev Deployment Pipeline: v{full_version}",
        {
            "Snapshot Tag": history_tag,
            "Floating Tag": latest_tag,
            "Release Only": release_only,
            "Skip Build": skip_build,
            "Skip Tests": skip_tests
        }
    )

    build_script = root / "build.py"
    if not skip_build:
        if not release_only:
            # Debug-канал публикуется как Native AOT: тестеры получают тот же рантайм, что и в Release, плюс консоль логов и тест-раннер.
            print(f"{Color.YELLOW}>>> Compiling Debug (Native AOT publish)...{Color.RESET}")
            run_cmd([sys.executable, str(build_script), "aot-debug", "nopause"], root, "Debug Native AOT publish failed")

            # Гейт качества до Release-публикации: Unit-тесты прогоняются на уже собранном AOT-бинарнике без пересборки.
            if not skip_tests:
                print(f"{Color.YELLOW}>>> Running Unit tests under Native AOT...{Color.RESET}")
                run_cmd([sys.executable, str(build_script), "aot-test", "--category=Unit", "run", "nobuild", "nopause"], root, "Native AOT unit tests failed")

        print(f"{Color.YELLOW}>>> Compiling Release (Native AOT publish)...{Color.RESET}")
        run_cmd([sys.executable, str(build_script), "publish", "nopause"], root, "Native AOT publish failed")

    publish_dir = root / "publish"
    debug_dir = root / "publish-aot-debug"
    verify_publish_output(root, publish_dir, commit_count, short_hash, commit_sha)
    if not release_only:
        verify_publish_output(root, debug_dir, commit_count, short_hash, commit_sha)

    versioned_release_7z = artifacts_dir / f"LMP-Release-v{full_version}.7z"
    print(f"{Color.YELLOW}>>> Packing Release package (LZMA2 Ultra, 64MB dict)...{Color.RESET}")
    run_cmd([seven_zip, "a", "-t7z", "-m0=lzma2", "-mx=9", "-md=64m", "-mfb=64", "-ms=on", "-mmt=8", str(versioned_release_7z), f"{publish_dir}/*"], root, "Release archiving failed")

    versioned_release_zip = artifacts_dir / f"LMP-Release-v{full_version}.zip"
    print(f"{Color.YELLOW}>>> Packing Release package (Standard ZIP for auto-updater)...{Color.RESET}")
    shutil.make_archive(str(artifacts_dir / f"LMP-Release-v{full_version}"), 'zip', publish_dir)
    verify_release_zip(versioned_release_zip)
    run_cmd([seven_zip, "t", str(versioned_release_7z)], root, "Release 7z integrity test failed")

    versioned_files = [versioned_release_7z, versioned_release_zip]
    versioned_debug_7z = artifacts_dir / f"LMP-Debug-v{full_version}.7z"

    if not release_only and debug_dir.exists():
        print(f"{Color.YELLOW}>>> Packing Debug package (LZMA2 Fast, 16MB dict)...{Color.RESET}")
        # Нативный PDB AOT-бинарника весит сотни мегабайт и нужен только для разбора дампов, поэтому остаётся локально в publish-aot-debug.
        run_cmd([seven_zip, "a", "-t7z", "-m0=lzma2", "-mx=5", "-md=16m", "-ms=on", "-mmt=8", "-xr!*.pdb", str(versioned_debug_7z), f"{debug_dir}/*"], root, "Debug archiving failed")
        run_cmd([seven_zip, "t", str(versioned_debug_7z)], root, "Debug 7z integrity test failed")
        versioned_files.append(versioned_debug_7z)

    latest_release_7z = artifacts_dir / "LMP-Release-latest.7z"
    shutil.copy2(versioned_release_7z, latest_release_7z)

    latest_release_zip = artifacts_dir / "LMP-Release-latest.zip"
    shutil.copy2(versioned_release_zip, latest_release_zip)

    latest_files = [latest_release_7z, latest_release_zip]

    if versioned_debug_7z.exists():
        latest_debug_7z = artifacts_dir / "LMP-Debug-latest.7z"
        shutil.copy2(versioned_debug_7z, latest_debug_7z)
        latest_files.append(latest_debug_7z)

    # One package set, shared by both publishers. Keep it even if one destination fails.
    # A signed retry accepts only packages recorded by this verified clean build.
    if rclone:
        verify_clean_signed_source(root, commit_sha)
    manifest = build_manifest(repo_slug, int(commit_count), commit_sha, full_version,
                              versioned_files, artifacts_dir / MANIFEST_NAME, signed_build=bool(rclone))
    if rclone:
        attest_local_manifest(root, signer, artifacts_dir, manifest)

    history_notes = (
        f"**Snapshot dev build for testing and rollback**\n\n"
        f"| Parameter | Value |\n|---|---|\n"
        f"| Version | `{full_version}` |\n"
        f"| Architecture | Native AOT (win-x64) |\n"
        f"| Tag | `{history_tag}` |\n"
        f"| Commit | `{short_hash}` |\n"
        f"| Total Commits | {commit_count} |\n\n"
        f"Latest rolling release is permanently accessible at [`{latest_tag}`](https://github.com/{repo_slug}/releases/tag/{latest_tag}).\n"
    )

    latest_notes = (
        f"# 🎵 LMP Dev Build (Latest)\n\n"
        f"Automated rolling pre-release based on **Native AOT**. Asset URLs in this release remain permanent.\n\n"
        f"| Parameter | Value |\n|---|---|\n"
        f"| Latest Version | `{full_version}` |\n"
        f"| Architecture | Native AOT (win-x64) |\n"
        f"| Commit Number | `{commit_count}` |\n"
        f"| Snapshot Tag | [`{history_tag}`](https://github.com/{repo_slug}/releases/tag/{history_tag}) |\n"
        f"| Updated At | {datetime.now(timezone.utc).strftime('%Y-%m-%d %H:%M UTC')} |\n\n"
        f"### 📥 Permanent Download Links:\n"
        f"- **[Download LMP-Release-latest.zip](https://github.com/{repo_slug}/releases/download/{latest_tag}/LMP-Release-latest.zip)** — Native In-App Updater Package (Fast Extraction)\n"
        f"- **[Download LMP-Release-latest.7z](https://github.com/{repo_slug}/releases/download/{latest_tag}/LMP-Release-latest.7z)** — Native AOT Standalone (Maximum LZMA2 Compression)\n"
        f"- **[Download LMP-Debug-latest.7z](https://github.com/{repo_slug}/releases/download/{latest_tag}/LMP-Debug-latest.7z)** — Debug build (Native AOT) with logging console and test runner\n"
    )

    versioned_metadata = {entry["name"]: {"size": entry["size"], "sha256": entry["sha256"]}
                          for entry in manifest["artifacts"]}
    latest_metadata = {latest.name: versioned_metadata[versioned.name]
                       for versioned, latest in zip(versioned_files, latest_files, strict=True)}

    github_ok = False
    drive_ok = False
    try:
        print(f"{Color.GREEN}>>> Publishing immutable snapshot '{history_tag}'...{Color.RESET}")
        publish_github_release(gh, root, repo_slug, history_tag, f"Dev Build v{full_version}",
                               history_notes, versioned_files, commit_sha, immutable=True,
                               expected_metadata=versioned_metadata)
        print(f"{Color.GREEN}>>> Updating rolling release '{latest_tag}'...{Color.RESET}")
        publish_github_release(gh, root, repo_slug, latest_tag, "LMP Dev Build (Latest)",
                               latest_notes, latest_files, commit_sha, immutable=False,
                               expected_metadata=latest_metadata)
        github_ok = True
        if not rclone:
            try:
                prune_github_history(gh, root, repo_slug, retention_count)
            except (PublishError, ValueError, OSError) as ex:
                print(f"{Color.YELLOW}[WARN] GitHub history rotation incomplete: {ex}{Color.RESET}")
        else:
            print("Dual publishing: keeping all GitHub and Drive versioned history.")
    except (PublishError, OSError, ValueError, subprocess.SubprocessError) as ex:
        print(f"{Color.RED}[ERROR] GitHub publication failed or incomplete: {ex}{Color.RESET}")

    if rclone:
        try:
            print(f">>> Publishing same verified archives to Google Drive...")
            publish_drive(rclone, root, artifacts_dir, destination, manifest, signer, approved_folder_id)
            drive_ok = True
        except (PublishError, OSError, ValueError, subprocess.SubprocessError) as ex:
            print(f"{Color.RED}[ERROR] Google Drive publication failed or incomplete: {ex}{Color.RESET}")

    print()
    print(f"GitHub: {'verified' if github_ok else 'failed or incomplete'}")
    print(f"Google Drive: {('verified' if drive_ok else 'failed or incomplete') if rclone else 'not requested'}")
    if github_ok:
        print(f" Latest : https://github.com/{repo_slug}/releases/tag/{latest_tag}")
        print(f" History: https://github.com/{repo_slug}/releases/tag/{history_tag}")
    if rclone and not drive_ok:
        print("Retry Google Drive only: python Tools/publish_dev.py --drive-only")
    print(f"Local package set and manifest retained: {artifacts_dir}")
    return 0 if github_ok and (not rclone or drive_ok) else 1


if __name__ == "__main__":
    sys.exit(main())
