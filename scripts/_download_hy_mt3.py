import hashlib
import json
import os
import time
from pathlib import Path

import requests

URL = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf?download=true"
TARGET = Path(r"c:\inetpub\iptv\Models\translation\Hy-MT3-1.8B-Q4_K_M.gguf")
EXPECTED_SIZE = 1_348_432_160
EXPECTED_SHA256 = "bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942"
STATUS = Path(r"c:\inetpub\iptv\docs\LiveCaption\evidence\P0\hy_mt3_download.json")


def current_size() -> int:
    return TARGET.stat().st_size if TARGET.exists() else 0


def download() -> None:
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    STATUS.parent.mkdir(parents=True, exist_ok=True)
    session = requests.Session()
    failures = 0
    last_report = 0

    while True:
        pos = current_size()
        if pos >= EXPECTED_SIZE:
            break
        headers = {"User-Agent": "Mozilla/5.0 IPTV-LiveCaption-downloader"}
        if pos:
            headers["Range"] = f"bytes={pos}-"
        try:
            response = session.get(URL, headers=headers, stream=True, timeout=(15, 90))
            if response.status_code not in (200, 206):
                raise RuntimeError(f"HTTP {response.status_code}")
            if pos and response.status_code == 200:
                TARGET.write_bytes(b"")
                pos = 0
            mode = "ab" if pos else "wb"
            with open(TARGET, mode) as handle:
                for chunk in response.iter_content(chunk_size=256 * 1024):
                    if not chunk:
                        continue
                    handle.write(chunk)
                    pos += len(chunk)
                    if pos - last_report >= 32 * 1024 * 1024:
                        last_report = pos
                        print(f"progress={pos}/{EXPECTED_SIZE}", flush=True)
            response.close()
            failures = 0
        except Exception as exc:
            failures += 1
            print(f"retry={failures} pos={current_size()} error={type(exc).__name__}:{exc}", flush=True)
            time.sleep(min(30, 3 + failures * 2))

    sha = hashlib.sha256()
    with open(TARGET, "rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            sha.update(block)
    digest = sha.hexdigest()
    ok = current_size() == EXPECTED_SIZE and digest == EXPECTED_SHA256
    STATUS.write_text(json.dumps({
        "file": str(TARGET),
        "size": current_size(),
        "expected_size": EXPECTED_SIZE,
        "sha256": digest,
        "expected_sha256": EXPECTED_SHA256,
        "verified": ok,
    }, indent=2), encoding="utf-8")
    print(f"DONE verified={ok} size={current_size()} sha256={digest}", flush=True)


if __name__ == "__main__":
    download()
