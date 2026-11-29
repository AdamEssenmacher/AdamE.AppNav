import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SWIFTUI = Path("src/AdamE.AppNav.SwiftUI")
IOS_RENDERER = SWIFTUI / "AdamE.AppNav.SwiftUI.csproj"
ANDROID_RENDERER = Path("src/AdamE.AppNav.Compose/AdamE.AppNav.Compose.csproj")
IOS_HOST = Path("prototype/Host/Host.csproj")
WORKFLOW = Path(".github/workflows/release-confidence.yml")
RUNTIME_JOB = "swiftui-ios16-build"
# GitHub matches repository names case-insensitively.
OAHU_REPOSITORY = r"""(?mi)^ {10}repository:[ \t]*["']?AdamEssenmacher/AdamE\.Oahu["']?[ \t]*(?:#.*)?$"""
HOSTING = Path("src/AdamE.AppNav.Oahu.Hosting/AdamE.AppNav.Oahu.Hosting.csproj")
HOSTING_CHECKS = Path("tests/Hosting.Checks/Hosting.Checks.csproj")
MANIFESTS = (
    SWIFTUI / "Swift/Package.swift",
    Path("prototype/Shell/ProbeScreens/Package.swift"),
)


def read_project_value(project_path, xpath, attribute=None):
    root = ET.parse(ROOT / project_path)
    matches = root.findall(xpath)
    if len(matches) != 1:
        raise ValueError(f"{project_path}: expected one {xpath}, found {len(matches)}")
    element = matches[0]
    return (element.get(attribute) if attribute else element.text) or ""


def require_value(path, name, actual, expected):
    if actual != expected:
        raise ValueError(f"{path}: expected {name} {expected!r}, found {actual!r}")


def read_package_version(project_path, package):
    reference = f"./ItemGroup/PackageReference[@Include='{package}']"
    return read_project_value(project_path, reference, "Version")


def verify_package_version(project_path, package, expected):
    require_value(project_path, f"{package} Version", read_package_version(project_path, package), expected)


def read_renderer_version(project_path, package):
    version = read_package_version(project_path, package)
    if not re.fullmatch(r"[0-9][0-9A-Za-z.-]*", version):
        raise ValueError(f"{project_path}: expected a literal {package} version, found {version!r}")
    return version


def verify_host(host_project, version):
    verify_package_version(host_project, "Oahu.CodeGen.Build", "$(OahuVersion)")
    host_version = read_project_value(host_project, "./PropertyGroup/OahuVersion")
    require_value(host_project, "OahuVersion", host_version, version)


def resolve_checkout_ref(workflow, job, ref):
    # A ref is either a literal SHA or one workflow-level env variable holding a literal SHA.
    expected = (
        f"{WORKFLOW}: expected one OAHU checkout ref in {job} that is a literal 40-character SHA "
        "or a workflow-level env variable holding one"
    )
    if len(ref) != 1:
        raise ValueError(expected)
    value = ref[0].strip()
    variable = re.fullmatch(r"\$\{\{\s*env\.(\w+)\s*\}\}", value)
    if variable:
        name = variable[1]
        env = re.search(r"(?m)^env:[ \t]*\n((?: {2}[^\n]*\n|[ \t]*\n)*)", workflow)
        values = re.findall(rf"(?m)^ {{2}}{name}:[ \t]*(.*)$", env[1]) if env else []
        if len(values) != 1:
            raise ValueError(f"{expected}; {name} is not defined once in the workflow-level env block")
        # A job, step, or GITHUB_ENV definition would shadow the value read here, in any YAML or shell
        # spelling, so the only mentions allowed outside comment lines are the definition and plain reads.
        # A trailing "#" may sit inside a quoted string, so only whole-line comments are skipped.
        code = re.sub(r"(?m)^[ \t]*#.*$", "", workflow)
        if len(re.findall(rf"(?i)(?<![\w.$])(?<!\$\{{){name}(?!\w)", code)) != 1:
            raise ValueError(f"{expected}; {name} must only be defined in the workflow-level env block")
        value = values[0].strip()
    if not re.fullmatch(r"[0-9a-fA-F]{40}", value):
        raise ValueError(f"{expected}, found {value!r}")
    return value.lower()


