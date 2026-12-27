"""Offline publisher regression tests. All gh/rclone commands are faked."""

import argparse
import base64
import contextlib
import hashlib
import io
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import publish_dev as pub

REAL_SUBPROCESS_RUN = subprocess.run
REAL_CAPTURE_CMD = pub.capture_cmd


def make_package(directory: Path, count: int = 42, sha: str = "a" * 40) -> tuple[dict, list[Path]]:
    directory.mkdir(parents=True, exist_ok=True)
    version = f"{count}-{sha[:7]}"
    files = [directory / f"LMP-Release-v{version}.{extension}" for extension in ("7z", "zip")]
    for index, file in enumerate(files):
        file.write_bytes(f"offline package {index} for {version}".encode("ascii"))
    manifest = pub.build_manifest("owner/project", count, sha, version, files, directory / pub.MANIFEST_NAME,
                                  signed_build=True)
    return manifest, files


class FakeRclone:
    """In-memory Drive tree, never allows real subprocess execution."""
    def __init__(self):
        self.files = {}
        self.dirs = set()
        self.calls = []
        self.fail_suffix = None
        self.omit_hash = False
        self.bad_hash = False
        self.drive_remotes = ["offline-drive:"]
        self.bad_stat_id = False
        self.stat_id_override = None
        self.omit_stat_id = False
        self.duplicate_folder = False
        self.stat_hash_mismatch = False
        self.resource_key = None
        self.folder_id = "approved_folder_fixture_123"

    def __call__(self, cmd, **kwargs):
        if Path(cmd[0]).name.lower() == "openssl.exe":
            # Use real local cryptography and only the explicitly generated ephemeral test key.
            return REAL_SUBPROCESS_RUN(cmd, **kwargs)
        self.calls.append(tuple(cmd))
        assert cmd[0] == "rclone", cmd
        action = cmd[1]

        def result(code=0, output=b""):
            return subprocess.CompletedProcess(cmd, code, stdout=output, stderr=b"")

        if action == "listremotes":
            assert cmd[2:] == ["--type", "drive", "--exact"]
            return result(output=("\n".join(self.drive_remotes) + "\n").encode("utf-8"))
        if action == "mkdir":
            self.dirs.add(cmd[2])
            return result()
        if action == "copyto":
            source, destination = Path(cmd[2]), cmd[3]
            if self.fail_suffix and destination.endswith(self.fail_suffix):
                return result(9)
            content = source.read_bytes()
            if "--immutable" in cmd and destination in self.files and self.files[destination] != content:
                return result(10)
            assert "--checksum" in cmd
            self.files[destination] = content
            parent = destination.rsplit("/", 1)[0]
            self.dirs.add(parent)
            return result()
        if action == "lsjson":
            directory = cmd[2]
            if "--dirs-only" in cmd:
                assert directory == "offline-drive:" and "LMP-Releases/" in cmd
                entry = {"Name": "LMP-Releases", "IsDir": True, "ID": self.folder_id}
                return result(output=json.dumps([entry, entry] if self.duplicate_folder else [entry]).encode())
            if "--stat" in cmd:
                if directory == "offline-drive:LMP-Releases":
                    # Real Google Drive directory stat omits ID.
                    return result(output=json.dumps({"Name": "LMP-Releases", "IsDir": True}).encode())
                content = self.files[directory]
                name = directory.rsplit("/", 1)[1]
                value = hashlib.sha256(content).hexdigest()
                entry = {"Name": name, "Size": len(content), "IsDir": False,
                         "ID": None if self.omit_stat_id or self.bad_stat_id else "object_" + hashlib.sha256(directory.encode()).hexdigest()[:28]}
                if self.stat_id_override is not None:
                    entry["ID"] = self.stat_id_override
                if self.resource_key is not None:
                    entry["ResourceKey"] = self.resource_key
                if not self.omit_hash:
                    entry["Hashes"] = {"SHA-256": "0" * 64 if self.stat_hash_mismatch else value}
                return result(output=json.dumps(entry).encode("utf-8"))
            prefix = directory + "/"
            entries = []
            children = set()
            for filename, content in self.files.items():
                if not filename.startswith(prefix):
                    continue
                relative = filename[len(prefix):]
                if "/" in relative:
                    children.add(relative.split("/", 1)[0])
                    continue
                if "--include" in cmd and relative != cmd[cmd.index("--include") + 1]:
                    continue
                entry = {"Name": relative, "Size": len(content), "IsDir": False,
                         "ID": None if self.bad_stat_id else "object_" + hashlib.sha256(filename.encode()).hexdigest()[:28]}
                if self.resource_key is not None:
                    entry["ResourceKey"] = self.resource_key
                if "--hash" in cmd and not self.omit_hash:
                    value = "0" * 64 if self.bad_hash and relative.endswith(".zip") else hashlib.sha256(content).hexdigest()
                    entry["Hashes"] = {"SHA-256": value}
                entries.append(entry)
            if "--files-only" not in cmd:
                entries += [{"Name": name, "Size": 0, "IsDir": True} for name in sorted(children)]
            return result(output=json.dumps(entries).encode("utf-8"))
        if action == "cat":
            return result(output=self.files[cmd[2]])
        if action == "hashsum":
            assert cmd[2] == "sha256" and "--download" in cmd
            content = self.files[cmd[3]]
            value = hashlib.sha256(content).hexdigest()
            return result(output=f"{value}  {cmd[3].rsplit('/', 1)[1]}\n".encode("ascii"))
        raise AssertionError(f"Unexpected rclone command {cmd}")


