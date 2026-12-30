#!/usr/bin/env python3
"""Drift report: compare live (or sim) fills written by ExecLogger with a backtest trade list.

It answers one question per strategy: did the live account trade what the backtest says it should have, and at what cost?

  python drift_report.py --fills "~/Documents/NinjaTrader 8/ExecLogger/fills" --backtest backtest_trades.csv --out drift.md

Inputs
  --fills      a folder of <strategy>_<account>_execlog.csv files (ExecLogger), or one such file.
  --backtest   a CSV of backtest trades. Two layouts are recognised by their header:
                 1. NinjaTrader Strategy Analyzer > Trades grid > right click > Export (columns such as "Market pos.",
                    "Entry time", "Exit price", "Strategy", "Instrument").
                 2. A plain CSV with the columns strategy, instrument, side (long/short), qty, entry_time, entry_price,
                    exit_time, exit_price (strategy and instrument may be left out when there is only one).
  --map        live=backtest pairs when the names differ, for example --map smacross=GuardedSmaCross (repeatable).
  --tolerance  seconds within which a live entry and a backtest entry count as the same trade (default 120).
  --shift      hours to add to backtest times before matching (use it when the two clocks are in different time zones).
  --point-value / --tick   ROOT=value pairs to add or override contract specs, for example --point-value MNQ=2 --tick MNQ=0.25.

What it does
  1. Reads every fill, merges partial fills of one order, and pairs fills first-in first-out into round-trip trades
     per strategy and instrument root. A close without an open, or a position still open at the end, is reported, not guessed.
     When a strategy's position was closed outside of it (by hand, or by an account flatten), that fill is in the "manual" file.
     It is taken as the strategy's exit and reported, so that the later trades are still paired correctly.
  2. Matches each live trade to the nearest unmatched backtest trade of the same strategy, root and side whose entry time is
     within the tolerance.
  3. Reports matched, live-only (the account traded, the backtest did not) and backtest-only (a missed trade) counts, entry and
     exit slippage in ticks (positive = worse than the backtest), and live versus backtest P&L on the matched trades.

Standard library only. Not trading advice; no warranty."""
import argparse
import csv
import datetime as dt
import io
import os
import re
import sys
from collections import defaultdict, deque

# root -> (point value in USD, tick size). Common CME Group futures; check your exchange's contract specs and override with
# --point-value / --tick where needed.
SPECS = {
    "ES": (50.0, 0.25), "MES": (5.0, 0.25), "NQ": (20.0, 0.25), "MNQ": (2.0, 0.25), "YM": (5.0, 1.0), "MYM": (0.5, 1.0),
    "RTY": (50.0, 0.1), "M2K": (5.0, 0.1), "GC": (100.0, 0.1), "MGC": (10.0, 0.1), "CL": (1000.0, 0.01), "MCL": (100.0, 0.01),
    "SI": (5000.0, 0.005), "SIL": (1000.0, 0.005), "HG": (25000.0, 0.0005), "MHG": (2500.0, 0.0005),
}
TIME_FORMATS = ("%Y-%m-%d %H:%M:%S.%f", "%Y-%m-%d %H:%M:%S", "%Y-%m-%dT%H:%M:%S", "%Y-%m-%d %H:%M", "%m/%d/%Y %I:%M:%S %p",
                "%m/%d/%Y %H:%M:%S", "%m/%d/%Y %H:%M", "%d.%m.%Y %H:%M:%S", "%d/%m/%Y %H:%M:%S")


def parse_time(text):
    text = (text or "").strip()
    for f in TIME_FORMATS:
        try:
            return dt.datetime.strptime(text, f)
        except ValueError:
            continue
    raise ValueError("time not understood: %r" % text)


def parse_number(text):
    t = (text or "").strip().replace("$", "").replace(" ", "")
    neg = t.startswith("(") and t.endswith(")")
    t = t.strip("()")
    if "," in t and "." in t:
        t = t.replace(",", "")
    elif "," in t:
        t = t.replace(",", ".")
    v = float(t)
    return -v if neg else v


