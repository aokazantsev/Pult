import json
import sys
from pathlib import Path

event = json.loads(sys.stdin.buffer.read().decode("utf-8"))
shown = {key: event[key] for key in ("hook_event_name", "tool_name", "source", "reason", "via") if key in event}
with (Path(sys.argv[1]) / "events.jsonl").open("a", encoding="utf-8") as stream:
    stream.write(json.dumps(shown, ensure_ascii=False) + "\n")
