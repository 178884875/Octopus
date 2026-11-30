#!/usr/bin/env bash
# Publishes Octopus (NativeAOT, linux-x64) inside an AlmaLinux 8 (glibc 2.28) container so the release
# binaries run on glibc 2.28+ distributions (UOS V20, Kylin V10, Debian 10, RHEL/AlmaLinux 8, Ubuntu 20.04+).
#
#   tools/publish-linux.sh <version> <out-dir> [extra dotnet publish args...]
set -euo pipefail

VERSION="${1:?usage: publish-linux.sh <version> <out-dir> [extra dotnet publish args...]}"
OUT="${2:?usage: publish-linux.sh <version> <out-dir> [extra dotnet publish args...]}"
shift 2

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
IMAGE="${OCTOPUS_LINUX_BUILD_IMAGE:-almalinux:8}"
MAX_GLIBC="${OCTOPUS_MAX_GLIBC:-2.28}"
MAX_GLIBCXX="${OCTOPUS_MAX_GLIBCXX:-3.4.25}"

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

HOST_UID="$(id -u)"
HOST_GID="$(id -g)"

docker run --rm -i --platform linux/amd64 \
  -v "$ROOT:/src:ro" \
  -v "$OUT:/out" \
  -e "VERSION=$VERSION" \
  -e "MAX_GLIBC=$MAX_GLIBC" \
  -e "MAX_GLIBCXX=$MAX_GLIBCXX" \
  -e "HOST_UID=$HOST_UID" \
  -e "HOST_GID=$HOST_GID" \
  -e "DOTNET_NOLOGO=true" \
  -e "DOTNET_CLI_TELEMETRY_OPTOUT=true" \
  -e "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=true" \
  "$IMAGE" \
  bash -s -- "$@" <<'CONTAINER_EOF'
set -euo pipefail

# AlmaLinux 8 ships curl-minimal, ca-certificates, binutils, tar, gzip and findutils.
# Use AlmaLinux 8's native GCC 8.5 toolchain (glibc 2.28 / GLIBCXX 3.4.25) instead of clang,
# which avoids pulling gcc-toolset-15 and keeps every linked symbol within the glibc 2.28 baseline.
dnf install -y --setopt=install_weak_deps=False gcc zlib-devel libicu

mkdir -p /work
tar -C /src \
  --exclude=./.git \
  --exclude=./build \
  --exclude=./dist \
  --exclude=./images \
  --exclude=./design \
  --exclude='*/bin' \
  --exclude='*/obj' \
  -cf - . | tar -C /work -xf -

cd /work

# dotnet-install.sh's --jsonfile parser fails on single-line global.json; extract the version explicitly.
SDK_VERSION="$(sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' /work/global.json | head -n 1)"
[ -n "$SDK_VERSION" ] || { echo "error: could not read sdk.version from global.json" >&2; exit 1; }

curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version "$SDK_VERSION" --install-dir /opt/dotnet --no-path
export DOTNET_ROOT=/opt/dotnet
export PATH="/opt/dotnet:$PATH"
# Exported so nested dotnet publish (PublishSignalForwarder) uses gcc as well.
export CppCompilerAndLinker=gcc

rm -rf /tmp/publish
dotnet publish src/Octopus.App -c Release -r linux-x64 \
  -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false \
  "$@" -o /tmp/publish
rm -f /tmp/publish/*.dbg /tmp/publish/*.pdb /tmp/publish/*.xml

bash /work/tools/check-linux-glibc.sh /tmp/publish "$MAX_GLIBC" "$MAX_GLIBCXX"

# Verify the glibc 2.28 dynamic loader accepts the main binaries without version mismatch errors.
for bin in /tmp/publish/Octopus /tmp/publish/octopus-signal /tmp/publish/libe_sqlite3.so; do
  if [ -f "$bin" ]; then
    ldd_out="$(ldd "$bin" 2>&1 || true)"
    if printf '%s\n' "$ldd_out" | grep -qE "version \`GLIBC_|version \`GLIBCXX_"; then
      echo "ERROR: dynamic loader version mismatch for $bin:" >&2
      printf '%s\n' "$ldd_out" >&2
      exit 1
    fi
  fi
done

rm -rf /out/* /out/.[!.]* /out/..?* 2>/dev/null || true
cp -a /tmp/publish/. /out/
chown -R "$HOST_UID:$HOST_GID" /out
CONTAINER_EOF

test -x "$OUT/Octopus" || { echo "error: publish did not produce $OUT/Octopus" >&2; exit 1; }
test -x "$OUT/octopus-signal" || { echo "error: publish did not produce $OUT/octopus-signal" >&2; exit 1; }
