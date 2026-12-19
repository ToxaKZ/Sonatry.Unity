#!/usr/bin/env python3
"""Feed a local WAV to the same Sonatry worker the Unity client uses."""
import argparse
import json
import struct
import subprocess
import time
import wave
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path


def audio_frame(path):
    with wave.open(str(path), "rb") as audio:
        count = audio.getnframes()
        if (audio.getframerate(), audio.getnchannels(), audio.getsampwidth()) != (16000, 1, 2):
            raise ValueError("Use PCM16 WAV, 16 kHz, mono.")
        if not 1 <= count <= 20 * 16000:
            raise ValueError("Use a WAV between one sample and 20 seconds.")
        pcm = audio.readframes(count)
        if len(pcm) != count * 2:
            raise ValueError(f"Truncated WAV data: {path}")
        return struct.pack("<I", count) + pcm


def receive(reader, worker, expected_kind):
    # Windows select() cannot wait on a subprocess pipe.
    line = reader.submit(worker.stdout.readline).result(timeout=30)
    if not line:
        raise RuntimeError(f"Sonatry worker closed stdout before {expected_kind}.")
    reply = json.loads(line)
    if reply["kind"] != expected_kind:
        raise RuntimeError(reply)
    return reply


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wav", type=Path, nargs="+")
    parser.add_argument("--worker", type=Path, required=True)
    parser.add_argument("--model", type=Path, required=True)
    args = parser.parse_args()
    results = []
    started = time.monotonic()
    with ThreadPoolExecutor(max_workers=1) as reader, subprocess.Popen(
        [args.worker.resolve(), args.model], stdin=subprocess.PIPE, stdout=subprocess.PIPE
    ) as worker:
        try:
            receive(reader, worker, "ready")
            prepare_ms = (time.monotonic() - started) * 1000
            for path in args.wav:
                frame = audio_frame(path)
                started = time.monotonic()
                worker.stdin.write(frame)
                worker.stdin.flush()
                result = receive(reader, worker, "final")
                if not result["text"].strip():
                    raise AssertionError(f"Empty transcript for {path}")
                results.append({
                    "file": str(path),
                    "recognitionMs": round((time.monotonic() - started) * 1000, 1),
                    "language": result["language"],
                    "text": result["text"],
                })
            worker.stdin.close()
            if worker.wait(timeout=3):
                raise RuntimeError(f"Sonatry worker exited with code {worker.returncode}.")
        finally:
            if worker.poll() is None:
                worker.kill()
    print(json.dumps({"prepareMs": round(prepare_ms, 1), "input": "local WAV", "results": results},
                     ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
