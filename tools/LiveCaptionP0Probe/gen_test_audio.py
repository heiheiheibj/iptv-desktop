"""Development-only helper: generate ja/ko speech samples with edge-tts.

Not part of the shipped application. Requires `pip install edge-tts` on the dev machine.
"""
import asyncio
import pathlib

import edge_tts

OUT = pathlib.Path(__file__).resolve().parent.parent.parent / "docs" / "LiveCaption" / "evidence" / "P0" / "audio"
OUT.mkdir(parents=True, exist_ok=True)

SAMPLES = [
    ("ja", "ja-JP-NanamiNeural", "今日、東京では晴れで、気温は二十五度です。新しい駅が開業し、多くの人が利用しました。"),
    ("ko", "ko-KR-SunHiNeural", "오늘 서울은 맑고 기온은 스물다섯 도입니다. 새로운 지하철역이 개업하여 많은 사람들이 이용했습니다."),
]


async def main() -> None:
    for lang, voice, text in SAMPLES:
        target = OUT / f"sample_{lang}.mp3"
        await edge_tts.Communicate(text, voice).save(str(target))
        print(f"{lang}: {target} ({target.stat().st_size} bytes)")


if __name__ == "__main__":
    asyncio.run(main())
