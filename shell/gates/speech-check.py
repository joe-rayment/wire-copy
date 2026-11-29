"""What probe-speak.mjs asks of a recording (workspace-76pwr).

  speech-check.py level <wav>        -> {"seconds": 3.8, "peak": 23656, "loud_seconds": 3.1}
  speech-check.py transcribe <wav>   -> the words heard, lower case, one line

Run with the Python that scripts/sandbox-x-env.sh --audio builds (~/.local/speech-check).
"""
import json
import re
import struct
import sys
import wave


def level(path):
    with wave.open(path) as w:
        rate, channels, frames = w.getframerate(), w.getnchannels(), w.getnframes()
        data = w.readframes(frames)
    samples = struct.unpack("<%dh" % (len(data) // 2), data)
    peak = max((abs(s) for s in samples), default=0)
    # A tenth of a second counts as loud when anything in it passes 2% of full scale.
    window = max(1, (rate * channels) // 10)
    loud = sum(1 for i in range(0, len(samples), window) if max((abs(s) for s in samples[i:i + window]), default=0) > 655)
    print(json.dumps({"seconds": round(frames / rate, 2), "peak": peak, "loud_seconds": round(loud / 10, 1)}))


def transcribe(path):
    from faster_whisper import WhisperModel

    model = WhisperModel("base.en", device="cpu", compute_type="int8")
    segments, _ = model.transcribe(path, beam_size=5, language="en", condition_on_previous_text=False)
    text = " ".join(segment.text for segment in segments).lower()
    print(re.sub(r"[^a-z0-9' ]+", " ", text).strip())


if __name__ == "__main__":
    {"level": level, "transcribe": transcribe}[sys.argv[1]](sys.argv[2])
