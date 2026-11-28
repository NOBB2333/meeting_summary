"""Ensure packaging never replaces a running app or discards the old bundle."""

import contextlib
import importlib.util
import io
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location(
    "package_macos", Path(__file__).resolve().parents[1] / "package-macos.py"
)
package_macos = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(package_macos)


class PackageMacosTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="OpenCap test ")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.default = self.root / "release/OpenCap.app"
        self.default.mkdir(parents=True)
        (self.default / "old-version").write_text("preserve")
        binary = self.root / "target/release/opencap"
        binary.parent.mkdir(parents=True)
        binary.write_text("new executable")
        binary.chmod(0o755)

    def fake_bundle(self, root, binary, staging, identity):
        staging.mkdir()
        (staging / "new-version").write_text(binary.read_text())
        return 0, "13.0"

    def test_running_process_match_including_spaces_and_old_launcher(self):
        executable = str(self.default / "Contents/MacOS/opencap")
        table = "\n".join([
            f"  11 {executable}",
            f"  12 {executable} --record",
            f"  13 {executable}.bin",
            f"  14 {executable}.bin --record",
            f"  15 /bin/echo {executable}",
            f"  16 {executable}-other",
            f"  17 {executable}.binary",
        ])
        self.assertEqual(package_macos.running_pids(self.default, table), ["11", "12", "13", "14"])

    def test_release_alias_and_debug_profile(self):
        parser = package_macos.build_parser()
        self.assertEqual(parser.parse_args([]).profile, "release")
        self.assertEqual(parser.parse_args(["--release"]).profile, "release")
        self.assertEqual(parser.parse_args(["--profile", "debug"]).profile, "debug")
        args = parser.parse_args(["--dev", "--no-build", "--binary", "/tmp/opencap"])
        self.assertEqual(args.binary, "/tmp/opencap")

    def test_custom_binary_cannot_be_used_for_a_release_or_during_build(self):
        with self.assertRaisesRegex(SystemExit, "requires --no-build and either --dev or --review"):
            package_macos.package("debug", "-", build=False, binary_override="/tmp/opencap")
        with self.assertRaisesRegex(SystemExit, "requires --no-build and either --dev or --review"):
            package_macos.package("debug", "-", dev=True, binary_override="/tmp/opencap")
        with self.assertRaisesRegex(SystemExit, "requires --no-build and either --dev or --review"):
            package_macos.package("debug", "-", review=True, binary_override="/tmp/opencap")

    def test_review_and_dev_cannot_be_selected_together(self):
        parser = package_macos.build_parser()
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            parser.parse_args(["--review", "--dev"])
        with self.assertRaisesRegex(SystemExit, "cannot be combined"):
            package_macos.package("debug", "-", dev=True, review=True)

    def test_review_destination_is_distinct_and_preserves_other_apps(self):
        dev = self.root / "release/OpenCap Dev.app"
        dev.mkdir()
        (dev / "old-version").write_text("dev")
        review = self.root / "release/OpenCap Review.app"
        with patch.object(package_macos, "running_pids", return_value=[]):
            self.assertEqual(package_macos.select_destination(self.root, review=True), review)
            for target, options in [
                (self.default, {"review": True}),
                (dev, {"review": True}),
                (review, {}),
                (review, {"dev": True}),
            ]:
                with self.subTest(target=target, options=options), self.assertRaisesRegex(SystemExit, "reserved"):
                    package_macos.select_destination(self.root, str(target), **options)
            # A symlink in a parent directory must not bypass the reserved path check.
            alias = self.root / "release-alias"
            alias.symlink_to(self.root / "release", target_is_directory=True)
            with self.assertRaisesRegex(SystemExit, "reserved"):
                package_macos.select_destination(self.root, str(alias / "OpenCap Dev.app"), review=True)
            # Review is absent; a case variant would alias it on typical macOS volumes.
            with self.assertRaisesRegex(SystemExit, "reserved"):
                package_macos.select_destination(self.root, str(self.root / "release/opencap review.APP"))
        self.assertEqual((self.default / "old-version").read_text(), "preserve")
        self.assertEqual((dev / "old-version").read_text(), "dev")
        self.assertFalse(review.exists())

    def test_running_review_bundle_gets_review_named_fallback(self):
        with patch.object(package_macos, "running_pids", return_value=["99"]), contextlib.redirect_stdout(io.StringIO()):
            destination = package_macos.select_destination(self.root, review=True)
            with self.assertRaisesRegex(SystemExit, "running"):
                package_macos.select_destination(self.root, review=True, require_default=True)
        self.assertEqual(destination.name, "OpenCap Review.app")
        self.assertEqual(destination.parent.parent.name, "builds")

    def test_running_default_gets_unique_safe_paths(self):
        with patch.object(package_macos, "running_pids", return_value=["99"]), contextlib.redirect_stdout(io.StringIO()):
            first = package_macos.select_destination(self.root)
            second = package_macos.select_destination(self.root)
            with self.assertRaisesRegex(SystemExit, "running"):
                package_macos.select_destination(self.root, str(self.default))
        self.assertNotEqual(first, second)
        self.assertEqual(first.name, "OpenCap.app")
        self.assertFalse(first.exists())
        self.assertEqual((self.default / "old-version").read_text(), "preserve")

    def test_rejects_existing_custom_target_invalid_suffix_and_symlink(self):
        custom = self.root / "Existing.app"
        custom.mkdir()
        link = self.root / "Link.app"
        link.symlink_to(custom, target_is_directory=True)
        with self.assertRaisesRegex(SystemExit, "already exists"):
            package_macos.select_destination(self.root, str(custom))
        with self.assertRaisesRegex(SystemExit, "end in .app"):
            package_macos.select_destination(self.root, str(self.root / "output"))
        with self.assertRaisesRegex(SystemExit, "symlink"):
            package_macos.select_destination(self.root, str(link))

    def package_with(self, side_effect, builder=None):
        with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
             patch.object(package_macos, "running_pids", side_effect=side_effect), \
             patch.object(package_macos, "run", return_value="OpenCap\n"), \
             patch.object(package_macos, "build_bundle", side_effect=builder or self.fake_bundle), \
             contextlib.redirect_stdout(io.StringIO()):
            package_macos.package("release", "-", build=False)

    def test_developer_bundle_uses_explicit_shared_cache_binary(self):
        binary = self.root / "target/debug/opencap"
        binary.parent.mkdir(parents=True)
        binary.write_text("shared debug executable")
        destination = self.root / "Preview.app"

        def build_dev(root, source, staging, identity, dev=False):
            self.assertTrue(dev)
            self.assertEqual(source, binary.resolve())
            return self.fake_bundle(root, source, staging, identity)

        with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
             patch.object(package_macos, "running_pids", return_value=[]), \
             patch.object(package_macos, "run", return_value="OpenCap Dev\n"), \
             patch.object(package_macos, "build_bundle", side_effect=build_dev), \
             contextlib.redirect_stdout(io.StringIO()):
            package_macos.package("debug", "-", build=False, output=str(destination), dev=True,
                                  binary_override=str(binary))
        self.assertEqual((destination / "new-version").read_text(), "shared debug executable")

    def test_review_build_selects_separate_feature_target_and_destination(self):
        review_binary = self.root / "target/opencap-review/debug/opencap"
        dev = self.root / "release/OpenCap Dev.app"
        dev.mkdir()
        (dev / "old-version").write_text("dev")

        def build(command, cwd, check, env):
            self.assertEqual(cwd, self.root)
            self.assertTrue(check)
            self.assertEqual(env["CARGO_TARGET_DIR"], str(self.root / "target/opencap-review"))
            self.assertEqual(command, [str(self.root / "scripts/dev.sh"), "build", "-p", "opencap",
                                       "--features", "opencap/review-profile"])
            review_binary.parent.mkdir(parents=True)
            review_binary.write_text("review executable")

        def bundle(root, source, staging, identity, review=False):
            self.assertTrue(review)
            self.assertEqual(source, review_binary)
            self.assertEqual(staging.name, "OpenCap Review.app")
            self.assertEqual(identity, "signer")
            return self.fake_bundle(root, source, staging, identity)

        with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
             patch.object(package_macos, "running_pids", return_value=[]), \
             patch.object(package_macos.subprocess, "run", side_effect=build), \
             patch.object(package_macos, "run", return_value="OpenCap Review\n") as inspect, \
             patch.object(package_macos, "build_bundle", side_effect=bundle), \
             contextlib.redirect_stdout(io.StringIO()):
            package_macos.package("debug", "signer", review=True)
        inspect.assert_called_once_with(str(review_binary), "--build-identity")
        self.assertEqual((self.root / "release/OpenCap Review.app/new-version").read_text(), "review executable")
        self.assertEqual((self.default / "old-version").read_text(), "preserve")
        self.assertEqual((dev / "old-version").read_text(), "dev")

    def test_release_build_options_keep_each_profiles_target_and_feature(self):
        variants = [
            ({}, "OpenCap", "", None),
            ({"dev": True}, "OpenCap Dev", "opencap-dev", "opencap/dev-profile"),
            ({"review": True}, "OpenCap Review", "opencap-review", "opencap/review-profile"),
        ]
        for options, name, target_dir, feature in variants:
            with self.subTest(name=name):
                expected_target = self.root / "target" / target_dir
                binary = expected_target / "release/opencap"
                expected_command = [str(self.root / "scripts/dev.sh"), "build", "-p", "opencap"]
                if feature:
                    expected_command.extend(["--features", feature])
                expected_command.append("--release")

                def build(command, cwd, check, env):
                    self.assertEqual(command, expected_command)
                    self.assertEqual(env["CARGO_TARGET_DIR"], str(expected_target))
                    binary.parent.mkdir(parents=True, exist_ok=True)
                    binary.write_text(name)

                def bundle(root, source, staging, identity, **kwargs):
                    self.assertEqual(kwargs, options)
                    self.assertEqual(source, binary)
                    return self.fake_bundle(root, source, staging, identity)

                with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
                     patch.object(package_macos, "running_pids", return_value=[]), \
                     patch.object(package_macos.subprocess, "run", side_effect=build), \
                     patch.object(package_macos, "run", return_value=name + "\n"), \
                     patch.object(package_macos, "build_bundle", side_effect=bundle), \
                     contextlib.redirect_stdout(io.StringIO()):
                    package_macos.package("release", "-", **options)
                self.assertEqual((self.root / f"release/{name}.app/new-version").read_text(), name)

    def test_review_rejects_production_and_dev_binaries_before_staging(self):
        review_binary = self.root / "target/opencap-review/debug/opencap"
        review_binary.parent.mkdir(parents=True)
        review_binary.write_text("wrong executable")
        for actual in ("OpenCap", "OpenCap Dev"):
            with self.subTest(actual=actual), \
                 patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
                 patch.object(package_macos, "running_pids", return_value=[]), \
                 patch.object(package_macos, "run", return_value=actual + "\n"), \
                 patch.object(package_macos, "build_bundle") as bundle:
                with self.assertRaisesRegex(SystemExit, "identity is not OpenCap Review"):
                    package_macos.package("debug", "-", build=False, review=True)
                bundle.assert_not_called()
        self.assertFalse((self.root / "release/OpenCap Review.app").exists())
        self.assertEqual((self.default / "old-version").read_text(), "preserve")

    def test_review_no_build_accepts_only_a_review_binary_and_keeps_previous_bundle(self):
        binary = self.root / "separate/opencap"
        binary.parent.mkdir()
        binary.write_text("review executable")
        review = self.root / "release/OpenCap Review.app"
        review.mkdir()
        (review / "old-version").write_text("previous review")

        def bundle(root, source, staging, identity, review=False):
            self.assertTrue(review)
            self.assertEqual(source, binary.resolve())
            return self.fake_bundle(root, source, staging, identity)

        with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
             patch.object(package_macos, "running_pids", return_value=[]), \
             patch.object(package_macos, "run", return_value="OpenCap Review\n"), \
             patch.object(package_macos, "build_bundle", side_effect=bundle), \
             contextlib.redirect_stdout(io.StringIO()):
            package_macos.package("debug", "-", build=False, review=True, binary_override=str(binary))
        self.assertEqual((review / "new-version").read_text(), "review executable")
        backups = list((self.root / "release/builds").glob("previous-*/OpenCap Review.app/old-version"))
        self.assertEqual([path.read_text() for path in backups], ["previous review"])
        self.assertEqual((self.default / "old-version").read_text(), "preserve")

    def prepare_bundle_source(self):
        source_root = Path(__file__).resolve().parents[2]
        info_dir = self.root / "crates/app/resources"
        info_dir.mkdir(parents=True)
        shutil.copy2(source_root / "crates/app/resources/Info.plist", info_dir / "Info.plist")
        (self.root / "LICENSES").mkdir()
        (self.root / "docs").mkdir()
        for name in ("LICENSE", "THIRD_PARTY.md", "README.md"):
            (self.root / name).write_text(name)
        for name in ("transcription-selection.md", "asr-models.md", "performance-review.md",
                     "technical-current.md", "asr-improvement-plan.md", "low-power-capture-plan.md",
                     "realtime-speaker-plan.md", "architecture.md", "build-and-linux.md",
                     "ui-workspace-layout.md", "ui-redesign.md"):
            (self.root / "docs" / name).write_text(name)
        binary = self.root / "target/release/opencap"
        assets = binary.parent / "opencap-assets"
        assets.mkdir()
        for icon in ("OpenCap.icns", "OpenCap-recording.icns"):
            (assets / icon).write_bytes(b"icon")
        return binary

    def test_real_bundle_metadata_and_signing_for_all_profiles(self):
        binary = self.prepare_bundle_source()
        dependency = self.root / "libexample.dylib"
        dependency.write_bytes(b"library")
        variants = [
            ({}, "OpenCap", "org.opencap.OpenCap"),
            ({"dev": True}, "OpenCap Dev", "org.opencap.OpenCap.Dev"),
            ({"review": True}, "OpenCap Review", "org.opencap.OpenCap.Review"),
        ]
        for options, name, bundle_id in variants:
            with self.subTest(name=name):
                staging = self.root / f"{name}.app"
                calls = []
                def native_command(*args):
                    calls.append(args)
                    if args[:3] == ("codesign", "--force", "--sign") and args[-1] == str(staging):
                        with (staging / "Contents/Info.plist").open("rb") as handle:
                            signed_info = plistlib.load(handle)
                        self.assertEqual(signed_info["CFBundleIdentifier"], bundle_id)
                        self.assertEqual(signed_info["CFBundleName"], name)
                    return ""
                with patch.object(package_macos, "rpaths", return_value=[]), \
                     patch.object(package_macos, "dependencies", side_effect=lambda path: [str(dependency)] if path == binary else []), \
                     patch.object(package_macos, "minimum_macos", side_effect=lambda path: (14, 0) if path.name.endswith(".dylib") else (13, 0)), \
                     patch.object(package_macos, "run", side_effect=native_command):
                    count, minimum = package_macos.build_bundle(self.root, binary, staging, "test certificate", **options)
                self.assertEqual((count, minimum), (1, "14.0"))
                with (staging / "Contents/Info.plist").open("rb") as handle:
                    info = plistlib.load(handle)
                self.assertEqual(info["CFBundleIdentifier"], bundle_id)
                self.assertEqual(info["CFBundleName"], name)
                self.assertEqual(info["CFBundleDisplayName"], name)
                self.assertEqual(info["LSMinimumSystemVersion"], "14.0")
                self.assertEqual(info["CFBundleIconFile"], "OpenCap.icns")
                self.assertIn(name, info["NSMicrophoneUsageDescription"])
                self.assertIn(name, info["NSScreenCaptureUsageDescription"])
                app_sign = ("codesign", "--force", "--sign", "test certificate")
                if options.get("review"):
                    app_sign += ("--identifier", "org.opencap.OpenCap.Review")
                app_sign += (str(staging),)
                self.assertEqual([call for call in calls if call[:3] == ("codesign", "--force", "--sign")], [
                    ("codesign", "--force", "--sign", "test certificate", str(staging / "Contents/Frameworks/libexample.dylib")),
                    app_sign,
                ])
                self.assertIn(("codesign", "--verify", "--deep", "--strict", str(staging)), calls)
                if options.get("review"):
                    self.assertEqual(calls[-1], ("codesign", "--verify", "--test-requirement",
                                                 '=identifier "org.opencap.OpenCap.Review"', str(staging)))

    @unittest.skipUnless(sys.platform == "darwin" and all(shutil.which(tool) for tool in ("cc", "otool", "codesign")),
                         "requires macOS compiler and code signing tools")
    def test_review_signature_overrides_embedded_production_plist_without_launching(self):
        binary = self.prepare_bundle_source()
        source = self.root / "test.c"
        source.write_text("int main(void) { return 0; }\n")
        plist = self.root / "crates/app/resources/Info.plist"
        subprocess.run(["cc", str(source), f"-Wl,-sectcreate,__TEXT,__info_plist,{plist}",
                        "-o", str(binary)], check=True, capture_output=True)
        staging = self.root / "OpenCap Review.app"
        package_macos.build_bundle(self.root, binary, staging, "-", review=True)
        signature = subprocess.run(["codesign", "--display", "--verbose=4", str(staging)],
                                   check=True, capture_output=True, text=True)
        self.assertIn("Identifier=org.opencap.OpenCap.Review", signature.stderr)
        mismatch = subprocess.run(["codesign", "--verify", "--test-requirement",
                                   '=identifier "org.opencap.OpenCap.Dev"', str(staging)],
                                  capture_output=True, text=True)
        self.assertNotEqual(mismatch.returncode, 0)

    def test_failed_review_signing_identity_verification_preserves_previous_app(self):
        binary = self.prepare_bundle_source().resolve()
        review = self.root / "release/OpenCap Review.app"
        review.mkdir()
        (review / "old-version").write_text("previous review")

        def native_command(*args):
            if args == (str(binary), "--build-identity"):
                return "OpenCap Review\n"
            if args[:3] == ("codesign", "--verify", "--test-requirement"):
                raise subprocess.CalledProcessError(1, args)
            return ""

        with patch.object(package_macos, "__file__", str(self.root / "scripts/package-macos.py")), \
             patch.object(package_macos, "running_pids", return_value=[]), \
             patch.object(package_macos, "rpaths", return_value=[]), \
             patch.object(package_macos, "dependencies", return_value=[]), \
             patch.object(package_macos, "minimum_macos", return_value=(13, 0)), \
             patch.object(package_macos, "run", side_effect=native_command), \
             contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaises(subprocess.CalledProcessError):
                package_macos.package("release", "-", build=False, review=True, binary_override=str(binary))
        self.assertEqual((review / "old-version").read_text(), "previous review")
        self.assertEqual((self.default / "old-version").read_text(), "preserve")

    def test_running_app_is_preserved_and_new_bundle_is_separate(self):
        self.package_with([["99"], []])
        self.assertEqual((self.default / "old-version").read_text(), "preserve")
        new_apps = list((self.root / "release/builds").glob("build-*/OpenCap.app/new-version"))
        self.assertEqual(len(new_apps), 1)
        self.assertEqual(new_apps[0].read_text(), "new executable")

    def test_app_started_during_build_is_preserved(self):
        self.package_with([[], ["99"]])
        self.assertEqual((self.default / "old-version").read_text(), "preserve")
        self.assertEqual(len(list((self.root / "release/builds").glob("build-*/OpenCap.app/new-version"))), 1)

    def test_stopped_app_is_backed_up_before_replacement(self):
        self.package_with([[], []])
        self.assertEqual((self.default / "new-version").read_text(), "new executable")
        backups = list((self.root / "release/builds").glob("previous-*/OpenCap.app/old-version"))
        self.assertEqual(len(backups), 1)
        self.assertEqual(backups[0].read_text(), "preserve")

    def test_failed_bundle_leaves_existing_app_untouched(self):
        def fail(*_args):
            raise RuntimeError("simulated signing failure")
        with self.assertRaisesRegex(RuntimeError, "signing failure"):
            self.package_with([[]], builder=fail)
        self.assertEqual((self.default / "old-version").read_text(), "preserve")


if __name__ == "__main__":
    unittest.main()
