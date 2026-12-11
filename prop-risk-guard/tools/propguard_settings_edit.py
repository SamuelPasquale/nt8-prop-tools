"""Check and publish the Prop Risk Guard settings file (format propguard-settings-1) the way the strategies read it.

The parser here follows PropGuardSettings.Parse in src/PropGuardShared.cs rule for rule and gives the same messages; both are
tested against the same files in tests/fixtures (expected.txt). NinjaTrader never runs this script. It needs only Python 3.

Commands (default file: Documents\\NinjaTrader 8\\PropGuard\\propguard_settings.txt; --file to use another one):
  python propguard_settings_edit.py check [--file F]
      Reads the file exactly as the strategies do and prints OK with its version and SHA-256, or the line and reason it
      would be rejected for. Changes nothing.
  python propguard_settings_edit.py publish --draft D --by NAME [--file F] [--now "YYYY-MM-DD HH:MM"]
      Takes your edited draft D (a copy of the file you changed in a text editor), sets version to the live file's version
      + 1, edited_by to NAME and edited_at to now (ET; the PC clock is assumed to be on Eastern time unless --now is given),
      checks the result with the same rules, writes F.tmp next to F and renames it over F in one step, and appends one line
      to propguard_settings_edits.log next to F. If the check fails nothing is written and the reason is printed.
Exit code 0 = OK, 1 = the file or draft would be rejected, 2 = usage or I/O error.
"""
import argparse
import datetime as _dt
import difflib
import hashlib
import os
import re
import sys

FILE_PATH = os.path.join(os.path.expanduser("~"), "Documents", "NinjaTrader 8", "PropGuard", "propguard_settings.txt")
FORMAT = "propguard-settings-1"
MAX_BYTES = 65536
MONTHS = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"]
ACCOUNT_REQUIRED = ["stage", "daily_loss_stop", "soft_stop", "soft_stop_spares_traded", "portfolio_loss_cap", "flat_by", "session_start",
                    "max_minis", "max_micros", "hedge_guard"]
STRATEGY_REQUIRED = ["pause", "size evaluation", "size funded", "size after_payout"]
HEADER_REQUIRED = ["format", "version", "edited_by", "edited_at"]


class Bad(Exception):
    pass


def family(root):
    m = root.strip().upper()
    if m in ("NQ", "ES", "MNQ", "MES"):
        return "IDX"
    if m in ("GC", "MGC"):
        return "MET"
    return m


def norm_contract(c):
    x = re.sub(r"\s+", " ", (c or "").strip().upper())
    m = re.fullmatch(r"(\S+) ([A-Z]{3})([0-9]{2})", x)
    if m and m.group(2) in MONTHS:
        return "%s %02d-%s" % (m.group(1), MONTHS.index(m.group(2)) + 1, m.group(3))
    return x


def _badval(ln, key, val, want):
    return Bad("line %d: %s = '%s' is not valid (%s)" % (ln, key, val, want))


def _yesno(v, key, ln):
    if v == "yes":
        return True
    if v == "no":
        return False
    raise _badval(ln, key, v, "yes or no")


def _onoff(v, key, ln):
    if v == "on":
        return True
    if v == "off":
        return False
    raise _badval(ln, key, v, "on or off")


def _int(v, key, ln, lo, hi):
    if not re.fullmatch(r"[0-9]{1,9}", v) or not lo <= int(v) <= hi:
        raise _badval(ln, key, v, "a whole number from %d to %d" % (lo, hi))
    return int(v)


def _dollars(v, key, ln, zero_ok):
    want = ("0 or " if zero_ok else "") + "dollars from 100 to 100000, digits only, at most 2 decimals"
    if not re.fullmatch(r"[0-9]{1,6}(\.[0-9]{1,2})?", v):
        raise _badval(ln, key, v, want)
    x = float(v)
    if zero_ok and x == 0:
        return 0.0
    if x < 100 or x > 100000:
        raise _badval(ln, key, v, want)
    return x


