"""Stage 1 paths and labels. Names, links and ids live only in labels.json, outside the repository."""
import json
import os
from pathlib import Path

DEV = Path(os.environ["LOCALAPPDATA"]) / "clipforge-dev"
DATA = DEV / "data" / "stage01"
TOOLS = DEV / "tools"


def labels() -> dict:
    return json.loads((DATA / "labels.json").read_text(encoding="utf-8"))
