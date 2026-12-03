import hashlib
import json
import os
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

import requests

URL = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf?download=true"
TARGET = Path(r"c:\inetpub\iptv\Models\translation\Hy-MT3-1.8B-Q4_K_M.gguf")
STATE = Path(r"c:\inetpub\iptv\docs\LiveCaption\evidence\P0\hy_range_state.json")
STATUS = Path(r"c:\inetpub\iptv\docs\LiveCaption\evidence\P0\hy_mt3_download.json")
EXPECTED_SIZE = 1_348_432_160
EXPECTED_SHA256 = "bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942"
CHUNK = 512 * 1024
WORKERS = 4
TOTAL = (EXPECTED_SIZE + CHUNK - 1) // CHUNK

_local = threading.local()
_state_lock = threading.Lock()
_print_lock = threading.Lock()
completed: set[int] = set()


def session() -> requests.Session:
    created = getattr(_local, "session", None)
    if created is None:
        created = requests.Session()
        _local.session = created
    return created


def save_state() -> None:
    with _state_lock:
        STATE.write_text(json.dumps({"completed": sorted(completed)}), encoding="utf-8")


def load_state() -> None:
    global completed
    if STATE.exists():
        try:
            data = json.loads(STATE.read_text(encoding="utf-8"))
            completed = set(int(x) for x in data.get("completed", []))
        except Exception:
            completed = set()


def fetch(index: int) -> bool:
    start = index * CHUNK
    end = min(start + CHUNK, EXPECTED_SIZE) - 1
    wanted = end - start + 1
    for attempt in range(1, 12):
        try:
            response = session().get(
                URL,
                headers={"Range": f"bytes={start}-{end}", "User-Agent": "Mozilla/5.0 IPTV-LiveCaption"},
                timeout=(60, 120),
            )
            if response.status_code != 206 or len(response.content) != wanted:
                raise RuntimeError(f"status={response.status_code} len={len(response.content)} wanted={wanted}")
            with open(TARGET, "r+b") as handle:
                handle.seek(start)
                handle.write(response.content)
            with _state_lock:
                completed.add(index)
                n = len(completed)
            if n % 10 == 0:
                with _print_lock:
                    print(f"progress={n}/{TOTAL}", flush=True)
                save_state()
            return True
        except Exception as exc:
            if attempt == 11:
                with _print_lock:
                    print(f"FAILED chunk={index} error={type(exc).__name__}:{exc}", flush=True)
                return False
            time.sleep(min(12, 2 + attempt))
    return False


def main() -> None:
    load_state()
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    if not TARGET.exists() or TARGET.stat().st_size != EXPECTED_SIZE:
        with open(TARGET, "wb") as handle:
            handle.truncate(EXPECTED_SIZE)

    pending = [i for i in range(TOTAL) if i not in completed]
    print(f"TOTAL={TOTAL} pending={len(pending)}", flush=True)
    with ThreadPoolExecutor(max_workers=WORKERS) as pool:
        futures = {pool.submit(fetch, i): i for i in pending}
        for future in as_completed(futures):
            future.result()

    save_state()
    sha = hashlib.sha256()
    with open(TARGET, "rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            sha.update(block)
    digest = sha.hexdigest()
    ok = TARGET.stat().st_size == EXPECTED_SIZE and digest == EXPECTED_SHA256 and len(completed) == TOTAL
    STATUS.write_text(json.dumps({
        "file": str(TARGET),
        "size": TARGET.stat().st_size,
        "expected_size": EXPECTED_SIZE,
        "sha256": digest,
        "expected_sha256": EXPECTED_SHA256,
        "verified": ok,
        "chunks": len(completed),
        "total_chunks": TOTAL,
    }, indent=2), encoding="utf-8")
    print(f"DONE verified={ok} size={TARGET.stat().st_size} sha256={digest}", flush=True)


if __name__ == "__main__":
    main()