def _hms(v, key, ln):
    m = re.fullmatch(r"([0-9]{2}):([0-9]{2}):([0-9]{2})", v)
    if not m:
        raise _badval(ln, key, v, "HH:MM:SS with colons, for example 16:45:00")
    h, mi, s = int(m.group(1)), int(m.group(2)), int(m.group(3))
    if h > 23 or mi > 59 or s > 59:
        raise _badval(ln, key, v, "a time from 00:00:00 to 23:59:59")
    return h * 10000 + mi * 100 + s


def _date(v, key, ln):
    ok = re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", v)
    d = None
    if ok:
        try:
            d = _dt.datetime.strptime(v, "%Y-%m-%d").date()
        except ValueError:
            d = None
    if d is None or not 2020 <= d.year <= 2099:
        raise _badval(ln, key, v, "a date YYYY-MM-DD from 2020 to 2099")
    return d


def _list(v):
    return [] if v == "" else v.split(",")


def _root(r, key, val, ln):
    x = r.strip()
    if not re.fullmatch(r"[A-Z0-9]{1,8}", x):
        raise _badval(ln, key, val, "instrument roots in capitals, for example MNQ")
    return x


def _text(v, key, ln, lo, hi):
    if not lo <= len(v) <= hi:
        raise _badval(ln, key, v, "text of %d to %d characters" % (lo, hi))
    return v


def _require(have, need, where, ln):
    for k in need:
        if k not in have:
            raise Bad("line %d: '%s' is missing in %s" % (ln, k, where))


def parse(data):
    """Returns a dict describing the file. Raises Bad('line N: reason') exactly where PropGuardSettings.Parse would."""
    if not data:
        raise Bad("line 1: the file is empty")
    if len(data) > MAX_BYTES:
        raise Bad("line 1: file larger than %d bytes" % MAX_BYTES)
    f = {"sha256": hashlib.sha256(data).hexdigest(), "note": "", "extra_days": {}, "expected": {}, "roll_dates": {}, "roll_alert_days": 0,
         "accounts": {}, "strategies": {}}
    try:
        text = data.decode("utf-8", errors="strict")
    except UnicodeDecodeError:
        raise Bad("line 1: the file is not UTF-8 text")
    if text.startswith("\ufeff"):
        text = text[1:]
    lines = text.split("\n")
    section, acc, st = "", None, None
    keys, header, allkeys = set(), set(), None
    sections = set()
    end_line = roll_line = 0

    def close(section, keys, ln):
        if section == "account":
            _require(keys, ACCOUNT_REQUIRED, "[account %s]" % acc["name"], ln)
            if acc["flat_by"] > 0 and acc["session_start"] <= acc["flat_by"]:
                raise Bad("line %d: in [account %s] session_start must be later than flat_by" % (ln, acc["name"]))
        elif section == "strategy":
            _require(keys, STRATEGY_REQUIRED, "[strategy %s]" % st["name"], ln)

    for i, raw in enumerate(lines):
        ln = i + 1
        raw = raw.rstrip("\r")
        h_ = raw.find("#")
        l = (raw[:h_] if h_ >= 0 else raw).strip()
        if not l:
            continue
        if end_line:
            raise Bad("line %d: text after the end line (line %d)" % (ln, end_line))
        if l.startswith("["):
            if not l.endswith("]"):
                raise Bad("line %d: a section header must end with ]" % ln)
            h = re.sub(r"\s+", " ", l[1:-1].strip())
            if h.lower() in sections:
                raise Bad("line %d: section [%s] appears twice" % (ln, h))
            sections.add(h.lower())
            close(section, keys, ln)
            keys = set()
            acc = st = None
            if section == "":
                _require(header, HEADER_REQUIRED, "the header (before the first section)", ln)
            if h == "all":
                section, allkeys = "all", keys
            elif h.startswith("account "):
                n = h[8:].strip()
                if not re.fullmatch(r"[A-Za-z0-9_.\-]{1,40}", n):
                    raise Bad("line %d: account name '%s' is not valid" % (ln, n))
                acc = {"name": n, "firm_profile": "", "family_add": {}, "info": [], "flat_by": 0, "session_start": 0}
                f["accounts"][n.lower()] = acc
                section = "account"
            elif h.startswith("strategy "):
                n = h[9:].strip()
                if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,63}", n):
                    raise Bad("line %d: strategy name '%s' is not valid (use the strategy's class name, for example GuardedSmaCross)" % (ln, n))
                st = {"name": n}
                f["strategies"][n] = st
                section = "strategy"
            else:
                raise Bad("line %d: unknown section [%s]" % (ln, h))
            continue
        eq = l.find("=")
        if eq <= 0:
            raise Bad("line %d: expected 'key = value'" % ln)
        key = re.sub(r"\s+", " ", l[:eq].strip())
        v = l[eq + 1:].strip()
        if key == "end":
            if v != FORMAT:
                raise Bad("line %d: the end line must be 'end = %s'" % (ln, FORMAT))
            end_line = ln
            continue
        seen = header if section == "" else keys
        if key in seen:
            raise Bad("line %d: '%s' appears twice in this section" % (ln, key))
        seen.add(key)
        if section == "":
            _header_key(f, key, v, ln)
        elif section == "all":
            if _all_key(f, key, v, ln) and roll_line == 0:
                roll_line = ln
        elif section == "account":
            _account_key(acc, key, v, ln)
        else:
            _strategy_key(st, key, v, ln)
    if not end_line:
        raise Bad("line %d: no end line 'end = %s' (the file may be cut short or still being saved)" % (len(lines), FORMAT))
    close(section, keys, end_line)
    if section == "":
        _require(header, HEADER_REQUIRED, "the header", end_line)
    if allkeys is None:
        raise Bad("line %d: no [all] section" % end_line)
    _require(allkeys, ["pause_all", "calendar_guard"], "[all]", end_line)
    if f["roll_dates"] and f["roll_alert_days"] == 0:
        raise Bad("line %d: roll_date needs roll_alert_days (1 to 30) in [all]" % roll_line)
    return f


