#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
S6_DIR="$ROOT/runelle/stage6"
OUT_DIR="$ROOT/runelle/target/stage6"
CC="${CC:-cc}"

BUILD_ONLY=0
CROSS_CHECK=0
RC6="${RUNELLE_RC6:-}"

for arg in "$@"; do
  case "$arg" in
    --build-only)
      BUILD_ONLY=1
      ;;
    --cross-check)
      CROSS_CHECK=1
      ;;
    --test|--run)
      BUILD_ONLY=0
      ;;
    *)
      if [[ -x "$arg" && -z "$RC6" ]]; then
        RC6="$arg"
      else
        echo "usage: $0 [--build-only] [--cross-check] [--test] [path/to/rc6_3]" >&2
        exit 2
      fi
      ;;
  esac
done

if [[ -z "$RC6" ]]; then
  if [[ -x "/tmp/rc6_shared/rc6_3" ]]; then
    RC6="/tmp/rc6_shared/rc6_3"
  elif [[ -x "${RUNELLE_HOME:-$HOME/.local/runelle}/bin/rc6_3" ]]; then
    RC6="${RUNELLE_HOME:-$HOME/.local/runelle}/bin/rc6_3"
  elif [[ -x "$ROOT/../Runelle/target/rc6_3" ]]; then
    RC6="$ROOT/../Runelle/target/rc6_3"
  elif command -v rc6_3 >/dev/null 2>&1; then
    RC6="$(command -v rc6_3)"
  else
    echo "error: Runelle Stage-6c compiler rc6_3 not found; set RUNELLE_RC6" >&2
    exit 1
  fi
fi

mkdir -p "$OUT_DIR"

RT6_OBJ="${RUNELLE_RT6_OBJ:-}"
RT6_SRC="${RUNELLE_RT6_SRC:-}"
if [[ -z "$RT6_OBJ" ]]; then
  if [[ -n "$RT6_SRC" && -f "$RT6_SRC" ]]; then
    RT6_OBJ="$OUT_DIR/runtime-stage6-vheap.o"
    "$CC" -std=c11 -O2 -Wall -Wextra -Werror -Wpedantic -c "$RT6_SRC" -o "$RT6_OBJ"
  elif [[ -f "/tmp/rc6_shared/runtime-stage6-vheap.o" ]]; then
    RT6_OBJ="/tmp/rc6_shared/runtime-stage6-vheap.o"
  elif [[ -f "$ROOT/../Runelle/bootstrap/linux/x64/stage6/runtime-stage6-vheap.c" ]]; then
    RT6_SRC="$ROOT/../Runelle/bootstrap/linux/x64/stage6/runtime-stage6-vheap.c"
    RT6_OBJ="$OUT_DIR/runtime-stage6-vheap.o"
    "$CC" -std=c11 -O2 -Wall -Wextra -Werror -Wpedantic -c "$RT6_SRC" -o "$RT6_OBJ"
  elif [[ -f "${RUNELLE_HOME:-$HOME/.local/runelle}/runtime/runtime-stage6-vheap.c" ]]; then
    RT6_SRC="${RUNELLE_HOME:-$HOME/.local/runelle}/runtime/runtime-stage6-vheap.c"
    RT6_OBJ="$OUT_DIR/runtime-stage6-vheap.o"
    "$CC" -std=c11 -O2 -Wall -Wextra -Werror -Wpedantic -c "$RT6_SRC" -o "$RT6_OBJ"
  else
    echo "error: runtime-stage6-vheap.{o,c} not found; set RUNELLE_RT6_OBJ or RUNELLE_RT6_SRC" >&2
    exit 1
  fi
fi

echo "[stage6] compiler: $RC6"
echo "[stage6] runtime:  $RT6_OBJ"

# 1. Separate compilation with content-hashed RMI1 interfaces (.rmi)
echo "[stage6] compiling f64_ops.runelle -> f64_ops.o + f64_ops.rmi"
"$RC6" "$S6_DIR/f64_ops.runelle" \
  --lib \
  --emit-rmi "$OUT_DIR/f64_ops.rmi" \
  -o "$OUT_DIR/f64_ops.o"

