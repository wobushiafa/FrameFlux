#!/bin/sh
set -eu
# Example cross-compile invocation on Ubuntu 16.04 with clang-10 + glibc 2.23 arm64 cross sysroot
./configure --target-os=linux --arch=aarch64 --enable-cross-compile \
  --host-cc=clang --cc="${ARM64_CC:-clang --target=aarch64-linux-gnu}" \
  --cross-prefix=aarch64-linux-gnu- --enable-shared --disable-static \
  --enable-version3 --disable-programs --disable-doc --disable-debug \
  --disable-avdevice --disable-autodetect --enable-pthreads --enable-network
make -j"$(nproc)"