def root_of(instrument):
    return (instrument or "").strip().split(" ")[0].upper()


def read_csv(path):
    with open(path, "rb") as fh:
        raw = fh.read()
    for enc in ("utf-8-sig", "utf-16", "cp1252"):
        try:
            text = raw.decode(enc)
            if "\x00" not in text:
                break
        except UnicodeDecodeError:
            continue
    first = text.splitlines()[0] if text.splitlines() else ""
    delim = ";" if first.count(";") > first.count(",") else ","
    return list(csv.DictReader(io.StringIO(text), delimiter=delim))


# ---------------------------------------------------------------------------------------------------------------- live fills
def read_fills(path):
    """-> list of fill dicts from one ExecLogger file. The file name gives the strategy key and the account."""
    name = os.path.basename(path)
    m = re.match(r"^(.+?)_([^_]+)_execlog(-old[0-9-]+)?\.csv$", name)
    key, account = (m.group(1), m.group(2)) if m else (os.path.splitext(name)[0], "")
    fills = []
    for n, r in enumerate(read_csv(path), start=2):
        act = (r.get("Action") or "").replace(" ", "").lower()
        if act not in ("buy", "sell", "buytocover", "sellshort"):
            continue
        fills.append(dict(strategy=key, account=account, line=n, file=name, instrument=r.get("Instrument", ""), root=root_of(r.get("Instrument")),
                          sign=1 if act in ("buy", "buytocover") else -1, opens=act in ("buy", "sellshort"), qty=int(round(parse_number(r["Quantity"]))),
                          price=parse_number(r["Price"]), time=parse_time(r["Time"]), order_id=(r.get("Order ID") or "").strip(),
                          commission=parse_number(r.get("Commission") or "0")))
    return fills


def merge_partials(fills):
    out = []
    for f in fills:
        a = out[-1] if out else None
        if a and f["order_id"] and a["order_id"] == f["order_id"] and a["sign"] == f["sign"] and a["root"] == f["root"]:
            q = a["qty"] + f["qty"]
            a["price"] = (a["price"] * a["qty"] + f["price"] * f["qty"]) / q
            a["qty"] = q
            a["commission"] += f["commission"]
        else:
            out.append(dict(f))
    return out


def assign_manual_closes(per):
    """Move fills of the "manual" files that closed a strategy's position to that strategy. per: (strategy, account) -> fills.
    -> problems. A manual fill first closes the account's manual position in the same root, then the position of the only strategy
    that is on the other side. With several such strategies it is only shared out when it closes all of them exactly."""
    problems = []
    for account in sorted(a for k, a in per if k == "manual"):
        net, kept = defaultdict(int), []                       # (strategy, root) -> signed open quantity
        fills = [f for (k, a), v in per.items() if a == account for f in merge_partials(sorted(v, key=lambda f: (f["time"], f["line"])))]
        for f in sorted(fills, key=lambda f: (f["time"], f["line"])):
            key, q = (f["strategy"], f["root"]), f["sign"] * f["qty"]
            if f["strategy"] != "manual":
                net[key] += q
                if not f["opens"] and net[key] * q > 0:        # a close never turns the position around
                    net[key] = 0
                continue
            own = min(f["qty"], abs(net[key])) if net[key] * q < 0 else 0
            rest = f["qty"] - own
            owners = {k[0]: abs(v) for k, v in net.items() if k[1] == f["root"] and k[0] != "manual" and v * q < 0}
            if rest and len(owners) > 1 and sum(owners.values()) != rest:
                problems.append("%s line %d: a manual fill (%s %d %s) can belong to more than one strategy (%s); not assigned" % (
                    f["file"], f["line"], "buy" if f["sign"] > 0 else "sell", rest, f["instrument"], ", ".join(sorted(owners))))
                owners = {}
            cpu = f["commission"] / f["qty"] if f["qty"] else 0.0
            for name in sorted(owners):
                n = min(rest, owners[name])
                if not n:
                    continue
                per[(name, account)].append(dict(f, strategy=name, qty=n, opens=False, commission=cpu * n))
                net[(name, f["root"])] += f["sign"] * n
                rest -= n
                problems.append("%s line %d: position of %s closed by hand or by an account flatten (%s %d %s at %s); used as its exit" % (
                    f["file"], f["line"], name, "buy" if f["sign"] > 0 else "sell", n, f["instrument"], fmt_t(f["time"])))
            if own + rest:
                kept.append(dict(f, qty=own + rest, commission=cpu * (own + rest)))
                net[key] += f["sign"] * (own + rest)
        per[("manual", account)] = kept
    return problems


