# U²-NetP model cache

This directory is populated by the **Sync U2-NetP model** GitHub Actions workflow.

- Upstream: `edgetools/u2netp` (byte-for-byte mirror of the rembg U²-NetP release asset).
- License: Apache-2.0 for the U²-Net weights.
- The workflow runs weekly, on workflow dispatch, and when the sync workflow/script is first added to `main`.
- It tries HF-Mirror, the official rembg GitHub Release, and Hugging Face Hub in order.
- It enforces a 20 MiB limit and validates the ONNX Runtime input/output tensor contract before committing.
- It updates `Data/remote-config.json` with the exact SHA-256, byte size, source revision, and an incremented configuration revision whenever the model changes.

The plugin does not package this model in the CIPX. It downloads the repository copy when it checks the remote configuration, verifies the manifest SHA-256 and size, validates the ONNX tensor contract locally, and only then atomically replaces its cached model. Failed downloads leave the previous local model intact.
