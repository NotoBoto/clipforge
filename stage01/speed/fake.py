"""Stands for the models in `run.py rehearse`: a script of a check runs as it is, but llama-server is a small local server
with made-up answers, faster_whisper and mediapipe are stubs. No video card, no model file is opened.

  python fake.py <script> <arguments>      started by run.py
  python fake.py server <port>             started instead of llama-server
"""
import json
import re
import runpy
import subprocess
import sys
import types
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

WORD = "слово"


def made_up(schema: dict, user) -> object:
    """The smallest answer a schema allows; the clips take their borders from the lines shown."""
    if "clips" in schema.get("properties", {}):
        lines = [(int(s), int(e)) for s, e in re.findall(r"^\[(\d+)–(\d+)\]", str(user), re.M)]
        start = lines[len(lines) // 3][0]
        end = next((e for _, e in lines if e >= start + 30), None)
        return {"clips": [{"start": start, "end": end, "score": 80, "caption": "подпись", "reason": "р"}] if end else []}
    kind = schema.get("type")
    if kind == "object":
        return {k: f"{WORD} {WORD} {WORD}" if k == "text" else made_up(v, user) for k, v in schema["properties"].items()}
    return {"boolean": False, "integer": 80, "number": 0}.get(kind, schema.get("enum", [""])[0])


class Server(BaseHTTPRequestHandler):
    def reply(self, data: dict) -> None:
        body = json.dumps(data, ensure_ascii=False).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        self.reply({})

    def do_POST(self):
        asked = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        said = made_up(asked["response_format"]["json_schema"]["schema"], asked["messages"][-1]["content"])
        self.reply({"choices": [{"message": {"content": json.dumps(said, ensure_ascii=False)}}], "usage": {}})

    def log_message(self, *_a):
        pass


class Popen(subprocess.Popen):
    def __init__(self, cmd, *a, **k):
        if Path(str(cmd[0])).name == "llama-server.exe":
            cmd = [sys.executable, __file__, "server", cmd[cmd.index("--port") + 1]]
        super().__init__(cmd, *a, **k)


class Pipe:
    def __init__(self, *_a, **_k):
        pass

    def transcribe(self, audio, **_k):
        """A sentence of five words every three seconds."""
        def word(t):
            return types.SimpleNamespace(start=t, end=t + 0.5, word=f" {WORD}", probability=1.0)
        return (types.SimpleNamespace(start=t, end=t + 2.6, text=f"{WORD} " * 5 + ".", words=[word(t + k * 0.52) for k in range(5)])
                for t in range(0, int(len(audio) / 16000) - 3, 3)), None


class Faces:
    def __init__(self, **_k):
        pass

    def process(self, _img):
        box = types.SimpleNamespace(xmin=0.4, ymin=0.2, width=0.2, height=0.3)
        return types.SimpleNamespace(detections=[types.SimpleNamespace(location_data=types.SimpleNamespace(relative_bounding_box=box))])


def stubs() -> None:
    subprocess.Popen = Popen
    speech, vad = types.ModuleType("faster_whisper"), types.ModuleType("faster_whisper.vad")
    speech.WhisperModel = speech.BatchedInferencePipeline = Pipe
    vad.VadOptions, vad.get_speech_timestamps = dict, lambda audio, _o: [{"start": 0, "end": len(audio)}]
    faces = types.ModuleType("mediapipe")
    faces.solutions = types.SimpleNamespace(face_detection=types.SimpleNamespace(FaceDetection=Faces))
    sys.modules |= {"faster_whisper": speech, "faster_whisper.vad": vad, "mediapipe": faces}


if __name__ == "__main__":
    if sys.argv[1] == "server":
        ThreadingHTTPServer(("127.0.0.1", int(sys.argv[2])), Server).serve_forever()
    stubs()
    sys.argv = sys.argv[1:]
    sys.path[0] = str(Path(sys.argv[0]).parent)  # as when the script is started by itself
    runpy.run_path(sys.argv[0], run_name="__main__")
