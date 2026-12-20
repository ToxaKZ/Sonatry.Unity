# Sonatry.Unity

[Sonatry](https://github.com/ToxaKZ/Sonatry#readme) / Unity integration · [Package](Packages/com.sonatry.unity) · [Rust worker](worker) · [MIT](LICENSE)

Give a Unity scene a push-to-talk microphone. The `SonatrySpeech` component sends one utterance at a time to a local [Sonatry.Core](https://github.com/ToxaKZ/Sonatry.Core) process and delivers a final transcript. The game decides what that text means. [Sonatry: Genesis](https://github.com/ToxaKZ/Sonatry.Genesis) uses this package to turn speech into tower commands.

**Tested target** is Unity 6000.3.29f1, Mono, macOS ARM64. The current worker runs Parakeet TDT v3 int8 with a Russian profile. It accepts up to 20 seconds of audio per utterance. It doesn't require Sonatry.Net, a server or an API key.

The [worker](worker/src/main.rs) links the Core, segmentation and Parakeet crates
[directly in Cargo](worker/Cargo.toml). Unity handles microphone access and
sends audio to the worker. Subscribe to the transcript in C# to add your own commands.

## Install from source

Start with two sibling checkouts and a Unity project. Install rustup with Rust 1.100.0 and the Xcode Command Line Tools.

```sh
git clone https://github.com/ToxaKZ/Sonatry.Core.git
git clone https://github.com/ToxaKZ/Sonatry.Unity.git
```

In Unity Package Manager, choose **Install package from disk** and select [package.json](Packages/com.sonatry.unity/package.json). The package supplies the C# assembly. Stage the native worker, libraries and model before building the player.

1. Extract the [Parakeet model](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2) outside the repositories. The model directory must contain `encoder.int8.onnx`, `decoder.int8.onnx`, `joiner.int8.onnx` and `tokens.txt`.
2. Provide [sherpa-onnx 2.0.3](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx.runtime.osx-arm64/2.0.3). The script checks the local NuGet cache or `SONATRY_SHERPA_NATIVE_DIR` for `libsherpa-onnx-c-api.dylib` and `libonnxruntime.dylib`.
3. Set the microphone usage description in macOS Player Settings and grant permission when the app requests it.

```sh
project="/path/to/UnityProject"
model="/path/to/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8"
./Sonatry.Unity/scripts/build-runtime.sh "$project" "$model"
```

Exclude `Assets/StreamingAssets/Sonatry` and `Assets/Plugins/Sonatry`, including their folder `.meta` files, from your game's source control. These directories contain generated files and separately licensed third-party assets. The build script replaces their runtime files.

## Connect a button

Attach `SonatrySpeech` and the following script to the same GameObject. Connect your UI's pointer-down event to `Begin` and pointer-up to `End`. The component loads the model at startup. Use `Ready` to enable the button and `Status` to show preparation or permission errors.

```csharp
using Sonatry.Unity;
using UnityEngine;

[RequireComponent(typeof(SonatrySpeech))]
public sealed class VoiceInput : MonoBehaviour
{
    private SonatrySpeech speech;

    private void Awake() => speech = GetComponent<SonatrySpeech>();
    private void OnEnable() => speech.FinalTranscript += OnText;
    private void OnDisable() => speech.FinalTranscript -= OnText;

    public void Begin() => speech.StartUtterance();
    public void End() => speech.StopUtterance();

    private void OnText(SpeechTranscript line)
    {
        // Send line.Text to your game's command handler.
    }
}
```

Set `Device` to an entry from `Devices` to select a microphone. `CancelUtterance()` discards the current capture. `CaptureChanged` reports microphone activity, `AudioLevel` provides a meter value, and `Error` includes a code and message. To override the model location, assign `ModelPath` before the component starts.

## Check the worker without a microphone

Use a short public Russian WAV, mono PCM16 at 16 kHz. The worker loads the model once and processes all supplied files. The test prints the resulting text locally.

```sh
stage="$project/Assets/StreamingAssets/Sonatry"
python3 Sonatry.Unity/scripts/smoke-speech.py --worker "$stage/sonatry-speech" \
  --model "$stage/model" /path/to/sample.wav
(cd Sonatry.Unity && cargo test --locked --manifest-path worker/Cargo.toml)
```

This checks the worker protocol and recognition. Device selection, microphone permissions and player signing require testing in the target application. Model weights and third-party runtimes have separate redistribution terms.
