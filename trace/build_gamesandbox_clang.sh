#!/usr/bin/env bash
# Builds gamesandbox + gamesandbox_probe for Linux x86-64 AND Linux ARM64 from the x86-64 WSL dev box, with no gcc,
# cmake or apt packages: llvm-mingw's clang (it targets every CPU, and has lld) against Ubuntu 24.04's own glibc,
# unpacked from its .deb files into a sysroot. Same sources, flags and output as build_gamesandbox.sh / build-arm64.sh
# (glibc 2.34 floor, RUNPATH $ORIGIN), into trace/bin-linux-x86_64/ and trace/bin-linux-aarch64/.
#
#   ./build_gamesandbox_clang.sh            both CPUs
#   ./build_gamesandbox_clang.sh x86_64     one of them (x86_64 | aarch64)
#
# One-time setup, no root (made 2026-11-04 when the box had lost gcc, cmake and ~/tools/arm64-root): for each of
# amd64 (archive.ubuntu.com/ubuntu) and arm64 (ports.ubuntu.com/ubuntu-ports), take noble's main Packages.xz, download
# libc6, libc6-dev, linux-libc-dev, libgcc-13-dev, libgcc-s1, libcrypt1, libcrypt-dev, `dpkg-deb -x` each into
# ~/tools/sysroot-noble-<amd64|arm64>, then `ln -s usr/lib lib` there (and `ln -s usr/lib64 lib64` for amd64): glibc's
# libc.so linker script names /lib/... paths.
set -euo pipefail

TRACE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CC="${CC:-$HOME/tools/llvm-mingw-20260922-msvcrt-ubuntu-22.04-x86_64/bin/clang}"
WGPU="$TRACE_DIR/third_party/wgpu-native-v29.0.1.1"
if [ $# -eq 0 ]; then ARCHS=(x86_64 aarch64); else ARCHS=("$@"); fi

for arch in "${ARCHS[@]}"; do
    case "$arch" in
        x86_64)  triple=x86_64-linux-gnu;  sysroot="$HOME/tools/sysroot-noble-amd64" ;;
        aarch64) triple=aarch64-linux-gnu; sysroot="$HOME/tools/sysroot-noble-arm64" ;;
        *) echo "unknown CPU $arch (x86_64 or aarch64)" >&2; exit 2 ;;
    esac
    [ -f "$sysroot/usr/lib/$triple/crt1.o" ] || { echo "no sysroot at $sysroot: see the setup above" >&2; exit 1; }
    wt="$TRACE_DIR/third_party/wasmtime-v48.0.2-$arch-linux-c-api"
    out="$TRACE_DIR/bin-linux-$arch"
    flags=(--target="$triple" --sysroot="$sysroot" -fuse-ld=lld -O2 -Wall -Wextra -std=gnu11 -pthread)
    mkdir -p "$out"
    echo "==> gamesandbox ($arch)"
    "$CC" "${flags[@]}" -Wno-unused-parameter -DTRACE_GPU -I"$wt/include" -I"$TRACE_DIR/include" \
        -I"$WGPU/include/webgpu" "$TRACE_DIR/host/gamesandbox.c" "$TRACE_DIR/host/gpu.c" \
        -L"$wt/lib" -lwasmtime -ldl -Wl,-rpath,'$ORIGIN' -o "$out/gamesandbox"
    "$CC" "${flags[@]}" -Wno-unused-but-set-variable -I"$TRACE_DIR/include" "$TRACE_DIR/tools/gamesandbox_probe.c" \
        -lm -o "$out/gamesandbox_probe"
    cp -f "$wt/lib/libwasmtime.so" "$WGPU/lib/linux-$arch/libwgpu_native.so" "$out/"
    chmod +x "$out/gamesandbox" "$out/gamesandbox_probe"
    echo "Built $out"
done
