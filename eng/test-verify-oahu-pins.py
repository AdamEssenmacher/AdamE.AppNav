import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from shutil import copyfile


ROOT = Path(__file__).resolve().parents[1]
VERIFIER = Path("eng/verify-oahu-pins.py")
WORKFLOW = Path(".github/workflows/release-confidence.yml")
HOSTS = (
    Path("prototype/Host/Host.csproj"),
    Path("prototype/Android/Host/Host.csproj"),
)
INPUTS = (
    VERIFIER,
    WORKFLOW,
    *HOSTS,
    Path("src/AdamE.AppNav.SwiftUI/AdamE.AppNav.SwiftUI.csproj"),
    Path("src/AdamE.AppNav.SwiftUI/Swift/Package.swift"),
    Path("prototype/Shell/ProbeScreens/Package.swift"),
    Path("src/AdamE.AppNav.Compose/AdamE.AppNav.Compose.csproj"),
    Path("prototype/Android/Native/gradle.properties"),
)


def copy_inputs(directory):
    root = Path(directory)
    for path in INPUTS:
        target = root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        copyfile(ROOT / path, target)
    return root


class VerifyOahuPinsTests(unittest.TestCase):
    def test_both_hosts_must_use_oahu_version_for_codegen(self):
        for host in HOSTS:
            with self.subTest(host=host), tempfile.TemporaryDirectory() as directory:
                root = copy_inputs(directory)

                project = root / host
                source = project.read_text(encoding="utf-8")
                reference = 'Include="Oahu.CodeGen.Build" Version="$(OahuVersion)"'
                self.assertEqual(source.count(reference), 1)
                project.write_text(
                    source.replace(reference, 'Include="Oahu.CodeGen.Build" Version="0.0.1"'),
                    encoding="utf-8",
                )

                result = subprocess.run(
                    [sys.executable, str(root / VERIFIER)], capture_output=True, text=True
                )
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(
                    f"{host}: expected Oahu.CodeGen.Build Version '$(OahuVersion)', found '0.0.1'",
                    result.stderr,
                )

    def test_ios_checkout_sha_must_match_package_version(self):
        with tempfile.TemporaryDirectory() as directory:
            root = copy_inputs(directory)
            workflow = root / WORKFLOW
            source = workflow.read_text(encoding="utf-8")
            before_job, job = source.split("  swiftui-ios16-build:\n", 1)
            updated, count = re.subn(
                r"(repository: AdamEssenmacher/AdamE\.Oahu\n +ref: )([0-9a-f]{8})",
                lambda match: match[1] + ("00000000" if match[2] != "00000000" else "11111111"),
                job,
                count=1,
            )
            self.assertEqual(count, 1)
            workflow.write_text(before_job + "  swiftui-ios16-build:\n" + updated, encoding="utf-8")

            result = subprocess.run(
                [sys.executable, str(root / VERIFIER)], capture_output=True, text=True
            )
            self.assertEqual(result.returncode, 1, result.stderr)
            self.assertIn(f"{WORKFLOW}: swiftui-ios16-build OAHU checkout", result.stderr)


if __name__ == "__main__":
    unittest.main()
