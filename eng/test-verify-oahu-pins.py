import re
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from shutil import copyfile


ROOT = Path(__file__).resolve().parents[1]
VERIFIER = Path("eng/verify-oahu-pins.py")
WORKFLOW = Path(".github/workflows/release-confidence.yml")
IOS_HOST = Path("prototype/Host/Host.csproj")
ANDROID_HOST = Path("prototype/Android/Host/Host.csproj")
IOS_RENDERER = Path("src/AdamE.AppNav.SwiftUI/AdamE.AppNav.SwiftUI.csproj")
ANDROID_RENDERER = Path("src/AdamE.AppNav.Compose/AdamE.AppNav.Compose.csproj")
GRADLE_PROPERTIES = Path("prototype/Android/Native/gradle.properties")
IOS_INPUTS = (
    IOS_HOST,
    IOS_RENDERER,
    Path("src/AdamE.AppNav.SwiftUI/Swift/Package.swift"),
    Path("prototype/Shell/ProbeScreens/Package.swift"),
)
ANDROID_INPUTS = (
    ANDROID_HOST,
    ANDROID_RENDERER,
    GRADLE_PROPERTIES,
)
HOSTING_PINS = (
    (Path("src/AdamE.AppNav.Oahu.Hosting/AdamE.AppNav.Oahu.Hosting.csproj"), "Oahu"),
    (Path("tests/Hosting.Checks/Hosting.Checks.csproj"), "Oahu.Testing"),
)
PINNED_INPUTS = (*IOS_INPUTS, *ANDROID_INPUTS, *(path for path, _ in HOSTING_PINS))
BUMPED_REVISION = "1234abcd"
BUMPED_VERSION = f"99.0.0-preview.test.g{BUMPED_REVISION}"


class VerifyOahuPinsTests(unittest.TestCase):
    def copy_fixture(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        for path in (VERIFIER, WORKFLOW, *PINNED_INPUTS):
            target = root / path
            target.parent.mkdir(parents=True, exist_ok=True)
            copyfile(ROOT / path, target)
        return root

    def bump_pins(self, root, paths):
        ios_renderer = ET.parse(ROOT / IOS_RENDERER)
        version = ios_renderer.find("./ItemGroup/PackageReference[@Include='Oahu.iOS']").attrib["Version"]
        self.assertNotEqual(version, BUMPED_VERSION)
        for path in paths:
            target = root / path
            source = target.read_text(encoding="utf-8")
            self.assertIn(version, source, str(path))
            target.write_text(source.replace(version, BUMPED_VERSION), encoding="utf-8")
        if IOS_RENDERER in paths:
            self.replace_ios_checkout_revision(root, lambda revision: BUMPED_REVISION)
        return version

    def replace_ios_checkout_revision(self, root, replace_revision):
        workflow = root / WORKFLOW
        source = workflow.read_text(encoding="utf-8")
        before_job, job = source.split("  swiftui-ios16-build:\n", 1)
        updated, count = re.subn(
            r"(repository: AdamEssenmacher/AdamE\.Oahu\n +ref: )([0-9a-fA-F]{8})",
            lambda match: match[1] + replace_revision(match[2]),
            job,
            count=1,
        )
        self.assertEqual(count, 1)
        workflow.write_text(before_job + "  swiftui-ios16-build:\n" + updated, encoding="utf-8")

    def run_verifier(self, root):
        return subprocess.run([sys.executable, str(root / VERIFIER)], capture_output=True, text=True)

    def test_both_hosts_must_use_oahu_version_for_codegen(self):
        for host in (IOS_HOST, ANDROID_HOST):
            with self.subTest(host=host):
                root = self.copy_fixture()
                project = root / host
                source = project.read_text(encoding="utf-8")
                reference = 'Include="Oahu.CodeGen.Build" Version="$(OahuVersion)"'
                self.assertEqual(source.count(reference), 1)
                project.write_text(
                    source.replace(reference, 'Include="Oahu.CodeGen.Build" Version="0.0.1"'),
                    encoding="utf-8",
                )

                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(
                    f"{host}: expected Oahu.CodeGen.Build Version '$(OahuVersion)', found '0.0.1'",
                    result.stderr,
                )

    def test_hosting_pins_must_match_the_renderers(self):
        for stale_path, package in HOSTING_PINS:
            with self.subTest(package=package):
                root = self.copy_fixture()
                old_version = self.bump_pins(root, [path for path in PINNED_INPUTS if path != stale_path])
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(
                    f"{stale_path}: expected {package} Version {BUMPED_VERSION!r}, found {old_version!r}",
                    result.stderr,
                )

    def test_renderers_must_match_each_other(self):
        root = self.copy_fixture()
        old_version = self.bump_pins(root, ANDROID_INPUTS)
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(
            f"{ANDROID_RENDERER}: expected Oahu.Android Version {old_version!r}, found {BUMPED_VERSION!r}",
            result.stderr,
        )

    def test_ios_checkout_sha_must_match_package_version(self):
        root = self.copy_fixture()
        self.replace_ios_checkout_revision(
            root, lambda revision: "00000000" if revision != "00000000" else "11111111"
        )
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(f"{WORKFLOW}: swiftui-ios16-build OAHU checkout", result.stderr)

    def test_gradle_aar_version_must_match_the_renderers(self):
        root = self.copy_fixture()
        old_version = self.bump_pins(root, (GRADLE_PROPERTIES,))
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(
            f"{GRADLE_PROPERTIES}: expected oahuAndroidVersion {old_version!r}, found {BUMPED_VERSION!r}",
            result.stderr,
        )

    def test_coordinated_bump_passes(self):
        root = self.copy_fixture()
        self.bump_pins(root, PINNED_INPUTS)
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 0, result.stderr)


if __name__ == "__main__":
    unittest.main()
