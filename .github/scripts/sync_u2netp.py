#!/usr/bin/env python3
"""Fetch, validate and stage the upstream U2-NetP ONNX model and manifest."""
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
    ("https://github.com/danielgatis/rembg/releases/download/v0.0.0/u2netp.onnx", "rembg-release"),
    ("https://hf-mirror.com/edgetools/u2netp/resolve/main/u2netp.onnx", "hf-mirror"),
    ("https://huggingface.co/edgetools/u2netp/resolve/main/u2netp.onnx", "huggingface"),
]


def fetch_bytes(url: str) -> bytes:
    request = urllib.request.Request(
        url, headers={"User-Agent": "ClassIsland-UniversityWallpaper-ModelSync/1.1"}
    )
    with urllib.request.urlopen(request, timeout=180) as response:
        data = bytearray()
        while True:
            chunk = response.read(1024 * 1024)
            if not chunk:
                break
            data.extend(chunk)
            if len(data) > MAX_BYTES:
                raise ValueError(f"model exceeds {MAX_BYTES} byte safety limit")
        if not data:
            raise ValueError("empty model response")
        return bytes(data)


def get_source_revision() -> str:
    try:
        info = json.loads(fetch_bytes("https://huggingface.co/api/models/edgetools/u2netp"))
        return str(info.get("sha") or "main")[:128]
    except Exception as exc:
        print(f"HF model revision metadata unavailable; recording upstream tag: {exc}")
        return "rembg:v0.0.0"


def validate_onnx(path: pathlib.Path) -> None:
    import onnxruntime as ort

    session = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    inputs = session.get_inputs()
    outputs = session.get_outputs()
    if not inputs or inputs[0].shape != [1, 3, 320, 320]:
        raise ValueError(f"unexpected U2-NetP input tensor: {inputs[0].shape if inputs else 'missing'}")
    if not outputs or outputs[0].shape != [1, 1, 320, 320]:
        raise ValueError(f"unexpected U2-NetP output tensor: {outputs[0].shape if outputs else 'missing'}")


def write_temp(target: pathlib.Path, payload: bytes) -> pathlib.Path:
    target.parent.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(prefix=target.name + ".", suffix=".tmp", dir=target.parent)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
    except Exception:
        pathlib.Path(name).unlink(missing_ok=True)
        raise
    return pathlib.Path(name)


def main() -> None:
    config = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
    downloaded = None
    selected_source = None
    failures = []
    temp_model = None
    temp_config = None

    try:
        for source, source_name in SOURCES:
            try:
                print(f"Downloading model from {source_name}: {source}")
                payload = fetch_bytes(source)
                temp_model = write_temp(MODEL_PATH, payload)
                validate_onnx(temp_model)
                downloaded = payload
                selected_source = source_name
                print(f"Validated model from {source_name}: {len(payload)} bytes")
                break
            except Exception as exc:
                failures.append(f"{source_name}: {type(exc).__name__}: {exc}")
                print(f"Source failed: {failures[-1]}")
                if temp_model is not None:
                    temp_model.unlink(missing_ok=True)
                    temp_model = None

        if downloaded is None or temp_model is None:
            raise RuntimeError("all model sources failed:\n" + "\n".join(failures))

        digest = hashlib.sha256(downloaded).hexdigest()
        old_digest = hashlib.sha256(MODEL_PATH.read_bytes()).hexdigest() if MODEL_PATH.exists() else None
        old_model = config.get("model") or {}
        source_revision = get_source_revision()
        if old_model.get("sha256") == digest and old_model.get("sourceRevision"):
            source_revision = old_model["sourceRevision"]

        new_model = {
            "version": f"u2netp-{digest[:12]}",
            "sha256": digest,
            "sizeBytes": len(downloaded),
            "sourceRevision": source_revision,
        }
        changed = digest != old_digest or new_model != old_model
        if changed:
            config["revision"] = int(config.get("revision", 0)) + 1
            now = datetime.now(timezone.utc).strftime("%Y%m%d")
            config["configVersion"] = f"model-{now}-{digest[:8]}"
        config["model"] = new_model

        # Stage both files in their destination directories. Git publishes the pair in
        # one commit; os.replace prevents readers/tools from seeing partially written files.
        config_bytes = (json.dumps(config, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
        temp_config = write_temp(CONFIG_PATH, config_bytes)
        os.replace(temp_model, MODEL_PATH)
        temp_model = None
        os.replace(temp_config, CONFIG_PATH)
        temp_config = None

        print(json.dumps({
            "changed": changed,
            "source": selected_source,
            "sha256": digest,
            "sizeBytes": len(downloaded),
            "revision": config["revision"],
        }, ensure_ascii=False))
    finally:
        if temp_model is not None:
            temp_model.unlink(missing_ok=True)
        if temp_config is not None:
            temp_config.unlink(missing_ok=True)


if __name__ == "__main__":
    main()
