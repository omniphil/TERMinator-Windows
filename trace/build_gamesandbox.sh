#!/usr/bin/env bash
# Builds gamesandbox (the TRACE engine's sandboxed module runner) + gamesandbox_probe on Linux or macOS.
# The Linux/macOS counterpart of build_gamesandbox.bat: same sources (host/gamesandbox.c, tools/gamesandbox_probe.c).
#
#   ./build_gamesandbox.sh              build for this machine -> trace/bin-<os>-<arch>/
#   ./build_gamesandbox.sh --universal  macOS only: x86_64 + arm64 glued with lipo -> trace/bin-macos-universal/
#
# Downloads the Wasmtime C API release for the target into trace/third_party/ if it isn't there yet. The CMake build
# tree lives outside Dropbox ($TRACE_BUILD_ROOT, default ~/build; a CMake cache bakes in absolute paths). The output
# folder gets gamesandbox, gamesandbox_probe and libwasmtime.so / libwasmtime.dylib, which the binary finds next to
# itself (rpath $ORIGIN / @loader_path): ship the three together.
#
# The GPU library (libwgpu_native.so / .dylib, from trace/third_party/wgpu-native-v29.0.1.1/lib/<os>-<arch>/) is
# copied in too when it's there. gamesandbox dlopen()s it at run time, so it is optional: without it modules simply
# draw on the processor and the client answers doors gpu=0.
set -euo pipefail

WASMTIME_VERSION="v48.0.2"
WGPU_NAME="wgpu-native-v29.0.1.1"
TRACE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUILD_ROOT="${TRACE_BUILD_ROOT:-$HOME/build}"

case "$(uname -s)" in
    Linux)  OS=linux ;;
    Darwin) OS=macos ;;
    *) echo "build_gamesandbox.sh: unsupported OS $(uname -s) (Windows: build_gamesandbox.bat)" >&2; exit 1 ;;
esac

norm_arch() {
    case "$1" in
        x86_64|amd64) echo x86_64 ;;
        aarch64|arm64) echo aarch64 ;;
        *) echo "build_gamesandbox.sh: unsupported CPU $1" >&2; exit 1 ;;
    esac
}

# fetch_wasmtime <arch>: make sure third_party/wasmtime-<ver>-<arch>-<os>-c-api exists
fetch_wasmtime() {
    local arch="$1" name dir tmp
    name="wasmtime-${WASMTIME_VERSION}-${arch}-${OS}-c-api"
    dir="$TRACE_DIR/third_party/$name"
    if [ -f "$dir/include/wasmtime.h" ]; then
        echo "$dir"
        return
    fi
    tmp="$(mktemp -d)"
    echo "Downloading $name ..." >&2
    curl -fL --retry 3 -o "$tmp/$name.tar.xz" \
        "https://github.com/bytecodealliance/wasmtime/releases/download/${WASMTIME_VERSION}/$name.tar.xz" >&2
    mkdir -p "$TRACE_DIR/third_party"
    tar -xJf "$tmp/$name.tar.xz" -C "$TRACE_DIR/third_party"
    rm -rf "$tmp"
    echo "$dir"
}

# build_one <arch> <outdir>
build_one() {
    local arch="$1" out="$2" wt build lib wgpulib extra=()
    wt="$(fetch_wasmtime "$arch")"
    build="$BUILD_ROOT/gamesandbox-$OS-$arch"
    if [ "$OS" = macos ]; then
        extra=(-DCMAKE_OSX_ARCHITECTURES="$([ "$arch" = aarch64 ] && echo arm64 || echo x86_64)"
               -DCMAKE_OSX_DEPLOYMENT_TARGET=11.0)
        lib=libwasmtime.dylib
        wgpulib=libwgpu_native.dylib
    else
        lib=libwasmtime.so
        wgpulib=libwgpu_native.so
    fi
    cmake -S "$TRACE_DIR/host" -B "$build" -DCMAKE_BUILD_TYPE=Release -DWASMTIME_DIR="$wt" "${extra[@]}"
    cmake --build "$build" --config Release -j
    mkdir -p "$out"
    cp -f "$build/gamesandbox" "$build/gamesandbox_probe" "$out/"
    cp -f "$wt/lib/$lib" "$out/"
    # The GPU library, if this checkout has it for the target (gamesandbox opens it by name at run time)
    if [ -f "$TRACE_DIR/third_party/$WGPU_NAME/lib/$OS-$arch/$wgpulib" ]; then
        cp -f "$TRACE_DIR/third_party/$WGPU_NAME/lib/$OS-$arch/$wgpulib" "$out/"
    else
        echo "note: no $wgpulib for $OS-$arch in third_party/$WGPU_NAME/lib -- this build has no GPU" >&2
    fi

    if [ "$OS" = macos ]; then
        # Make the binary look for the dylib by @rpath (-> @loader_path), whatever install name the release has,
        # then re-sign ad hoc: install_name_tool invalidates the signature, and arm64 won't run unsigned code.
        local old
        old="$(otool -L "$out/gamesandbox" | awk '/libwasmtime/ {print $1; exit}')"
        install_name_tool -id "@rpath/libwasmtime.dylib" "$out/$lib"
        if [ -n "$old" ] && [ "$old" != "@rpath/libwasmtime.dylib" ]; then
            install_name_tool -change "$old" "@rpath/libwasmtime.dylib" "$out/gamesandbox"
        fi
        if [ -f "$out/$wgpulib" ]; then
            install_name_tool -id "@rpath/$wgpulib" "$out/$wgpulib"
            codesign -f -s - "$out/$wgpulib"
        fi
        codesign -f -s - "$out/$lib" "$out/gamesandbox" "$out/gamesandbox_probe"
    fi
    echo "Built $out"
}

if [ "${1:-}" = "--universal" ]; then
    [ "$OS" = macos ] || { echo "--universal is macOS only" >&2; exit 1; }
    build_one x86_64 "$TRACE_DIR/bin-macos-x86_64"
    build_one aarch64 "$TRACE_DIR/bin-macos-aarch64"
    out="$TRACE_DIR/bin-macos-universal"
    mkdir -p "$out"
    for f in gamesandbox gamesandbox_probe libwasmtime.dylib; do
        lipo -create "$TRACE_DIR/bin-macos-x86_64/$f" "$TRACE_DIR/bin-macos-aarch64/$f" -output "$out/$f"
    done
    if [ -f "$TRACE_DIR/bin-macos-x86_64/libwgpu_native.dylib" ] \
       && [ -f "$TRACE_DIR/bin-macos-aarch64/libwgpu_native.dylib" ]; then
        lipo -create "$TRACE_DIR/bin-macos-x86_64/libwgpu_native.dylib" \
                     "$TRACE_DIR/bin-macos-aarch64/libwgpu_native.dylib" -output "$out/libwgpu_native.dylib"
        install_name_tool -id "@rpath/libwgpu_native.dylib" "$out/libwgpu_native.dylib"
        codesign -f -s - "$out/libwgpu_native.dylib"
    fi
    codesign -f -s - "$out/libwasmtime.dylib" "$out/gamesandbox" "$out/gamesandbox_probe"
    echo "Built $out"
else
    ARCH="$(norm_arch "$(uname -m)")"
    build_one "$ARCH" "$TRACE_DIR/bin-$OS-$ARCH"
fi
