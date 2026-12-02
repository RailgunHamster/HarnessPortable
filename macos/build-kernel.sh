#!/bin/bash
set -euo pipefail
export PATH="$HOME/.cargo/bin:$PATH"
kernel="$SRCROOT/../kernel"
target_dir="$PROJECT_TEMP_DIR/rust"
archives=()
for arch in $ARCHS; do
    case "$arch" in
        arm64) target=aarch64-apple-darwin ;;
        x86_64) target=x86_64-apple-darwin ;;
        *) echo "Unsupported macOS architecture: $arch" >&2; exit 1 ;;
    esac
    cargo build --manifest-path "$kernel/Cargo.toml" --locked --release --lib --target "$target" --target-dir "$target_dir"
    archives+=("$target_dir/$target/release/libharness_kernel.a")
done
/usr/bin/lipo -create "${archives[@]}" -output "$DERIVED_FILE_DIR/libharness_kernel.a"