echo "[stage6] compiling layout_s6.runelle -> layout_s6.o + layout_s6.rmi (importing f64_ops.rmi)"
"$RC6" "$S6_DIR/layout_s6.runelle" \
  --lib \
  --import-rmi "$OUT_DIR/f64_ops.rmi" \
  --emit-rmi "$OUT_DIR/layout_s6.rmi" \
  -o "$OUT_DIR/layout_s6.o"

echo "[stage6] compiling dom_s6.runelle -> dom_s6.o + dom_s6.rmi (importing f64_ops.rmi, layout_s6.rmi)"
"$RC6" "$S6_DIR/dom_s6.runelle" \
  --lib \
  --import-rmi "$OUT_DIR/f64_ops.rmi" \
  --import-rmi "$OUT_DIR/layout_s6.rmi" \
  --emit-rmi "$OUT_DIR/dom_s6.rmi" \
  -o "$OUT_DIR/dom_s6.o"

echo "[stage6] compiling folio_s6_test.runelle -> folio_s6_test.o (importing all 3 .rmi files)"
"$RC6" "$S6_DIR/folio_s6_test.runelle" \
  --import-rmi "$OUT_DIR/f64_ops.rmi" \
  --import-rmi "$OUT_DIR/layout_s6.rmi" \
  --import-rmi "$OUT_DIR/dom_s6.rmi" \
  -o "$OUT_DIR/folio_s6_test.o"

# 2. Link native Stage-6c executable (zero Stage-4 runtime, zero C11 host bridge, libc-only)
echo "[stage6] linking $OUT_DIR/folio_s6_test"
"$CC" -no-pie \
  "$OUT_DIR/f64_ops.o" \
  "$OUT_DIR/layout_s6.o" \
  "$OUT_DIR/dom_s6.o" \
  "$OUT_DIR/folio_s6_test.o" \
  "$RT6_OBJ" \
  -Wl,-z,noexecstack \
  -o "$OUT_DIR/folio_s6_test"
chmod +x "$OUT_DIR/folio_s6_test"

echo "[stage6] OK: $OUT_DIR/folio_s6_test ($(wc -c < "$OUT_DIR/folio_s6_test") bytes)"

if [[ "$CROSS_CHECK" -eq 1 ]]; then
  echo "[stage6] verifying cross-OS object emission (win64-coff, arm64-elf, arm64-macho)..."
  for tgt in win64-coff arm64-elf arm64-macho; do
    ext="o"
    if [[ "$tgt" == "win64-coff" ]]; then ext="obj"; fi
    "$RC6" "$S6_DIR/f64_ops.runelle" --lib --target "$tgt" -o "$OUT_DIR/f64_ops_${tgt}.${ext}"
    "$RC6" "$S6_DIR/layout_s6.runelle" --lib --target "$tgt" --import-rmi "$OUT_DIR/f64_ops.rmi" -o "$OUT_DIR/layout_s6_${tgt}.${ext}"
    "$RC6" "$S6_DIR/dom_s6.runelle" --lib --target "$tgt" --import-rmi "$OUT_DIR/f64_ops.rmi" --import-rmi "$OUT_DIR/layout_s6.rmi" -o "$OUT_DIR/dom_s6_${tgt}.${ext}"
    "$RC6" "$S6_DIR/folio_s6_test.runelle" --target "$tgt" --import-rmi "$OUT_DIR/f64_ops.rmi" --import-rmi "$OUT_DIR/layout_s6.rmi" --import-rmi "$OUT_DIR/dom_s6.rmi" -o "$OUT_DIR/folio_s6_test_${tgt}.${ext}"
  done
  echo "[stage6] cross-OS object checks PASSED."
fi

if [[ "$BUILD_ONLY" -eq 0 ]]; then
  echo "[stage6] running $OUT_DIR/folio_s6_test..."
  "$OUT_DIR/folio_s6_test"
fi
