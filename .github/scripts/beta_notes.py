"""Writes docs/release-notes/beta.md: what changed since the previous beta, from the commit messages.

Run by CI before building a beta. The app shows it as a beta's "What's new", and the beta's GitHub page lists it,
so each beta says only what is new in it (the full release notes are for published releases). No previous beta,
or nothing new: no file, and the app falls back to the version's release notes.
Usage: python beta_notes.py [output-path]   (needs the full history and tags: checkout with fetch-depth 0)
"""
import pathlib
import re
import subprocess
import sys

TRAILER = re.compile(r"^[A-Za-z][A-Za-z-]*: \S")


def git(*args: str) -> str:
    return subprocess.run(["git", *args], capture_output=True, text=True, check=True, encoding="utf-8").stdout


def body_markdown(body: str) -> list[str]:
    """Unwraps the commit body: paragraphs and "- " bullets on one line each; trailers (Co-Authored-By...) dropped."""
    out: list[str] = []
    current = ""
    for raw in body.splitlines():
        line = raw.rstrip()
        if not line.strip():
            if current: out.append(current); current = ""
            continue
        if TRAILER.match(line) and " " not in line.split(":", 1)[0]:
            continue
        stripped = line.lstrip()
        if stripped.startswith(("- ", "* ")):
            if current: out.append(current)
            current = "- " + stripped[2:]
        elif current:
            current += " " + stripped
        else:
            current = stripped
    if current: out.append(current)
    return out


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")   # Windows runners' console isn't UTF-8
    target = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "docs/release-notes/beta.md")
    betas = []
    for tag in git("tag", "-l").split():
        m = re.fullmatch(r"v[\d.]+-(?:beta|dev)\.(\d+)", tag)
        if m: betas.append((int(m.group(1)), tag))
    if not betas:
        print("No previous beta: no beta notes.")
        return 0
    number, previous = max(betas)
    log = git("log", "--no-merges", "--reverse", "--format=%s%x1f%b%x1e", f"{previous}..HEAD")
    entries = [e.strip("\n") for e in log.split("\x1e") if e.strip()]
    if not entries:
        print(f"Nothing new since {previous}.")
        return 0
    lines = ["## What's new in this beta", "", f"Changes since beta {number}:", ""]
    for entry in entries:
        subject, _, body = entry.partition("\x1f")
        lines += [f"### {subject.strip()}", ""]
        paragraphs = body_markdown(body)
        if paragraphs: lines += [*paragraphs, ""]
    target.write_text("\n".join(lines).rstrip() + "\n", encoding="utf-8")
    print(target.read_text(encoding="utf-8"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