def _header_key(f, key, v, ln):
    if key == "format":
        if v != FORMAT:
            raise _badval(ln, key, v, FORMAT)
    elif key == "version":
        if not re.fullmatch(r"[0-9]{1,9}", v) or int(v) < 1:
            raise _badval(ln, key, v, "a whole number from 1, raised by 1 on every edit")
        f["version"] = int(v)
    elif key == "edited_by":
        f["edited_by"] = _text(v, key, ln, 1, 40)
    elif key == "edited_at":
        ok = re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2} ET", v)
        if ok:
            try:
                _dt.datetime.strptime(v[:16], "%Y-%m-%d %H:%M")
            except ValueError:
                ok = None
        if not ok:
            raise _badval(ln, key, v, "YYYY-MM-DD HH:MM ET")
        f["edited_at"] = v
    elif key == "note":
        f["note"] = _text(v, key, ln, 0, 200)
    else:
        raise Bad("line %d: unknown key '%s' in the header" % (ln, key))


def _all_key(f, key, v, ln):
    if key == "pause_all":
        f["pause_all"] = _yesno(v, key, ln)
    elif key == "calendar_guard":
        f["calendar_guard"] = _onoff(v, key, ln)
    elif key == "extra_closed_days":
        for d in _list(v):
            x = _date(d.strip(), key, ln)
            k = x.year * 10000 + x.month * 100 + x.day
            if k in f["extra_days"]:
                raise _badval(ln, key, v, "each date once")
            f["extra_days"][k] = 0
    elif key == "extra_half_days":
        for d in _list(v):
            t = re.sub(r"\s+", " ", d.strip())
            m = re.fullmatch(r"([0-9]{4}-[0-9]{2}-[0-9]{2}) ([0-9]{2}):([0-9]{2})", t)
            if not m:
                raise _badval(ln, key, v, "dates with the early close time in ET, for example 2026-12-24 13:00")
            x = _date(m.group(1), key, ln)
            hh, mm = int(m.group(2)), int(m.group(3))
            if hh > 23 or mm > 59 or hh * 100 + mm == 0:
                raise _badval(ln, key, v, "a close time from 00:01 to 23:59")
            k = x.year * 10000 + x.month * 100 + x.day
            if k in f["extra_days"]:
                raise _badval(ln, key, v, "each date once, in one of the two lists")
            f["extra_days"][k] = hh * 100 + mm
    elif key.startswith("expected_contract "):
        r = _root(key[18:], key, v, ln)
        c = norm_contract(_text(v, key, ln, 1, 40))
        if not c.startswith(r + " "):
            raise _badval(ln, key, v, "a contract of %s, for example %s 03-27" % (r, r))
        f["expected"][r] = c
    elif key.startswith("roll_date "):
        f["roll_dates"][_root(key[10:], key, v, ln)] = _date(v, key, ln)
        return True
    elif key == "roll_alert_days":
        f["roll_alert_days"] = _int(v, key, ln, 1, 30)
    else:
        raise Bad("line %d: unknown key '%s' in [all]" % (ln, key))
    return False


