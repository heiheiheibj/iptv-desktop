import hashlib
import json
import os
from pathlib import Path

from huggingface_hub import hf_hub_download

REPO = "tencent/Hy-MT3-1.8B-GGUF"
FILENAME = "Hy-MT3-1.8B-Q4_K_M.gguf"
LOCAL_DIR = Path(r"c:\inetpub\iptv\Models\translation")
EXPECTED_SIZE = 1_348_432_160
EXPECTED_SHA256 = "bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942"
STATUS = Path(r"c:\inetpub\iptv\docs\LiveCaption\evidence\P0\hy_mt3_download.json")

os.environ.setdefault("HF_HUB_DISABLE_XET", "0")


def main() -> None:
    LOCAL_DIR.mkdir(parents=True, exist_ok=True)
    STATUS.parent.mkdir(parents=True, exist_ok=True)
    path = Path(hf_hub_download(
        repo_id=REPO,
        filename=FILENAME,
        local_dir=str(LOCAL_DIR),
        force_download=False,
    ))
    sha = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            sha.update(block)
    digest = sha.hexdigest()
    ok = path.stat().st_size == EXPECTED_SIZE and digest == EXPECTED_SHA256
    STATUS.write_text(json.dumps({
        "file": str(path),
        "size": path.stat().st_size,
        "expected_size": EXPECTED_SIZE,
        "sha256": digest,
        "expected_sha256": EXPECTED_SHA256,
        "verified": ok,
    }, indent=2), encoding="utf-8")
    print(f"DONE verified={ok} size={path.stat().st_size} sha256={digest}", flush=True)


if __name__ == "__main__":
    main()
