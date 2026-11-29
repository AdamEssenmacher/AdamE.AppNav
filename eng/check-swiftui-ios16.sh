#!/usr/bin/env bash
set -euo pipefail

: "${OAHU_RUNTIME_SWIFT:?Set OAHU_RUNTIME_SWIFT to an OahuRuntime package that supports iOS 16}"
runtime="$(cd "$OAHU_RUNTIME_SWIFT" && pwd -P)"
if [[ ! -f "$runtime/Package.swift" ]]; then
    echo "OahuRuntime has no Package.swift at $runtime" >&2
    exit 1
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
package="$repo/src/AdamE.AppNav.SwiftUI/Swift"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

# The shipping manifest targets iOS 17 until the managed OAHU dependency is upgraded.
# Lower the platform only in the throwaway package used for this availability check.
cp -R "$package/Sources" "$package/Tests" "$scratch/"
sed 's/\.iOS(\.v17)/.iOS(.v16)/' "$package/Package.swift" > "$scratch/Package.swift"
if ! grep -Fq '.iOS(.v16)' "$scratch/Package.swift"; then
    echo "Expected an iOS 16 deployment target in the temporary Swift package" >&2
    exit 1
fi

OAHU_RUNTIME_SWIFT="$runtime" swift build \
    --package-path "$scratch" \
    --triple arm64-apple-ios16.0-simulator \
    --sdk "$(xcrun --sdk iphonesimulator --show-sdk-path)" \
    --target AppNavSwiftUI
