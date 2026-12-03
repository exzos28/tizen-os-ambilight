#!/bin/sh
# Builds ../res/libtzcapturec.so from tzcapturec_stub.c (see the comment there), then checks it
# (check.sh). Needs clang and lld (LLVM); no Tizen SDK. The output is committed, so the service
# builds without them; rebuild only when the source changes.
#
# TV userland is 32-bit ARM EABI5 soft-float: a hard-float library is refused by the TV's loader.
set -eu
cd "$(dirname "$0")"
CLANG="${CLANG:-clang}"
OBJCOPY="${OBJCOPY:-llvm-objcopy}"
out=../res/libtzcapturec.so
"$CLANG" --target=armv7a-linux-gnueabi -mfloat-abi=soft -mthumb -O2 -fPIC -shared -nostdlib \
  -fuse-ld=lld -Wl,--hash-style=both -Wl,-soname,libtzcapturec.so -Wl,--build-id=none \
  -o "$out" tzcapturec_stub.c
# .comment holds the compiler and linker versions, the only bytes that differ between toolchains.
"$OBJCOPY" --remove-section=.comment "$out"
./check.sh "$out"
