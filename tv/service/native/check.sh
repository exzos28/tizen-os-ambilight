#!/bin/sh
# Checks the libtzcapturec.so stub (default ../res/libtzcapturec.so): a 32-bit ARM soft-float shared
# object named libtzcapturec.so that exports exactly the three TZCAPTURE_* functions and needs no
# other library. Run by build.sh and by CI. Needs llvm-readelf, or binutils' readelf.
set -eu
cd "$(dirname "$0")"
so="${1:-../res/libtzcapturec.so}"
READELF="${READELF:-$(command -v llvm-readelf || command -v readelf)}"
fail() { echo "libtzcapturec.so: $*" >&2; exit 1; }

header=$("$READELF" -h "$so")
echo "$header" | grep -q 'Class: *ELF32' || fail "not ELF32"
echo "$header" | grep -q 'Machine: *ARM' || fail "not ARM"
echo "$header" | grep -q 'Type: *DYN' || fail "not a shared object"
# EABI5 with EF_ARM_ABI_FLOAT_SOFT (0x200); GNU readelf also spells it out, llvm-readelf only shows the flags.
flags=$(echo "$header" | awk '/Flags:/ { sub(",", "", $2); print $2 }')   # GNU: "0x5000200, Version5 EABI, ..."
[ $(( flags & 0xFF000000 )) -eq $(( 0x05000000 )) ] || fail "not EABI5 (flags $flags)"
[ $(( flags & 0x200 )) -ne 0 ] && [ $(( flags & 0x400 )) -eq 0 ] || fail "not the soft-float ABI (flags $flags)"

dyn=$("$READELF" -d "$so")
echo "$dyn" | grep -q 'SONAME.*\[libtzcapturec.so\]' || fail "soname is not libtzcapturec.so"
if echo "$dyn" | grep -q 'NEEDED'; then fail "needs other libraries"; fi

exports=$("$READELF" --dyn-syms -W "$so" | awk '$5 == "GLOBAL" && $7 != "UND" { print $8 }' | sort | tr '\n' ' ')
[ "$exports" = "TZCAPTURE_Capture_screen TZCAPTURE_Finalize TZCAPTURE_Initialize " ] || fail "exports: $exports"
echo "ok: $so"
