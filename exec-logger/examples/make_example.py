"""Writes a small SYNTHETIC example (made-up prices, not market data): an ExecLogger fills file and a matching backtest trade list,
with one missed trade, one extra live trade and a few ticks of slippage. Run: python examples/make_example.py"""
import os, random
H = os.path.dirname(os.path.abspath(__file__))
random.seed(7)
hdr = "Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session"
fills, back = [hdr], ["strategy,instrument,side,qty,entry_time,entry_price,exit_time,exit_price"]
px, n = 21000.0, 0
for day in range(2, 13):
    if day in (7, 8):
        continue
    side = random.choice(["long", "short"]); sg = 1 if side == "long" else -1
    px += random.choice([-60, -25, 15, 40, 75])
    move = random.choice([-20, -20, 30, 45])
    ent, ext = px, px + sg * move
    back.append("GuardedSmaCross,MNQ MAR26,%s,1,2026-02-%02d 10:00:00,%.2f,2026-02-%02d 11:30:00,%.2f" % (side, day, ent, day, ext))
    if day == 5:
        continue                                   # a trade the live account missed
    n += 1
    le, lx = ent + sg * 0.25 * random.choice([0, 1, 1, 2]), ext - sg * 0.25 * random.choice([0, 0, 1, 3])
    a_in, a_out = ("Buy", "Sell") if side == "long" else ("SellShort", "BuyToCover")
    fills.append("MNQ MAR26,%s,1,%.2f,2026-02-%02d 10:00:01.250,e%da,o%da,Entry,SMA,0.35,Sim101,GuardedSmaCross,S1" % (a_in, le, day, n, n))
    fills.append("MNQ MAR26,%s,1,%.2f,2026-02-%02d 11:30:02.100,e%db,o%db,Exit,Stop loss,0.35,Sim101,GuardedSmaCross,S1" % (a_out, lx, day, n, n))
fills.append("MNQ MAR26,Buy,1,21100.00,2026-02-11 14:05:00.000,e99a,o99a,Entry,SMA,0.35,Sim101,GuardedSmaCross,S1")   # a live trade the backtest does not have
fills.append("MNQ MAR26,Sell,1,21090.00,2026-02-11 14:40:00.000,e99b,o99b,Exit,Stop loss,0.35,Sim101,GuardedSmaCross,S1")
os.makedirs(os.path.join(H, "fills"), exist_ok=True)
open(os.path.join(H, "fills", "GuardedSmaCross_Sim101_execlog.csv"), "w").write("\r\n".join(fills) + "\r\n")
open(os.path.join(H, "backtest_trades.csv"), "w").write("\n".join(back) + "\n")
print("wrote", len(fills) - 1, "fills and", len(back) - 1, "backtest trades (synthetic)")
