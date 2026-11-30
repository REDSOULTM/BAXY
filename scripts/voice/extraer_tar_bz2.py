"""INST1: extracts a .tar.bz2 with Python's own bz2 (no external bzip2, nothing read from PATH).

    python -I extraer_tar_bz2.py ARCHIVE DEST

Used by instalar_reconocedor.ps1. Windows' System32\\tar.exe (bsdtar 3.5.2) has no bzip2 built in: it runs a `bzip2 -d`
it finds on PATH and pipes through it, and with the one from Git for Windows that pipe stalls (0 CPU, 0 I/O, for
good) on the 490 MB recognizer. Every member is checked BEFORE it is written: only plain files and folders, no absolute
or drive path, no `..`, and the resolved target must stay inside DEST. A member that breaks that stops the extraction
(exit 3, `stt_unsafe_member`); any other failure exits 2.
"""

from __future__ import annotations

import os
import sys
import tarfile
from pathlib import PurePosixPath, PureWindowsPath


_DEVICES = {"CON", "PRN", "AUX", "NUL", *(f"COM{n}" for n in range(1, 10)), *(f"LPT{n}" for n in range(1, 10))}


def _unsafe(name: str) -> str | None:
    if not name or name.startswith(("/", "\\")):
        return "absolute path"
    if PureWindowsPath(name).drive or PurePosixPath(name).is_absolute():
        return "absolute path"
    parts = name.replace("\\", "/").split("/")
    if ".." in parts:
        return "parent folder (..)"
    if any(":" in part for part in parts):
        return "drive or stream marker"
    for part in parts:
        if part.endswith((".", " ")) and part not in (".", ""):
            return "name ending in a dot or space"
        if part.split(".")[0].strip().upper() in _DEVICES:
            return "Windows device name"
    return None


def extract(archive: str, dest: str) -> int:
    dest_real = os.path.realpath(dest)
    count = 0
    with tarfile.open(archive, mode="r:bz2") as tar:
        for member in tar:
            reason = _unsafe(member.name)
            if reason is None and not (member.isreg() or member.isdir()):
                reason = "not a plain file or folder (link or device)"
            target = os.path.realpath(os.path.join(dest_real, *member.name.replace("\\", "/").split("/")))
            if reason is None and os.path.commonpath([dest_real, target]) != dest_real:
                reason = "resolves outside the destination"
            if reason is not None:
                print(f"stt_unsafe_member: {member.name!r}: {reason}", file=sys.stderr)
                return 3
            if member.isdir():
                os.makedirs(target, exist_ok=True)
                continue
            os.makedirs(os.path.dirname(target), exist_ok=True)
            source = tar.extractfile(member)
            assert source is not None
            with source, open(target, "xb") as out:
                while chunk := source.read(1 << 20):
                    out.write(chunk)
            count += 1
    print(f"extracted {count} files")
    return 0


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print("usage: extraer_tar_bz2.py ARCHIVE DEST", file=sys.stderr)
        return 2
    try:
        return extract(argv[1], argv[2])
    except (OSError, tarfile.TarError, EOFError, ValueError) as error:
        print(f"stt_extract_failed: {type(error).__name__}: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
