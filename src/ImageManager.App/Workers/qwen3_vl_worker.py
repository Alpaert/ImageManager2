"""ImageManager2 Qwen3-VL-Embedding-2B GPU stdio JSON-Lines worker.

Reads one JSON request per line from stdin and writes one JSON response per line
to stdout. All third-party library logs/prints are redirected to stderr so stdout
remains strictly machine-readable JSON-Lines.
"""
from __future__ import annotations

import argparse
import base64
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import sys
import time
from typing import Any

# Preserve original stdout exclusively for JSON-Lines protocol output.
_JSON_OUT = sys.stdout
sys.stdout = sys.stderr

os.environ.setdefault("OMP_NUM_THREADS", "4")
os.environ.setdefault("OPENBLAS_NUM_THREADS", "1")
os.environ.setdefault("MKL_NUM_THREADS", "4")
os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")

_SCRIPT_DIR = Path(__file__).resolve().parent
if str(_SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(_SCRIPT_DIR))

_EMBEDDER = None


def emit(payload: dict[str, Any]) -> None:
    _JSON_OUT.write(json.dumps(payload, ensure_ascii=False) + "\n")
    _JSON_OUT.flush()


def load_embedder(model_dir: str, min_pixels: int, max_pixels: int):
    global _EMBEDDER
    if _EMBEDDER is not None:
        return _EMBEDDER

    import torch
    from qwen3_vl_embedding import Qwen3VLEmbedder

    torch.set_num_threads(4)
    dtype = torch.float16 if torch.cuda.is_available() else torch.float32
    kwargs: dict[str, Any] = {
        "model_name_or_path": model_dir,
        "max_length": 4096,
        "min_pixels": min_pixels,
        "max_pixels": max_pixels,
        "torch_dtype": dtype,
        "low_cpu_mem_usage": True,
        "local_files_only": True,
    }
    if torch.cuda.is_available():
        kwargs["attn_implementation"] = "sdpa"

    _EMBEDDER = Qwen3VLEmbedder(**kwargs)
    return _EMBEDDER


def decode_image(path_str: str) -> tuple[Any | None, str | None]:
    try:
        from PIL import Image, ImageOps

        with Image.open(path_str) as img:
            if getattr(img, "is_animated", False):
                img.seek(0)
            rgb = ImageOps.exif_transpose(img).convert("RGB")
            rgb.load()
            return rgb, None
    except Exception as ex:
        return None, str(ex)


def encode_mrl_vectors(raw_embeddings, dim: int) -> list[str]:
    import numpy as np
    import torch
    import torch.nn.functional as F

    if raw_embeddings.ndim == 1:
        raw_embeddings = raw_embeddings.unsqueeze(0)

    target_dim = min(dim, int(raw_embeddings.shape[-1]))
    sliced = raw_embeddings[:, :target_dim].to(dtype=torch.float32)
    normalized = F.normalize(sliced, p=2, dim=-1)
    arr = np.ascontiguousarray(normalized.detach().cpu().numpy(), dtype="<f4")
    return [base64.b64encode(arr[i].tobytes()).decode("ascii") for i in range(arr.shape[0])]


def handle_embed_text(req: dict[str, Any], args: argparse.Namespace) -> dict[str, Any]:
    text = str(req.get("text") or "").strip()
    if not text:
        return {"id": req.get("id"), "ok": False, "error": "empty text"}

    t0 = time.perf_counter()
    import torch

    embedder = load_embedder(args.model_dir, args.min_pixels, args.max_pixels)
    with torch.inference_mode():
        raw = embedder.process([{"text": text}], normalize=False)
        vec_b64 = encode_mrl_vectors(raw, args.dim)[0]

    ms = int((time.perf_counter() - t0) * 1000)
    return {"id": req.get("id"), "ok": True, "dim": args.dim, "vec_b64": vec_b64, "ms": ms}


def handle_embed_images(
    req: dict[str, Any],
    args: argparse.Namespace,
    decoder_pool: ThreadPoolExecutor,
) -> dict[str, Any]:
    paths = req.get("paths")
    if not isinstance(paths, list) or len(paths) == 0:
        return {"id": req.get("id"), "ok": True, "dim": args.dim, "items": [], "ms": 0}

    t0 = time.perf_counter()
    decoded = list(decoder_pool.map(decode_image, [str(p) for p in paths]))
    items: list[dict[str, Any]] = [{"ok": False, "error": "unprocessed"} for _ in paths]

    valid_indices: list[int] = []
    valid_inputs: list[dict[str, Any]] = []
    for idx, (img, err) in enumerate(decoded):
        if img is None:
            items[idx] = {"ok": False, "error": err or "decode failed"}
        else:
            valid_indices.append(idx)
            valid_inputs.append({"image": img})

    if valid_inputs:
        import torch

        embedder = load_embedder(args.model_dir, args.min_pixels, args.max_pixels)
        with torch.inference_mode():
            raw = embedder.process(valid_inputs, normalize=False)
            vecs = encode_mrl_vectors(raw, args.dim)
        for idx, vec_b64 in zip(valid_indices, vecs):
            items[idx] = {"ok": True, "vec_b64": vec_b64}

    ms = int((time.perf_counter() - t0) * 1000)
    return {"id": req.get("id"), "ok": True, "dim": args.dim, "items": items, "ms": ms}


def main() -> int:
    parser = argparse.ArgumentParser(description="ImageManager2 Qwen3-VL embedding worker")
    parser.add_argument("--model-dir", required=True)
    parser.add_argument("--dim", type=int, default=768)
    parser.add_argument("--min-pixels", type=int, default=4096)
    parser.add_argument("--max-pixels", type=int, default=65536)
    args = parser.parse_args()

    emit({
        "event": "ready",
        "model_key": "qwen3-vl-embedding-2b",
        "dim": args.dim,
    })

    with ThreadPoolExecutor(max_workers=4) as decoder_pool:
        for raw_line in sys.stdin:
            line = raw_line.strip()
            if not line:
                continue

            req_id = None
            try:
                req = json.loads(line)
                req_id = req.get("id")
                cmd = req.get("cmd")

                if cmd == "ping":
                    emit({"id": req_id, "ok": True, "loaded": _EMBEDDER is not None})
                elif cmd == "embed_text":
                    emit(handle_embed_text(req, args))
                elif cmd == "embed_images":
                    emit(handle_embed_images(req, args, decoder_pool))
                elif cmd == "shutdown":
                    emit({"id": req_id, "ok": True})
                    break
                else:
                    emit({"id": req_id, "ok": False, "error": f"unknown cmd: {cmd}"})
            except Exception as ex:
                emit({"id": req_id, "ok": False, "error": str(ex)})

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
