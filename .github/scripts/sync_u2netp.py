#!/usr/bin/env python3
"""Fetch, validate and publish the upstream U2-NetP ONNX model into this repository."""
from __future__ import annotations

import hashlib
import json
import os
import pathlib
import tempfile
import urllib.request
from datetime import datetime, timezone

ROOT = pathlib.Path(__file__).resolve().parents[2]
MODEL_PATH = ROOT / "Data" / "Models" / "u2netp.onnx"
CONFIG_PATH = ROOT / "Data" / "remote-config.json"
MAX_BYTES = 20 * 1024 * 1024
SOURCES = [
    "https://hf-mirror.com/edgetools/u2netp/resolve/main/u2netp.onnx",
    "https://github.com/danielgatis/rembg/releases/download/v0.0.0/u2netp.onnx",
    "https://huggingface.co/edgetools/u2netp/resolve/main/u2netp.onnx",
]


def fetch_bytes(url: str) -> bytes:
    request = urllib.request.Request(url, headers={"User-Agent": "ClassIsland-UniversityWallpaper-ModelSync/1.0"})
    with urllib.request.urlopen(request, timeout=180) as response:
        data = bytearray()
        while True:
            chunk = response.read(1024 * 1024)
            if not chunk:
                break
            data.extend(chunk)
            if len(data) > MAX_BYTES:
                raise ValueError(f"model exceeds {MAX_BYTES} byte safety limit")
        return bytes(data)


def get_source_revision() -> str:
    try:
        info = json.loads(fetch_bytes("https://huggingface.co/api/models/edgetools/u2netp"))
        return str(info.get("sha") or "main")[:128]
    except Exception as exc:
        print(f"HF model revision metadata unavailable; recording branch name: {exc}")
        return "main"


def validate_onnx(path: pathlib.Path) -> None:
    import onnxruntime as ort

    session = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    inputs = session.get_inputs()
    outputs = session.get_outputs()
    if not inputs or inputs[0].shape != [1, 3, 320, 320]:
        raise ValueError(f"unexpected U2-NetP input tensor: {inputs[0].shape if inputs else 'missing'}")
    if not outputs or outputs[0].shape != [1, 1, 320, 320]:
        raise ValueError(f"unexpected U2-NetP output tensor: {outputs[0].shape if outputs else 'missing'}")


def main() -> None:
    MODEL_PATH.parent.mkdir(parents=True, exist_ok=True)
    downloaded = None
    failures = []
    with tempfile.NamedTemporaryFile(prefix="u2netp-", suffix=".onnx", delete=False) as handle:
        temp_path = pathlib.Path(handle.name)
    try:
        for source in SOURCES:
            try:
                print(f"Downloading model from {source}")
                payload = fetch_bytes(source)
                if not payload:
                    raise ValueError("empty model response")
                temp_path.write_bytes(payload)
                validate_onnx(temp_path)
                downloaded = payload
                print(f"Validated model from {source}: {len(payload)} bytes")
                break
            except Exception as exc:
                failures.append(f"{source}: {type(exc).__name__}: {exc}")
                print(f"Source failed: {failures[-1]}")
        if downloaded is None:
            raise RuntimeError("all model sources failed:\n" + "\n".join(failures))

        digest = hashlib.sha256(downloaded).hexdigest()
        old_digest = None
        if MODEL_PATH.exists():
            old_digest = hashlib.sha256(MODEL_PATH.read_bytes()).hexdigest()
        config = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        old_model = config.get("model") or {}
        source_revision = get_source_revision()
        if old_model.get("sha256") == digest and old_model.get("sourceRevision"):
            # Do not rewrite the manifest just because upstream metadata changed while
            # the actual model weights stayed byte-for-byte identical.
            source_revision = old_model["sourceRevision"]
        new_model = {
            "version": f"u2netp-{digest[:12]}",
            "sha256": digest,
            "sizeBytes": len(downloaded),
            "sourceRevision": source_revision,
        }
        changed = digest != old_digest or new_model != old_model

        MODEL_PATH.write_bytes(downloaded)
        if changed:
            config["revision"] = int(config.get("revision", 0)) + 1
            now = datetime.now(timezone.utc).strftime("%Y%m%d")
            config["configVersion"] = f"model-{now}-{digest[:8]}"
        config["model"] = new_model
        CONFIG_PATH.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"changed": changed, "sha256": digest, "sizeBytes": len(downloaded), "revision": config["revision"]}, ensure_ascii=False))
    finally:
        try:
            temp_path.unlink(missing_ok=True)
        except OSError:
            pass


if __name__ == "__main__":
    main()
