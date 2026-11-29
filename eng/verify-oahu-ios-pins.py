import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
RENDERER = Path("src/AdamE.AppNav.SwiftUI")
HOST_PROJECT = Path("prototype/Host/Host.csproj")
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

    print(f"Oahu.iOS versions match ({version}).")


if __name__ == "__main__":
    try:
        verify()
    except (OSError, ET.ParseError, ValueError) as error:
        sys.exit(str(error))
