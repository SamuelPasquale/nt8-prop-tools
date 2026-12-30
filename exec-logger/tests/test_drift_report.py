"""Tests for drift_report.py on synthetic fills. Run: python -m unittest discover -s exec-logger/tests"""
import datetime as dt
import os
import sys
import tempfile
import unittest

H = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(H, "..", "drift_report"))
import drift_report as D  # noqa: E402

HDR = "Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session"


def fills_file(folder, key, rows):
    p = os.path.join(folder, key + "_Sim101_execlog.csv")
    open(p, "w").write("\r\n".join([HDR] + rows) + "\r\n")
    return p


class DriftTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()

    def test_partials_merge_and_fifo_pairing(self):
        p = fills_file(self.dir, "alpha", [
            "MNQ MAR26,Buy,4,21000.00,2026-02-02 10:00:00.000,e1,o1,Entry,L,1.40,Sim101,Alpha,S1",
            "MNQ MAR26,Buy,2,21001.00,2026-02-02 10:00:00.200,e2,o1,Entry,L,0.70,Sim101,Alpha,S1",
            "MNQ MAR26,Sell,6,21010.00,2026-02-02 10:30:00.000,e3,o2,Exit,T,2.10,Sim101,Alpha,S1"])
        trades, problems = D.pair_fills(D.read_fills(p))
        self.assertEqual(problems, [])
        self.assertEqual(len(trades), 1)
        t = trades[0]
        self.assertEqual((t["qty"], t["side"], t["strategy"], t["account"]), (6, 1, "alpha", "Sim101"))
        self.assertAlmostEqual(t["entry_price"], (4 * 21000 + 2 * 21001) / 6)
        self.assertAlmostEqual(t["commission"], 4.2)

    def test_close_without_open_and_open_at_end_are_reported(self):
        p = fills_file(self.dir, "beta", [
            "MES MAR26,Sell,1,6000.00,2026-02-02 09:00:00.000,e1,o1,Exit,X,0.35,Sim101,Beta,S1",
            "MES MAR26,SellShort,1,6001.00,2026-02-02 10:00:00.000,e2,o2,Entry,S,0.35,Sim101,Beta,S1"])
        trades, problems = D.pair_fills(D.read_fills(p))
        self.assertEqual(trades, [])
        self.assertEqual(len(problems), 2)
        self.assertIn("closing fill", problems[0])
        self.assertIn("still open", problems[1])

    def test_position_closed_by_hand_does_not_shift_later_trades(self):
        fills_file(self.dir, "alpha", [
            "MNQ MAR26,Buy,1,21000.00,2026-02-02 10:00:00.000,e1,o1,Entry,L,0.35,Sim101,Alpha,S1",
            "MNQ MAR26,Buy,1,21100.00,2026-02-03 10:00:00.000,e3,o3,Entry,L,0.35,Sim101,Alpha,S1",
            "MNQ MAR26,Sell,1,21110.00,2026-02-03 10:30:00.000,e4,o4,Exit,T,0.35,Sim101,Alpha,S1"])
        fills_file(self.dir, "manual", [
            "MNQ MAR26,Sell,1,20990.00,2026-02-02 10:20:00.000,e2,o2,,Close,0.35,Sim101,,S1"])
        trades, problems = D.load_trades(D.fill_files(self.dir))
        self.assertEqual([(t["strategy"], t["entry_price"], t["exit_price"]) for t in trades], [("alpha", 21000.0, 20990.0), ("alpha", 21100.0, 21110.0)])
        self.assertEqual(len(problems), 1)
        self.assertIn("closed by hand", problems[0])

    def test_manual_trades_of_their_own_stay_manual(self):
        fills_file(self.dir, "alpha", [
            "MNQ MAR26,Buy,1,21000.00,2026-02-02 10:00:00.000,e1,o1,Entry,L,0.35,Sim101,Alpha,S1",
            "MNQ MAR26,Sell,1,21010.00,2026-02-02 10:30:00.000,e4,o4,Exit,T,0.35,Sim101,Alpha,S1"])
        fills_file(self.dir, "manual", [
            "MES MAR26,SellShort,1,6000.00,2026-02-02 10:10:00.000,e2,o2,,M,0.35,Sim101,,S1",
            "MES MAR26,BuyToCover,1,6001.00,2026-02-02 10:20:00.000,e3,o3,,M,0.35,Sim101,,S1",
            "MNQ MAR26,Buy,1,21003.00,2026-02-02 10:12:00.000,e5,o5,,M,0.35,Sim101,,S1",
            "MNQ MAR26,Sell,1,21004.00,2026-02-02 10:14:00.000,e6,o6,,M,0.35,Sim101,,S1"])
        trades, problems = D.load_trades(D.fill_files(self.dir))
        self.assertEqual(problems, [])
        self.assertEqual(sorted((t["strategy"], t["root"], t["entry_price"], t["exit_price"]) for t in trades),
                         [("alpha", "MNQ", 21000.0, 21010.0), ("manual", "MES", 6000.0, 6001.0), ("manual", "MNQ", 21003.0, 21004.0)])

    def test_manual_close_with_two_possible_owners(self):
        for key, oid in (("alpha", "a"), ("beta", "b")):
            fills_file(self.dir, key, ["MNQ MAR26,Buy,1,21000.00,2026-02-02 10:00:00.000,%s1,%s1,Entry,L,0.35,Sim101,X,S1" % (oid, oid)])
        manual = "MNQ MAR26,Sell,%d,20990.00,2026-02-02 10:20:00.000,m1,m1,,Close,0.35,Sim101,,S1"
        fills_file(self.dir, "manual", [manual % 2])                       # the whole account was flattened: both are closed
        trades, _ = D.load_trades(D.fill_files(self.dir))
        self.assertEqual(sorted((t["strategy"], t["qty"]) for t in trades), [("alpha", 1), ("beta", 1)])
        fills_file(self.dir, "manual", [manual % 1])                       # one of two: not guessed
        trades, problems = D.load_trades(D.fill_files(self.dir))
        self.assertEqual(trades, [])
        self.assertTrue(any("more than one strategy" in p for p in problems))

    def test_close_larger_than_the_open_position_opens_nothing(self):
        p = fills_file(self.dir, "beta", [
            "MES MAR26,Buy,1,6000.00,2026-02-02 09:00:00.000,e1,o1,Entry,L,0.35,Sim101,Beta,S1",
            "MES MAR26,Sell,2,6001.00,2026-02-02 10:00:00.000,e2,o2,Exit,X,0.70,Sim101,Beta,S1"])
        trades, problems = D.pair_fills(D.read_fills(p))
        self.assertEqual([t["qty"] for t in trades], [1])
        self.assertEqual(len(problems), 1)
        self.assertIn("larger than the open position", problems[0])

    def test_match_slippage_and_missed_trades(self):
        live = [dict(strategy="s", root="MNQ", instrument="MNQ MAR26", side=1, qty=1, entry_time=dt.datetime(2026, 2, 2, 10, 0, 1), entry_price=21000.5,
                     exit_time=dt.datetime(2026, 2, 2, 11, 0), exit_price=21009.75),
                dict(strategy="s", root="MNQ", instrument="MNQ MAR26", side=-1, qty=1, entry_time=dt.datetime(2026, 2, 3, 10, 0, 1), entry_price=21000.0,
                     exit_time=dt.datetime(2026, 2, 3, 11, 0), exit_price=20990.0)]
        back = [dict(strategy="s", root="MNQ", instrument="MNQ MAR26", side=1, qty=1, entry_time=dt.datetime(2026, 2, 2, 10, 0), entry_price=21000.0,
                     exit_time=dt.datetime(2026, 2, 2, 11, 0), exit_price=21010.0),
                dict(strategy="s", root="MNQ", instrument="MNQ MAR26", side=1, qty=1, entry_time=dt.datetime(2026, 2, 3, 10, 0), entry_price=21000.0,
                     exit_time=dt.datetime(2026, 2, 3, 11, 0), exit_price=21010.0)]
        pairs, lo, bo = D.match(live, back, 120)
        self.assertEqual((len(pairs), len(lo), len(bo)), (1, 1, 1))       # the short has no backtest twin: side must agree
        rep = D.build_report(live, back, [], {}, 120, D.SPECS)
        self.assertIn("| s | 2 | 2 | 1 | 1 | 1 | +2.00 | +1.00 | 18.50 | 20.00 | -1.50 |", rep)
        self.assertIn("LIVE ONLY", rep)
        self.assertIn("BACKTEST ONLY", rep)

    def test_ninjatrader_trades_export_layout(self):
        p = os.path.join(self.dir, "nt.csv")
        open(p, "w").write("Trade number,Instrument,Account,Strategy,Market pos.,Qty,Entry price,Exit price,Entry time,Exit time,Entry name,Exit name,Profit\n"
                           "1,MNQ MAR26,Backtest,Alpha,Long,2,21000.00,21010.00,2/2/2026 10:00:00 AM,2/2/2026 10:30:00 AM,L,T,$40.00\n"
                           "2,MNQ MAR26,Backtest,Alpha,Short,1,21020.00,21030.00,2/3/2026 1:15:00 PM,2/3/2026 2:00:00 PM,S,Stop,($20.00)\n")
        b = D.read_backtest(p, shift_hours=1)
        self.assertEqual(len(b), 2)
        self.assertEqual((b[0]["strategy"], b[0]["root"], b[0]["side"], b[0]["qty"]), ("Alpha", "MNQ", 1, 2))
        self.assertEqual(b[1]["entry_time"], dt.datetime(2026, 2, 3, 14, 15))
        self.assertEqual(b[1]["side"], -1)

    def test_cli_end_to_end_with_name_map(self):
        fills_file(self.dir, "alpha", [
            "MNQ MAR26,Buy,1,21000.25,2026-02-02 10:00:01.000,e1,o1,Entry,L,0.35,Sim101,Alpha,S1",
            "MNQ MAR26,Sell,1,21010.00,2026-02-02 10:30:00.000,e2,o2,Exit,T,0.35,Sim101,Alpha,S1"])
        bt = os.path.join(self.dir, "bt.csv")
        open(bt, "w").write("strategy,instrument,side,qty,entry_time,entry_price,exit_time,exit_price\nAlphaStrategy,MNQ MAR26,long,1,2026-02-02 10:00:00,21000.00,2026-02-02 10:30:00,21010.00\n")
        out = os.path.join(self.dir, "r.md")
        self.assertEqual(D.main(["--fills", self.dir, "--backtest", bt, "--map", "alpha=AlphaStrategy", "--out", out]), 0)
        rep = open(out).read()
        self.assertIn("| alpha | 1 | 1 | 1 | 0 | 0 | +1.00 | +0.00 | 19.50 | 20.00 | -0.50 |", rep)


if __name__ == "__main__":
    unittest.main()
