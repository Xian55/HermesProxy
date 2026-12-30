#!/usr/bin/env bash
# Publishes HermesProxy for macOS as one universal binary (arm64 + x86_64). Needs no Mac: the .NET SDK
# signs a macOS build ad hoc on any system, and llvm-lipo joins the two halves as Apple's lipo does.
# Arguments go to both `dotnet publish` calls, for the version properties of a release.
#
# Leaves the result in HermesProxy/bin/Release/osx-x64/publish and removes the osx-arm64 folder, as
# the workflows copy */publish.
set -euo pipefail
cd "$(dirname "$0")/.."

release=HermesProxy/bin/Release
arm64=$release/osx-arm64/publish/HermesProxy
x64=$release/osx-x64/publish/HermesProxy

for tool in llvm-lipo llvm-objdump; do
  command -v "$tool" >/dev/null || { echo "$tool not found: apt-get install llvm" >&2; exit 1; }
done

for rid in osx-arm64 osx-x64; do
  dotnet publish HermesProxy --configuration Release --runtime "$rid" -p:UsePublishBuildSettings=true "$@"
done

llvm-lipo -create "$arm64" "$x64" -output "$x64.universal"
mv "$x64.universal" "$x64"
rm -rf "$release/osx-arm64"

# An Apple silicon Mac kills an unsigned binary at start, and nothing later in the build runs this one.
for arch in arm64 x86_64; do
  llvm-lipo "$x64" -verify_arch "$arch"
  if ! llvm-objdump --macho --arch="$arch" --private-headers "$x64" | grep LC_CODE_SIGNATURE >/dev/null; then
    echo "The $arch half carries no signature" >&2
    exit 1
  fi
done
echo "Universal binary: $(llvm-lipo -archs "$x64"), both halves signed"