def read_checkout_shas():
    workflow = (ROOT / WORKFLOW).read_text(encoding="utf-8")
    # Read the block-style job and checkout inputs used by Release Confidence.
    jobs = re.split(r"(?m)^  ([\w-]+):[^\n]*\n", workflow)
    if jobs[1::2].count(RUNTIME_JOB) != 1:
        raise ValueError(f"{WORKFLOW}: expected one {RUNTIME_JOB} job")

    shas = {}
    found = 0
    # Report the runtime job first; the other checkouts are compared with it.
    for job, body in sorted(zip(jobs[1::2], jobs[2::2]), key=lambda item: item[0] != RUNTIME_JOB):
        oahu_inputs = []
        for step in re.split(r"(?m)^      - ", body)[1:]:
            if not re.search(r"(?m)^(?: {8})?uses: actions/checkout@\S+", step):
                continue
            inputs = re.search(r"(?m)^ {8}with:[ \t]*\n((?: {10}[^\n]*\n?)*)", step)
            if inputs and re.search(OAHU_REPOSITORY, inputs[1]):
                oahu_inputs.append(inputs[1])
        found += len(oahu_inputs)
        if len(oahu_inputs) > 1 or (job == RUNTIME_JOB and not oahu_inputs):
            raise ValueError(f"{WORKFLOW}: expected one AdamEssenmacher/AdamE.Oahu checkout in {job}")
        if oahu_inputs:
            refs = re.findall(r"(?m)^ {10}ref:[ \t]*(.*)$", oahu_inputs[0])
            shas[job] = resolve_checkout_ref(workflow, job, refs)
    # A checkout this reader cannot place in a job would escape the comparison.
    if found != len(re.findall(r"(?mi)^[^#\n]*\brepository:.*\badame\.oahu(?![\w.-])", workflow)):
        raise ValueError(f"{WORKFLOW}: expected every AdamEssenmacher/AdamE.Oahu checkout to be a block-style job step")
    return shas


def verify_ios(version):
    verify_package_version(IOS_HOST, "Oahu.iOS", "$(OahuVersion)")
    verify_host(IOS_HOST, version)

    for manifest in MANIFESTS:
        source = (ROOT / manifest).read_text(encoding="utf-8")
        matches = re.findall(r'appendingPathComponent\("oahu\.ios/([^/"]+)/swift/OahuRuntime"\)', source)
        if len(matches) != 1:
            raise ValueError(f"{manifest}: expected one OahuRuntime fallback path pinned to {version!r}")
        require_value(manifest, "OahuRuntime fallback version", matches[0], version)

    revision = re.search(r"\.g([0-9a-fA-F]{8})$", version)
    if not revision:
        raise ValueError(f"{IOS_RENDERER}: expected Oahu.iOS version {version!r} to end in .g<8 hex digits>")
    checkout_shas = read_checkout_shas()
    for job, checkout_sha in checkout_shas.items():
        if not checkout_sha.startswith(revision[1].lower()):
            raise ValueError(
                f"{WORKFLOW}: {job} OAHU checkout {checkout_sha!r} "
                f"must start with {revision[1]!r} from Oahu.iOS {version!r}"
            )
        require_value(WORKFLOW, f"{job} OAHU checkout", checkout_sha, checkout_shas[RUNTIME_JOB])
    return checkout_shas[RUNTIME_JOB]


def verify_android(version):
    host_project = Path("prototype/Android/Host/Host.csproj")
    gradle_properties = Path("prototype/Android/Native/gradle.properties")
    verify_host(host_project, version)

    source = (ROOT / gradle_properties).read_text(encoding="utf-8")
    matches = re.findall(r"^oahuAndroidVersion=(.*)$", source, re.MULTILINE)
    if len(matches) != 1:
        raise ValueError(f"{gradle_properties}: expected one oahuAndroidVersion pinned to {version!r}")
    require_value(gradle_properties, "oahuAndroidVersion", matches[0], version)


def verify():
    version = read_renderer_version(IOS_RENDERER, "Oahu.iOS")
    verify_package_version(ANDROID_RENDERER, "Oahu.Android", version)
    verify_package_version(HOSTING, "Oahu", version)
    verify_package_version(HOSTING_CHECKS, "Oahu.Testing", version)
    checkout_sha = verify_ios(version)
    verify_android(version)
    print(f"OAHU versions match ({version}, iOS checkout {checkout_sha}).")


if __name__ == "__main__":
    try:
        verify()
    except (OSError, ET.ParseError, ValueError) as error:
        sys.exit(str(error))
