#!/usr/bin/env bash
# Single release recipe for TBTun artifacts.
#
# usage:
#   scripts/publish.sh cli linux-x64 [outdir]
#   scripts/publish.sh cli linux-arm64 [outdir]
#   scripts/publish.sh cli jit [outdir]
#   scripts/publish.sh nativelib linux-x64 [outdir]
#
# Reads the version from the repository-root VERSION file. NativeAOT is
# enabled only for linux-* RIDs (see src/Tbt.Cli/Tbt.Cli.fsproj); a bare
# build stays JIT. After publishing, writes sha256sums.txt next to the
# artifact and, when the target matches this host, runs a binary smoke test
# (--version, --help, and the no-option exit-2 contract).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

fail() { echo "publish: $*" >&2; exit 1; }

command -v dotnet >/dev/null 2>&1 || fail "dotnet not found on PATH"

KIND="${1:-}"
TARGET="${2:-}"
OUTDIR="${3:-}"

VERSION="$(tr -d '[:space:]' <"$ROOT/VERSION" 2>/dev/null || true)"
[[ -n "$VERSION" ]] || fail "cannot read VERSION at repo root"

case "$KIND" in
  cli)
    case "$TARGET" in
      linux-x64|linux-arm64)
        OUTDIR="${OUTDIR:-$ROOT/artifacts/publish/Tbt.Cli/$TARGET}"
        if [[ "$TARGET" == "linux-arm64" ]] && ! command -v aarch64-linux-gnu-gcc >/dev/null 2>&1; then
          echo "publish: linux-arm64 requested but aarch64-linux-gnu-gcc is missing;" >&2
          echo "publish: install gcc-aarch64-linux-gnu (cross toolchain) and retry." >&2
          exit 1
        fi
        # PublishAot is turned on by the fsproj when the RID starts with
        # linux-; keep the flags explicit so the recipe is self-documenting.
        dotnet publish src/Tbt.Cli/Tbt.Cli.fsproj -c Release -r "$TARGET" \
            -p:PublishAot=true -o "$OUTDIR"
        BIN="$OUTDIR/tbtun"
        ;;
      jit)
        OUTDIR="${OUTDIR:-$ROOT/artifacts/publish/Tbt.Cli/jit}"
        dotnet publish src/Tbt.Cli/Tbt.Cli.fsproj -c Release \
            -p:PublishAot=false -o "$OUTDIR"
        BIN="$OUTDIR/tbtun"
        ;;
      *) fail "usage: publish.sh cli <linux-x64|linux-arm64|jit> [outdir]" ;;
    esac
    ;;
  nativelib)
    [[ "$TARGET" == "linux-x64" ]] || fail "usage: publish.sh nativelib linux-x64 [outdir]"
    OUTDIR="${OUTDIR:-$ROOT/artifacts/publish/Tbt.NativeLib/$TARGET}"
    dotnet publish src/Tbt.NativeLib/Tbt.NativeLib.csproj -c Release -r "$TARGET" \
        -p:PublishAot=true -p:NativeLib=Shared -o "$OUTDIR"
    BIN="$OUTDIR/libtbt.so"
    ;;
  *) fail "usage: publish.sh <cli|nativelib> <target> [outdir]" ;;
esac

[[ -f "$BIN" ]] || fail "expected artifact missing: $BIN"
mkdir -p "$OUTDIR"
(
  cd "$OUTDIR"
  sha256sum "$(basename "$BIN")" >sha256sums.txt
)
echo "publish: $KIND $TARGET version=$VERSION"
echo "publish: artifact=$BIN size=$(stat -c%s "$BIN") bytes"
echo "publish: sha256=$(cut -d' ' -f1 "$OUTDIR/sha256sums.txt")"
echo "publish: sums=$OUTDIR/sha256sums.txt"

# Smoke test only when the artifact can run on this host.
HOST_ARCH="$(uname -m)"
run_smoke=false
case "$KIND:$TARGET:$HOST_ARCH" in
  cli:linux-x64:x86_64) run_smoke=true ;;
  cli:linux-arm64:aarch64) run_smoke=true ;;
  cli:jit:*) [[ -x "$BIN" ]] && run_smoke=true ;;
esac

if [[ "$run_smoke" == true && -x "$BIN" ]]; then
  echo "publish: running smoke test on $BIN"
  verout="$("$BIN" --version 2>&1)" || fail "smoke: --version exited non-zero: $verout"
  echo "$verout" | grep -Eq "^tbtun [0-9]+\.[0-9]+\.[0-9]+\+" \
    || fail "smoke: unexpected --version output: $verout"
  "$BIN" --help >/dev/null 2>&1 || fail "smoke: --help exited non-zero"
  set +e
  noargs_out="$("$BIN" 2>&1)"
  rc=$?
  set -e
  [[ $rc -eq 2 ]] || fail "smoke: no-option run exited $rc, want 2"
  echo "$noargs_out" | grep -q '^usage:' || fail "smoke: no-option output lacks usage:"
  echo "publish: smoke ok"
else
  echo "publish: skipping smoke test (target $TARGET on host $HOST_ARCH)"
fi

echo "publish: done"
