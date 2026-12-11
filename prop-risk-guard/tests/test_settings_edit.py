"""The Python settings helper gives exactly the verdict in fixtures/expected.txt for every fixture (the C# reader is tested
against the same file in SettingsTests.cs). Run: python3 tests/test_settings_edit.py"""
import os, sys
H = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(H, "..", "tools"))
import propguard_settings_edit as Q  # noqa: E402
bad = n = 0
for row in open(os.path.join(H, "fixtures", "expected.txt"), encoding="utf-8"):
    if not row.strip():
        continue
    name, want = row.rstrip("\n").split("|", 1)
    ok, res = Q.check_bytes(open(os.path.join(H, "fixtures", name + ".txt"), "rb").read())
    got = "OK" if ok else res
    n += 1
    if got != want:
        bad += 1
        print("FAIL %s: got [%s] expected [%s]" % (name, got, want))
print(("PASS" if not bad else "FAIL"), n - bad, "/", n, "settings helper fixtures")
sys.exit(1 if bad else 0)
