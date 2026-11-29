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
RUNTIME_JOB = "swiftui-ios16-build"
ENV_REF = "${{ env.OAHU_SOURCE_REF }}"
OAHU_CHECKOUT = "repository: AdamEssenmacher/AdamE.Oahu\n"


def ref_error(job):
    return (
        f"{WORKFLOW}: expected one OAHU checkout ref in {job} that is a literal 40-character SHA "
        "or a workflow-level env variable holding one"
    )


REF_ERROR = ref_error(RUNTIME_JOB)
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
        # The revision lives in the workflow-level env variable or in literal checkout refs.
        workflow = root / WORKFLOW
        updated, count = re.subn(
            r"(?m)^(  OAHU_SOURCE_REF: | +repository: AdamEssenmacher/AdamE\.Oahu\n +ref: )([0-9a-fA-F]{8})",
            lambda match: match[1] + replace_revision(match[2]),
            workflow.read_text(encoding="utf-8"),
        )
        self.assertGreaterEqual(count, 1)
        workflow.write_text(updated, encoding="utf-8")

    def read_pinned_sha(self):
        source = (ROOT / WORKFLOW).read_text(encoding="utf-8")
        shas = set(
            re.findall(
                r"(?m)^(?:  OAHU_SOURCE_REF: | +repository: AdamEssenmacher/AdamE\.Oahu\n +ref: )([0-9a-fA-F]{40})$",
                source,
            )
        )
        self.assertEqual(len(shas), 1)
        return shas.pop()

    def write_checkout_refs(self, root, env_value, refs=None, default_ref=ENV_REF):
        """Rewrite the env variable (None removes it) and each job's OAHU checkout ref."""
        workflow = root / WORKFLOW
        source = re.sub(r"(?m)^  OAHU_SOURCE_REF:.*\n", "", workflow.read_text(encoding="utf-8"))
        if env_value is not None:
            source, count = re.subn(r"(?m)^env:\n", f"env:\n  OAHU_SOURCE_REF: {env_value}\n", source)
            self.assertEqual(count, 1)
        parts = re.split(r"(?m)^(  [\w-]+:[^\n]*\n)", source)
        seen = set()
        for index in range(1, len(parts), 2):
            job = parts[index].strip().split(":")[0]
            ref = (refs or {}).get(job, default_ref)
            parts[index + 1], count = re.subn(
                r"(repository: AdamEssenmacher/AdamE\.Oahu\n +ref: ).*",
                lambda match: match[1] + ref,
                parts[index + 1],
            )
            if count:
                seen.add(job)
        self.assertIn(RUNTIME_JOB, seen)
        self.assertGreaterEqual(seen, set(refs or {}))
        workflow.write_text("".join(parts), encoding="utf-8")
        return seen

    def edit_job(self, root, job, old, new):
        workflow = root / WORKFLOW
        before_job, body = workflow.read_text(encoding="utf-8").split(f"  {job}:\n", 1)
        self.assertIn(old, body)
        workflow.write_text(before_job + f"  {job}:\n" + body.replace(old, new, 1), encoding="utf-8")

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

    def test_env_checkout_ref_holding_the_sha_passes(self):
        root = self.copy_fixture()
        self.write_checkout_refs(root, self.read_pinned_sha())
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_literal_checkout_sha_passes(self):
        root = self.copy_fixture()
        self.write_checkout_refs(root, None, default_ref=self.read_pinned_sha())
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_env_checkout_ref_must_be_defined(self):
        root = self.copy_fixture()
        self.write_checkout_refs(root, None)
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(f"{REF_ERROR}; OAHU_SOURCE_REF is not defined once", result.stderr)

    def test_env_checkout_ref_must_hold_a_sha(self):
        for value in ("main", self.read_pinned_sha()[:8], "${{ inputs.oahu_ref }}"):
            with self.subTest(value=value):
                root = self.copy_fixture()
                self.write_checkout_refs(root, value)
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(f"{REF_ERROR}, found {value!r}", result.stderr)

    def test_checkout_ref_must_be_a_sha_or_workflow_env_variable(self):
        for ref in ("main", "${{ github.sha }}", "${{ vars.OAHU_SOURCE_REF }}", "${{ env.OAHU_SOURCE_REF || 'main' }}"):
            with self.subTest(ref=ref):
                root = self.copy_fixture()
                self.write_checkout_refs(root, self.read_pinned_sha(), {RUNTIME_JOB: ref})
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(f"{REF_ERROR}, found {ref!r}", result.stderr)

    def test_env_checkout_ref_must_not_be_shadowed(self):
        sha = self.read_pinned_sha()
        job_env = "    env:\n      DEVELOPER_DIR:"
        run = "        run: bash eng/check-swiftui-ios16.sh"
        shadows = (
            (job_env, "    env:\n      OAHU_SOURCE_REF: main\n      DEVELOPER_DIR:"),
            (job_env, '    env:\n      "OAHU_SOURCE_REF": main\n      DEVELOPER_DIR:'),
            (job_env, "    env:\n      oahu_source_ref: main\n      DEVELOPER_DIR:"),
            (job_env, "    env: { OAHU_SOURCE_REF: main }\n    # DEVELOPER_DIR:"),
            (run, '        run: echo "OAHU_SOURCE_REF=main" >> "$GITHUB_ENV"'),
            (run, "        run: \"{ echo 'OAHU_SOURCE_REF<<EOF'; echo main; echo EOF; } >> $GITHUB_ENV\""),
            (run, '        run: echo "issue #1"; echo "OAHU_SOURCE_REF=main" >> "$GITHUB_ENV"'),
            (job_env, '    env: { NOTE: "a #b", OAHU_SOURCE_REF: main }\n    # DEVELOPER_DIR:'),
            (run, run + " # OAHU_SOURCE_REF: main"),
        )
        for old, new in shadows:
            with self.subTest(shadow=new):
                root = self.copy_fixture()
                self.write_checkout_refs(root, sha)
                self.edit_job(root, RUNTIME_JOB, old, new)
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(
                    f"{REF_ERROR}; OAHU_SOURCE_REF must only be defined in the workflow-level env block",
                    result.stderr,
                )

    def test_every_oahu_checkout_must_use_the_runtime_sha(self):
        sha = self.read_pinned_sha()
        jobs = self.write_checkout_refs(self.copy_fixture(), sha) - {RUNTIME_JOB}
        self.assertTrue(jobs)
        for job in sorted(jobs):
            for ref in ("main", sha[:-1] + ("0" if sha[-1] != "0" else "1")):
                with self.subTest(job=job, ref=ref):
                    root = self.copy_fixture()
                    self.write_checkout_refs(root, sha, {job: ref})
                    result = self.run_verifier(root)
                    self.assertEqual(result.returncode, 1, result.stderr)
                    if ref == "main":
                        self.assertIn(f"{ref_error(job)}, found {ref!r}", result.stderr)
                    else:
                        self.assertIn(f"{WORKFLOW}: expected {job} OAHU checkout {sha!r}, found {ref!r}", result.stderr)

    def test_env_checkout_ref_may_be_read_and_mentioned_in_comment_lines(self):
        root = self.copy_fixture()
        self.write_checkout_refs(root, self.read_pinned_sha())
        self.edit_job(
            root,
            RUNTIME_JOB,
            "        run: bash eng/check-swiftui-ios16.sh",
            '        # OAHU_SOURCE_REF: pinned\n        run: echo "$OAHU_SOURCE_REF ${OAHU_SOURCE_REF}"',
        )
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_oahu_checkouts_are_found_however_the_repository_is_spelled(self):
        sha = self.read_pinned_sha()
        jobs = self.write_checkout_refs(self.copy_fixture(), sha) - {RUNTIME_JOB}
        spellings = (
            "repository: adamessenmacher/adame.oahu\n",
            "repository: AdamEssenmacher/AdamE.Oahu # sources\n",
            'repository: "AdamEssenmacher/AdamE.Oahu"\n',
        )
        for job in sorted(jobs):
            for spelling in spellings:
                with self.subTest(job=job, spelling=spelling):
                    root = self.copy_fixture()
                    self.write_checkout_refs(root, sha)
                    self.edit_job(root, job, OAHU_CHECKOUT + "          ref: " + ENV_REF, spelling + "          ref: main")
                    result = self.run_verifier(root)
                    self.assertEqual(result.returncode, 1, result.stderr)
                    self.assertIn(f"{ref_error(job)}, found 'main'", result.stderr)

    def test_oahu_checkout_outside_a_block_style_step_is_rejected(self):
        root = self.copy_fixture()
        self.write_checkout_refs(root, self.read_pinned_sha())
        self.edit_job(
            root,
            RUNTIME_JOB,
            "      - name: Compile AppNavSwiftUI at iOS 16\n",
            "      - uses: actions/checkout@v7\n"
            "        with: { repository: AdamEssenmacher/AdamE.Oahu, ref: main }\n"
            "      - name: Compile AppNavSwiftUI at iOS 16\n",
        )
        result = self.run_verifier(root)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("expected every AdamEssenmacher/AdamE.Oahu checkout to be a block-style job step", result.stderr)

    def test_every_oahu_checkout_must_have_one_ref(self):
        sha = self.read_pinned_sha()
        jobs = self.write_checkout_refs(self.copy_fixture(), sha)
        for job in sorted(jobs):
            with self.subTest(job=job):
                root = self.copy_fixture()
                self.write_checkout_refs(root, sha)
                self.edit_job(root, job, OAHU_CHECKOUT + "          ref: " + ENV_REF + "\n", OAHU_CHECKOUT)
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(ref_error(job) + "\n", result.stderr)

    def test_a_job_must_not_check_out_oahu_twice(self):
        sha = self.read_pinned_sha()
        jobs = self.write_checkout_refs(self.copy_fixture(), sha)
        step = f"      - uses: actions/checkout@v7\n        with:\n          {OAHU_CHECKOUT}          ref: {sha}\n"
        for job in sorted(jobs):
            with self.subTest(job=job):
                root = self.copy_fixture()
                self.write_checkout_refs(root, sha)
                self.edit_job(root, job, "    steps:\n", "    steps:\n" + step)
                result = self.run_verifier(root)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn(f"{WORKFLOW}: expected one AdamEssenmacher/AdamE.Oahu checkout in {job}", result.stderr)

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
