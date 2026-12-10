#!/usr/bin/env python3

"""Keep public compatibility references within the approved nominative inventory."""

from __future__ import annotations

import argparse
import hashlib
import re
from collections import Counter
from pathlib import Path


# R30 permits only inventoried nominative references; the inventory is empty,
# so any match fails. It holds line digests rather than text so the check does
# not duplicate the footprint it protects.
APPROVED_LINE_DIGESTS: Counter[str] = Counter()

FOOTPRINT = re.compile(
    r"arc" r"py|arc" r"gis pro|arc" r"gispro|arc" r"gis-pro|\.ap" r"rx|\.at" r"bx",
    re.IGNORECASE,
)

IGNORED_PARTS = {".git", "bin", "obj", "node_modules", ".venv"}
SELF = Path(__file__).resolve()


def digest(path: Path, line: str, root: Path) -> str:
    relative = path.relative_to(root).as_posix()
    return hashlib.sha256(f"{relative}\0{line}".encode()).hexdigest()


def matching_lines(root: Path) -> Counter[str]:
    matches: Counter[str] = Counter()
    for path in root.rglob("*"):
        if not path.is_file() or path.resolve() == SELF or IGNORED_PARTS.intersection(path.parts):
            continue
        try:
            lines = path.read_text(encoding="utf-8").splitlines()
        except (UnicodeDecodeError, OSError):
            continue
        for line in lines:
            if FOOTPRINT.search(line):
                matches[digest(path, line, root)] += 1
    return matches


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Reject desktop-client compatibility detail outside the R30 nominative inventory."
    )
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parent.parent)
    args = parser.parse_args()
    root = args.root.resolve()
    actual = matching_lines(root)

    unexpected = actual - APPROVED_LINE_DIGESTS
    missing = APPROVED_LINE_DIGESTS - actual
    if unexpected or missing:
        print("[ERROR] Public compatibility content differs from the R30-approved nominative inventory.")
        print(f"        unexpected matching lines: {sum(unexpected.values())}")
        print(f"        missing approved lines: {sum(missing.values())}")
        print("        Keep product references nominative; do not add test, runner, UI, licence, installation, screenshot, or per-client result detail.")
        return 1

    print(f"Public compatibility content policy passed ({sum(actual.values())} approved nominative lines).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
