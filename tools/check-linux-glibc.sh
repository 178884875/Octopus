#!/usr/bin/env bash
# Verifies every ELF binary in a Linux publish directory stays within the glibc / libstdc++ ceiling
# (default: GLIBC 2.28 / GLIBCXX 3.4.25, matching UOS V20, Kylin V10, Debian 10 and RHEL/AlmaLinux 8).
#
#   tools/check-linux-glibc.sh <publish-dir> [max-glibc] [max-glibcxx]
set -euo pipefail

DIR="${1:?usage: check-linux-glibc.sh <publish-dir> [max-glibc] [max-glibcxx]}"
MAX_GLIBC="${2:-2.28}"
MAX_GLIBCXX="${3:-3.4.25}"

if ! command -v readelf >/dev/null 2>&1; then
  echo "error: readelf (binutils) is required" >&2
  exit 2
fi

version_gt() {
  awk -v a="$1" -v b="$2" 'BEGIN {
    na = split(a, pa, "."); nb = split(b, pb, ".");
    n = na > nb ? na : nb;
    for (i = 1; i <= n; i++) {
      va = (i <= na) ? pa[i] + 0 : 0;
      vb = (i <= nb) ? pb[i] + 0 : 0;
      if (va != vb) exit (va > vb ? 0 : 1);
    }
    exit 1;
  }'
}

checked=0
failed=0

while IFS= read -r -d '' file; do
  # Check ELF magic (\x7fELF) without relying on `file`.
  magic="$(od -An -tx1 -N4 "$file" 2>/dev/null | tr -d ' \n' || true)"
  [ "$magic" = "7f454c46" ] || continue

  checked=$((checked + 1))
  rel="${file#"$DIR"/}"

  verinfo="$(readelf -V --wide "$file" 2>/dev/null || true)"
  glibc_vers="$(printf '%s\n' "$verinfo" | sed -nE 's/.*Name: GLIBC_([0-9]+(\.[0-9]+)*).*/\1/p' | sort -u)"
  glibcxx_vers="$(printf '%s\n' "$verinfo" | sed -nE 's/.*Name: GLIBCXX_([0-9]+(\.[0-9]+)*).*/\1/p' | sort -u)"

  max_g=""
  bad_g=""
  for v in $glibc_vers; do
    if [ -z "$max_g" ] || version_gt "$v" "$max_g"; then max_g="$v"; fi
    if version_gt "$v" "$MAX_GLIBC"; then bad_g="${bad_g:+$bad_g,}$v"; fi
  done

  max_cxx=""
  bad_cxx=""
  for v in $glibcxx_vers; do
    if [ -z "$max_cxx" ] || version_gt "$v" "$max_cxx"; then max_cxx="$v"; fi
    if version_gt "$v" "$MAX_GLIBCXX"; then bad_cxx="${bad_cxx:+$bad_cxx,}$v"; fi
  done

  printf '  %-40s GLIBC<=%-8s GLIBCXX<=%-8s\n' "$rel" "${max_g:-none}" "${max_cxx:-none}"
  if [ -n "$bad_g" ]; then
    echo "ERROR: $rel requires GLIBC > $MAX_GLIBC: $bad_g" >&2
    failed=1
  fi
  if [ -n "$bad_cxx" ]; then
    echo "ERROR: $rel requires GLIBCXX > $MAX_GLIBCXX: $bad_cxx" >&2
    failed=1
  fi
done < <(find "$DIR" -type f -print0 | sort -z)

if [ "$checked" -eq 0 ]; then
  echo "error: no ELF binaries found under $DIR" >&2
  exit 1
fi

if [ "$failed" -ne 0 ]; then
  exit 1
fi

echo "OK: $checked ELF binaries are compatible with GLIBC <= $MAX_GLIBC and GLIBCXX <= $MAX_GLIBCXX"
