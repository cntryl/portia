#!/usr/bin/env python3
"""Summarize strace sync calls in the qualification probe's recorded windows."""

import collections
import datetime
import json
import pathlib
import re
import sys


def timestamp(text):
    normalized = re.sub(
        r"\.(\d+)(?=[+-])", lambda match: "." + (match.group(1) + "000000")[:6], text
    )
    return datetime.datetime.fromisoformat(normalized).timestamp()


def main():
    if len(sys.argv) != 3:
        raise SystemExit("Usage: summarize-cassie-sync-trace.py WINDOWS.json STRACE.txt")

    windows = json.loads(pathlib.Path(sys.argv[1]).read_text())
    ranges = {
        "noop": (timestamp(windows["noopStart"]), timestamp(windows["noopEnd"])),
        "drain": (timestamp(windows["noopEnd"]), timestamp(windows["writesStart"])),
        "writes": (timestamp(windows["writesStart"]), timestamp(windows["writesEnd"])),
    }
    counts = {name: collections.Counter() for name in ranges}
    pattern = re.compile(r"\s*\d+\s+(\d+\.\d+)\s+(fsync|fdatasync|syncfs)\(([^,)]*)")

    for line in pathlib.Path(sys.argv[2]).read_text().splitlines():
        match = pattern.match(line)
        if not match:
            continue
        instant = float(match.group(1))
        argument = match.group(3)
        path = re.search(r"<([^>]*)>", argument)
        key = f"{match.group(2)}:{path.group(1) if path else 'unresolved'}"
        for name, (start, end) in ranges.items():
            if start <= instant < end:
                counts[name][key] += 1

    print(json.dumps({name: dict(counter) for name, counter in counts.items()}, indent=2))


if __name__ == "__main__":
    main()
