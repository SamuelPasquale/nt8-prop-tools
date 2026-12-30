// GuardTests.cs: tests for PropGuardShared.cs and PropGuardStrategy.cs, run against NtStub.cs (NOT NinjaTrader). Run: tests/run.sh
// They prove the guard's own logic (what it sends, cancels, latches and logs for a given position, account P&L and order state).
// They do not prove NinjaTrader's order handling, fills, threading or compile.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Strategies;

public static class P
{
	static int fails, checks;
	static string cur = "";
	static void Check(bool ok, string what) { checks++; if (!ok) { fails++; Console.WriteLine("FAIL [" + cur + "] " + what); } }
	const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
	static object Call(object o, string m, params object[] a)
	{
		for (Type t = o.GetType(); t != null; t = t.BaseType)
		{
			MethodInfo mi = t.GetMethods(BF | BindingFlags.DeclaredOnly).FirstOrDefault(x => x.Name == m && x.GetParameters().Length == a.Length);
			if (mi != null) return mi.Invoke(o, a);
		}
		throw new MissingMethodException(m);
	}
	static FieldInfo Fld(object o, string f) { for (Type t = o.GetType(); t != null; t = t.BaseType) { FieldInfo fi = t.GetField(f, BF | BindingFlags.DeclaredOnly); if (fi != null) return fi; } return null; }
	static PropertyInfo Prp(object o, string f) { for (Type t = o.GetType(); t != null; t = t.BaseType) { PropertyInfo pi = t.GetProperty(f, BF | BindingFlags.DeclaredOnly); if (pi != null) return pi; } throw new MissingFieldException(f); }
	static void SetF(object o, string f, object v) { FieldInfo fi = Fld(o, f); if (fi != null) fi.SetValue(o, v); else Prp(o, f).SetValue(o, v); }
	static object GetF(object o, string f) { FieldInfo fi = Fld(o, f); return fi != null ? fi.GetValue(o) : Prp(o, f).GetValue(o); }

	// 2026-11-25 is a Wednesday; the stub's NinjaTrader time zone is UTC, so 15:46:30 UTC is 10:46:30 ET (EST).
	static readonly DateTime T0 = new DateTime(2026, 11, 25, 15, 46, 30);
	static DateTime now;
	static void Clock(DateTime t) { now = t; NinjaTrader.Core.Globals.Now = t; }
	static void Tick(Strategy s, double secs) { Clock(now.AddSeconds(secs)); s.Time.V = now; s.DrvTick(); }

	static T Make<T>(string acct, string master, string full) where T : Strategy, new()
	{
		T s = new T();
		s.DrvState(State.SetDefaults);
		s.Account.Name = acct;
		foreach (var b in s.BarsArray) { b.Instrument.MasterInstrument.Name = master; b.Instrument.FullName = full; }
		s.Positions[0].Instrument = s.BarsArray[0].Instrument;
		s.DrvState(State.Configure);
		SetF(s, "HardFlatTimeEt", 0);      // tests of the hard flat time set it themselves
		SetF(s, "AllowedAccounts", acct);  // account guard: the tests run on their own test account names
		s.State = State.Realtime;          // DataLoaded is skipped: the tests drive the block, not the strategy rules
		s.Time.V = now;
		return s;
	}
	static int Count(Strategy s, string name) { return s.Sent.Count(o => o.Name == name); }
	static bool Logged(Strategy s, string part) { return s.Lines.Any(l => l.Contains(part)); }
	static bool Allowed(Strategy s) { s.Time.V = now; return (bool)Call(s, "PgEntriesAllowed", s.Time.V.AddHours(-5)); }
	static bool Hedge(Strategy s, int side, bool resting) { return (bool)Call(s, "PgHedgeOk", side, resting, now.AddHours(-5)); }

	static void Shared()
	{
		cur = "PropGuardShared";
		PropGuardShared.ResetForTests();
		DateTime t = new DateTime(2026, 11, 26, 15, 0, 0); string b;
		Check(PropGuardShared.Family("MNQ") == "IDX" && PropGuardShared.Family("ES") == "IDX" && PropGuardShared.Family("NQ") == "IDX" && PropGuardShared.Family("mes") == "IDX", "IDX family");
		Check(PropGuardShared.Family("GC") == "MET" && PropGuardShared.Family("MGC") == "MET" && PropGuardShared.Family("CL") == "CL" && PropGuardShared.Family(null) == "", "MET family and others");
		Check(PropGuardShared.HedgeTryReserve("A", "IDX", "i1", "S1", 1, t, out b), "first reservation wins");
		Check(!PropGuardShared.HedgeTryReserve("A", "IDX", "i2", "S2", -1, t.AddSeconds(1), out b) && b.Contains("S1 long"), "opposite refused while the first is pending");
		Check(PropGuardShared.HedgeTryReserve("A", "IDX", "i3", "S3", 1, t.AddSeconds(1), out b), "same side allowed");
		Check(PropGuardShared.HedgeTryReserve("B", "IDX", "i4", "S4", -1, t.AddSeconds(1), out b), "other account allowed");
		Check(PropGuardShared.HedgeTryReserve("A", "MET", "i5", "S5", -1, t.AddSeconds(1), out b), "other family allowed");
		PropGuardShared.HedgeSetPosition("A", "IDX", "i3", "S3", 0, t.AddSeconds(2));
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", -1, t.AddSeconds(9)) != null, "fresh reservation survives a flat report");
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", -1, t.AddSeconds(11.5)) == null, "unused reservations lapse after PendingSeconds");
		PropGuardShared.HedgeSetPosition("A", "IDX", "i1", "S1", 1, t.AddSeconds(3));
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", -1, t.AddHours(5)) != null, "an open position blocks without time limit");
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i1", -1, t.AddHours(5)) == null, "an instance never blocks itself");
		PropGuardShared.HedgeSetPosition("A", "IDX", "i1", "S1", 0, t.AddHours(5));
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", -1, t.AddHours(5)) == null, "flat releases at once");
		PropGuardShared.HedgeEntryFilled("A", "IDX", "i6", "S6", -1, t);
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", 1, t.AddSeconds(1)) != null, "an entry fill counts before the position shows");
		PropGuardShared.HedgeUnreserve("i6");
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", 1, t.AddSeconds(1)) == null, "unreserve drops a reservation");
		PropGuardShared.HedgeSetPosition("A", "IDX", "i7", "S7", -1, t); PropGuardShared.Remove("i7");
		Check(PropGuardShared.HedgeOpposite("A", "IDX", "i2", 1, t) == null, "Remove drops the holder");

		DateTime d = new DateTime(2026, 11, 26); double cap, low;
		Check(PropGuardShared.PnlReport("A", d, -100) == -100 && PropGuardShared.PnlReport("A", d, -900) == -900 && PropGuardShared.PnlReport("A", d, -200) == -900, "low-water mark");
		Check(PropGuardShared.PnlReport("B", d, 50) == 50, "per account");
		Check(!PropGuardShared.CapTripped("A", d, out cap, out low), "no cap published");
		PropGuardShared.CapPublish("A", "i1", 1500); PropGuardShared.CapPublish("A", "i2", 800); PropGuardShared.CapPublish("B", "i4", 10);
		Check(PropGuardShared.CapTripped("A", d, out cap, out low) && cap == 800 && low == -900, "smallest positive cap of the account trips");
		Check(!PropGuardShared.CapTripped("B", d, out cap, out low), "other account not tripped");
		PropGuardShared.CapPublish("A", "i2", 0); PropGuardShared.Remove("i1");
		Check(PropGuardShared.CapTripped("A", d, out cap, out low), "trip stays latched after the caps are gone");
		Check(PropGuardShared.PnlReport("A", d.AddDays(1), -5) == -5 && !PropGuardShared.CapTripped("A", d.AddDays(1), out cap, out low), "new trading day resets mark and latch");
		Check(PropGuardShared.PnlReport("A", d, -5000) == -5, "a stale-day report changes nothing");
	}