def pair_fills(fills):
    """First-in first-out round trips per instrument root. -> (trades, problems)."""
    fills = merge_partials(sorted(fills, key=lambda f: (f["time"], f["line"])))
    lots, trades, problems = defaultdict(deque), [], []
    for f in fills:
        book, q = lots[f["root"]], f["sign"] * f["qty"]
        if not f["opens"] and not book:
            problems.append("%s line %d: a closing fill (%s %d %s) with no open position in the log; ignored" % (
                f["file"], f["line"], "buy" if f["sign"] > 0 else "sell", f["qty"], f["instrument"]))
            continue
        cpu = f["commission"] / abs(q) if q else 0.0
        while q and book and (book[0]["q"] > 0) != (q > 0):
            lot = book[0]
            n = min(abs(q), abs(lot["q"]))
            side = 1 if lot["q"] > 0 else -1
            trades.append(dict(strategy=f["strategy"], account=f["account"], instrument=f["instrument"], root=f["root"], side=side, qty=n,
                               entry_time=lot["time"], entry_price=lot["price"], exit_time=f["time"], exit_price=f["price"],
                               commission=(lot["cpu"] + cpu) * n))
            lot["q"] -= side * n
            q -= (1 if q > 0 else -1) * n
            if lot["q"] == 0:
                book.popleft()
        if q and not f["opens"] and f["strategy"] != "manual":
            problems.append("%s line %d: a closing fill (%s %d %s) is larger than the open position in the log; %d ignored" % (
                f["file"], f["line"], "buy" if f["sign"] > 0 else "sell", f["qty"], f["instrument"], abs(q)))
        elif q:
            book.append(dict(q=q, price=f["price"], time=f["time"], cpu=cpu))
    for root, book in lots.items():
        for lot in book:
            problems.append("%s: position still open at the end of the log (%+d %s since %s); not a round trip" % (
                fills[0]["file"] if fills else "?", lot["q"], root, lot["time"]))
    return trades, problems


# ----------------------------------------------------------------------------------------------------------- backtest trades
def read_backtest(path, shift_hours=0.0):
    rows = read_csv(path)
    if not rows:
        return []
    cols = {re.sub(r"[^a-z]", "", (c or "").lower()): c for c in rows[0].keys()}
    nt = "marketpos" in cols
    def col(*names):
        for n in names:
            if n in cols:
                return cols[n]
        return None
    c_strat, c_inst = col("strategy"), col("instrument")
    c_side, c_qty = col("marketpos", "side"), col("qty", "quantity")
    c_et, c_ep, c_xt, c_xp = col("entrytime"), col("entryprice"), col("exittime"), col("exitprice")
    missing = [n for n, c in (("side", c_side), ("qty", c_qty), ("entry_time", c_et), ("entry_price", c_ep), ("exit_time", c_xt), ("exit_price", c_xp)) if c is None]
    if missing:
        raise SystemExit("backtest file %s: column(s) not found: %s" % (path, ", ".join(missing)))
    shift = dt.timedelta(hours=shift_hours)
    out = []
    for r in rows:
        if not (r.get(c_et) or "").strip():
            continue
        side = (r[c_side] or "").strip().lower()
        out.append(dict(strategy=(r[c_strat].strip() if c_strat else ""), instrument=(r[c_inst].strip() if c_inst else ""),
                        root=root_of(r[c_inst]) if c_inst else "", side=1 if side.startswith(("l", "b")) else -1, qty=int(round(parse_number(r[c_qty]))),
                        entry_time=parse_time(r[c_et]) + shift, entry_price=parse_number(r[c_ep]),
                        exit_time=parse_time(r[c_xt]) + shift, exit_price=parse_number(r[c_xp])))
    return out