def _account_key(a, key, v, ln):
    if key == "stage":
        if v not in ("evaluation", "funded", "after_payout"):
            raise _badval(ln, key, v, "evaluation, funded or after_payout")
        a["stage"] = v
    elif key == "daily_loss_stop":
        a["daily_loss_stop"] = _dollars(v, key, ln, False)
    elif key == "soft_stop":
        a["soft_stop"] = _dollars(v, key, ln, True)
    elif key == "portfolio_loss_cap":
        a["portfolio_loss_cap"] = _dollars(v, key, ln, True)
    elif key == "soft_stop_spares_traded":
        a["soft_stop_spares_traded"] = _yesno(v, key, ln)
    elif key == "flat_by":
        a["flat_by"] = 0 if v == "off" else _hms(v, key, ln)
    elif key == "session_start":
        a["session_start"] = _hms(v, key, ln)
        if a["session_start"] < 120000:
            raise _badval(ln, key, v, "12:00:00 to 23:59:59")
    elif key in ("max_minis", "max_micros"):
        a[key] = _int(v, key, ln, 0, 200)
    elif key == "hedge_guard":
        if v != "on":
            raise _badval(ln, key, v, "on; the file cannot turn the hedge guard off")
        a["hedge_guard"] = True
    elif key.startswith("hedge_family_add "):
        fam = key[17:].strip()
        if not re.fullmatch(r"[A-Z]{2,8}", fam):
            raise _badval(ln, key, v, "a family name in capitals, for example IDX")
        for r0 in _list(v):
            r = _root(r0, key, v, ln)
            b = family(r)
            if b != r and b != fam:
                raise _badval(ln, key, v, "%s is in family %s in code; a file can only add, never move" % (r, b))
            if r in a["family_add"]:
                raise _badval(ln, key, v, "each root once")
            a["family_add"][r] = fam
    elif key == "firm_profile":
        a["firm_profile"] = _text(v, key, ln, 0, 60)
    elif re.fullmatch(r"info_[a-z0-9_]{1,30}", key):
        a["info"].append(key + " = " + _text(v, key, ln, 0, 120))
    else:
        raise Bad("line %d: unknown key '%s' in [account %s]" % (ln, key, a["name"]))


def _strategy_key(s, key, v, ln):
    if key == "pause":
        s["pause"] = _yesno(v, key, ln)
    elif key in ("size evaluation", "size funded", "size after_payout"):
        s[key] = _int(v, key, ln, 0, 10)
    elif key == "stale_data_seconds":
        s["stale_data_seconds"] = _int(v, key, ln, 5, 3600)
    else:
        raise Bad("line %d: unknown key '%s' in [strategy %s]" % (ln, key, s["name"]))


def check_bytes(data):
    """(True, parsed) or (False, 'line N: reason')."""
    try:
        return True, parse(data)
    except Bad as e:
        return False, str(e)


def _set_header(text, key, value):
    """Replaces the value of one header key (before the first section), keeping a trailing comment. Raises Bad if absent."""
    lines = text.split("\n")
    for i, raw in enumerate(lines):
        body = raw.split("#", 1)[0].strip()
        if body.startswith("["):
            break
        m = re.match(r"^(\s*" + re.escape(key) + r"\s*=)([^#\r]*)(.*)$", raw)
        if m:
            lines[i] = m.group(1) + " " + value + (("    " + m.group(3).lstrip()) if m.group(3).strip() else m.group(3))
            return "\n".join(lines)
    raise Bad("line 1: '%s' is missing in the header (before the first section)" % key)


