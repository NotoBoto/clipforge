"""Stage 1 paths and labels. Names, links and ids live only in labels.json, outside the repository."""
import json
import os
from pathlib import Path

DEV = Path(r"C:\dev\clipforge-data")  # not %LOCALAPPDATA%: the Claude app redirects it into its package folder
BASE = DEV / "data" / "stage01"
DATA = Path(os.environ.get("CLIPFORGE_STAGE01_DATA", BASE))  # set only by speed/run.py: the same scripts over a folder of its own
TOOLS = DEV / "tools"


def labels() -> dict:
    return json.loads((BASE / "labels.json").read_text(encoding="utf-8"))
