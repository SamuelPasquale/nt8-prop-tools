"""Source check: every entry order call in a strategy file sits behind the two Prop Risk Guard gates.

For each call of EnterLong / EnterShort / EnterLongLimit / EnterShortLimit / EnterLongStopMarket / EnterShortStopMarket, and each
SubmitOrderUnmanaged with OrderAction.Buy or OrderAction.SellShort, the text of its enclosing method up to the call must contain
both PgEntriesAllowed( and PgHedgeOk(, and each gate's result must be used: the gate sits in an if / while / return line, or in an
assignment whose variable is read again before the entry call. This is a text check, not a control-flow proof.
Run: python3 tools/gate_check.py [files or folders...]   (default: ../samples; exit 1 on any unguarded entry)
     python3 tools/gate_check.py --selftest               (checks that the rule rejects a removed, an ignored and an empty-if gate)"""
import os, re, sys, glob

N = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "samples"))
ENTRY = re.compile(r"\bEnter(Long|Short)(Limit|StopMarket|StopLimit|MIT)?\s*\(|SubmitOrderUnmanaged\s*\([^;]*OrderAction\.(Buy|SellShort)\b")
METHOD = re.compile(r"^\t\t(private|protected|public|internal)\b[^;=]*\(")
GATES = ("PgEntriesAllowed(", "PgHedgeOk(")
ASSIGN = re.compile(r"\b(\w+)\s*=(?!=)")


def used(body_lines, gate):
    """True when the gate is called and every call's result is used before the entry call (last line of body_lines)."""
    seen = False
    for k, l in enumerate(body_lines[:-1]):
        if gate not in l:
            continue
        seen = True
        if re.search(r"\bif\s*\(.*" + re.escape(gate) + r".*\)\s*(\{\s*\}|;)\s*$", l):
            return False   # a gate inside an empty if (or an if with an empty statement) decides nothing
        if re.search(r"\b(if|while|return)\b", l) or gate in body_lines[-1]:
            continue
        names = [n for n in ASSIGN.findall(l.split(gate)[0]) if n not in ("bool", "var")]
        rest = "\n".join(body_lines[k + 1:])
        if not any(re.search(r"\b" + re.escape(n) + r"\b", rest) for n in names):
            return False
    return seen or gate in body_lines[-1]


def guarded(body_lines):
    return all(used(body_lines, g) for g in GATES)


if "--selftest" in sys.argv:
    ok = ["if (!PgEntriesAllowed(et)) return;", "bool h = PgHedgeOk(1, false, et);", "if (h) EnterLong(1, \"X\");"]
    m4a = ["bool enter = warm;", "if (enter && !PgHedgeOk(1, false, et)) enter = false;", "if (enter) EnterLong(1, \"X\");"]
    m4b = ["bool gateIgnored = PgEntriesAllowed(et); bool enter = warm;", "if (enter && !PgHedgeOk(1, false, et)) enter = false;", "if (enter) EnterLong(1, \"X\");"]
    m4c = ["if (PgEntriesAllowed(et)) { }", "bool enter = warm;", "if (enter && !PgHedgeOk(1, false, et)) enter = false;", "if (enter) EnterLong(1, \"X\");"]
    r = (guarded(ok), guarded(m4a), guarded(m4b), guarded(m4c))
    print("gate_check selftest: ok", r[0], "removed gate rejected", not r[1], "ignored gate rejected", not r[2], "empty-if gate rejected", not r[3])
    sys.exit(0 if r == (True, False, False, False) else 1)

args = [a for a in sys.argv[1:] if not a.startswith("--")] or [N]
files = []
for a in args:
    files += sorted(glob.glob(os.path.join(a, "*.cs"))) if os.path.isdir(a) else [a]
bad = total = 0
for f in files:
    if os.path.basename(f) in ("PropGuardShared.cs", "PropGuardStrategy.cs"):
        continue
    lines = open(f).read().split("\n")
    for i, l in enumerate(lines):
        code = l.split("//")[0]
        if not ENTRY.search(code) or "Order Enter" in code or "protected Order" in code:
            continue
        j = i
        while j > 0 and not METHOD.match(lines[j]): j -= 1
        ok = guarded([x.split("//")[0] for x in lines[j:i + 1]])
        total += 1; bad += not ok
        print(("ok   " if ok else "FAIL ") + os.path.basename(f) + ":" + str(i + 1) + " in " + lines[j].strip()[:60] + " :: " + code.strip()[:70])
print("gate_check:", total, "entry calls,", bad, "unguarded")
sys.exit(1 if bad or total == 0 else 0)
