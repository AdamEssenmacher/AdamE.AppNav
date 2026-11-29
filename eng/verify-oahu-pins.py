import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SWIFTUI = Path("src/AdamE.AppNav.SwiftUI")
IOS_HOST = Path("prototype/Host/Host.csproj")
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


def read_renderer_version(project_path, package):
    version = read_package_version(project_path, package)
    if not re.fullmatch(r"[0-9][0-9A-Za-z.-]*", version):
        raise ValueError(f"{project_path}: expected a literal {package} version, found {version!r}")
    return version


def verify_ios():
    renderer_project = SWIFTUI / "AdamE.AppNav.SwiftUI.csproj"
    version = read_renderer_version(renderer_project, "Oahu.iOS")

    host_reference = read_package_version(IOS_HOST, "Oahu.iOS")
    require_value(IOS_HOST, "Oahu.iOS Version", host_reference, "$(OahuVersion)")
    host_version = read_project_value(IOS_HOST, "./PropertyGroup/OahuVersion")
    require_value(IOS_HOST, "OahuVersion", host_version, version)

    for manifest in MANIFESTS:
        source = (ROOT / manifest).read_text(encoding="utf-8")
        matches = re.findall(r'appendingPathComponent\("oahu\.ios/([^/"]+)/swift/OahuRuntime"\)', source)
        if len(matches) != 1:
            raise ValueError(f"{manifest}: expected one OahuRuntime fallback path pinned to {version!r}")
        require_value(manifest, "OahuRuntime fallback version", matches[0], version)

    print(f"Oahu.iOS versions match ({version}).")


def verify_android():
    renderer_project = Path("src/AdamE.AppNav.Compose/AdamE.AppNav.Compose.csproj")
    host_project = Path("prototype/Android/Host/Host.csproj")
    gradle_project = Path("prototype/Android/Native/screens/build.gradle.kts")
    version = read_renderer_version(renderer_project, "Oahu.Android")

    codegen_reference = read_package_version(host_project, "Oahu.CodeGen.Build")
    require_value(host_project, "Oahu.CodeGen.Build Version", codegen_reference, "$(OahuVersion)")
    host_version = read_project_value(host_project, "./PropertyGroup/OahuVersion")
    require_value(host_project, "OahuVersion", host_version, version)

    source = (ROOT / gradle_project).read_text(encoding="utf-8")
    matches = re.findall(r'^\s*"\$it/oahu\.android/([^/"]+)/lib/[^/"]+"\s*$', source, re.MULTILINE)
    if len(matches) != 1:
        raise ValueError(f"{gradle_project}: expected one Oahu.Android AAR path pinned to {version!r}")
    require_value(gradle_project, "Oahu.Android AAR version", matches[0], version)

    print(f"Oahu.Android versions match ({version}).")


if __name__ == "__main__":
    try:
        verify_ios()
        verify_android()
    except (OSError, ET.ParseError, ValueError) as error:
        sys.exit(str(error))