def publish(draft_path, by, live_path, now=None):
    """Returns (0, message) on success, (1, reason) when rejected. Writes live_path atomically and appends the edit log."""
    with open(draft_path, "rb") as fh:
        draft = fh.read()
    old = b""
    old_version = 0
    if os.path.exists(live_path):
        with open(live_path, "rb") as fh:
            old = fh.read()
        ok, res = check_bytes(old)
        if ok:
            old_version = res["version"]
        else:
            m = re.search(rb"(?m)^\s*version\s*=\s*([0-9]{1,9})\s*(#.*)?\r?$", old)
            if not m:
                return 1, "the live file is rejected (%s) and its version cannot be read; fix the version line by hand" % res
            old_version = int(m.group(1))
    if not re.fullmatch(r".{1,40}", by or ""):
        return 1, "--by must be 1 to 40 characters"
    stamp = now or _dt.datetime.now().strftime("%Y-%m-%d %H:%M")
    try:
        text = draft.decode("utf-8")
    except UnicodeDecodeError:
        return 1, "line 1: the file is not UTF-8 text"
    if text.startswith("\ufeff"):
        text = text[1:]
    try:
        text = _set_header(text, "version", str(old_version + 1))
        text = _set_header(text, "edited_by", by)
        text = _set_header(text, "edited_at", stamp + " ET")
    except Bad as e:
        return 1, str(e)
    new = text.encode("utf-8")
    ok, res = check_bytes(new)
    if not ok:
        return 1, res
    if old and hashlib.sha256(old).hexdigest() == res["sha256"]:
        return 0, "unchanged"
    tmp = live_path + ".tmp"
    with open(tmp, "wb") as fh:
        fh.write(new)
        fh.flush()
        os.fsync(fh.fileno())
    os.replace(tmp, live_path)   # one rename on the same drive: a reader sees the old or the new file, never half of one
    changed = [l for l in difflib.unified_diff(old.decode("utf-8", "replace").splitlines(), text.splitlines(), lineterm="", n=0)
               if (l.startswith("+") or l.startswith("-")) and not l.startswith("+++") and not l.startswith("---")]
    log = os.path.join(os.path.dirname(os.path.abspath(live_path)), "propguard_settings_edits.log")
    with open(log, "a", encoding="utf-8") as fh:
        fh.write("%s ET | %s | version %d -> %d | old %s | new %s | %s\n" % (
            stamp, by, old_version, old_version + 1, hashlib.sha256(old).hexdigest()[:16] if old else "none", res["sha256"][:16],
            " ; ".join(c.replace("|", "/") for c in changed)))
    return 0, "published version %d, sha256 %s" % (old_version + 1, res["sha256"])


def main(argv=None):
    ap = argparse.ArgumentParser(description="Check or publish the Prop Risk Guard settings file (propguard-settings-1).")
    sub = ap.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("check")
    c.add_argument("--file", default=FILE_PATH)
    p = sub.add_parser("publish")
    p.add_argument("--draft", required=True)
    p.add_argument("--by", required=True)
    p.add_argument("--file", default=FILE_PATH)
    p.add_argument("--now", default=None, help="YYYY-MM-DD HH:MM (ET); default: the PC clock")
    a = ap.parse_args(argv)
    try:
        if a.cmd == "check":
            with open(a.file, "rb") as fh:
                ok, res = check_bytes(fh.read())
            if ok:
                print("OK %s version %d by %s at %s sha256 %s" % (a.file, res["version"], res["edited_by"], res["edited_at"], res["sha256"]))
                return 0
            print("REJECTED %s %s" % (a.file, res))
            return 1
        if a.now is not None and not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}", a.now):
            print("--now must be YYYY-MM-DD HH:MM")
            return 2
        rc, msg = publish(a.draft, a.by, a.file, a.now)
        print(("OK " if rc == 0 else "REJECTED ") + msg)
        return rc
    except OSError as e:
        print("ERROR %s" % e)
        return 2


if __name__ == "__main__":
    sys.exit(main())
