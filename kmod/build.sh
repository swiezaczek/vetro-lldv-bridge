#!/bin/sh
# Builds vldv_pq.ko with plain clang (no kernel headers needed). Commit the result: the helper embeds it.
cd "$(dirname "$0")" || exit 1
exec clang --target=armv7-none-linux-gnueabi -march=armv7-a -marm -mfloat-abi=soft -mfpu=none -O2 -Wall -Werror \
  -ffreestanding -fno-builtin -fno-pic -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables \
  -fno-vectorize -mno-unaligned-access -fno-ident -c vldv_pq.c -o vldv_pq.ko
