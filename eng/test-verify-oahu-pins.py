import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from shutil import copyfile


ROOT = Path(__file__).resolve().parents[1]
VERIFIER = Path("eng/verify-oahu-pins.py")
HOSTS = (
    Path("prototype/Host/Host.csproj"),
    Path("prototype/Android/Host/Host.csproj"),
)
INPUTS = (
    VERIFIER,
    *HOSTS,
    Path("src/AdamE.AppNav.SwiftUI/AdamE.AppNav.SwiftUI.csproj"),
    Path("src/AdamE.AppNav.SwiftUI/Swift/Package.swift"),
    Path("prototype/Shell/ProbeScreens/Package.swift"),
    Path("src/AdamE.AppNav.Compose/AdamE.AppNav.Compose.csproj"),
    Path("prototype/Android/Native/screens/build.gradle.kts"),
)


class VerifyOahuPinsTests(unittest.TestCase):
    def test_both_hosts_must_use_oahu_version_for_codegen(self):
        for host in HOSTS:
            with self.subTest(host=host), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                for path in INPUTS:
                    target = root / path
                    target.parent.mkdir(parents=True, exist_ok=True)
                    copyfile(ROOT / path, target)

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


if __name__ == "__main__":
    unittest.main()
