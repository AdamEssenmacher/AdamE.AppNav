#!/usr/bin/env bash

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
package_directory="${1:-artifacts/packages}"
expected_package_version="${2:-}"
if [[ -z "$expected_package_version" ]]; then
  echo 'Usage: verify-package-assets.sh <package-directory> <expected-package-version>' >&2
  exit 2
fi

shopt -s nullglob
core_candidates=("${package_directory}"/AdamE.AppNav.[0-9]*.nupkg)
maui_candidates=("${package_directory}"/AdamE.AppNav.Maui.[0-9]*.nupkg)
core_symbol_candidates=("${package_directory}"/AdamE.AppNav.[0-9]*.snupkg)
maui_symbol_candidates=("${package_directory}"/AdamE.AppNav.Maui.[0-9]*.snupkg)
ios_candidates=("${package_directory}"/AdamE.AppNav.iOS.[0-9]*.nupkg)
ios_symbol_candidates=("${package_directory}"/AdamE.AppNav.iOS.[0-9]*.snupkg)
android_candidates=("${package_directory}"/AdamE.AppNav.Android.[0-9]*.nupkg)
android_symbol_candidates=("${package_directory}"/AdamE.AppNav.Android.[0-9]*.snupkg)

if [[ ${#core_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav package in ${package_directory}." >&2
  exit 1
fi

if [[ ${#maui_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav.Maui package in ${package_directory}." >&2
  exit 1
fi

if [[ ${#core_symbol_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav symbol package in ${package_directory}." >&2
  exit 1
fi

if [[ ${#maui_symbol_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav.Maui symbol package in ${package_directory}." >&2
  exit 1
fi

if [[ ${#ios_candidates[@]} -ne 1 || ${#ios_symbol_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav.iOS package and symbol package in ${package_directory}." >&2
  exit 1
fi

if [[ ${#android_candidates[@]} -ne 1 || ${#android_symbol_candidates[@]} -ne 1 ]]; then
  echo "Expected exactly one AdamE.AppNav.Android package and symbol package in ${package_directory}." >&2
  exit 1
fi

core_entries="$(unzip -Z1 "${core_candidates[0]}")"
android_entries="$(unzip -Z1 "${android_candidates[0]}")"
android_symbol_entries="$(unzip -Z1 "${android_symbol_candidates[0]}")"
android_nuspec="$(unzip -p "${android_candidates[0]}" AdamE.AppNav.Android.nuspec)"
ios_entries="$(unzip -Z1 "${ios_candidates[0]}")"
ios_symbol_entries="$(unzip -Z1 "${ios_symbol_candidates[0]}")"
ios_nuspec="$(unzip -p "${ios_candidates[0]}" AdamE.AppNav.iOS.nuspec)"
maui_entries="$(unzip -Z1 "${maui_candidates[0]}")"
core_symbol_entries="$(unzip -Z1 "${core_symbol_candidates[0]}")"
maui_symbol_entries="$(unzip -Z1 "${maui_symbol_candidates[0]}")"
maui_nuspec="$(unzip -p "${maui_candidates[0]}" AdamE.AppNav.Maui.nuspec)"
core_nuspec="$(unzip -p "${core_candidates[0]}" AdamE.AppNav.nuspec)"

dotnet run \
  --file "$ROOT/eng/verify-package-versions.cs" \
  -- \
  "$expected_package_version" \
  "${core_candidates[0]}" \
  "${maui_candidates[0]}"

require_asset() {
  local entries="$1"
  local pattern="$2"
  local description="$3"

  if ! grep -Eq "${pattern}" <<<"${entries}"; then
    echo "Package is missing ${description}." >&2
    exit 1
  fi
}

reject_asset() {
  local entries="$1"
  local pattern="$2"
  local description="$3"

  if grep -Eq "${pattern}" <<<"${entries}"; then
    echo "Package unexpectedly contains ${description}." >&2
    exit 1
  fi
}

verify_symbol_archive() {
  local package="$1"
  local entries="$2"
  local pdb_pattern="$3"
  local expected_source="$4"
  local description="$5"

  if ! unzip -tq "${package}" >/dev/null; then
    echo "${description} symbol package is not a readable ZIP archive." >&2
    exit 1
  fi

  local pdb_count
  pdb_count="$(grep -Ec "${pdb_pattern}" <<<"${entries}")"
  if [[ "${pdb_count}" -eq 0 ]]; then
    echo "${description} symbol package contains no expected portable PDB entries." >&2
    exit 1
  fi

  local pdb_entry
  while IFS= read -r pdb_entry; do
    [[ -n "${pdb_entry}" ]] || continue

    local signature
    signature="$(set +o pipefail; unzip -p "${package}" "${pdb_entry}" | dd bs=4 count=1 2>/dev/null)"
    if [[ "${signature}" != "BSJB" ]]; then
      echo "${description} symbol entry '${pdb_entry}' is not a portable PDB." >&2
      exit 1
    fi

    if ! unzip -p "${package}" "${pdb_entry}" | strings | grep -F "${expected_source}" >/dev/null; then
      echo "${description} symbol entry '${pdb_entry}' does not describe '${expected_source}'." >&2
      exit 1
    fi
  done < <(grep -E "${pdb_pattern}" <<<"${entries}")
}

require_asset "${core_entries}" '^lib/net11\.0/AdamE\.AppNav\.dll$' 'the core net11.0 assembly'
require_asset "${core_entries}" '^analyzers/dotnet/cs/AdamE\.AppNav\.Generators\.dll$' 'the route source generator'
reject_asset "${core_entries}" '^analyzers/dotnet/cs/AdamE\.AppNav\.Maui\.Generators\.dll$' 'the MAUI page source generator'
require_asset "${core_symbol_entries}" '^lib/net11\.0/AdamE\.AppNav\.pdb$' 'the core portable PDB'
reject_asset "${core_nuspec}" '<dependency id="JetBrains\.Annotations"' 'a core dependency on JetBrains.Annotations'

require_asset "${maui_entries}" '^lib/net11\.0/AdamE\.AppNav\.Maui\.dll$' 'the MAUI net11.0 assembly'
require_asset "${maui_entries}" '^lib/net11\.0-android[^/]*/AdamE\.AppNav\.Maui\.dll$' 'the MAUI net11.0 Android assembly'
require_asset "${maui_entries}" '^lib/net11\.0-ios[^/]*/AdamE\.AppNav\.Maui\.dll$' 'the MAUI net11.0 iOS assembly'
require_asset "${maui_entries}" '^lib/net11\.0-maccatalyst[^/]*/AdamE\.AppNav\.Maui\.dll$' 'the MAUI net11.0 Mac Catalyst assembly'
require_asset "${maui_entries}" '^analyzers/dotnet/cs/AdamE\.AppNav\.Maui\.Generators\.dll$' 'the MAUI page source generator'
reject_asset "${maui_entries}" '^analyzers/dotnet/cs/AdamE\.AppNav\.Generators\.dll$' 'the route source generator directly'
require_asset "${maui_symbol_entries}" '^lib/net11\.0/AdamE\.AppNav\.Maui\.pdb$' 'the MAUI net11.0 portable PDB'
require_asset "${maui_symbol_entries}" '^lib/net11\.0-android[^/]*/AdamE\.AppNav\.Maui\.pdb$' 'the MAUI Android portable PDB'
require_asset "${maui_symbol_entries}" '^lib/net11\.0-ios[^/]*/AdamE\.AppNav\.Maui\.pdb$' 'the MAUI iOS portable PDB'
require_asset "${maui_symbol_entries}" '^lib/net11\.0-maccatalyst[^/]*/AdamE\.AppNav\.Maui\.pdb$' 'the MAUI Mac Catalyst portable PDB'
require_asset "${maui_nuspec}" '<group targetFramework="net11\.0">' 'the MAUI net11.0 dependency group'
require_asset "${maui_nuspec}" '<dependency id="Microsoft\.Maui\.Controls" version="11\.0\.0"' 'the MAUI 11 dependency for net11.0 assets'
require_asset "${ios_entries}" '^lib/net11\.0-ios[^/]*/AdamE\.AppNav\.iOS\.dll$' 'the UIKit adapter iOS assembly'
reject_asset "${ios_entries}" '^lib/net11\.0/' 'a platform-neutral UIKit adapter assembly'
reject_asset "${ios_entries}" '^analyzers/' 'a source generator in the UIKit adapter'
require_asset "${ios_symbol_entries}" '^lib/net11\.0-ios[^/]*/AdamE\.AppNav\.iOS\.pdb$' 'the UIKit adapter portable PDB'
ios_core_dependency="<dependency id=\"AdamE\.AppNav\" version=\"${expected_package_version//./\\.}\""
require_asset "${ios_nuspec}" "${ios_core_dependency}" 'the UIKit adapter dependency on the same AppNav core version'
if grep -Eq '<dependency id="Microsoft\.Maui' <<<"${ios_nuspec}"; then
  echo 'The UIKit adapter package unexpectedly depends on MAUI.' >&2
  exit 1
fi
require_asset "${android_entries}" '^lib/net11\.0-android[^/]*/AdamE\.AppNav\.Android\.dll$' 'the Android adapter assembly'
reject_asset "${android_entries}" '^lib/net11\.0/' 'a platform-neutral Android adapter assembly'
reject_asset "${android_entries}" '^analyzers/' 'a source generator in the Android adapter'
require_asset "${android_symbol_entries}" '^lib/net11\.0-android[^/]*/AdamE\.AppNav\.Android\.pdb$' 'the Android adapter portable PDB'
require_asset "${android_nuspec}" "${ios_core_dependency}" 'the Android adapter dependency on the same AppNav core version'
require_asset "${android_nuspec}" '<dependency id="Xamarin\.AndroidX\.Activity"' 'the Android adapter dependency on AndroidX Activity'
if grep -Eq '<dependency id="Microsoft\.Maui' <<<"${android_nuspec}"; then
  echo 'The Android adapter package unexpectedly depends on MAUI.' >&2
  exit 1
fi
# A resource designer assembly gets a new identity on every build, and the adapter records its references' identities,
# so referencing one makes the package irreproducible from the same source. The adapter has no Android resources.
# unzip is not in a pipeline with grep: under pipefail, grep -q stopping early would kill a still-writing unzip and
# turn a match into a pass once the assembly outgrows the pipe buffer.
if LC_ALL=C grep -aq '_Microsoft\.Android\.Resource\.Designer' \
  < <(unzip -p "${android_candidates[0]}" 'lib/net11.0-android*/AdamE.AppNav.Android.dll'); then
  echo 'The Android adapter references a resource designer assembly, which makes its package irreproducible.' >&2
  exit 1
fi
require_asset "${core_nuspec}" '<repository type="git" url="https://github\.com/AdamEssenmacher/AdamE\.AppNav\.git"' 'the AppNav repository metadata'
if [[ "${AppNavStableRelease:-false}" == "true" ]]; then
  require_asset "${core_nuspec}" '<version>[0-9]+\.[0-9]+\.[0-9]+</version>' 'a semantic package version'
else
  require_asset "${core_nuspec}" '<version>[0-9]+\.[0-9]+\.[0-9]+-[^<]+</version>' 'a prerelease package version'
fi

for entries in "$core_entries" "$maui_entries" "$ios_entries" "$android_entries" \
               "$core_symbol_entries" "$maui_symbol_entries" "$ios_symbol_entries" "$android_symbol_entries"; do
  unsupported="$(grep '^lib/' <<<"$entries" | grep -Ev '^lib/net11\.0(/|-)' || true)"
  if [[ -n "$unsupported" ]]; then
    echo "Package contains assets outside the .NET 11 targets: $unsupported" >&2
    exit 1
  fi
done

verify_symbol_archive \
  "${core_symbol_candidates[0]}" \
  "${core_symbol_entries}" \
  '^lib/net11\.0/AdamE\.AppNav\.pdb$' \
  'RouterNavigator.cs' \
  'Core'
verify_symbol_archive \
  "${maui_symbol_candidates[0]}" \
  "${maui_symbol_entries}" \
  '^lib/net11\.0(-android[^/]*|-ios[^/]*|-maccatalyst[^/]*)?/AdamE\.AppNav\.Maui\.pdb$' \
  'MauiNavigationPresenter.cs' \
  'MAUI'
verify_symbol_archive \
  "${ios_symbol_candidates[0]}" \
  "${ios_symbol_entries}" \
  '^lib/net11\.0-ios[^/]*/AdamE\.AppNav\.iOS\.pdb$' \
  'UIKitNavigationPresenter.cs' \
  'UIKit adapter'

verify_symbol_archive \
  "${android_symbol_candidates[0]}" \
  "${android_symbol_entries}" \
  '^lib/net11\.0-android[^/]*/AdamE\.AppNav\.Android\.pdb$' \
  'AndroidNavigationPresenter.cs' \
  'Android adapter'

echo 'Package assets match the supported .NET 11 public-preview contract.'
