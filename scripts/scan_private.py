#!/usr/bin/env python3
"""Fails when a tracked file looks like it carries something that must not be in a public repository:
a secret, a webhook, a personal Windows path, a real-looking account number, or market data.
Generic patterns only. Run: python3 scripts/scan_private.py   (exit 1 on any finding)"""
import os, re, subprocess, sys

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
RULES = [
    ("private key", re.compile(r"-----BEGIN [A-Z ]*PRIVATE KEY-----")),
    ("token", re.compile(r"\b(ghp_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|sk-[A-Za-z0-9_-]{24,}|xox[abp]-[A-Za-z0-9-]{20,}|AKIA[0-9A-Z]{16}|db-[A-Za-z0-9]{20,})\b")),
    ("webhook or push topic", re.compile(r"https://(discord(app)?\.com/api/webhooks|hooks\.slack\.com|ntfy\.sh)/[A-Za-z0-9_/-]{6,}")),
    ("personal path", re.compile(r"[A-Za-z]:\\Users\\(?!<|you\b|YourName\b)[A-Za-z0-9._-]+\\|/(home|Users)/(?!user/|you/|runner/)[A-Za-z0-9._-]+/")),
    ("drive path", re.compile(r"\b[D-Zd-z]:\\[A-Za-z0-9_]+\\")),
    ("account number", re.compile(r"\b(DEMO|APEX|PA|TPT|LFE|MFFU|TDY)[-_]?\d{5,}\b|\baccount\w*\s*[=:]\s*\"?\d{6,}\b", re.I)),
    ("e-mail address", re.compile(r"\b[A-Za-z0-9._%+-]+@(?!example\.(com|org)\b)[A-Za-z0-9.-]+\.[a-z]{2,}\b")),
]
DATA_EXT = (".dbn", ".zst", ".parquet", ".feather", ".h5", ".hdf5", ".ncd", ".nrd", ".sqlite", ".db", ".pkl", ".npz", ".npy")
MAX_BYTES = 300_000
SELF = os.path.join("scripts", "scan_private.py")


def files():
    try:
        out = subprocess.run(["git", "-C", ROOT, "ls-files", "-co", "--exclude-standard"], capture_output=True, text=True, check=True).stdout.split("\n")
        return [f for f in out if f]
    except Exception:
        res = []
        for d, dn, fn in os.walk(ROOT):
            dn[:] = [x for x in dn if x not in (".git", "bin", "obj", "__pycache__")]
            res += [os.path.relpath(os.path.join(d, f), ROOT) for f in fn]
        return res


def main():
    bad = []
    for rel in sorted(files()):
        p = os.path.join(ROOT, rel)
        if not os.path.isfile(p) or os.path.normpath(rel) == SELF:
            continue
        if rel.lower().endswith(DATA_EXT):
            bad.append((rel, 0, "data file type", rel)); continue
        size = os.path.getsize(p)
        if size > MAX_BYTES:
            bad.append((rel, 0, "file over %d bytes (market data?)" % MAX_BYTES, str(size))); continue
        try:
            text = open(p, encoding="utf-8").read()
        except UnicodeDecodeError:
            bad.append((rel, 0, "binary file", "")); continue
        for n, line in enumerate(text.split("\n"), 1):
            for name, rx in RULES:
                m = rx.search(line)
                if m:
                    bad.append((rel, n, name, m.group(0)[:60]))
    for rel, n, name, what in bad:
        print("%s:%d: %s: %s" % (rel, n, name, what))
    print("scan_private: %d finding(s) in the repository" % len(bad))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
