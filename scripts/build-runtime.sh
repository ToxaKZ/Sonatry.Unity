#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 || ! -d "$1/Assets" || ! -d "$2" ]]; then
  echo "Usage: $0 <Unity project directory> <Parakeet model directory>" >&2
  exit 2
fi

root="$(cd "$(dirname "$0")/.." && pwd)"
sonatry_core="$root/../Sonatry.Core"
speech_project="$root/worker"
target_dir="${CARGO_TARGET_DIR:-$root/artifacts/cargo-target}"
unity_assets="$1/Assets"
speech_stage="$unity_assets/StreamingAssets/Sonatry"
mic_plugins="$unity_assets/Plugins/Sonatry/macOS"
speech_model="$2"
sherpa_package=org.k2fsa.sherpa.onnx.runtime
sherpa_version=2.0.3

case "$(uname -s):$(uname -m)" in
  Darwin:arm64) speech_rid=osx-arm64; speech_binary=sonatry-speech; sherpa_lib=libsherpa-onnx-c-api.dylib; onnx_lib=libonnxruntime.dylib ;;
  Darwin:x86_64) speech_rid=osx-x64; speech_binary=sonatry-speech; sherpa_lib=libsherpa-onnx-c-api.dylib; onnx_lib=libonnxruntime.dylib ;;
  MINGW*:x86_64|MSYS*:x86_64) speech_rid=win-x64; speech_binary=sonatry-speech.exe; sherpa_lib=sherpa-onnx-c-api.dll; onnx_lib=onnxruntime.dll ;;
  *) echo "Unsupported Sonatry build host." >&2; exit 2 ;;
esac
nuget_packages="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
sherpa_directory="${SONATRY_SHERPA_NATIVE_DIR:-$nuget_packages/$sherpa_package.$speech_rid/$sherpa_version/runtimes/$speech_rid/native}"
model_files=(encoder.int8.onnx decoder.int8.onnx joiner.int8.onnx tokens.txt)

for model_file in "${model_files[@]}"; do
  [[ -s "$speech_model/$model_file" ]] || { echo "Parakeet model file missing: $speech_model/$model_file" >&2; exit 1; }
done
for runtime_file in "$sherpa_lib" "$onnx_lib"; do
  [[ -s "$sherpa_directory/$runtime_file" ]] || { echo "Sherpa $sherpa_version runtime missing: $sherpa_directory/$runtime_file" >&2; exit 1; }
done
if [[ -z "${LIBCLANG_PATH:-}" && "$(uname -s)" == Darwin ]]; then
  xcode_lib="$(xcode-select -p)/usr/lib"
  if [[ -f "$xcode_lib/libclang.dylib" ]]; then
    export LIBCLANG_PATH="$xcode_lib"
  fi
fi

cargo +1.100.0 build --release --locked --manifest-path "$speech_project/Cargo.toml" \
  --target-dir "$target_dir"

mkdir -p "$speech_stage/model"
install -m 755 "$target_dir/release/$speech_binary" "$speech_stage/$speech_binary"
install -m 755 "$sherpa_directory/$sherpa_lib" "$sherpa_directory/$onnx_lib" "$speech_stage"
for model_file in "${model_files[@]}"; do
  if ! cmp -s "$speech_model/$model_file" "$speech_stage/model/$model_file"; then
    cp "$speech_model/$model_file" "$speech_stage/model/$model_file"
  fi
done
if [[ -f "$speech_model/README.md" ]] && ! cmp -s "$speech_model/README.md" "$speech_stage/model/README.md"; then
  cp "$speech_model/README.md" "$speech_stage/model/README.md"
fi
cp "$sonatry_core/LICENSE" "$speech_stage/Sonatry.Core-LICENSE.txt"
cp "$sonatry_core/crates/sherpa-runtime/upstream/LICENSE" "$speech_stage/Sherpa-ONNX-LICENSE.txt"

if [[ "$(uname -s)" == Darwin ]]; then
  mkdir -p "$mic_plugins"
  xcrun clang -dynamiclib -fobjc-arc -O2 -mmacosx-version-min=11.0 \
    -framework AVFoundation -framework Foundation "$speech_project/microphone_permission.m" \
    -o "$mic_plugins/libSonatryMicrophone.dylib"
  codesign --force --sign - "$mic_plugins/libSonatryMicrophone.dylib"
fi

echo "Local Sonatry runtime staged at $speech_stage"