# ------------------------------------------------------------------------------------------------------------------ matching
def pnl(t, pv):
    return t["side"] * (t["exit_price"] - t["entry_price"]) * t["qty"] * pv


def match(live, back, tolerance):
    """Greedy nearest-entry-time match within one strategy / root / side. -> (pairs, live_only, back_only)."""
    cands = []
    for i, a in enumerate(live):
        for j, b in enumerate(back):
            if a["side"] != b["side"] or (b["root"] and a["root"] != b["root"]):
                continue
            d = abs((a["entry_time"] - b["entry_time"]).total_seconds())
            if d <= tolerance:
                cands.append((d, i, j))
    used_l, used_b, pairs = set(), set(), []
    for d, i, j in sorted(cands):
        if i in used_l or j in used_b:
            continue
        used_l.add(i); used_b.add(j); pairs.append((live[i], back[j]))
    pairs.sort(key=lambda p: p[0]["entry_time"])
    return pairs, [a for i, a in enumerate(live) if i not in used_l], [b for j, b in enumerate(back) if j not in used_b]


def fmt_t(t):
    return t.strftime("%Y-%m-%d %H:%M:%S")


def build_report(live_trades, back_trades, problems, name_map, tolerance, specs):
    lines = ["# Drift report", "", "Live fills versus backtest trades. Slippage is in ticks, positive = the live fill was worse than the backtest price.", ""]
    by_live, by_back = defaultdict(list), defaultdict(list)
    for t in live_trades:
        by_live[t["strategy"]].append(t)
    for t in back_trades:
        by_back[t["strategy"]].append(t)
    single_back = list(by_back.keys()) == [""]
    summary, detail, missing_spec = [], [], set()
    for key in sorted(set(by_live) | {k for k in by_back if k}):
        bname = name_map.get(key, key)
        back = by_back.get("" if single_back else bname, [])
        if key not in by_live and any(v == key for v in name_map.values()):
            continue
        live = by_live.get(key, [])
        if not live and not back:
            continue
        if live:
            lo, hi = min(t["entry_time"] for t in live), max(t["exit_time"] for t in live)
            back = [b for b in back if lo - dt.timedelta(seconds=tolerance) <= b["entry_time"] <= hi + dt.timedelta(seconds=tolerance)]
        pairs, live_only, back_only = match(live, back, tolerance)
        es, xs, lp, bp = [], [], 0.0, 0.0
        rows = []
        for a, b in pairs:
            pv, tick = specs.get(a["root"], (None, None))
            if pv is None:
                missing_spec.add(a["root"]); pv, tick = 1.0, 1.0
            e = a["side"] * (a["entry_price"] - b["entry_price"]) / tick + 0.0
            x = a["side"] * (b["exit_price"] - a["exit_price"]) / tick + 0.0
            q = min(a["qty"], b["qty"])
            la, lb = pnl(dict(a, qty=q), pv), pnl(dict(b, qty=q), pv)
            es.append(e); xs.append(x); lp += la; bp += lb
            rows.append("| %s | %s | %s | %d / %d | %.2f | %.2f | %+.1f | %.2f | %.2f | %+.1f | %+.2f |" % (
                fmt_t(a["entry_time"]), a["instrument"], "long" if a["side"] > 0 else "short", a["qty"], b["qty"],
                a["entry_price"], b["entry_price"], e, a["exit_price"], b["exit_price"], x, la - lb))
        mean = lambda v: sum(v) / len(v) if v else 0.0
        summary.append("| %s | %d | %d | %d | %d | %d | %+.2f | %+.2f | %.2f | %.2f | %+.2f |" % (
            key, len(live), len(back), len(pairs), len(live_only), len(back_only), mean(es), mean(xs), lp, bp, lp - bp))
        detail += ["", "## " + key + (" (backtest name: %s)" % bname if bname != key else ""), ""]
        if rows:
            detail += ["| Entry time (live) | Instrument | Side | Qty live / backtest | Entry live | Entry backtest | Entry slip (ticks) | Exit live | Exit backtest | Exit slip (ticks) | P&L live minus backtest |",
                       "|---|---|---|---|---|---|---|---|---|---|---|"] + rows
        for t in live_only:
            detail.append("- LIVE ONLY: %s %s %s %d at %.2f (no backtest trade within %d s)" % (fmt_t(t["entry_time"]), t["instrument"], "long" if t["side"] > 0 else "short", t["qty"], t["entry_price"], tolerance))
        for t in back_only:
            detail.append("- BACKTEST ONLY (missed live): %s %s %s %d at %.2f" % (fmt_t(t["entry_time"]), t["instrument"] or t["root"], "long" if t["side"] > 0 else "short", t["qty"], t["entry_price"]))
    lines += ["| Strategy | Live trades | Backtest trades | Matched | Live only | Backtest only | Mean entry slip (ticks) | Mean exit slip (ticks) | Live P&L, matched | Backtest P&L, matched | Difference |",
              "|---|---|---|---|---|---|---|---|---|---|---|"] + summary
    lines += ["", "P&L is gross (price only, before commissions) on the quantity both sides traded. Backtest trades outside the period the live log covers are left out."]
    if missing_spec:
        lines += ["", "**No contract spec for: %s.** Their slippage is shown in price units and their P&L in points; pass --point-value and --tick." % ", ".join(sorted(missing_spec))]
    if problems:
        lines += ["", "## Log problems", ""] + ["- " + p for p in problems]
    return "\n".join(lines + detail) + "\n"