class FakeGithub:
    def __init__(self):
        self.releases = {}
        self.calls = []
        self.omit_digest = False
        self.fail_upload = False
        self.tags = {}
        self.annotated = {}

    def __call__(self, cmd, **kwargs):
        self.calls.append(tuple(cmd))
        assert cmd[0] == "gh", cmd

        def result(code=0, output=b""):
            return subprocess.CompletedProcess(cmd, code, stdout=output, stderr=b"")

        if cmd[1] == "api":
            if "--method" in cmd:
                assert cmd[cmd.index("--method") + 1] == "POST"
                assert cmd[cmd.index("--method") + 2].endswith("/git/refs")
                ref = next(x for x in cmd if x.startswith("ref=refs/tags/")).split("/")[-1]
                sha = next(x for x in cmd if x.startswith("sha="))[4:]
                if ref in self.tags:
                    return result(1)
                self.tags[ref] = {"type": "commit", "sha": sha}
                return result()
            endpoint = cmd[-1]
            tag = endpoint.rsplit("/", 1)[1]
            if "/git/ref/tags/" in endpoint:
                if tag not in self.tags:
                    return result(1, b'HTTP/2.0 404 Not Found\r\n\r\n{}')
                return result(output=b"HTTP/2.0 200 OK\r\n\r\n" +
                              json.dumps({"ref": f"refs/tags/{tag}", "object": self.tags[tag]}).encode())
            if "/git/tags/" in endpoint:
                return result(output=b"HTTP/2.0 200 OK\r\n\r\n" +
                              json.dumps(self.annotated[tag]).encode())
            if tag not in self.releases:
                return result(1, b'HTTP/2.0 404 Not Found\r\n\r\n{}')
            assets = [
                {"name": name, "size": len(data),
                 "digest": None if self.omit_digest else "sha256:" + hashlib.sha256(data).hexdigest()}
                for name, data in self.releases[tag].items()
            ]
            return result(output=b"HTTP/2.0 200 OK\r\nContent-Type: application/json\r\n\r\n"
                          + json.dumps({"tag_name": tag, "assets": assets}).encode("utf-8"))
        action, tag = cmd[2:4]
        if action == "create":
            assert tag not in self.releases
            if "--verify-tag" in cmd:
                assert tag in self.tags
            self.releases[tag] = {}
            for name in cmd[4:cmd.index("--repo")]:
                path = Path(name)
                self.releases[tag][path.name] = path.read_bytes()
            return result()
        if action == "upload":
            if self.fail_upload:
                return result(8)
            path = Path(cmd[4])
            if path.name in self.releases[tag] and "--clobber" not in cmd:
                return result(7)
            self.releases[tag][path.name] = path.read_bytes()
            return result()
        if action == "edit":
            return result()
        if action == "download":
            filename = cmd[cmd.index("--pattern") + 1]
            directory = Path(cmd[cmd.index("--dir") + 1])
            (directory / filename).write_bytes(self.releases[tag][filename])
            return result()
        raise AssertionError(f"Unexpected GitHub command {cmd}")


class PublisherTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # Never access the real publishing key. Generate a fresh test-only P-256 key
        # and verify all signatures with the actual bundled Git OpenSSL executable.
        cls.key_temp = tempfile.TemporaryDirectory(prefix="lmp-signing-test-only-")
        cls.addClassCleanup(cls.key_temp.cleanup)
        openssl = pub.resolve_openssl()
        key = Path(cls.key_temp.name) / "ephemeral.pem"
        REAL_SUBPROCESS_RUN([openssl, "genpkey", "-algorithm", "EC", "-pkeyopt",
                             "ec_paramgen_curve:prime256v1", "-out", str(key)], check=True, capture_output=True)
        public = REAL_SUBPROCESS_RUN([openssl, "pkey", "-in", str(key), "-pubout", "-outform", "DER"],
                                     check=True, capture_output=True).stdout
        cls.signer = pub.load_signing_key(Path.cwd(), openssl, key, public)

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="lmp-publisher-fixture-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.artifacts = self.root / "publish-dev"
        self.manifest, self.files = make_package(self.artifacts)
        pub.attest_local_manifest(self.root, self.signer, self.artifacts, self.manifest)
        self.destination = "offline-drive:LMP-Releases/dev"
        self.version_dir = f"{self.destination}/versions/{self.manifest['version']}"
        self.latest = f"{self.destination}/latest.json"
        self.signed_latest = "offline-drive:LMP-Releases/latest.signed.json"
        self.signed_version = f"{self.version_dir}/manifest.signed.json"
        self.approved_folder_id = "approved_folder_fixture_123"

    def test_manifest_validation_and_determinism(self):
        before = (self.artifacts / pub.MANIFEST_NAME).read_bytes()
        same = pub.build_manifest("owner/project", 42, "a" * 40, "42-aaaaaaa",
                                  self.files, self.artifacts / pub.MANIFEST_NAME, signed_build=True)
        self.assertEqual(self.manifest, same)
        self.assertEqual(before, (self.artifacts / pub.MANIFEST_NAME).read_bytes())
        pub.verify_local_artifacts(self.artifacts, same)
        changed = json.loads(before)
        changed["artifacts"][0]["name"] = "../secret"
        with self.assertRaises(pub.PublishError):
            pub.validate_manifest(changed)

    def test_drive_upload_orders_and_idempotent_retry(self):
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            expected = {f"{self.version_dir}/{file.name}": file.read_bytes() for file in self.files}
            manifest_bytes = (self.artifacts / pub.MANIFEST_NAME).read_bytes()
            expected[f"{self.version_dir}/manifest.json"] = manifest_bytes
            expected[self.latest] = manifest_bytes
            signed_bytes = (self.artifacts / pub.SIGNED_VERSION_NAME).read_bytes()
            expected[self.signed_version] = signed_bytes
            expected[self.signed_latest] = signed_bytes
            self.assertEqual(expected, fake.files)
            writes = [c for c in fake.calls if c[1] == "copyto"]
            self.assertEqual(self.signed_latest, writes[-1][3])
            self.assertEqual(self.latest, writes[-2][3])
            self.assertNotIn("--immutable", writes[-1])
            self.assertTrue(all("--immutable" in c for c in writes[:-2]))
            manifest_upload = next(i for i, c in enumerate(fake.calls)
                                   if c[1] == "copyto" and c[3] == self.signed_version)
            self.assertEqual(2, sum(c[1] == "lsjson" and "--stat" in c and c[2].startswith(self.version_dir + "/")
                                    for c in fake.calls[:manifest_upload]))
            self.assertTrue(any(c[1] == "lsjson" and "--hash" in c
                                for c in fake.calls[:manifest_upload]))
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertEqual(expected, fake.files)
            self.assertEqual(1, sum(c[1] == "copyto" and c[3] == self.signed_latest for c in fake.calls))
            self.assertEqual(1, sum(c[1] == "copyto" and c[3] == self.signed_version for c in fake.calls))
            self.assertFalse(any(c[1] in ("delete", "sync", "link", "purge") for c in fake.calls))

    def test_drive_failed_artifact_and_checksum_do_not_advance_latest(self):
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            fake.fail_suffix = ".zip"
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertNotIn(self.latest, fake.files)
            self.assertNotIn(f"{self.version_dir}/manifest.json", fake.files)

            fake.fail_suffix = None
            fake.bad_hash = True
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertNotIn(self.latest, fake.files)
            fake.bad_hash = False
            fake.omit_hash = True
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertIn(self.latest, fake.files)
            self.assertTrue(any(c[1] == "hashsum" and "--download" in c for c in fake.calls))

    def test_drive_changed_snapshot_or_local_file_refused(self):
        fake = FakeRclone()
        remote = f"{self.version_dir}/{self.files[0].name}"
        fake.files[remote] = b"unrelated versioned data"
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertEqual(b"unrelated versioned data", fake.files[remote])
            self.assertNotIn(self.latest, fake.files)
            self.files[0].write_bytes(b"changed local artifact")
            call_count = len(fake.calls)
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertEqual(call_count, len(fake.calls), "No remote operation after local verification failure")

    def test_drive_older_retry_cannot_roll_back_latest(self):
        fake = FakeRclone()
        newer, _ = make_package(self.root / "newer", 43, "b" * 40)
        fake.files[self.latest] = json.dumps(newer).encode("utf-8")
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
        self.assertEqual(newer, json.loads(fake.files[self.latest]))
        self.assertFalse(any(c[1] == "copyto" for c in fake.calls))

    def test_github_snapshot_never_clobbers_and_rolling_alias_can(self):
        fake = FakeGithub()
        args = ("gh", self.root, "owner/project", "dev-42", "Snapshot", "notes", self.files, "a" * 40)
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_github_release(*args, immutable=True)
            self.assertFalse(any("--clobber" in c for c in fake.calls))
            first_calls = len(fake.calls)
            fake.omit_digest = True
            pub.publish_github_release(*args, immutable=True)
            retry = fake.calls[first_calls:]
            self.assertTrue(any(c[2:3] == ("download",) for c in retry))
            self.assertFalse(any(c[2:3] == ("upload",) for c in retry))

            fake.omit_digest = False
            original = fake.releases["dev-42"][self.files[0].name]
            self.files[0].write_bytes(b"conflicting rebuild")
            first_calls = len(fake.calls)
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True)
            self.assertEqual(original, fake.releases["dev-42"][self.files[0].name])
            self.assertFalse(any(c[2:3] in (("upload",), ("edit",)) for c in fake.calls[first_calls:]))

            fake.releases["dev"] = {file.name: b"old rolling content" for file in self.files}
            pub.publish_github_release("gh", self.root, "owner/project", "dev", "Rolling", "notes",
                                       self.files, "a" * 40, immutable=False)
            self.assertTrue(any(c[2:4] == ("upload", "dev") and "--clobber" in c for c in fake.calls))

    def test_github_conflicting_version_upload_and_lookup_failure_stop(self):
        fake = FakeGithub()
        fake.releases["dev-42"] = {"LMP-Release-v42-bbbbbbb.zip": b"other"}
        fake.tags["dev-42"] = {"type": "commit", "sha": "a" * 40}
        args = ("gh", self.root, "owner/project", "dev-42", "Snapshot", "notes", self.files, "a" * 40)
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True)
        self.assertEqual({"LMP-Release-v42-bbbbbbb.zip": b"other"}, fake.releases["dev-42"])
        self.assertTrue(all(c[1] == "api" for c in fake.calls))

        bad_lookup = subprocess.CompletedProcess([], 1, stdout=b"HTTP/2.0 429 Too Many Requests\r\n\r\n{}", stderr=b"")
        with mock.patch.object(pub.subprocess, "run", return_value=bad_lookup) as run:
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True)
            self.assertEqual(1, run.call_count)

    def test_github_expected_manifest_and_unknown_empty_tag(self):
        fake = FakeGithub()
        args = ("gh", self.root, "owner/project", "dev-42", "Snapshot", "notes", self.files, "a" * 40)
        metadata = {entry["name"]: {"size": entry["size"], "sha256": entry["sha256"]}
                    for entry in self.manifest["artifacts"]}
        with mock.patch.object(pub.subprocess, "run", fake):
            # Empty legacy tag with no matching title or assets is not evidence of this build.
            fake.releases["dev-42"] = {}
            fake.tags["dev-42"] = {"type": "commit", "sha": "a" * 40}
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True, expected_metadata=metadata)
            self.assertEqual({}, fake.releases["dev-42"])
            self.files[0].write_bytes(b"changed after manifest creation")
            call_count = len(fake.calls)
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True, expected_metadata=metadata)
            self.assertEqual(call_count, len(fake.calls))

    def test_mirror_only_no_build_or_github(self):
        fake = FakeRclone()
        with (mock.patch.object(pub, "get_project_root", return_value=self.root),
              mock.patch.object(pub, "resolve_rclone", return_value="rclone"),
              mock.patch.object(pub, "prepare_signing", return_value=self.signer),
              mock.patch.object(pub, "read_approved_folder_id", return_value=self.approved_folder_id),
              mock.patch.dict(pub.os.environ, {pub.DRIVE_DEST_ENV: "offline-drive:LMP-Releases"}),
              mock.patch.object(pub, "resolve_gh", side_effect=AssertionError("GitHub must not be used")),
              mock.patch.object(pub, "resolve_7zip", side_effect=AssertionError("Build must not be used")),
              mock.patch.object(pub.subprocess, "run", fake)):
            status = pub.main(["--drive-only"])
        self.assertEqual(0, status)
        self.assertIn(self.latest, fake.files)
        self.assertTrue(all(c[0] == "rclone" for c in fake.calls))
        self.assertEqual(self.manifest, pub.read_attested_manifest(self.root, self.signer, self.artifacts))

    def test_mirror_only_rejects_rewritten_archive_and_manifest(self):
        attestation = self.artifacts / pub.LOCAL_ATTESTATION_NAME
        manifest_path = self.artifacts / pub.MANIFEST_NAME
        original_manifest = manifest_path.read_bytes()
        original_signature = attestation.read_bytes()
        self.files[0].write_bytes(b"modified executable fixture")
        # An attacker can recalculate every unsigned hash and set signedBuild,
        # but cannot forge the clean build's authenticated local manifest.
        changed = pub.build_manifest("owner/project", 42, "a" * 40, "42-aaaaaaa", self.files,
                                     manifest_path, signed_build=True)
        pub.verify_local_artifacts(self.artifacts, changed)
        fake = FakeRclone()
        with (mock.patch.object(pub, "get_project_root", return_value=self.root),
              mock.patch.object(pub, "resolve_rclone", return_value="rclone"),
              mock.patch.object(pub, "prepare_signing", return_value=self.signer),
              mock.patch.object(pub, "read_approved_folder_id", return_value=self.approved_folder_id),
              mock.patch.dict(pub.os.environ, {pub.DRIVE_DEST_ENV: "offline-drive:LMP-Releases"}),
              mock.patch.object(pub.subprocess, "run", fake),
              mock.patch.object(pub, "sign_payload", side_effect=AssertionError("Retry must not attest modified manifest")),
              contextlib.redirect_stdout(io.StringIO())):
            self.assertEqual(1, pub.main(["--drive-only"]))
            self.assertEqual([], fake.calls)
            with self.assertRaisesRegex(pub.PublishError, "signature verification failed"):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, changed,
                                  self.signer, self.approved_folder_id)
            self.assertEqual([], fake.calls)
            manifest_path.write_bytes(original_manifest)
            attestation.unlink()
            self.assertEqual(1, pub.main(["--drive-only"]))
            self.assertEqual([], fake.calls)
            attestation.write_bytes(original_signature)
            # Original manifest has now been restored, but its archive was modified.
            self.assertEqual(1, pub.main(["--drive-only"]))
            self.assertEqual([], fake.calls)

    def test_local_attestation_is_domain_separated(self):
        raw = (self.artifacts / pub.MANIFEST_NAME).read_bytes()
        signature = (self.artifacts / pub.LOCAL_ATTESTATION_NAME).read_bytes()
        pub.verify_signature(self.root, self.signer, pub.LOCAL_ATTESTATION_DOMAIN + raw, signature)
        with self.assertRaisesRegex(pub.PublishError, "signature verification failed"):
            pub.verify_signature(self.root, self.signer, raw, signature)

    def test_invalid_drive_destination(self):
        for destination in ("", "C:relative", "x:relative", "C:\\path", "offline:", "offline:/", "offline:a/../b", "https://example.invalid/path"):
            with self.subTest(destination=destination):
                with mock.patch.dict(pub.os.environ, {pub.DRIVE_DEST_ENV: destination}):
                    with self.assertRaises(pub.PublishError):
                        pub.drive_destination()

    def test_non_drive_remote_aborts_before_upload(self):
        fake = FakeRclone()
        fake.drive_remotes = ["other-drive:"]
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
        self.assertEqual(["listremotes"], [c[1] for c in fake.calls])
        self.assertEqual({}, fake.files)

    def test_github_tag_without_release_must_match_exact_commit(self):
        fake = FakeGithub()
        fake.tags["dev-42"] = {"type": "commit", "sha": "b" * 40}
        args = ("gh", self.root, "owner/project", "dev-42", "Snapshot", "notes", self.files, "a" * 40)
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_github_release(*args, immutable=True)
        self.assertEqual({}, fake.releases)
        self.assertTrue(all(c[1] == "api" and "--method" not in c for c in fake.calls))

        tag_sha = "c" * 40
        fake.tags["dev-42"] = {"type": "tag", "sha": tag_sha}
        fake.annotated[tag_sha] = {"sha": tag_sha, "object": {"type": "commit", "sha": "a" * 40}}
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_github_release(*args, immutable=True)
        self.assertTrue(any(c[2:4] == ("create", "dev-42") and "--verify-tag" in c for c in fake.calls))
        self.assertFalse(any("--method" in c for c in fake.calls), "Existing tags must never be updated")

    def test_publish_output_and_zip_integrity(self):
        output = self.root / "fixture-output"
        output.mkdir()
        (output / "LMP.exe").write_bytes(b"fixture")
        with mock.patch.object(pub, "capture_cmd") as version:
            with self.assertRaises(pub.PublishError):
                pub.verify_publish_output(self.root, output, "42", "aaaaaaa", "a" * 40)
            version.assert_not_called()
        for filename in pub.REQUIRED_RUNTIME_FILES:
            (output / filename).write_bytes(b"fixture")
        with mock.patch.object(pub, "capture_cmd", return_value=b"0.0.41+bbbbbbb." + b"b" * 40):
            with self.assertRaises(pub.PublishError):
                pub.verify_publish_output(self.root, output, "42", "aaaaaaa", "a" * 40)
        with mock.patch.object(pub, "capture_cmd", return_value=b"0.0.42+aaaaaaa." + b"a" * 40):
            pub.verify_publish_output(self.root, output, "42", "aaaaaaa", "a" * 40)
        archive = Path(pub.shutil.make_archive(str(self.root / "output"), "zip", output))
        pub.verify_release_zip(archive)
        archive.write_bytes(b"incomplete ZIP")
        with self.assertRaises(pub.PublishError):
            pub.verify_release_zip(archive)

    def test_signed_wire_format_exact_bytes_ids_and_tamper(self):
        fake = FakeRclone()
        fake.resource_key = "resource-test_1"
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            raw = fake.files[self.signed_latest]
            envelope = json.loads(raw)
            self.assertEqual({"payload", "signature"}, set(envelope))
            encoded_payload = base64.b64decode(envelope["payload"], validate=True)
            signature = base64.b64decode(envelope["signature"], validate=True)
            self.assertTrue(signature.startswith(b"\x30"))
            pub.verify_signature(self.root, self.signer, encoded_payload, signature)
            payload = pub.decode_signed_envelope(self.root, self.signer, raw)
            self.assertEqual({"schema", "channel", "commit_count", "commit_sha", "version", "created_utc", "assets"}, set(payload))
            self.assertEqual(42, payload["commit_count"])
            self.assertEqual("a" * 40, payload["commit_sha"])
            for asset in payload["assets"]:
                source = f"{self.version_dir}/{asset['name']}"
                self.assertEqual("object_" + hashlib.sha256(source.encode()).hexdigest()[:28], asset["drive_id"])
                self.assertEqual("resource-test_1", asset["resource_key"])
                self.assertEqual(hashlib.sha256(fake.files[source]).hexdigest(), asset["sha256"])
                self.assertEqual(len(fake.files[source]), asset["size"])
                self.assertEqual({"name", "size", "sha256", "drive_id", "resource_key"}, set(asset))

            payload["created_utc"] = "2030-01-01T00:00:00Z"
            envelope["payload"] = base64.b64encode(json.dumps(payload).encode()).decode("ascii")
            with self.assertRaises(pub.PublishError):
                pub.decode_signed_envelope(self.root, self.signer, json.dumps(envelope).encode())

    def test_invalid_stat_identity_or_hash_never_publishes_signed_pointer(self):
        for fault in ("bad_stat_id", "stat_hash_mismatch"):
            with self.subTest(fault=fault):
                fake = FakeRclone()
                setattr(fake, fault, True)
                with mock.patch.object(pub.subprocess, "run", fake):
                    with self.assertRaises(pub.PublishError):
                        pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
                self.assertNotIn(self.signed_version, fake.files)
                self.assertNotIn(self.signed_latest, fake.files)
                self.assertNotIn(self.latest, fake.files)

    def test_signed_metadata_matches_consumer_bounds(self):
        payload = {"schema": 1, "channel": "dev", "commit_count": 42, "commit_sha": "a" * 40,
                   "version": "42-aaaaaaa", "created_utc": "2026-12-27T00:00:00Z", "assets": [
                       {"name": entry["name"], "size": pub.MAX_RELEASE_ARCHIVE_SIZE, "sha256": entry["sha256"],
                        "drive_id": "a" * 10 if i == 0 else "b" * 200,
                        "resource_key": "x" if i == 0 else "y" * 200}
                       for i, entry in enumerate(self.manifest["artifacts"])]}
        pub.validate_signed_payload(payload)
        for field, value in (("size", 0), ("size", pub.MAX_RELEASE_ARCHIVE_SIZE + 1),
                             ("drive_id", "a" * 9), ("drive_id", "a" * 201),
                             ("drive_id", "invalid/id1234"), ("drive_id", "invalid.id1234"),
                             ("resource_key", ""), ("resource_key", "a" * 201), ("resource_key", "invalid?") ):
            with self.subTest(field=field, value=value):
                changed = json.loads(json.dumps(payload))
                changed["assets"][0][field] = value
                with mock.patch.object(pub, "sign_payload") as sign:
                    with self.assertRaises(pub.PublishError):
                        pub.encode_signed_envelope(self.root, self.signer, changed)
                    sign.assert_not_called()
        for created in ("2026-12-27T00:00:00+00:00", "2026-02-31T00:00:00Z"):
            with self.subTest(created=created), self.assertRaises(pub.PublishError):
                pub.validate_signed_payload({**payload, "created_utc": created})

    def test_oversized_release_rejected_before_publication_or_signing(self):
        # Avoid allocating giant test files: package metadata stand-in represents
        # the size measured during compression/hash verification.
        with mock.patch.object(pub, "file_metadata", return_value={"size": pub.MAX_RELEASE_ARCHIVE_SIZE,
                                                                    "sha256": "a" * 64}):
            at_limit = pub.build_manifest("owner/project", 42, "a" * 40, "42-aaaaaaa", self.files,
                                          self.root / "at-limit.json", signed_build=True)
        self.assertEqual(pub.MAX_RELEASE_ARCHIVE_SIZE, at_limit["artifacts"][0]["size"])
        with mock.patch.object(pub, "file_metadata", return_value={"size": pub.MAX_RELEASE_ARCHIVE_SIZE + 1,
                                                                    "sha256": "a" * 64}):
            with self.assertRaisesRegex(pub.PublishError, "512 MiB"):
                pub.build_manifest("owner/project", 42, "a" * 40, "42-aaaaaaa", self.files,
                                   self.root / "too-large.json", signed_build=True)
        self.assertFalse((self.root / "too-large.json").exists())

        # An authentically attested older package that exceeds the new contract
        # must still be rejected before remote work, not re-signed.
        at_limit["artifacts"][0]["size"] += 1
        raw = json.dumps(at_limit).encode()
        (self.artifacts / pub.MANIFEST_NAME).write_bytes(raw)
        (self.artifacts / pub.LOCAL_ATTESTATION_NAME).write_bytes(
            pub.sign_payload(self.root, self.signer, pub.LOCAL_ATTESTATION_DOMAIN + raw))
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaisesRegex(pub.PublishError, "512 MiB"):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, at_limit,
                                  self.signer, self.approved_folder_id)
        self.assertEqual([], fake.calls)

    def test_invalid_remote_id_or_resource_key_never_signs(self):
        for field, value in (("stat_id_override", "a" * 9), ("stat_id_override", "a" * 201),
                             ("resource_key", "a" * 201)):
            with self.subTest(field=field, value=value):
                fake = FakeRclone()
                setattr(fake, field, value)
                with (mock.patch.object(pub.subprocess, "run", fake),
                      mock.patch.object(pub, "sign_payload") as sign):
                    with self.assertRaises(pub.PublishError):
                        pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest,
                                          self.signer, self.approved_folder_id)
                    sign.assert_not_called()
                self.assertNotIn(self.signed_version, fake.files)
                self.assertNotIn(self.signed_latest, fake.files)
                self.assertNotIn(self.latest, fake.files)

    def test_file_stat_missing_id_uses_one_exact_verified_parent_listing(self):
        fake = FakeRclone()
        fake.omit_stat_id = True
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest,
                              self.signer, self.approved_folder_id)
            payload = pub.decode_signed_envelope(self.root, self.signer, fake.files[self.signed_latest])
            for asset in payload["assets"]:
                source = f"{self.version_dir}/{asset['name']}"
                self.assertEqual("object_" + hashlib.sha256(source.encode()).hexdigest()[:28], asset["drive_id"])
        self.assertEqual(2, sum(c[1] == "lsjson" and "--files-only" in c and "--include" in c for c in fake.calls))

    def test_signed_latest_retains_valid_different_signature_on_retry(self):
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            immutable = fake.files[self.signed_version]
            payload = pub.decode_signed_envelope(self.root, self.signer, immutable)
            different = pub.encode_signed_envelope(self.root, self.signer, payload)
            fake.files[self.signed_latest] = different
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
        self.assertEqual(immutable, fake.files[self.signed_version])
        self.assertEqual(different, fake.files[self.signed_latest])
        self.assertEqual(1, sum(c[1] == "copyto" and c[3] == self.signed_latest for c in fake.calls))

    def test_signed_latest_older_retry_and_tampered_pointer_refused(self):
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            payload = pub.decode_signed_envelope(self.root, self.signer, fake.files[self.signed_latest])
            payload["commit_count"] = 43
            payload["commit_sha"] = "b" * 40
            payload["version"] = "43-bbbbbbb"
            for asset in payload["assets"]:
                asset["name"] = asset["name"].replace("42-aaaaaaa", "43-bbbbbbb")
            newer = pub.encode_signed_envelope(self.root, self.signer, payload)
            fake.files[self.signed_latest] = newer
            before = len(fake.calls)
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertFalse(any(c[1] == "copyto" for c in fake.calls[before:]))
            self.assertEqual(newer, fake.files[self.signed_latest])
            envelope = json.loads(newer)
            signature = bytearray(base64.b64decode(envelope["signature"]))
            signature[-1] ^= 1
            envelope["signature"] = base64.b64encode(signature).decode("ascii")
            fake.files[self.signed_latest] = json.dumps(envelope).encode()
            before = len(fake.calls)
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest, self.signer, self.approved_folder_id)
            self.assertFalse(any(c[1] == "copyto" for c in fake.calls[before:]))

    def test_signing_preflight_blocks_wrong_key_and_no_real_publish(self):
        with self.assertRaises(pub.PublishError):
            pub.load_signing_key(self.root, self.signer.openssl, self.signer.private_path, b"wrong pinned public")
        with (mock.patch.object(pub, "get_project_root", return_value=self.root),
              mock.patch.object(pub, "resolve_rclone", return_value="rclone"),
              mock.patch.dict(pub.os.environ, {pub.DRIVE_DEST_ENV: "offline-drive:LMP-Releases"}),
              mock.patch.object(pub, "prepare_signing", side_effect=pub.PublishError("No signing key")),
              mock.patch.object(pub, "verify_drive_remote") as drive,
              mock.patch.object(pub, "publish_dev") as publish):
            self.assertEqual(1, pub.main(["--drive"]))
            drive.assert_not_called()
            publish.assert_not_called()

    def test_approved_folder_pin_rejects_mismatch_before_any_writes(self):
        fake = FakeRclone()
        fake.folder_id = "wrong_folder"
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, self.manifest,
                                  self.signer, self.approved_folder_id)
        self.assertFalse(any(c[1] in ("mkdir", "copyto") for c in fake.calls))
        self.assertEqual({}, fake.files)
        self.assertTrue(any(c[1] == "lsjson" and "--dirs-only" in c for c in fake.calls))
        self.assertFalse(any(c[1] == "lsjson" and "--stat" in c for c in fake.calls))
        fake.folder_id = self.approved_folder_id
        fake.duplicate_folder = True
        with mock.patch.object(pub.subprocess, "run", fake):
            with self.assertRaises(pub.PublishError):
                pub.verify_approved_folder("rclone", self.root, self.destination, self.approved_folder_id)

        source = self.root / "drive-update-source.json"
        source.write_text(json.dumps({"folder_id": self.approved_folder_id, "api_key": "synthetic-secret"}),
                          encoding="utf-8")
        with mock.patch.object(pub, "publisher_folder", return_value=self.root):
            self.assertEqual(self.approved_folder_id, pub.read_approved_folder_id())
            source.write_text('{"folder_id":"a","folder_id":"b","api_key":"synthetic-secret"}', encoding="utf-8")
            with self.assertRaises(pub.PublishError):
                pub.read_approved_folder_id()

    def test_debug_remains_github_only_and_unverified_legacy_retry_refused(self):
        debug = self.artifacts / f"LMP-Debug-v{self.manifest['version']}.7z"
        debug.write_bytes(b"synthetic debug build")
        full = pub.build_manifest("owner/project", 42, "a" * 40, "42-aaaaaaa",
                                  self.files + [debug], self.artifacts / pub.MANIFEST_NAME, signed_build=True)
        (self.artifacts / pub.LOCAL_ATTESTATION_NAME).unlink()
        pub.attest_local_manifest(self.root, self.signer, self.artifacts, full)
        fake = FakeRclone()
        with mock.patch.object(pub.subprocess, "run", fake):
            pub.publish_drive("rclone", self.root, self.artifacts, self.destination, full,
                              self.signer, self.approved_folder_id)
            self.assertFalse(any("LMP-Debug-" in path for path in fake.files))
            legacy = json.loads(fake.files[self.latest])
            signed = pub.decode_signed_envelope(self.root, self.signer, fake.files[self.signed_latest])
            self.assertEqual(2, len(legacy["artifacts"]))
            self.assertEqual(2, len(signed["assets"]))
            prior_calls = len(fake.calls)
            full["signedBuild"] = False
            with self.assertRaises(pub.PublishError):
                pub.publish_drive("rclone", self.root, self.artifacts, self.destination, full,
                                  self.signer, self.approved_folder_id)
            self.assertEqual(prior_calls, len(fake.calls))

    def test_signature_verified_before_payload_parse_and_duplicate_json_rejected(self):
        bad_payload = b"not-json"
        # Deliberately sign different bytes so verification must fail before parsing.
        signature = pub.sign_payload(self.root, self.signer, b"different")
        raw = json.dumps({"payload": base64.b64encode(bad_payload).decode(),
                          "signature": base64.b64encode(signature).decode()}).encode()
        with mock.patch.object(pub, "strict_json", wraps=pub.strict_json) as parse:
            with self.assertRaisesRegex(pub.PublishError, "signature verification failed"):
                pub.decode_signed_envelope(self.root, self.signer, raw)
            self.assertEqual(1, parse.call_count, "Only the outer envelope may be parsed before signature verification")

        duplicate = b'{"a":1,"a":2}'
        signature = pub.sign_payload(self.root, self.signer, duplicate)
        raw = json.dumps({"payload": base64.b64encode(duplicate).decode(),
                          "signature": base64.b64encode(signature).decode()}).encode()
        with self.assertRaisesRegex(pub.PublishError, "Malformed authenticated"):
            pub.decode_signed_envelope(self.root, self.signer, raw)

    def test_signed_build_rejects_dirty_tree_changed_head_and_skip_build(self):
        with mock.patch.object(pub, "capture_cmd", return_value=b" M changed.cs"):
            with self.assertRaises(pub.PublishError):
                pub.verify_clean_signed_source(self.root)
        with mock.patch.object(pub, "capture_cmd", side_effect=[b"", b"b" * 40]):
            with self.assertRaises(pub.PublishError):
                pub.verify_clean_signed_source(self.root, "a" * 40)
        args = argparse.Namespace(skip_build=True, release_only=True, skip_tests=False, retention=10)
        with mock.patch.object(pub, "resolve_gh") as gh:
            with self.assertRaises(pub.PublishError):
                pub.publish_dev(args, self.root, self.artifacts, "rclone", self.destination,
                                self.signer, self.approved_folder_id)
            gh.assert_not_called()

    def test_partial_destination_outcomes_nonzero_and_no_dual_pruning(self):
        # Fake the packaging and publisher boundaries; assert both destinations are attempted.
        publish = self.root / "publish"
        publish.mkdir()
        for filename in pub.REQUIRED_RUNTIME_FILES:
            (publish / filename).write_bytes(b"fixture")
        args = argparse.Namespace(skip_build=False, release_only=True, skip_tests=False, retention=10)

        def fake_capture(cmd, *args, **kwargs):
            if Path(cmd[0]).name.lower() == "openssl.exe":
                return REAL_CAPTURE_CMD(cmd, *args, **kwargs)
            if cmd[0] == "powershell.exe":
                return b"0.0.42+aaaaaaa." + b"a" * 40
            if cmd[:2] == ["gh", "repo"]:
                return b'{"owner":{"login":"owner"},"name":"project"}'
            if cmd[:2] == ["git", "status"]:
                return b""
            if cmd[:2] == ["git", "rev-list"]:
                return b"42"
            if "--short=7" in cmd:
                return b"aaaaaaa"
            if cmd[:2] == ["git", "rev-parse"]:
                return b"a" * 40
            raise AssertionError(cmd)

        def fake_pack(cmd, *_):
            if cmd[0] == pub.sys.executable:
                assert Path(cmd[1]).name == "build.py"
                return  # Build outputs are an isolated fixture; never run build.py.
            assert cmd[0] == "7z", cmd
            path = next(Path(argument) for argument in cmd if str(argument).endswith(".7z"))
            if cmd[1] == "a":
                path.write_bytes(b"archive fixture")
            else:
                assert cmd[1] == "t" and path.is_file()

        def fake_process(cmd, **kwargs):
            if Path(cmd[0]).name.lower() == "openssl.exe":
                return REAL_SUBPROCESS_RUN(cmd, **kwargs)
            assert cmd == ["gh", "auth", "status"], cmd
            return subprocess.CompletedProcess(cmd, 0)

        for failed in ("github", "drive"):
            with self.subTest(failed=failed):
                github_error = pub.PublishError("offline GitHub failure") if failed == "github" else None
                drive_error = pub.PublishError("offline Drive failure") if failed == "drive" else None
                stream = io.StringIO()
                with (mock.patch.object(pub, "resolve_7zip", return_value="7z"),
                      mock.patch.object(pub, "resolve_gh", return_value="gh"),
                      mock.patch.object(pub.subprocess, "run", side_effect=fake_process),
                      mock.patch.object(pub, "capture_cmd", side_effect=fake_capture),
                      mock.patch.object(pub, "run_cmd", side_effect=fake_pack),
                      mock.patch.object(pub, "publish_github_release", side_effect=github_error) as gh,
                      mock.patch.object(pub, "publish_drive", side_effect=drive_error) as drive,
                      mock.patch.object(pub, "prune_github_history", side_effect=AssertionError("Dual mode must not prune")),
                      contextlib.redirect_stdout(stream)):
                    code = pub.publish_dev(args, self.root, self.artifacts, "rclone", self.destination,
                                           self.signer, self.approved_folder_id)
                self.assertEqual(1, code)
                self.assertTrue(gh.called)
                self.assertTrue(drive.called)
                self.assertIn("GitHub: " + ("failed or incomplete" if failed == "github" else "verified"), stream.getvalue())
                self.assertIn("Google Drive: " + ("failed or incomplete" if failed == "drive" else "verified"), stream.getvalue())
                self.assertTrue((self.artifacts / pub.MANIFEST_NAME).is_file())
                self.assertTrue((self.artifacts / pub.LOCAL_ATTESTATION_NAME).is_file())
                self.assertTrue(pub.read_attested_manifest(self.root, self.signer, self.artifacts)["signedBuild"])


if __name__ == "__main__":
    unittest.main()
