"""Stage 1 paths and labels. Names, links and ids live only in labels.json, outside the repository."""
import json
from pathlib import Path

DEV = Path(r"C:\dev\clipforge-data")  # not %LOCALAPPDATA%: the Claude app redirects it into its package folder
DATA = DEV / "data" / "stage01"
TOOLS = DEV / "tools"


def labels() -> dict:
    return json.loads((DATA / "labels.json").read_text(encoding="utf-8"))