def fill_files(path):
    if os.path.isfile(path):
        return [path]
    return sorted(os.path.join(path, f) for f in os.listdir(path) if f.lower().endswith(".csv") and "_execlog" in f)


def load_trades(files):
    """-> (round trips, problems) of all files together."""
    per = defaultdict(list)
    for f in files:
        for x in read_fills(f):
            per[(x["strategy"], x["account"])].append(x)
    live, problems = [], assign_manual_closes(per)
    for k in sorted(per):
        t, p = pair_fills(per[k]); live += t; problems += p
    return live, problems


def main(argv=None):
    ap = argparse.ArgumentParser(description="Compare ExecLogger fills with a backtest trade list.")
    ap.add_argument("--fills", required=True)
    ap.add_argument("--backtest", required=True)
    ap.add_argument("--out", default=None, help="write the Markdown report here (default: print it)")
    ap.add_argument("--map", action="append", default=[], metavar="LIVE=BACKTEST")
    ap.add_argument("--tolerance", type=float, default=120.0)
    ap.add_argument("--shift", type=float, default=0.0)
    ap.add_argument("--point-value", action="append", default=[], metavar="ROOT=USD")
    ap.add_argument("--tick", action="append", default=[], metavar="ROOT=SIZE")
    a = ap.parse_args(argv)
    specs = dict(SPECS)
    for kv in a.point_value:
        k, v = kv.split("=", 1); specs[k.upper()] = (float(v), specs.get(k.upper(), (0, 1.0))[1])
    for kv in a.tick:
        k, v = kv.split("=", 1); specs[k.upper()] = (specs.get(k.upper(), (1.0, 0))[0], float(v))
    name_map = dict(kv.split("=", 1) for kv in a.map)
    path = os.path.expanduser(a.fills)
    files = fill_files(path)
    if not files:
        raise SystemExit("no *_execlog.csv files in %s" % path)
    live, problems = load_trades(files)
    report = build_report(live, read_backtest(os.path.expanduser(a.backtest), a.shift), problems, name_map, a.tolerance, specs)
    if a.out:
        with open(a.out, "w", encoding="utf-8") as fh:
            fh.write(report)
        print("report written to", a.out)
    else:
        sys.stdout.write(report)
    return 0


if __name__ == "__main__":
    sys.exit(main())