	static void Flatten()
	{
		cur = "managed flatten";
		PropGuardShared.ResetForTests(); Clock(T0);
		var u = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		u.DailyLossStop = 1000;
		u.DrvPosition(MarketPosition.Long, 6); u.OpenEntrySignals.Add("U_L");
		u.Account.Realized = -300; u.Account.Unrealized = -720.19;
		Tick(u, 1);
		Check(Count(u, "PG_Flat") == 1, "one PG_Flat order is sent");
		Order f = u.Sent.Last();
		Check(f.OrderAction == OrderAction.Sell && f.OrderType == OrderType.Market && f.Quantity == 6 && f.FromEntrySignal == "", "sell 6 at market, tied to all entries");
		Check(Logged(u, "LOG Alert TestHost PROPGUARD BLOCK: DailyLossStop account P&L -1020.19"), "the loss stop is logged as an Alert");
		Check(!Allowed(u), "entries blocked");
		u.DrvOrder(f, OrderState.Working, 0, now);
		for (int i = 0; i < 20; i++) Tick(u, 1);
		Check(Count(u, "PG_Flat") == 1, "no second flatten while the first is working");
		u.DrvOrder(f, OrderState.Rejected, 0, now);
		Tick(u, 1); Tick(u, 3);
		Check(Count(u, "PG_Flat") == 1, "no immediate resend after a reject");
		for (int i = 0; i < 12; i++) Tick(u, 1);
		Check(Count(u, "PG_Flat") == 2, "resent after the back-off");
		Order f2 = u.Sent.Last();
		u.DrvOrder(f2, OrderState.Filled, 6, now); u.DrvPosition(MarketPosition.Flat, 0);
		for (int i = 0; i < 400; i++) Tick(u, 1);
		Check(Count(u, "PG_Flat") == 2, "nothing more once flat");

		cur = "ignored flatten is retried";
		PropGuardShared.ResetForTests(); Clock(T0);
		var r = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		r.DailyLossStop = 1000; r.DrvPosition(MarketPosition.Short, 1); r.Account.Realized = -1500;
		r.RefuseOrders = true;
		Tick(r, 1); Tick(r, 1);
		Check(Count(r, "PG_Flat") == 0 && !(bool)GetF(r, "pgFlattenSent"), "an order NinjaTrader ignores does not set the sent flag");
		r.RefuseOrders = false;
		Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1 && r.Sent.Last().OrderAction == OrderAction.BuyToCover, "next check sends the flatten (short -> buy to cover)");
		for (int i = 0; i < 90; i++) Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1, "sent but never reported by NinjaTrader: no second order, however long");
		Check(Logged(r, "LOG Alert TestHost PROPGUARD BLOCK: PG_Flat was sent 60 s ago"), "and the operator is alerted once after 60 s");
		Order rf = r.Sent.Last();
		r.DrvOrder(rf, OrderState.Working, 0, now);
		for (int i = 0; i < 30; i++) Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1, "working: waits");
		r.DrvOrder(rf, OrderState.PartFilled, 0, now);
		for (int i = 0; i < 30; i++) Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1, "part filled: still waits");
		r.DrvOrder(rf, OrderState.Filled, 1, now);                // a LATE fill, long after the send; the position object lags behind it
		Tick(r, 1); Tick(r, 1); Tick(r, 1); Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1, "no second exit in the 5 s after the fill, although the send was minutes ago");
		r.DrvPosition(MarketPosition.Flat, 0);
		for (int i = 0; i < 60; i++) Tick(r, 1);
		Check(Count(r, "PG_Flat") == 1, "position caught up: nothing more");
		r.DrvPosition(MarketPosition.Short, 1);                   // a real remainder: still short well after a filled flatten
		Tick(r, 1);
		Check(Count(r, "PG_Flat") == 2, "still in a position more than 5 s after the flatten's fill: send again");

		cur = "limits of a removed instance";
		PropGuardShared.ResetForTests();
		DateTime ld = new DateTime(2026, 11, 25); double lLoss; int lFf;
		PropGuardShared.LimitsPublish("A", "l1", "L1", ld, 500, 0, 180000); PropGuardShared.LimitsPublish("A", "l2", "L2", ld, 1000, 0, 180000);
		Check(PropGuardShared.LimitsDisagree("A", ld) != null, "two running instances with different limits disagree");
		PropGuardShared.Remove("l1");
		Check(PropGuardShared.LimitsDisagree("A", ld) == null, "a removed instance no longer disagrees with the one still running");
		PropGuardShared.AccountLimits("A", ld, out lLoss, out lFf);
		Check(lLoss == 500, "but its stricter limit stays in force for the session day");
		PropGuardShared.LimitsPublish("A", "l1", "L1", ld, 500, 0, 180000);
		Check(PropGuardShared.LimitsDisagree("A", ld) != null, "and counts again once it publishes again");

		cur = "flatten reported inside the call";
		PropGuardShared.ResetForTests(); Clock(T0);
		var q = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		q.DailyLossStop = 1000; q.DrvPosition(MarketPosition.Long, 1); q.Account.Realized = -1500; q.ReportInsideCall = true;
		Tick(q, 1);
		Check(Count(q, "PG_Flat") == 1 && !Logged(q, "sent again"), "the first PG_Flat is not called a second one");
		Check(ReferenceEquals(GetF(q, "pgFlatOrder"), q.Sent.Last()), "and the order reported inside the call is kept");
		for (int i = 0; i < 90; i++) Tick(q, 1);
		Check(Count(q, "PG_Flat") == 1 && !Logged(q, "PG_Flat was sent 60 s ago"), "a reported order raises no \"not reported\" alert");
		q.DrvOrder(q.Sent.Last(), OrderState.Rejected, 0, now);
		for (int i = 0; i < 12; i++) Tick(q, 1);
		Check(Count(q, "PG_Flat") == 2 && Logged(q, "after PG_Flat Rejected: sent again"), "a real resend still says so");

		cur = "flatten rejected inside the call, which returns nothing";
		PropGuardShared.ResetForTests(); Clock(T0);
		var qn = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		qn.DailyLossStop = 1000; qn.DrvPosition(MarketPosition.Long, 1); qn.Account.Realized = -1500; qn.RejectInsideCall = true;
		for (int i = 0; i < 91; i++) Tick(qn, 1);
		Check(Count(qn, "PG_Flat") == 4, "the wait between rejected orders still applies (4 orders in 91 s, not one a second)");

		cur = "hard flat time";
		PropGuardShared.ResetForTests(); Clock(new DateTime(2026, 11, 25, 17, 4, 58));   // 12:04:58 ET
		var h = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		h.DailyLossStop = 0; h.HardFlatTimeEt = 120500;
		Tick(h, 1);
		Check(!Logged(h, "PROPGUARD BLOCK"), "before HardFlatTimeEt 12:05:00 nothing");
		Tick(h, 2);
		Check(Logged(h, "LOG Information TestHost PROPGUARD BLOCK: HardFlatTimeEt") && !h.Lines.Any(l => l.StartsWith("LOG Alert")), "flat at the hard flat time: Information, no Alert pop-up");
		Check(h.Lines.Count(l => l.Contains("PROPGUARD BLOCK: HardFlatTimeEt")) == 1, "once per day");
		for (int i = 0; i < 30; i++) Tick(h, 1);
		Check(h.Lines.Count(l => l.Contains("PROPGUARD BLOCK: HardFlatTimeEt")) == 1 && h.Sent.Count == 0, "still once, no orders when flat");
		Clock(new DateTime(2026, 11, 25, 17, 4, 58));
		var h2 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		h2.DailyLossStop = 0; h2.HardFlatTimeEt = 120500; h2.DrvPosition(MarketPosition.Long, 6); h2.OpenEntrySignals.Add("U_L");
		Tick(h2, 3);
		Check(Count(h2, "PG_Flat") == 1 && Logged(h2, "LOG Warning TestHost PROPGUARD BLOCK: HardFlatTimeEt"), "position open at the hard flat time: flatten sent, Warning");

		cur = "library port (OvernightHold) keeps its own exit rules";
		PropGuardShared.ResetForTests(); Clock(T0);
		var o = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		o.DailyLossStop = 1000; o.DrvPosition(MarketPosition.Long, 1); o.Account.Realized = -1020.19;
		Tick(o, 1);
		Check(Count(o, "PG_Flat") == 1, "PG_Flat sent");
		for (int i = 0; i < 30; i++) Tick(o, 1);
		Check(Count(o, "PG_Flat") == 1, "no duplicate while the host's exit order is live");
	}

	static void Soft()
	{
		cur = "defaults change nothing";
		PropGuardShared.ResetForTests(); Clock(T0);
		var d0 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		Check(d0.SoftStopDollars == 0 && d0.PortfolioLossCap == 0 && d0.HedgeGuard && !d0.SoftStopSparesTraded && d0.DailyLossStop == 1000, "new settings default to off, HedgeGuard on, DailyLossStop as before");
		d0.Account.Realized = -999; Tick(d0, 1);
		Check(Allowed(d0) && d0.Sent.Count == 0, "no soft stop and no cap by default");
		Check(Logged(d0, "PROPGUARD " + PropGuardShared.Version + " active on ACC"), "start-up line names the version and settings");

		cur = "soft stop";
		PropGuardShared.ResetForTests(); Clock(T0);
		var a = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var b = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var c = Make<TestHostB>("OTHER", "MES", "MES DEC26");
		foreach (Strategy s in new Strategy[] { a, b, c }) { SetF(s, "SoftStopDollars", 1000.0); SetF(s, "DailyLossStop", 0.0); }
		a.DrvPosition(MarketPosition.Long, 6); a.OpenEntrySignals.Add("U_L");
		Order rest = new Order { Name = "U_L", OrderAction = OrderAction.Buy, OrderType = OrderType.Limit, Quantity = 6 };
		b.Account.Realized = -990; Tick(b, 1);
		Check(Allowed(b), "above the level: entries allowed");
		a.Account.Realized = -1005; Tick(a, 1);
		Check(!Allowed(a) && Logged(a, "SOFT STOP"), "tripped on the instance that read -1005");
		Check(a.Sent.Count == 0 && a.Cancels.Count == 0, "nothing flattened, no stop or target touched");
		b.Account.Realized = -900; Tick(b, 1);
		Check(!Allowed(b), "the other instance on the account trips from the shared low although it reads -900 itself");
		c.Account.Realized = -10; Tick(c, 1);
		Check(Allowed(c), "another account is not affected");
		a.Account.Realized = 500; Tick(a, 60);
		Check(!Allowed(a), "latched: recovery does not clear it");
		Check(!Logged(a, "PROPGUARD BLOCK"), "the soft stop is not a hard block");
		Clock(new DateTime(2026, 11, 25, 23, 0, 30));   // 18:00:30 ET: next trading day
		a.Account.Realized = 0; b.Account.Realized = 0; Tick(a, 1); Tick(b, 1);
		Check(Allowed(a) && Allowed(b), "cleared at the 18:00 ET session start");

		cur = "soft stop cancels working entries";
		PropGuardShared.ResetForTests(); Clock(T0);
		var u = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(u, "SoftStopDollars", 1000.0); SetF(u, "DailyLossStop", 0.0);
		u.DrvOrder(rest, OrderState.Working, 0, now);
		u.Account.Realized = -1200; Tick(u, 1);
		Check(u.Cancels.Contains(rest) && u.Sent.Count == 0, "working entry limit cancelled, nothing else");

		cur = "stale P&L at the 18:00 ET rollover";
		PropGuardShared.ResetForTests(); Clock(new DateTime(2026, 11, 25, 23, 0, 5));   // 18:00:05 ET
		var s1 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); var s2 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		foreach (Strategy x in new Strategy[] { s1, s2 }) { SetF(x, "DailyLossStop", 0.0); SetF(x, "SoftStopDollars", 1000.0); }
		SetF(s2, "PortfolioLossCap", 1000.0);
		s1.Account.Realized = -1012.48; s2.Account.Realized = -1012.48;            // yesterday's figure, not reset yet
		for (int i = 0; i < 50; i++) { Tick(s1, 1); s2.Time.V = now; s2.DrvTick(); }
		Check(Allowed(s1) && Allowed(s2) && !Logged(s1, "SOFT STOP") && !Logged(s2, "PORTFOLIO LOSS CAP"), "readings in 18:00:00 to 18:00:59 ET trip nothing");
		s1.Account.Realized = 0; s2.Account.Realized = 0;
		Clock(new DateTime(2026, 11, 25, 23, 1, 0)); Tick(s1, 1); s2.Time.V = now; s2.DrvTick();
		Check(Allowed(s1) && Allowed(s2), "after the reset the session runs normally");
		s1.Account.Realized = -1001; Tick(s1, 1); s2.Time.V = now; Clock(now.AddSeconds(1)); s2.Time.V = now; s2.DrvTick();
		Check(!Allowed(s1) && !Allowed(s2), "and a real loss after 18:01 still trips soft stop and cap");

		cur = "SoftStopSparesTraded";
		PropGuardShared.ResetForTests(); Clock(T0);
		var t1 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); var t2 = Make<TestHostB>("ACC", "MES", "MES DEC26");
		foreach (Strategy s in new Strategy[] { t1, t2 }) { SetF(s, "SoftStopDollars", 1000.0); SetF(s, "DailyLossStop", 0.0); SetF(s, "SoftStopSparesTraded", true); }
		Order e = new Order { Name = "T_N", OrderAction = OrderAction.SellShort, Quantity = 1 };
		t1.DrvOrder(e, OrderState.Filled, 1, now);
		t1.Account.Realized = -1100; t2.Account.Realized = -1100; Tick(t1, 1); Tick(t2, 1);
		Check(Allowed(t2), "fill-quiet: a reading 1 to 2 s after a fill on the account does not set the day low, so no soft stop yet");
		Clock(now.AddSeconds(3)); Tick(t1, 1); Tick(t2, 1);                 // past FillQuietMs: the same loss is reported
		Check(Allowed(t1), "an instance with an entry fill this session carries on");
		Check(!Allowed(t2), "an instance that has not traded is blocked");

		cur = "portfolio loss cap";
		PropGuardShared.ResetForTests(); Clock(T0);
		var p1 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); var p2 = Make<TestHostB>("ACC", "MES", "MES DEC26"); var p3 = Make<TestHost>("OTHER", "MNQ", "MNQ DEC26");
		foreach (Strategy s in new Strategy[] { p1, p2, p3 }) SetF(s, "DailyLossStop", 0.0);
		SetF(p1, "PortfolioLossCap", 1500.0);
		p1.Account.Realized = -1400; p2.Account.Realized = -1400; p3.Account.Realized = -1400; Tick(p1, 1); Tick(p2, 1); Tick(p3, 1);
		Check(Allowed(p1) && Allowed(p2), "above the cap");
		p2.Account.Realized = -1501; Tick(p2, 1); Tick(p1, 1); Tick(p3, 1);
		Check(!Allowed(p1) && !Allowed(p2), "one cap on one instance blocks every guarded instance on the account");
		Check(Allowed(p3), "not the other account");
		Check(p1.Sent.Count == 0 && p2.Sent.Count == 0 && !Logged(p2, "PROPGUARD BLOCK"), "no flatten");
		Check(Logged(p2, "PORTFOLIO LOSS CAP"), "logged");
	}

	static void HedgeGuard()
	{
		cur = "hedge guard registry";
		PropGuardShared.ResetForTests(); Clock(T0);
		var a = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var b = Make<TestHostB>("ACC", "MES", "MES DEC26");
		var g = Make<TestHost>("ACC", "MGC", "MGC FEB27");
		var x = Make<TestHostB>("OTHER", "MES", "MES DEC26");
		foreach (Strategy s in new Strategy[] { a, b, g, x }) SetF(s, "DailyLossStop", 0.0);
		Check(Hedge(a, 1, false), "first entry (long MNQ) wins");
		Check(!Hedge(b, -1, false) && Logged(b, "hedge guard: short entry opposite to TestHost long"), "short MES on the same account is skipped and logged");
		Check(Hedge(b, 1, false), "same side is fine");
		Check(Hedge(g, -1, true), "metals are another family");
		Check(Hedge(x, -1, false), "another account is another scope");
		a.DrvPosition(MarketPosition.Long, 1); Tick(a, 1);
		b.DrvPosition(MarketPosition.Flat, 0);
		PropGuardShared.HedgeUnreserve((string)GetF(b, "pgId"));
		Check(!Hedge(b, -1, false), "still skipped while the long is open");
		a.DrvPosition(MarketPosition.Flat, 0); Tick(a, 1);
		Check(Hedge(b, -1, false), "allowed once the long is flat");
		PropGuardShared.HedgeUnreserve((string)GetF(b, "pgId"));
		a.DrvPosition(MarketPosition.Long, 1); Tick(a, 1);
		SetF(b, "HedgeGuard", false);
		Check(Hedge(b, -1, false), "HedgeGuard off on an instance: not checked");
		SetF(b, "HedgeGuard", true);
		a.State = State.Terminated; Call(a, "OnStateChange");
		Check(Hedge(b, -1, false), "a terminated instance leaves the registry");
		a.State = State.Historical;
		Check(Hedge(a, 1, false) && PropGuardShared.HedgeOpposite("ACC", "IDX", "none", 1, DateTime.UtcNow) != null && PropGuardShared.HedgeOpposite("ACC", "IDX", "none", -1, DateTime.UtcNow) == null, "historical bars are never guarded and reserve nothing (the registry holds only b's short)");

		cur = "hedge guard account positions";
		PropGuardShared.ResetForTests(); Clock(T0);
		var r = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(r, "DailyLossStop", 0.0);
		var orb = new Position { MarketPosition = MarketPosition.Short, Quantity = 2 }; orb.Instrument.MasterInstrument.Name = "MNQ"; orb.Instrument.FullName = "MNQ DEC26";
		r.Account.Positions.Add(orb);
		Check(!Hedge(r, 1, false) && Logged(r, "account position MNQ DEC26 short 2"), "a position of a strategy outside the registry (another strategy, manual) blocks the opposite entry");
		Check(PropGuardShared.HedgeOpposite("ACC", "IDX", "none", -1, DateTime.UtcNow) == null, "and the refused reservation is dropped");
		Check(Hedge(r, -1, false), "same side as the account position is fine");
		PropGuardShared.HedgeUnreserve((string)GetF(r, "pgId"));
		orb.MarketPosition = MarketPosition.Long; orb.Quantity = 3; r.DrvPosition(MarketPosition.Long, 3);
		Check(Hedge(r, -1, false), "the instance's own share of the account position is netted out");
		PropGuardShared.HedgeUnreserve((string)GetF(r, "pgId"));
		var gc = new Position { MarketPosition = MarketPosition.Short, Quantity = 1 }; gc.Instrument.MasterInstrument.Name = "MGC"; gc.Instrument.FullName = "MGC FEB27";
		r.Account.Positions.Clear(); r.Account.Positions.Add(gc); r.DrvPosition(MarketPosition.Flat, 0);
		Check(Hedge(r, 1, false), "a metals position does not block an index entry");

		cur = "hedge guard resting entries";
		PropGuardShared.ResetForTests(); Clock(T0);
		var u = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var s2 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(u, "DailyLossStop", 0.0); SetF(s2, "DailyLossStop", 0.0);
		Check(Hedge(u, 1, true), "resting long limit allowed when nothing is open");
		Order rest = new Order { Name = "U_L", OrderAction = OrderAction.Buy, OrderType = OrderType.Limit, Quantity = 6 };
		u.DrvOrder(rest, OrderState.Working, 0, now);
		Check(Hedge(s2, -1, false), "a resting, unfilled order does not block the other side (only positions do)");
		s2.DrvPosition(MarketPosition.Short, 1); Tick(s2, 1);
		Tick(u, 1);
		Check(u.Cancels.Contains(rest) && Logged(u, "PROPGUARD HEDGE GUARD: working long entry cancelled"), "the resting long is cancelled once the short is open");
		Check(!Hedge(u, 1, true), "and a new resting long is refused");

		cur = "hedge breach alert";
		PropGuardShared.ResetForTests(); Clock(T0);
		var bu = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var bs = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(bu, "DailyLossStop", 0.0); SetF(bs, "DailyLossStop", 0.0);
		Order lim = new Order { Name = "U_L", OrderAction = OrderAction.Buy, OrderType = OrderType.Limit, Quantity = 6 };
		bu.DrvOrder(lim, OrderState.Working, 0, now);
		bs.DrvPosition(MarketPosition.Short, 1); Tick(bs, 1);          // the short opens ...
		bu.DrvOrder(lim, OrderState.Filled, 6, now); bu.DrvPosition(MarketPosition.Long, 6);   // ... and the resting long fills before its cancel
		Tick(bu, 0.2);
		Check(!Logged(bu, "PROPGUARD HEDGE BREACH"), "not judged in the same instant as the fill");
		Tick(bu, 1); Tick(bu, 1);
		Check(bu.Lines.Count(l => l.StartsWith("LOG Alert TestHost PROPGUARD HEDGE BREACH: this instance is long 6 while TestHost short")) == 1, "one Alert names both sides");
		Check(bu.Sent.Count == 0, "nothing is flattened automatically");
		PropGuardShared.ResetForTests(); Clock(T0);
		var ok1 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); SetF(ok1, "DailyLossStop", 0.0);
		Order en = new Order { Name = "T_N", OrderAction = OrderAction.Buy, Quantity = 1 };
		ok1.DrvOrder(en, OrderState.Filled, 1, now); ok1.DrvPosition(MarketPosition.Long, 1);
		var own = new Position { MarketPosition = MarketPosition.Long, Quantity = 1 }; own.Instrument.MasterInstrument.Name = "MNQ"; own.Instrument.FullName = "MNQ DEC26";
		ok1.Account.Positions.Add(own);
		Tick(ok1, 1); Tick(ok1, 1); Tick(ok1, 1);
		Check(!Logged(ok1, "PROPGUARD HEDGE BREACH"), "an ordinary entry fill raises no alert");
		// an opposite position that appears long after the entry (a manual trade)
		for (int i = 0; i < 8; i++) Tick(ok1, 1);
		var man = new Position { MarketPosition = MarketPosition.Short, Quantity = 1 }; man.Instrument.MasterInstrument.Name = "MES"; man.Instrument.FullName = "MES DEC26";
		ok1.Account.Positions.Add(man);
		Tick(ok1, 0.2);
		Check(!Logged(ok1, "PROPGUARD HEDGE BREACH"), "a manual opposite trade: not judged on its first sighting");
		for (int i = 0; i < 10; i++) Tick(ok1, 1);
		Check(ok1.Lines.Count(l => l.StartsWith("LOG Alert TestHost PROPGUARD HEDGE BREACH: this instance is long 1 while account position MES DEC26 short 1")) == 1, "one Alert for the manual trade, not repeated");
		Check(ok1.Sent.Count == 0, "and nothing is flattened");
		ok1.Account.Positions.Remove(man); Tick(ok1, 1); Tick(ok1, 1);
		ok1.Account.Positions.Add(man); Tick(ok1, 1); Tick(ok1, 1); Tick(ok1, 1);
		Check(ok1.Lines.Count(l => l.StartsWith("LOG Alert TestHost PROPGUARD HEDGE BREACH")) == 2, "a new breach after the first one ended alerts again");

	}

	static void Drill()
	{
		cur = "drill strategy";
		PropGuardShared.ResetForTests(); Clock(T0);
		var a = Make<PropGuardDrill>("Sim101", "MNQ", "MNQ DEC26");
		var b = Make<PropGuardDrill>("Sim101", "MES", "MES DEC26"); b.DrillSide = -1;
		var w = Make<PropGuardDrill>("LIVE12345", "MNQ", "MNQ DEC26"); w.DrillAccount = "LIVE12345";
		var w2 = Make<PropGuardDrill>("Sim102", "MNQ", "MNQ DEC26");
		var w3 = Make<PropGuardDrill>("PROP50K123", "MNQ", "MNQ DEC26"); w3.DrillAccount = "PROP50K123";
		var w4 = Make<PropGuardDrill>("Sim101", "MNQ", "MNQ DEC26"); w4.DrillSide = 0;
		w3.DrvBar(now); w4.DrvBar(now);
		Check(w3.Sent.Count == 0 && Logged(w3, "PROPGUARD DRILL refused"), "an account that does not look like a sim account is refused even when typed into DrillAccount");
		Check(w4.Sent.Count == 0 && Logged(w4, "PROPGUARD DRILL refused"), "DrillSide 0 is refused");
		a.DrvBar(now); 
		Check(Count(a, "DRILL_L") == 1 && a.Sent[0].Quantity == 1 && a.Sent[0].OrderAction == OrderAction.Buy, "A enters long 1");
		w.DrvBar(now); w2.DrvBar(now);
		Check(w.Sent.Count == 0 && w2.Sent.Count == 0 && Logged(w, "PROPGUARD DRILL refused"), "no order on the live account or on an account other than DrillAccount");
		a.DrvOrder(a.Sent[0], OrderState.Filled, 1, now); a.DrvPosition(MarketPosition.Long, 1); a.OpenEntrySignals.Add("DRILL_L");
		Call(a, "OnExecutionUpdate", new Execution { Order = a.Sent[0] }, "x", 26000.0, 1, MarketPosition.Long, "id", now);
		Tick(a, 1);
		b.DrvBar(now);
		Check(b.Sent.Count == 0 && Logged(b, "hedge guard: short entry opposite to PropGuardDrill long"), "B's short is skipped while A is long");
		Clock(now.AddSeconds(60)); a.DrvBar(now);
		Check(Count(a, "PG_Flat") == 0, "no flatten before FlattenAfterSeconds");
		Clock(now.AddSeconds(60)); a.DrvBar(now);
		Check(Count(a, "PG_Flat") == 1 && a.Sent.Last().OrderAction == OrderAction.Sell && Logged(a, "PROPGUARD BLOCK: DrillFlatten"), "forced protection flatten sends PG_Flat");
		a.DrvOrder(a.Sent.Last(), OrderState.Filled, 1, now); a.DrvPosition(MarketPosition.Flat, 0); Tick(a, 1);
		Clock(now.AddSeconds(60)); a.DrvBar(now);
		Check(a.Sent.Count == 2, "A never enters twice");
		b.DrvBar(now);
		Check(Count(b, "DRILL_S") == 1, "B enters once A is flat");
	}

	static void ScreenOnly()
	{
		cur = "no settings file";
		PropGuardShared.ResetForTests(); Clock(T0); SettingsTests.UseNoFile();
		var s = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); s.UseSettingsFile = false;
		Tick(s, 1);
		Check(Allowed(s) && !Logged(s, "PROPGUARD SETTINGS"), "UseSettingsFile off: entries allowed with no file, and the file is never read");
		var f = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		Tick(f, 1);
		Check(!Allowed(f) && Logged(f, "PROPGUARD SETTINGS STAND ASIDE"), "UseSettingsFile on: a missing file means no new entries");

		cur = "screen max contracts";
		PropGuardShared.ResetForTests(); Clock(T0);
		var m = Make<TestHost>("ACC", "NQ", "NQ DEC26"); m.UseSettingsFile = false; m.MaxMinis = 2; m.BaseQuantity = 3;
		Tick(m, 1);
		Check(!Allowed(m) && Logged(m, "max contracts: this entry of 3"), "an entry of 3 minis is refused with MaxMinis 2");
		m.BaseQuantity = 2; Tick(m, 6);
		Check(Allowed(m), "an entry of 2 minis fits MaxMinis 2");
		var u = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); u.UseSettingsFile = false; u.MaxMicros = 25; u.BaseQuantity = 6;
		Tick(u, 1);
		Check(!Allowed(u) && Logged(u, "max contracts"), "6 micros on top of 2 reserved minis exceed MaxMicros 25 (micro-equivalents)");

		cur = "account guard";
		PropGuardShared.ResetForTests(); Clock(T0);
		var x = Make<TestHost>("PROP50K123", "MNQ", "MNQ DEC26"); x.UseSettingsFile = false; x.AllowedAccounts = "Sim101, Playback101";
		Tick(x, 1);
		Check(!Allowed(x) && Logged(x, "is not in AllowedAccounts") && Logged(x, "LOG Alert TestHost PROPGUARD 1.0.0 active on PROP50K123"), "an account that is not listed gets no entries and one start-up Alert");
		x.AllowedAccounts = "Sim101, prop50k123";
		Check(Allowed(x), "listed (case-insensitive): entries allowed");
		SettingsTests.RestorePermissive();
	}

	static void Round2()
	{
		cur = "latch keyed by session day (N2)";
		PropGuardShared.ResetForTests();
		DateTime d = new DateTime(2026, 11, 25); string by; double pnl;
		PropGuardShared.HardLatch("ACC", d, "i1", "A", -1001);
		PropGuardShared.HardLatch("ACC", d.AddDays(1), "i2", "B", -1002);   // an instance on a later session day latches too
		Check(PropGuardShared.HardLatched("ACC", d, "i3", out by, out pnl) && pnl == -1001 && by == "A", "a later day's latch does not erase the earlier day's");
		Check(PropGuardShared.HardLatched("ACC", d.AddDays(1), "i3", out by, out pnl) && pnl == -1002, "the later day's latch holds too");

		cur = "one tracked entry per order after the realtime swap (N3)";
		PropGuardShared.ResetForTests(); Clock(T0);
		var u = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		u.DailyLossStop = 1000;
		u.State = State.Historical;
		Order h = new Order { Name = "U_L", OrderAction = OrderAction.Buy, OrderType = OrderType.Limit, Quantity = 1 };
		u.DrvOrder(h, OrderState.Working, 0, now);
		Order rt = new Order { Name = "U_L", OrderAction = OrderAction.Buy, OrderType = OrderType.Limit, Quantity = 1 };
		u.State = State.Realtime;
		u.DrvOrder(rt, OrderState.Working, 0, now);                  // the realtime object is reported before the first realtime check
		u.RealtimeMap[h] = rt;
		u.Account.Realized = -1000.82;
		Tick(u, 1);
		Check(u.Cancels.Count(o => o == rt) == 1 && !u.Cancels.Contains(h), "one cancel request for the realtime order, none for the historical object");
		Tick(u, 1);                                                   // round 3 SF-C: still Working at the next check: asked again
		Check(u.Cancels.Count(o => o == rt) == 2, "a still-working entry is cancel-requested again at the next check (2 requests in 2 checks)");
	}


	// Silent skips: a bar refused as stale and ticks 600 s late (a Delayed market-data subscription) must each raise ONE Alert per session day and
	// change no order.
	static void SimThree()
	{
		cur = "stale decision bar";
		PropGuardShared.ResetForTests(); Clock(T0);
		var s = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(s, "StaleDataSeconds", 60);
		s.Time.V = now.AddSeconds(-600);
		bool ok1 = (bool)Call(s, "PgEntriesAllowed", now.AddHours(-5));
		bool ok2 = (bool)Call(s, "PgEntriesAllowed", now.AddHours(-5));
		Check(!ok1 && !ok2, "a 600 s old bar is still refused (gate unchanged)");
		Check(s.Lines.Count(l => l.StartsWith("LOG Alert TestHost PROPGUARD STALE BAR") && l.Contains("ended 600 s ago") && l.Contains("quiet market")) == 1, "one Alert names the 600 s age; no late ticks seen, so the quiet-market wording");
		s.Time.V = now;
		Check(Allowed(s), "a fresh bar is allowed");

		cur = "late ticks (Delayed subscription)";
		PropGuardShared.ResetForTests(); Clock(T0);
		var o = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(o, "StaleDataSeconds", 60);
		for (int i = 0; i < 5; i++) { Clock(now.AddSeconds(1.1)); o.DrvTickAt(now.AddSeconds(-600)); }
		Check(o.Lines.Count(l => l.StartsWith("LOG Alert TestHost PROPGUARD DATA LAG") && l.Contains("ticks arrive 600 s")) == 1, "one Alert for ticks 600 s late");
		PropGuardShared.ResetForTests(); Clock(T0);
		var o2 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(o2, "StaleDataSeconds", 60);
		for (int i = 0; i < 5; i++) { Clock(now.AddSeconds(1.1)); o2.DrvTickAt(now.AddSeconds(-0.1)); }
		Check(!o2.Lines.Any(l => l.Contains("PROPGUARD DATA LAG")) && o2.Sent.Count == 0, "real-time ticks: no Alert, no order");

		cur = "review SF1 own 30 s threshold, not StaleDataSeconds";
		PropGuardShared.ResetForTests(); Clock(T0);
		var th = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		SetF(th, "StaleDataSeconds", 900);
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); th.DrvTickAt(now.AddSeconds(-25)); }
		Check(!th.Lines.Any(l => l.Contains("PROPGUARD DATA LAG")), "ticks 25 s late: nothing");
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); th.DrvTickAt(now.AddSeconds(-600)); }
		Check(th.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("ticks arrive 600 s") && l.Contains("more than 30 s")) == 1, "ticks 600 s late with StaleDataSeconds 900: one Alert (the 11-22 case)");

		cur = "review SF2 and SF3: quiet market vs feed lag, a refusal after a tick-lag Alert";
		PropGuardShared.ResetForTests(); Clock(T0);
		var qm = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); SetF(qm, "StaleDataSeconds", 120);
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); qm.DrvTickAt(now.AddSeconds(-0.2)); }
		qm.Time.V = now.AddSeconds(-540);
		Check(!(bool)Call(qm, "PgEntriesAllowed", now.AddHours(-5)) && qm.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD STALE BAR") && l.Contains("ended 540 s ago") && l.Contains("quiet market")) == 1
			&& !qm.Lines.Any(l => l.Contains("Delayed?")), "timely ticks, 540 s old bar: refused, Alert says quiet market, not the feed");
		PropGuardShared.ResetForTests(); Clock(T0);
		var fl = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); SetF(fl, "StaleDataSeconds", 120);
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); fl.DrvTickAt(now.AddSeconds(-90)); }
		fl.Time.V = now.AddSeconds(-150);
		Check(!(bool)Call(fl, "PgEntriesAllowed", now.AddHours(-5)), "late ticks, 150 s old bar: refused");
		Check(fl.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD DATA LAG")) == 1 && fl.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD STALE BAR") && l.Contains("feed lag")) == 1,
			"the tick-lag Alert and then the refusal's own Alert (feed-lag wording): 1 + 1");

		cur = "review: tick stamp safety (default, future, whole hours), Transition, Print throttle, secondary series, 18:00";
		PropGuardShared.ResetForTests(); Clock(T0);
		var d0 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); d0.DrvTickAt(DateTime.MinValue); }
		Check(!d0.Lines.Any(l => l.Contains("PROPGUARD DATA LAG")), "default (MinValue) stamp: nothing");
		var fu = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		Clock(now.AddSeconds(1.1)); fu.DrvTickAt(now.AddSeconds(300));
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); fu.DrvTickAt(now.AddSeconds(-600)); }
		Check(fu.Lines.Count(l => l.StartsWith("LOG Information") && l.Contains("PROPGUARD DATA LAG check off")) == 1 && !fu.Lines.Any(l => (l.StartsWith("LOG Alert") || l.StartsWith("LOG Warning")) && l.Contains("PROPGUARD DATA LAG")), "a stamp 300 s in the future: check off with one Information line, no Alert after");
		var hr = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); hr.DrvTickAt(now.AddSeconds(-3603)); }
		Check(hr.Lines.Count(l => l.StartsWith("LOG Information") && l.Contains("PROPGUARD DATA LAG check off") && l.Contains("about 1 h")) == 1 && !hr.Lines.Any(l => l.StartsWith("LOG Alert")), "stamps 1 h off (exchange-local time): check off, no daily false Alert");
		var tr = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); tr.State = State.Transition;
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); tr.DrvTickAt(now.AddSeconds(-600)); }
		Check(!tr.Lines.Any(l => l.Contains("PROPGUARD DATA LAG")), "Transition state: nothing");
		PropGuardShared.ResetForTests(); Clock(T0);
		var pt = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 120; i++) { Clock(now.AddSeconds(1.1)); pt.DrvTickAt(now.AddSeconds(-600)); }
		int prints = pt.Lines.Count(l => l.StartsWith("PRINT") && l.Contains("PROPGUARD DATA LAG"));
		Check(prints >= 2 && prints <= 3, "132 s of late ticks: " + prints + " Output lines (at most one a minute), not 120");
		PropGuardShared.ResetForTests(); Clock(T0);
		var sec = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		sec.BarsArray[1].Instrument = new Instrument { FullName = "NQ DEC26" }; sec.BarsArray[1].Instrument.MasterInstrument.Name = "NQ";
		sec.BarsInProgress = 1;
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1.1)); sec.DrvTickAt(now.AddSeconds(-600)); }
		sec.BarsInProgress = 0;
		Check(sec.Lines.Any(l => l.StartsWith("LOG Alert") && l.Contains("on NQ DEC26: ticks arrive")) && !sec.Lines.Any(l => l.Contains("on MNQ DEC26: ticks")), "a late tick of the NQ signal series is labelled NQ DEC26");
		PropGuardShared.ResetForTests(); Clock(new DateTime(2026, 11, 25, 22, 59, 50));   // 17:59:50 ET
		var b18 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 20; i++) { Clock(now.AddSeconds(1.1)); b18.DrvTickAt(now.AddSeconds(-600)); }
		Check(b18.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("ticks arrive")) == 2, "lag across 18:00 ET: one Alert per session day, so 2 (by design)");
		PropGuardShared.ResetForTests(); Clock(T0);
		var rp = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 4; i++) { Clock(now.AddMinutes(5)); Call(rp, "PgHistoryShort", now.AddHours(-5), "test need"); }
		Check(rp.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD HISTORY SHORT")) == 1 && rp.Lines.Count(l => l.StartsWith("PRINT") && l.Contains("PROPGUARD HISTORY SHORT")) == 4, "four skips in one day from one host: 1 Alert, 4 Output lines");
		rp.State = State.Historical; Call(rp, "PgHistoryShort", now.AddHours(-5), "test need");
		Check(rp.Lines.Count(l => l.Contains("PROPGUARD HISTORY SHORT")) == 5, "historical: nothing");

		cur = "late ticks seen by 14 instances (no Alert storm)";
		PropGuardShared.ResetForTests(); Clock(T0);
		var many = new List<TestHost>();
		for (int i = 0; i < 14; i++) { var x = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); SetF(x, "StaleDataSeconds", 60); many.Add(x); }
		var other = Make<TestHost>("ACC", "MGC", "MGC FEB27"); SetF(other, "StaleDataSeconds", 60);
		for (int k = 0; k < 30; k++) { Clock(now.AddSeconds(1.1)); foreach (var x in many) x.DrvTickAt(now.AddSeconds(-600)); other.DrvTickAt(now.AddSeconds(-600)); }
		int alerts = many.Sum(x => x.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD DATA LAG")));
		int warns = many.Sum(x => x.Lines.Count(l => l.StartsWith("LOG Warning") && l.Contains("PROPGUARD DATA LAG")));
		Check(alerts == 1 && warns == 13, "14 instances on MNQ DEC26 over 30 s: 1 Alert pop-up and 13 Warning log lines (got " + alerts + " and " + warns + ")");
		Check(other.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD DATA LAG") && l.Contains("MGC FEB27")) == 1, "another instrument raises its own one Alert");
		Check(many.All(x => x.Sent.Count == 0) && other.Sent.Count == 0, "no order from any instance");
		Clock(now.AddDays(1));
		foreach (var x in many) x.DrvTickAt(now.AddSeconds(-600));
		Check(many.Sum(x => x.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD DATA LAG"))) == 2, "the next session day: one more Alert, not 14");
	}


	// Settings file: exact max_minis arithmetic, roll Alert, family add.
	static void SettingsBlock()
	{
		cur = "settings max_minis 10 (9 minis held)";
		PropGuardShared.ResetForTests(); Clock(T0);
		SettingsTests.UseFile(SettingsTests.Permissive(1).Replace("max_minis = 0", "max_minis = 10"));
		var r = Make<TestHost>("ACC", "NQ", "NQ DEC26");   // a mini: BaseQuantity 1 x SizeMultiplier
		var held = new Position { MarketPosition = MarketPosition.Long, Quantity = 9 }; held.Instrument.MasterInstrument.Name = "ES"; held.Instrument.FullName = "ES DEC26";
		r.Account.Positions.Add(held);
		SetF(r, "SizeMultiplier", 1); Call(r, "PgHardChecks", now.AddHours(-5));
		Check(Allowed(r), "9 minis held + 1 = 10: allowed");
		SetF(r, "SizeMultiplier", 2);
		Check(!Allowed(r) && r.Lines.Any(l => l.Contains("max contracts: this entry of 2 would make the account 11 minis")), "9 minis held + 2 = 11: refused, named");
		SetF(r, "SizeMultiplier", 1);
		var w = new Order { Name = "X", OrderAction = OrderAction.SellShort, Quantity = 1, OrderState = OrderState.Working, Instrument = held.Instrument };
		r.Account.Orders.Add(w);
		Check(!Allowed(r), "a working entry order of another holder counts (9 + 1 working + 1 = 11)");

		cur = "settings roll due Alert";
		PropGuardShared.ResetForTests(); Clock(T0);   // T0 = 2026-11-25 10:46:30 ET, trading day 2026-11-25
		SettingsTests.UseFile(SettingsTests.Permissive(1, "roll_alert_days = 5\nroll_date MNQ = 2026-11-30\nroll_date MGC = 2027-01-30\n"));
		var a = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); var b = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		for (int i = 0; i < 3; i++) { Clock(now.AddSeconds(1)); a.DrvTick(); b.DrvTick(); }
		int al = a.Lines.Count(l => l.StartsWith("LOG Alert") && l.Contains("PROPGUARD ROLL DUE: MNQ roll date 2026-11-30") && l.Contains("in 5 days"));
		int bl = b.Lines.Count(l => l.StartsWith("LOG Information") && l.Contains("PROPGUARD ROLL DUE: MNQ"));
		Check(al == 1 && bl == 1, "5 days before the roll date (roll_alert_days 5): one Alert pop-up, the second instance logs Information (" + al + ", " + bl + ")");
		Check(Allowed(a) && a.Sent.Count == 0, "information only: entries still allowed, no order");
		Check(!a.Lines.Any(l => l.Contains("ROLL DUE: MGC")), "no line for a root this instance does not trade");

		cur = "settings hedge_family_add";
		PropGuardShared.ResetForTests(); Clock(T0);
		SettingsTests.UseFile(SettingsTests.Permissive(1, "", "hedge_family_add IDX = RTY\n"));
		var h = Make<TestHost>("ACC", "MNQ", "MNQ DEC26");
		var rty = new Position { MarketPosition = MarketPosition.Short, Quantity = 1 }; rty.Instrument.MasterInstrument.Name = "RTY"; rty.Instrument.FullName = "RTY DEC26";
		h.Account.Positions.Add(rty);
		Call(h, "PgHardChecks", now.AddHours(-5));
		Check(!Hedge(h, 1, false), "RTY added to IDX by the file: a long MNQ entry opposite to a short RTY is refused");
		SettingsTests.RestorePermissive();
		var h2 = Make<TestHost>("ACC", "MNQ", "MNQ DEC26"); h2.Account.Positions.Add(rty);
		Call(h2, "PgHardChecks", now.AddHours(-5));
		Check(Hedge(h2, 1, false), "without the line RTY is its own family (code default)");
		SettingsTests.RestorePermissive();
	}
	// Max contracts reservation, PropGuardShared alone: real threads, and the end rules.
	static void ContractsRace()
	{
		cur = "contracts reservation, 8 threads at the limit";
		int rounds = 300, bad = 0;
		var t0 = new DateTime(2026, 11, 25, 15, 46, 30);
		for (int n = 0; n < rounds; n++)
		{
			PropGuardShared.ResetForTests();
			int admitted = 0;
			var go = new System.Threading.ManualResetEventSlim(false);
			var th = new List<System.Threading.Thread>();
			for (int i = 0; i < 8; i++)
			{
				string id = "I" + i;
				var x = new System.Threading.Thread(() => { go.Wait(); int a, b, c; if (PropGuardShared.ContractsTryReserve("ACC", id, 9, 0, new HashSet<object>(), 1, false, 10, 0, t0, out a, out b, out c) == null) System.Threading.Interlocked.Increment(ref admitted); });
				x.Start(); th.Add(x);
			}
			go.Set(); foreach (var x in th) x.Join();
			if (admitted != 1) bad++;
		}
		Check(bad == 0, "9 minis held, max_minis 10, 8 one-lot entries at once: exactly 1 admitted in each of " + rounds + " rounds (bad " + bad + ")");
		Check(PropGuardShared.ContractsReserved("ACC", t0) == 1 && PropGuardShared.ContractsReserved("OTHER", t0) == 0, "one contract reserved, on that account only");

		cur = "contracts reservation end rules";
		int m, u, rs; object ord = new object();
		Func<DateTime, bool> fits = at => PropGuardShared.ContractsTryReserve("ACC", "B", 9, 0, new HashSet<object>(), 1, false, 10, 0, at, out m, out u, out rs) == null;
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		Check(!fits(t0.AddMilliseconds(4999)) && rs == 1, "unlinked: still counted at 4.999 s");
		Check(fits(t0.AddMilliseconds(5000)), "unlinked: ends at 5 s (no order was sent)");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", ord, false, false, t0.AddSeconds(4));
		Check(!fits(t0.AddSeconds(6)), "linked at 4 s, order working, not in the snapshot: counted past the unlinked limit");
		Check(PropGuardShared.ContractsTryReserve("ACC", "B", 9, 0, new HashSet<object> { ord }, 1, false, 10, 0, t0.AddSeconds(6), out m, out u, out rs) == null && rs == 0 && m == 10,
			"the snapshot counts the order: its reservation is not counted again (9 incl. the order + 1 = 10, admitted, reserved 0)");
		Check(fits(t0.AddSeconds(9)), "linked and working: ends 5 s after the link");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", ord, false, false, t0);   // Submitted: links
		PropGuardShared.ContractsOnOrder("A", ord, true, false, t0.AddSeconds(1));
		Check(!fits(t0.AddMilliseconds(3999)), "filled at 1 s: counted until 3 s after the fill");
		Check(fits(t0.AddMilliseconds(4000)), "filled: ends 3 s after the fill");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", ord, false, false, t0);
		PropGuardShared.ContractsOnOrder("A", ord, false, true, t0.AddSeconds(1));
		Check(fits(t0.AddSeconds(1)), "rejected or cancelled after its first report: ends at once");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", new object(), false, false, t0);   // links
		PropGuardShared.ContractsOnOrder("A", ord, false, true, t0);              // another order of A: no reservation of its own, nothing ends
		Check(!fits(t0.AddSeconds(1)), "a second order of the same instance does not end the first one's reservation");
		PropGuardShared.ContractsRemove("A");
		Check(fits(t0.AddSeconds(1)), "instance terminated: its reservations end");
		cur = "contracts reservation, review of #48 (D2, N2)";
		PropGuardShared.ResetForTests();
		object old = new object(), neu = new object();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", old, false, true, t0);            // a late Cancelled of an earlier entry, before the new one's first report
		PropGuardShared.ContractsOnOrder("A", old, true, false, t0);            // and a late Filled of another earlier one: no linked reservation to mark
		Check(!fits(t0.AddSeconds(1)), "D2: a terminal report of an earlier order neither takes nor ends the new reservation");
		PropGuardShared.ContractsOnOrder("A", neu, false, false, t0.AddSeconds(2));
		PropGuardShared.ContractsOnOrder("A", neu, false, true, t0.AddSeconds(2));
		Check(fits(t0.AddSeconds(2)), "D2: the new order's own first live report links it, its cancel ends it");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", neu, false, false, t0);
		PropGuardShared.ContractsOnOrder("A", neu, true, false, t0.AddSeconds(1));   // the block passes filled for a cancel after a part fill
		Check(!fits(t0.AddMilliseconds(3999)) && fits(t0.AddMilliseconds(4000)), "N2: cancelled after a part fill: counted until 3 s after it, then ends");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		PropGuardShared.ContractsOnOrder("A", old, false, false, t0);           // OCO leg 1 links
		PropGuardShared.ContractsOnOrder("A", neu, true, false, t0.AddSeconds(1));  // leg 2 (no reservation of its own) fills
		PropGuardShared.ContractsOnOrder("A", old, false, true, t0.AddSeconds(1));  // leg 1 cancelled by the OCO
		Check(!fits(t0.AddMilliseconds(3999)) && fits(t0.AddMilliseconds(4000)), "N2: the other OCO leg fills, the linked leg is cancelled: counted until 3 s after the fill");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsOnOrder("A", neu, false, false, t0); PropGuardShared.ContractsRemove("A");
		Check(PropGuardShared.ContractsReserved("ACC", t0) == 0, "no reservation anywhere: order and terminate calls change nothing");

		cur = "contracts reservation, micros";
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 0, 95, null, 5, true, 0, 100, t0, out m, out u, out rs);
		Check(PropGuardShared.ContractsTryReserve("ACC", "B", 0, 95, null, 1, true, 0, 100, t0, out m, out u, out rs) == "max_micros 100" && u == 101,
			"micros: 95 held + 5 reserved + 1 = 101 > max_micros 100");
		Check(PropGuardShared.ContractsTryReserve("ACC", "B", 0, 0, null, 1, false, 10, 0, t0, out m, out u, out rs) == null && m == 1 && u == 5,
			"a mini entry counts the 5 reserved micros as micro-equivalents (10 + 5 = 15 <= 100)");
		Check(PropGuardShared.ContractsTryReserve("ACC", "C", 0, 0, null, 0, false, 10, 0, t0, out m, out u, out rs) == null && PropGuardShared.ContractsReserved("ACC", t0) == 6, "an entry of 0 reserves nothing");
		PropGuardShared.ResetForTests();
		PropGuardShared.ContractsTryReserve("ACC", "A", 9, 0, null, 1, false, 10, 0, t0, out m, out u, out rs);
		Check(fits(t0.AddSeconds(-2)), "NinjaTrader clock stepped back more than 1 s: reservations taken later end");
	}

	public static int Main()
	{
		try { TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
		catch (Exception ex) { Console.WriteLine("SETUP: time zone 'Eastern Standard Time' not available here: " + ex.Message); return 2; }
		SettingsTests.UsePermissive();   // the block tests run with a settings file that changes nothing
		Shared(); Flatten(); Soft(); HedgeGuard(); Drill(); ScreenOnly(); Round2(); SimThree(); SettingsBlock(); ContractsRace();
		Console.WriteLine((fails == 0 ? "PASS " : "FAIL ") + (checks - fails) + "/" + checks + " checks");
		int set = SettingsTests.Run();  // settings file reader (SettingsTests.cs)
		return fails == 0 && set == 0 ? 0 : 1;
	}
}
