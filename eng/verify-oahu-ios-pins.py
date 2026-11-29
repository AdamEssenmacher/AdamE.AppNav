import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
RENDERER = Path("src/AdamE.AppNav.SwiftUI")
HOST_PROJECT = Path("prototype/Host/Host.csproj")
WORKFLOW = Path(".github/workflows/release-confidence.yml")
MANIFESTS = (
    RENDERER / "Swift/Package.swift",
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


def read_runtime_checkout_sha():
    workflow = (ROOT / WORKFLOW).read_text(encoding="utf-8")
    # Read the block-style job and checkout inputs used by Release Confidence.
    jobs = re.split(r"(?m)^  ([\w-]+):[^\n]*\n", workflow)
    runtime_jobs = [body for name, body in zip(jobs[1::2], jobs[2::2]) if name == "swiftui-ios16-build"]
    if len(runtime_jobs) != 1:
        raise ValueError(f"{WORKFLOW}: expected one swiftui-ios16-build job")

    runtime_inputs = []
    for step in re.split(r"(?m)^      - ", runtime_jobs[0])[1:]:
        if not re.search(r"(?m)^(?: {8})?uses: actions/checkout@\S+", step):
            continue
        inputs = re.search(r"(?m)^ {8}with:[ \t]*\n((?: {10}[^\n]*\n?)*)", step)
        if inputs and re.search(r"(?m)^ {10}repository: AdamEssenmacher/AdamE\.Oahu[ \t]*$", inputs[1]):
            runtime_inputs.append(inputs[1])
    if len(runtime_inputs) != 1:
        raise ValueError(f"{WORKFLOW}: expected one AdamEssenmacher/AdamE.Oahu checkout in swiftui-ios16-build")

    refs = re.findall(r"(?m)^ {10}ref:[ \t]*(.*)$", runtime_inputs[0])
    if len(refs) != 1 or not re.fullmatch(r"[0-9a-fA-F]{40}", refs[0].strip()):
        raise ValueError(f"{WORKFLOW}: expected one literal 40-character OAHU checkout SHA in swiftui-ios16-build")
    return refs[0].strip().lower()


def verify():
    oahu_reference = "./ItemGroup/PackageReference[@Include='Oahu.iOS']"
    renderer_project = RENDERER / "AdamE.AppNav.SwiftUI.csproj"
    version = read_project_value(renderer_project, oahu_reference, "Version")
    if not re.fullmatch(r"[0-9][0-9A-Za-z.-]*", version):
        raise ValueError(f"{renderer_project}: expected a literal Oahu.iOS version, found {version!r}")

    host_reference = read_project_value(HOST_PROJECT, oahu_reference, "Version")
    require_value(HOST_PROJECT, "Oahu.iOS Version", host_reference, "$(OahuVersion)")
    host_version = read_project_value(HOST_PROJECT, "./PropertyGroup/OahuVersion")
    require_value(HOST_PROJECT, "OahuVersion", host_version, version)

    for manifest in MANIFESTS:
        source = (ROOT / manifest).read_text(encoding="utf-8")
        matches = re.findall(r'appendingPathComponent\("oahu\.ios/([^/"]+)/swift/OahuRuntime"\)', source)
        if len(matches) != 1:
            raise ValueError(f"{manifest}: expected one OahuRuntime fallback path pinned to {version!r}")
        require_value(manifest, "OahuRuntime fallback version", matches[0], version)

    revision = re.search(r"\.g([0-9a-fA-F]{8})$", version)
    if not revision:
        raise ValueError(f"{renderer_project}: expected Oahu.iOS version {version!r} to end in .g<8 hex digits>")
    checkout_sha = read_runtime_checkout_sha()
    if not checkout_sha.startswith(revision[1].lower()):
        raise ValueError(
            f"{WORKFLOW}: swiftui-ios16-build OAHU checkout {checkout_sha!r} "
            f"must start with {revision[1]!r} from Oahu.iOS {version!r}"
        )

    print(f"Oahu.iOS pins match ({version}, checkout {checkout_sha}).")


if __name__ == "__main__":
    try:
        verify()
    except (OSError, ET.ParseError, ValueError) as error:
        sys.exit(str(error))
