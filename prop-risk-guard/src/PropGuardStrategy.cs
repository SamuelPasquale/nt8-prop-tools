// =====================================================================================================================
// PropGuardStrategy.cs - a base class that gives any NinjaTrader 8 strategy an account-level safety layer for prop accounts.
// Part of nt8-prop-tools / prop-risk-guard. MIT License. Not trading advice; no warranty. Test on a simulation account first.
// Copy to Documents\NinjaTrader 8\bin\Custom\Strategies together with PropGuardShared.cs, then derive your strategy from
// PropGuardStrategy instead of Strategy (see samples/GuardedSmaCross.cs).
//
// What every derived strategy gets (settings group "Prop Guard"):
//   - DailyLossStop: account-wide hard stop on realized + unrealized P&L. The first instance that reads the account at or below
//     the limit latches it; every guarded instance on that account cancels its entries, flattens (retrying until flat) and
//     takes no entries until the next session start. A reading taken within 3 s of a fill is held, not latched, because
//     NinjaTrader can count a just-closed position twice for a moment.
//   - HedgeGuard: an entry opposite to an open position in the same product family (NQ/MNQ/ES/MES, GC/MGC) on the account is
//     skipped; a resting entry that becomes opposite is cancelled. First entry wins.
//   - MaxMinis / MaxMicros: account-wide cap on open plus working contracts, with race-free reservations.
//   - HardFlatTimeEt (this instance) and FirmFlatTimeEt (account-wide, earliest wins): flat and no entries until the next session.
//   - SoftStopDollars and PortfolioLossCap: no new entries below an account day P&L; open trades run to their own exits.
//   - AllowedAccounts: realtime entries only on the accounts you list.
//   - CalendarGuard: no entries on a CME/NYSE half day or holiday trading day; flat 10 minutes before an early close.
//   - StaleDataSeconds and tick-lag Alerts: an entry on a stale decision bar is refused and says why.
//   - Optional settings file (UseSettingsFile): pause, size by account stage and firm limits in one text file that can only
//     make a strategy more careful than its screen settings.
// The guard never sends an entry order and never adds, removes or moves a stop or target. Its only order is the market exit
// "PG_Flat" on a hard block. It does NOT enforce a trailing or end-of-day drawdown.
//
// What the derived strategy must do:
//   State.Configure:   call PgInit()
//   State.Terminated:  call PgTerminated()
//   OnBarUpdate:       for the primary series, first call PgOnBar(etBarEnd) with etBarEnd = PgToEt(Time[0])
//   before any entry:  if (PgEntriesAllowed(etBarEnd) && PgHedgeOk(side, resting, etBarEnd)) { ...send the entry... }
//                      side +1 long / -1 short; resting = true for a limit or stop entry. PgHedgeOk must be the LAST gate.
//   OnOrderUpdate:     call PgOnOrder(order, PgToEt(time))
//   OnMarketData:      if you override it, call base.OnMarketData(e) first (the once-a-second checks run from there)
//   sizing:            use PgSizeMult() where you would use a contract multiplier, and override PgNextEntryQty() to match
//   own exit orders:   override PgCancelAllWorking() / PgFlattenPosition() only if you submit your own exit orders;
//                      never place or move an exit limit while PgBlockedNow() is true
// tools/gate_check.py verifies that every entry call in a strategy file sits behind both gates.
// =====================================================================================================================
#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
	public abstract class PropGuardStrategy : Strategy
	{
		private TimeZoneInfo pgEt;
		private readonly string pgId = Guid.NewGuid().ToString("N");
		private DateTime pgBlockedDay = DateTime.MinValue, pgLastPnlCheck = DateTime.MinValue, pgLastEt = DateTime.MinValue;
		private bool pgFlattenSent, pgAnnounced, pgAcctErrLogged;
		private bool pgFlatPending;      // set by a block with a position open, cleared only when the position is flat (survives the session boundary)
		private bool pgRtSwapped;        // tracked historical entry orders swapped for their realtime objects
		private string pgLimitsWarned = "";
		private DateTime pgReconcileDay = DateTime.MinValue;   // session day of the PROPGUARD RECONCILE Alert (account does not hold the strategy's position)
		private DateTime pgMismatchSince = DateTime.MinValue;  // first check that saw that mismatch (it must last 5 s: the account can lag a fill)
		private Account pgExecAcct;                             // fill-quiet: account whose ExecutionUpdate this instance listens to
		private DateTime pgHeldFillNoted = DateTime.MinValue;   // fill-quiet: the fill time of the last held reading this instance logged
		private readonly Dictionary<Order, DateTime> pgCancelAsked = new Dictionary<Order, DateTime>();   // order -> check (pgLastEt) of its last cancel request
		private Order pgFlatOrder;                                  // the PG_Flat order as reported in PgOnOrder (null from the send until its first report)
		private bool pgFlatUnseenLogged;
		private DateTime pgFlatSentEt = DateTime.MinValue;       // time of the PG_Flat send, then of its fill / cancel / reject
		private DateTime pgBreachSince = DateTime.MinValue; private bool pgBreachTold;   // hedge breach: first check that saw it, and whether it was alerted
		private int pgFlatRejects;
		private DateTime pgSoftDay = DateTime.MinValue, pgCapDay = DateTime.MinValue, pgEntryFillDay = DateTime.MinValue, pgSkipLogDay = DateTime.MinValue;
		private string pgSkipLogged = "";
		private readonly List<Order> pgEntries = new List<Order>();   // this instance's entry orders (Buy / SellShort) as reported in PgOnOrder, until final
		private const int PgEarlyCloseLeadMinutes = 10;               // CalendarGuard: hard block this many minutes before a listed early close
		// exchange calendar (pairs yyyyMMdd, HHmm ET earliest CME close; 1700 = CME full, NYSE-only day; 0 = closed), from
		// tools/gen_calendar.py (pandas_market_calendars: CME_Equity, CMEGlobex_GC, NYSE). Regenerate once a year; unscheduled closures are not in it.
		private static readonly int[] PgCalRows = {
			20240101, 0, 20240115, 1300, 20240219, 1300, 20240329, 0, 20240527, 1300, 20240619, 1300, 20240703, 1300, 20240704, 1300,
			20240902, 1300, 20241128, 1300, 20241129, 1300, 20241224, 1300, 20241225, 0, 20250101, 0, 20250109, 1700, 20250120, 1300,
			20250217, 1300, 20250418, 0, 20250526, 1300, 20250619, 1300, 20250703, 1300, 20250704, 1300, 20250901, 1300, 20251127, 1300,
			20251128, 1300, 20251224, 1300, 20251225, 0, 20260101, 0, 20260119, 1300, 20260216, 1300, 20260403, 915, 20260525, 1300,
			20260619, 1300, 20260703, 1300, 20260907, 1300, 20261126, 1300, 20261127, 1300, 20261224, 1300, 20261225, 0, 20270101, 0,
			20270118, 1300, 20270215, 1300, 20270326, 0, 20270531, 1300, 20270618, 1300, 20270705, 1300, 20270906, 1300, 20271125, 1300,
			20271126, 1300, 20271224, 0
		};
		private static Dictionary<int, int> pgCal;
		[NinjaScriptProperty, Range(1, 10), Display(Name = "SizeMultiplier (multiplies the strategy's base quantity; with a settings file this is the ceiling)", Order = 100, GroupName = "Prop Guard")]
		public int SizeMultiplier { get; set; } = 1;
		[NinjaScriptProperty, Range(0, 235959), Display(Name = "HardFlatTimeEt (HHmmss, ET)", Order = 101, GroupName = "Prop Guard")]
		public int HardFlatTimeEt { get; set; } = 0;
		[NinjaScriptProperty, Range(0, double.MaxValue), Display(Name = "DailyLossStop ($, account realized+unrealized; HARD: flatten and block every guarded instance of the account until the next session; account-wide: the smallest value set on any guarded instance of the account applies to all; set the firm limit on EVERY instance; 0 = this instance sets none)", Order = 102, GroupName = "Prop Guard")]
		public double DailyLossStop { get; set; } = 0;
		[NinjaScriptProperty, Range(1, 3600), Display(Name = "StaleDataSeconds", Order = 103, GroupName = "Prop Guard")]
		public int StaleDataSeconds { get; set; } = 60;
		[NinjaScriptProperty, Range(0, double.MaxValue), Display(Name = "SoftStopDollars ($, account day P&L; SOFT: no new entries, open trades run; 0 = off)", Order = 106, GroupName = "Prop Guard")]
		public double SoftStopDollars { get; set; } = 0;
		[NinjaScriptProperty, Display(Name = "SoftStopSparesTraded (true = an instance that already had an entry fill this session keeps trading)", Order = 107, GroupName = "Prop Guard")]
		public bool SoftStopSparesTraded { get; set; } = false;
		[NinjaScriptProperty, Display(Name = "HedgeGuard (skip an entry opposite to an open position in the same product family on this account)", Order = 108, GroupName = "Prop Guard")]
		public bool HedgeGuard { get; set; } = true;
		[NinjaScriptProperty, Range(0, double.MaxValue), Display(Name = "PortfolioLossCap ($, account day P&L; blocks new entries of ALL guarded instances on the account; 0 = this instance sets none)", Order = 109, GroupName = "Prop Guard")]
		public double PortfolioLossCap { get; set; } = 0;
		[NinjaScriptProperty, Range(0, 235959), Display(Name = "FirmFlatTimeEt (HHmmss ET; firm rule, account-wide: the earliest value set on any guarded instance of the account applies to all; set it on EVERY instance; 0 = this instance sets none)", Order = 110, GroupName = "Prop Guard")]
		public int FirmFlatTimeEt { get; set; } = 0;
		[NinjaScriptProperty, Display(Name = "AllowedAccounts (comma list; realtime entries only on these accounts, names exactly as NinjaTrader shows them)", Order = 111, GroupName = "Prop Guard")]
		public string AllowedAccounts { get; set; } = "Sim101";
		[NinjaScriptProperty, Display(Name = "UseSettingsFile (read Documents\\NinjaTrader 8\\PropGuard\\propguard_settings.txt in realtime; the file can only tighten the screen values; with it on, a missing or rejected file means no new entries)", Order = 114, GroupName = "Prop Guard")]
		public bool UseSettingsFile { get; set; } = false;
		[NinjaScriptProperty, Range(0, 200), Display(Name = "MaxMinis (account-wide cap on open plus working mini contracts, 1 mini = 10 micros; 0 = no limit)", Order = 115, GroupName = "Prop Guard")]
		public int MaxMinis { get; set; } = 0;
		[NinjaScriptProperty, Range(0, 200), Display(Name = "MaxMicros (account-wide cap on open plus working contracts in micro-equivalents; 0 = no limit)", Order = 116, GroupName = "Prop Guard")]
		public int MaxMicros { get; set; } = 0;
		[NinjaScriptProperty, Display(Name = "CalendarGuard (no entries on a CME half day or holiday trading day, flat 10 min before an early close)", Order = 112, GroupName = "Prop Guard")]
		public bool CalendarGuard { get; set; } = false;
		[NinjaScriptProperty, Range(120000, 235959), Display(Name = "SessionStartEt (HHmmss ET, 12:00:00 to 23:59:59, later than HardFlatTimeEt and FirmFlatTimeEt or 18:00:00 is used; every block, latch and daily limit of the block lasts until the next session start; set the same value on every instance)", Order = 113, GroupName = "Prop Guard")]
		public int SessionStartEt { get; set; } = 180000;
		protected DateTime PgToEt(DateTime ninjaLocal) { return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(ninjaLocal, DateTimeKind.Unspecified), Core.Globals.GeneralOptions.TimeZoneInfo, pgEt); }
		protected static DateTime PgTradingDay(DateTime et) { return et.AddHours(6).Date; } // CME trading day rolls at 18:00 ET
		// the block's own session day. Default 18:00:00 ET = PgTradingDay (CME). Hosts keep using PgTradingDay for their own rules.
		// An inconsistent SessionStartEt (outside 12:00:00..23:59:59 or not later than this instance's flat times) would switch the
		// flat rules off, so it is replaced by 18:00:00 and reported once at start-up.
		private bool PgSessionStartValid() { int v = PgSessionStartRaw(); int ff = PgFirmFlatEff(); return v >= 120000 && v <= 235959 && v % 100 < 60 && v / 100 % 100 < 60 && (HardFlatTimeEt <= 0 || v > HardFlatTimeEt) && (ff <= 0 || v > ff); }
		private int PgSessionStartEff() { return PgSessionStartValid() ? PgSessionStartRaw() : 180000; }
		private int PgSessionSec() { int v = PgSessionStartEff(); return (v / 10000) * 3600 + (v / 100 % 100) * 60 + v % 100; }
		protected DateTime PgSessionDay(DateTime et) { return et.AddSeconds(86400 - PgSessionSec()).Date; }
		private bool PgBeforeSessionStart(DateTime et) { int s = et.Hour * 3600 + et.Minute * 60 + et.Second; return s < PgSessionSec(); }
		protected bool PgBlocked(DateTime et) { return PgSessionDay(et) == pgBlockedDay; }
		protected bool PgBlockedNow() { return pgFlatPending || (pgLastEt != DateTime.MinValue && PgBlocked(pgLastEt)); }   // at the last bar or check this instance saw
		private static bool PgTerminal(Order o) { return o == null || o.OrderState == OrderState.Filled || o.OrderState == OrderState.Cancelled || o.OrderState == OrderState.Rejected; }
		protected string PgFamily() { return PgFam(BarsArray[0].Instrument.MasterInstrument.Name); }
		protected static bool PgSimAccountName(string n) { return n != null && (n.StartsWith("DEMO", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Sim", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Playback", StringComparison.OrdinalIgnoreCase)); }
		private bool PgAccountAllowed()   // account guard: the account is listed in AllowedAccounts
		{
			if (Account == null) return false;
			foreach (string a in (AllowedAccounts ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
				if (string.Equals(a.Trim(), Account.Name, StringComparison.OrdinalIgnoreCase)) return true;
			return false;
		}
		private static int PgCalClose(DateTime tradingDay)   // -1 = full session; else the HHmm ET earliest CME close (0 = closed, 1700 = NYSE-only day)
		{
			if (pgCal == null) { Dictionary<int, int> c = new Dictionary<int, int>(); for (int i = 0; i + 1 < PgCalRows.Length; i += 2) c[PgCalRows[i]] = PgCalRows[i + 1]; pgCal = c; }
			int v;
			return pgCal.TryGetValue(tradingDay.Year * 10000 + tradingDay.Month * 100 + tradingDay.Day, out v) ? v : -1;
		}
		protected void PgInit()
		{
			pgEt = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); // Windows id; DST handled by the OS rules
			RealtimeErrorHandling = RealtimeErrorHandling.StopCancelCloseIgnoreRejects; // rejects -> PgOnOrder; other errors -> NT8 stop/cancel/close
			StartBehavior = StartBehavior.WaitUntilFlat;                      // never adopt the shared account position
			ConnectionLossHandling = ConnectionLossHandling.KeepRunning;     // ride out a connection drop; the strategy, its stop and its target stay in place
		}
		protected void PgTerminated()   // host: State.Terminated. Safe on instances that never ran.
		{
			if (pgExecAcct != null) { pgExecAcct.ExecutionUpdate -= PgOnAccountExecution; pgExecAcct = null; }
			PropGuardShared.Remove(pgId);
			PropGuardShared.ContractsRemove(pgId);
		}
		// fill-quiet: every fill on the account, from any strategy or by hand (NinjaTrader raises this on its own thread;
		// NoteFill only takes the shared lock). The NinjaTrader clock is the same one the checks read.
		private void PgOnAccountExecution(object sender, ExecutionEventArgs e) { PropGuardShared.NoteFill(pgExecAcct != null ? pgExecAcct.Name : (Account != null ? Account.Name : ""), Core.Globals.Now); }
		protected void PgNote(string msg, LogLevel level)          // Output window always; NinjaTrader log in realtime only
		{
			Print(Name + " " + msg);
			if (State == State.Realtime) Log(Name + " " + msg, level);
		}
		// Silent skips (an entry refused for warm-up, stale data or late ticks) raise one
		// Alert per session day in realtime (Output window line every time in realtime). Nothing here changes whether or when an entry
		// is sent: the host's own condition and PgEntriesAllowed decide exactly as before.
		private DateTime pgHistShortDay = DateTime.MinValue;
		// Host: call where an entry is skipped because the loaded history is shorter than the rule needs (need = what, have = how much).
		protected void PgHistoryShort(DateTime et, string need)
		{
			if (State != State.Realtime) return;   // warm-up inside the loaded history is normal; only a realtime decision matters
			string msg = "PROPGUARD HISTORY SHORT " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: " + need + "; no entry today. Raise Days to load and re-enable.";
			Print(Name + " " + msg);
			DateTime day = PgSessionDay(et);
			if (pgHistShortDay != day) { pgHistShortDay = day; Log(Name + " " + msg, LogLevel.Alert); }
		}
		// Ticks arriving late (for example a Delayed market-data subscription makes every tick about 600 s late). The check has
		// its own fixed threshold (PgTickLagSeconds), not StaleDataSeconds; it is labelled with the
		// series the tick belongs to; Output line at most once a minute; and safe against an unexpected meaning of the tick stamp:
		// a lag that sits within 60 s of a whole number of hours (1 to 23), or a stamp more than 60 s in the future, means the stamp
		// is in another time zone than the NinjaTrader clock, so the check switches itself off for this instance with one
		// Information line. A stamp equal to the arrival time (lag always 0) cannot be detected here.
		private const double PgTickLagSeconds = 30;
		private DateTime pgTickLagDay = DateTime.MinValue, pgBarLagDay = DateTime.MinValue, pgTickLagPrinted = DateTime.MinValue;
		private bool pgTickLagOff, pgTickLate;           // pgTickLate: the last checked tick was late (for the stale-bar wording)
		private void PgTickLag(DateTime nowLocal, DateTime stamp, string inst)
		{
			if (pgTickLagOff || stamp <= DateTime.MinValue) return;
			double lag = (nowLocal - stamp).TotalSeconds;
			double h = Math.Round(lag / 3600.0);
			if (lag < -60 || (h >= 1 && h <= 23 && Math.Abs(lag - h * 3600) <= 60))
			{
				pgTickLagOff = true; pgTickLate = false;
				PgNote("PROPGUARD DATA LAG check off: tick time stamps on " + inst + " differ from the NinjaTrader clock by " + lag.ToString("F0") + " s (about " + h.ToString("F0")
					+ " h): the stamp is not in the NinjaTrader time zone. Nothing else changes.", LogLevel.Information);
				return;
			}
			pgTickLate = lag > PgTickLagSeconds;
			if (!pgTickLate) return;
			DateTime et = PgToEt(nowLocal);
			string msg = "PROPGUARD DATA LAG " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET on " + inst + ": ticks arrive " + lag.ToString("F0") + " s after their time stamp (more than "
				+ PgTickLagSeconds.ToString("F0") + " s). Check the connection's market-data subscription (Delayed?) and the PC clock.";
			if ((nowLocal - pgTickLagPrinted).TotalSeconds >= 60) { pgTickLagPrinted = nowLocal; Print(Name + " " + msg); }
			DateTime day = PgSessionDay(et);
			if (pgTickLagDay == day) return;
			pgTickLagDay = day;   // each instance logs once per session day; only the first instance on this instrument that day raises the pop-up
			Log(Name + " " + msg, PropGuardShared.AlertFirst("LAG|" + inst + "|" + day.ToString("yyyyMMdd")) ? LogLevel.Alert : LogLevel.Warning);
		}
		// An entry refused because the decision bar is older than StaleDataSeconds: this instance loses that signal, so it is its own
		// Alert (once per instance and session day; Output line every time). The cause named depends on the ticks: late ticks = feed
		// lag; timely ticks = no trade closed the bar sooner (quiet market) or the PC clock.
		private void PgBarLag(DateTime et, double age)
		{
			if (State != State.Realtime) return;
			string msg = "PROPGUARD STALE BAR " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET on " + BarsArray[0].Instrument.FullName + ": entry refused, the decision bar ended " + age.ToString("F0")
				+ " s ago (StaleDataSeconds " + PgStaleEff() + "). " + (pgTickLate
					? "Ticks are arriving late (feed lag): check the connection's market-data subscription (Delayed?) and the PC clock."
					: "Ticks are on time, so no trade closed the bar sooner (quiet market), or the PC clock is off. No order for this signal.");
			Print(Name + " " + msg);
			DateTime day = PgSessionDay(et);
			if (pgBarLagDay != day) { pgBarLagDay = day; Log(Name + " " + msg, LogLevel.Alert); }
		}

		// ---- hard block: cancel, flatten, no entries until the next trading day (HardFlatTimeEt, DailyLossStop, rejected order) ----
		protected void PgBlock(DateTime et, string why)
		{
			pgLastEt = et;
			if (!PgBlocked(et))
			{
				bool flat = Positions[0].MarketPosition == MarketPosition.Flat;
				// The daily hard-flat block of a flat strategy is routine: Information, no pop-up. With a position open it is a Warning.
				// Loss stop and rejected orders stay Alert (pop-up).
				LogLevel lvl = why == "HardFlatTimeEt" ? (flat ? LogLevel.Information : LogLevel.Warning) : LogLevel.Alert;
				Print(Name + " PROPGUARD BLOCK " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: " + why);
				if (State == State.Realtime) Log(Name + " PROPGUARD BLOCK: " + why, lvl);
				if (!flat) Print(Name + " PROPGUARD BLOCK " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: position " + Positions[0].MarketPosition + " " + Positions[0].Quantity + " open, flattening");
			}
			pgBlockedDay = PgSessionDay(et);
			if (Positions[0].MarketPosition != MarketPosition.Flat) pgFlatPending = true;
			PgCancelOwn();
			PgTryFlatten(et);
		}
		// Sends PG_Flat when the position of series 0 is open and no flatten order can still fill. Called at the block, then on every
		// primary bar and every 1-second check while blocked, until the position is flat. After a send nothing more is sent while
		// that order has not been reported yet or is in any state other than Filled, Cancelled or Rejected, however long that takes.
		// After it has ended, a new one goes out only if the position is still open 5 seconds after that final update (so a fill has
		// reached the position); after rejected flattens the wait doubles (10, 20 ... 300 seconds). A host may refuse (returns false:
		// its own exit is working, its exit back-off, or waiting for its own stop to be cancelled); then nothing is flagged and the
		// next check asks again.
		private void PgTryFlatten(DateTime et)
		{
			if (Positions[0].MarketPosition == MarketPosition.Flat) { pgFlatPending = false; pgMismatchSince = DateTime.MinValue; return; }   // a later flatten gets its full 5 s grace
			pgFlatPending = true;
			if (pgFlattenSent)
			{
				if (pgFlatOrder == null)   // sent, not reported by NinjaTrader yet: it can still fill, so never a second one
				{
					if (!pgFlatUnseenLogged && Math.Abs((et - pgFlatSentEt).TotalSeconds) >= 60)
					{
						pgFlatUnseenLogged = true;
						PgNote("PROPGUARD BLOCK: PG_Flat was sent 60 s ago and NinjaTrader has not reported the order; position still " + Positions[0].MarketPosition + " " + Positions[0].Quantity
							+ ". No second order is sent. Operator: check the Orders tab and flatten by hand.", LogLevel.Alert);
					}
					return;
				}
				if (!PgTerminal(pgFlatOrder)) return;                                    // the flatten order can still fill
				double wait = Math.Min(300.0, 5.0 * Math.Pow(2.0, Math.Min(pgFlatRejects, 6)));
				if (Math.Abs((et - pgFlatSentEt).TotalSeconds) < wait) return;           // counted from the order's final update
			}
			PgCancelOwn();
			// before every PG_Flat the account must hold this instrument on the strategy's side, at
			// least the strategy's quantity. Otherwise nothing is sent while that lasts (after 5 s: one Alert per session, its text naming
			// the case), and entries stay refused while the strategy position is open:
			//   account flat or on the other side: a PG_Flat would open or add to the other side;
			//   account on the strategy's side but smaller (part closed outside, or another holder on the other side): the account still
			//   holds a REAL position; a PG_Flat of the strategy's quantity would overshoot, and a quantity-limited exit is not used
			//   (not expressible the same way in every host), so the Alert asks the operator to flatten by hand now.
			// If the account shows the full position again, the flatten resumes by itself.
			int acct = PgAccountNet();
			int own = PgOwnSide(), ownQty = Positions[0].Quantity;
			bool sameSide = acct != int.MinValue && acct != 0 && (acct > 0 ? 1 : -1) == own;
			bool mismatch = acct != int.MinValue && (!sameSide || Math.Abs(acct) < ownQty);
			if (!mismatch)
			{
				pgMismatchSince = DateTime.MinValue;
				if (pgReconcileDay == PgSessionDay(et)) { pgReconcileDay = DateTime.MinValue; PgNote("PROPGUARD RECONCILE: the account shows the position again; the flatten resumes", LogLevel.Warning); }
			}
			else
			{
				if (pgMismatchSince == DateTime.MinValue) pgMismatchSince = et;
				if (Math.Abs((et - pgMismatchSince).TotalSeconds) < 5 || pgReconcileDay == PgSessionDay(et)) return;   // wait out a lagging account update; alert once
				pgReconcileDay = PgSessionDay(et);
				string inst = BarsArray[0].Instrument.FullName;
				string acctTxt = acct == 0 ? "no position" : (acct > 0 ? "LONG " : "SHORT ") + Math.Abs(acct);
				string what = sameSide
					? "The account still holds a real position (" + acctTxt + "): no PG_Flat is sent (one of " + ownQty + " would overshoot). FLATTEN " + inst + " BY HAND NOW."
					: "No PG_Flat is sent (it would open or add to the other side).";
				PgNote("PROPGUARD RECONCILE " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: account " + acctTxt + " in " + inst + ", strategy thinks " + Positions[0].MarketPosition.ToString().ToUpper() + " " + ownQty + ". " + what
					+ " No entries for this session. Operator: DISABLE THIS INSTANCE FIRST (that cancels its own stop and target), then check the Positions and Orders tabs for "
					+ inst + " and close by hand whatever the account still holds. Do not flatten by hand while the instance is enabled: if the account shows the position again, the block sends PG_Flat itself.", LogLevel.Alert);
				return;
			}
			// NinjaTrader can report the new order (PgOnOrder) inside the call below, before it returns. So the state is set first, and put
			// back when no order went out.
			bool again = pgFlattenSent, unseen = pgFlatUnseenLogged; Order last = pgFlatOrder; DateTime lastEt = pgFlatSentEt;
			pgFlattenSent = true; pgFlatSentEt = et; pgFlatOrder = null; pgFlatUnseenLogged = false;
			if (!PgFlattenPosition("PG_Flat"))
			{
				if (pgFlatOrder == null) { pgFlattenSent = again; pgFlatSentEt = lastEt; pgFlatOrder = last; pgFlatUnseenLogged = unseen; }   // an order reported inside the call did go out, whatever the call returned
				return;
			}
			if (again) Print(Name + " PROPGUARD BLOCK " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: still " + Positions[0].MarketPosition + " " + Positions[0].Quantity
				+ " after PG_Flat " + (last == null ? "" : last.OrderState.ToString()) + ": sent again");
		}

		// ---- checks run on every primary bar and about once a second in realtime ----
		private void PgHardChecks(DateTime et)
		{
			pgLastEt = et;
			if (UseSettingsFile && State == State.Realtime && Account != null) PgSettingsApply(et);   // settings file: before any rule reads a value
			int hms = et.Hour * 10000 + et.Minute * 100 + et.Second;
			if (HardFlatTimeEt > 0 && hms >= HardFlatTimeEt && PgBeforeSessionStart(et) && !PgBlocked(et)) PgBlock(et, "HardFlatTimeEt");
			bool rt = State == State.Realtime && Account != null;
			double acctLoss = PgLossEff(); int firmFlat = PgFirmFlatEff();
			if (rt)
			{
				DateTime sd = PgSessionDay(et);
				PropGuardShared.LimitsPublish(Account.Name, pgId, Name, sd, PgLossEff(), PgFirmFlatEff(), PgSessionStartEff());   // the start in force; settings: the values in force
				PropGuardShared.AccountLimits(Account.Name, sd, out acctLoss, out firmFlat);
				string dis = PropGuardShared.LimitsDisagree(Account.Name, sd);   // instances of one account set different firm values
				if (dis != null && dis != pgLimitsWarned) { pgLimitsWarned = dis; PgNote("PROPGUARD LIMITS DISAGREE on " + Account.Name + ": " + dis + ". The strictest applies to every instance; set the same values on every instance.", LogLevel.Alert); }
			}
			if (firmFlat > 0 && hms >= firmFlat && PgBeforeSessionStart(et) && !PgBlocked(et)) PgBlock(et, "FirmFlatTimeEt " + firmFlat);
			if (PgCalEff() && !PgBlocked(et))
			{
				int cl = PgCalCloseEff(PgSessionDay(et));
				if (cl > 0 && cl < 1700 && PgBeforeSessionStart(et) && et.Hour * 60 + et.Minute >= (cl / 100) * 60 + cl % 100 - PgEarlyCloseLeadMinutes)
					PgBlock(et, "CalendarGuard early close " + cl.ToString("0000") + " ET");
			}
			if (rt)
			{
				DateTime day = PgSessionDay(et);
				if (!pgRtSwapped)   // entry orders tracked on historical bars are replaced by their realtime objects (NinjaTrader help: GetRealtimeOrder)
				{
					pgRtSwapped = true;
					for (int i = pgEntries.Count - 1; i >= 0; i--) { Order r = GetRealtimeOrder(pgEntries[i]); if (r == null) pgEntries.RemoveAt(i); else pgEntries[i] = r; }
					for (int i = pgEntries.Count - 1; i > 0; i--) if (pgEntries.IndexOf(pgEntries[i]) < i) pgEntries.RemoveAt(i);   // one entry per order
				}
				if (!PgAccountAllowed()) { PgCancelEntries(1); PgCancelEntries(-1); }   // a carried-over resting entry never works on a refused account
				if (!pgAnnounced)
				{
					pgAnnounced = true;
					if (!PgSessionStartValid()) PgNote("PROPGUARD: SessionStartEt " + PgSessionStartRaw() + " is not later than HardFlatTimeEt " + HardFlatTimeEt + " / FirmFlatTimeEt " + PgFirmFlatEff()
						+ " or outside 12:00:00..23:59:59; 18:00:00 ET is used instead", LogLevel.Alert);
					PgNote("PROPGUARD " + PropGuardShared.Version + " active on " + Account.Name + ": family " + PgFamily() + ", HedgeGuard " + (HedgeGuard ? "on" : "off")
						+ ", SoftStopDollars " + SoftStopDollars.ToString("F0") + (SoftStopSparesTraded ? " (spares traded)" : "") + ", PortfolioLossCap " + PortfolioLossCap.ToString("F0")
						+ ", DailyLossStop " + DailyLossStop.ToString("F0") + ", HardFlatTimeEt " + HardFlatTimeEt + ", SizeMultiplier " + SizeMultiplier
						+ ", FirmFlatTimeEt " + FirmFlatTimeEt + ", SessionStartEt " + SessionStartEt + ", MaxMinis " + MaxMinis + ", MaxMicros " + MaxMicros + ", settings file " + (UseSettingsFile ? "on" : "off") + " (screen values); account-wide now: DailyLossStop " + acctLoss.ToString("F0") + ", FirmFlatTimeEt " + firmFlat + ", CalendarGuard " + (PgCalEff() ? "on" : "off") + ", account " + (PgAccountAllowed() ? "allowed" : "NOT in AllowedAccounts (" + AllowedAccounts + "): NO ENTRIES on this instance"),
						PgAccountAllowed() ? LogLevel.Information : LogLevel.Alert);   // a pop-up when the account is not allowed
				}
				if (pgExecAcct == null) { pgExecAcct = Account; pgExecAcct.ExecutionUpdate += PgOnAccountExecution; }   // fill-quiet
				double pnl = Account.Get(AccountItem.RealizedProfitLoss, Currency.UsDollar) + Account.Get(AccountItem.UnrealizedProfitLoss, Currency.UsDollar);
				// 18:00:00 to 18:00:59 ET: the account figure may still be yesterday's (when NinjaTrader resets it is not verified), so
				// readings in the first minute of a session are not reported and trip neither the soft stop nor the cap.
				int ss = et.Hour * 3600 + et.Minute * 60 + et.Second - PgSessionSec();
				bool settling = ss >= 0 && ss < 60;
				bool quiet = PropGuardShared.FillQuiet(Account.Name, Core.Globals.Now);               // fill-quiet: a reading within FillQuietMs of a fill
				double low = settling ? 0.0 : (quiet ? PropGuardShared.PnlReport(Account.Name, day, pnl)   // lowest value any guarded instance has read for this account today
					: PropGuardShared.PnlLowPeek(Account.Name, day));                                     // a held reading does not set the low
				PropGuardShared.CapPublish(Account.Name, pgId, PgCapEff());
				double softEff = PgSoftEff();
				if (!settling && softEff > 0 && pgSoftDay != day && low <= -softEff)
				{
					pgSoftDay = day;
					bool spared = PgSparesEff() && pgEntryFillDay == day;
					PgEntryStop(et, "SOFT STOP: account day P&L low " + low.ToString("F2") + " (now " + pnl.ToString("F2") + ") <= -" + softEff.ToString("F0")
						+ (spared ? "; this instance already traded this session and carries on (SoftStopSparesTraded)" : "; no new entries until 18:00 ET, open trades run to their own exits"), !spared);
				}
				double cap, capLow;
				if (!settling && pgCapDay != day && PropGuardShared.CapTripped(Account.Name, day, out cap, out capLow))
				{
					pgCapDay = day;
					PgEntryStop(et, "PORTFOLIO LOSS CAP: account day P&L low " + capLow.ToString("F2") + " <= -" + cap.ToString("F0")
						+ "; no new entries on any guarded instance of this account until 18:00 ET, open trades run to their own exits", true);
				}
				// the account's limit is the smallest DailyLossStop published on it; the first reading at or below it latches the
				// account for the trading day, and every guarded instance on the account blocks at its next check (not only the one that read it).
				// not in the first 60 s of a session (the figure may still be the previous session's). A latch set wrongly
				// clears only at the next session start (SessionStartEt); disabling and re-enabling a strategy does not clear it.
				// Fill-quiet: a reading less than PropGuardShared.FillQuietMs after a fill on the account is held, not latched; the
				// first reading after the window that is still at or below the limit latches, and so does a run of held breach readings
				// lasting FillQuietMs while fills keep coming. A reading away from any fill latches at once.
				if (!settling && acctLoss > 0)
				{
					bool breach = pnl <= -acctLoss;
					if (PropGuardShared.LossReadingMayLatch(Account.Name, Core.Globals.Now, breach)) PropGuardShared.HardLatch(Account.Name, day, pgId, Name, pnl);
					else if (breach)
					{
						DateTime lf = PropGuardShared.LastFillAt(Account.Name);
						if (lf != pgHeldFillNoted)
						{
							pgHeldFillNoted = lf;
							PgNote("PROPGUARD LOSS READING HELD: account P&L " + pnl.ToString("F2") + " read " + (Core.Globals.Now - lf).TotalMilliseconds.ToString("F0") + " ms after a fill on "
								+ Account.Name + "; it latches the DailyLossStop if a reading at least " + PropGuardShared.FillQuietMs.ToString("F0") + " ms after the last fill, or held readings for "
								+ PropGuardShared.FillQuietMs.ToString("F0") + " ms, stay at or below -" + acctLoss.ToString("F0"), LogLevel.Warning);
						}
					}
				}
				string latchBy; double latchPnl;
				if (!PgBlocked(et) && PropGuardShared.HardLatched(Account.Name, day, pgId, out latchBy, out latchPnl))
					PgBlock(et, "DailyLossStop account P&L " + latchPnl.ToString("F2") + (latchBy == null ? "" : " (read by " + latchBy + ")"));
				PgHedgeSync();
			}
			if (Positions[0].MarketPosition == MarketPosition.Flat) { pgFlatPending = false; pgMismatchSince = DateTime.MinValue; }
			if (PgBlocked(et) || pgFlatPending) { PgCancelOwn(); PgTryFlatten(et); }   // while blocked or a flatten is pending (also past the session start): retry until flat
		}
		// this instance's entry orders, tracked from PgOnOrder (every host calls it from OnOrderUpdate), so every strategy cancels
		// the same orders the same way. Returns true when a cancel was asked for. Orders not yet reported (Initialized) are seen next check.
		private bool PgCancelEntries(int side)
		{
			bool any = false;
			for (int i = pgEntries.Count - 1; i >= 0; i--)
			{
				Order o = pgEntries[i];
				if (PgTerminal(o)) { pgEntries.RemoveAt(i); continue; }
				if ((o.OrderAction == OrderAction.Buy ? 1 : -1) == side && PgCancelIfLive(o)) any = true;
			}
			return any;
		}
		private void PgCancelOwn() { PgCancelEntries(1); PgCancelEntries(-1); PgCancelAllWorking(); }   // entries (block), then the host's own exits
		// Soft stop / cap trip: nothing is flattened, no stop or target is touched; working ENTRY orders are cancelled.
		private void PgEntryStop(DateTime et, string msg, bool cancelEntries)
		{
			PgNote("PROPGUARD " + msg + " (" + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET, position " + Positions[0].MarketPosition + ")", LogLevel.Warning);
			if (cancelEntries) { PgCancelEntries(1); PgCancelEntries(-1); }
		}
		protected void PgOnBar(DateTime etBarEnd)
		{
			if (!PgBlocked(etBarEnd) && !pgFlatPending) { pgFlattenSent = false; pgFlatOrder = null; pgFlatRejects = 0; pgFlatUnseenLogged = false; }
			PgHardChecks(etBarEnd);
		}
		private void PgSkip(DateTime et, string reason)   // Output window every time; NinjaTrader log once per reason and trading day
		{
			DateTime day = PgSessionDay(et);
			if (pgSkipLogDay != day) { pgSkipLogDay = day; pgSkipLogged = ""; }
			string msg = "PROPGUARD ENTRY SKIPPED " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: " + reason;
			Print(Name + " " + msg);
			if (State == State.Realtime && pgSkipLogged.IndexOf("|" + reason + "|") < 0) { pgSkipLogged += "|" + reason + "|"; Log(Name + " " + msg, LogLevel.Information); }
		}
		protected bool PgEntriesAllowed(DateTime etBarEnd)
		{
			if (PgBlocked(etBarEnd) || pgFlatPending || pgReconcileDay == PgSessionDay(etBarEnd)) return false;
			if (PgCalEff() && PgCalCloseEff(PgSessionDay(etBarEnd)) >= 0) { PgSkip(etBarEnd, "CalendarGuard: trading day " + PgSessionDay(etBarEnd).ToString("yyyy-MM-dd") + " is a CME/NYSE half day or holiday"); return false; }
			if (State == State.Historical) return true;
			if (State != State.Realtime) return false;
			if (!PgAccountAllowed()) { PgSkip(etBarEnd, "account " + (Account == null ? "none" : Account.Name) + " is not in AllowedAccounts (" + AllowedAccounts + ")"); return false; }
			if (UseSettingsFile)
			{
				if (!pgFApplied && Account != null) PgSettingsApply(etBarEnd);   // an entry before this instance's first realtime check
				if (!pgFApplied || pgFAside != null) { PgSkip(etBarEnd, "settings: " + (pgFAside ?? "the settings file has not been read yet")); return false; }   // stand aside
			}
			DateTime day = PgSessionDay(etBarEnd);
			if (pgCapDay == day) { PgSkip(etBarEnd, "portfolio loss cap tripped"); return false; }
			if (pgSoftDay == day && !(PgSparesEff() && pgEntryFillDay == day)) { PgSkip(etBarEnd, "soft stop tripped"); return false; }
			double pgAge = (Core.Globals.Now - Time[0]).TotalSeconds;   // bar end vs NT clock (PC clock must be NTP-synced)
			if (pgAge > PgStaleEff()) { PgBarLag(etBarEnd, pgAge); return false; }
			return PgMaxContractsOk(etBarEnd);   // settings: max_minis / max_micros; last, because it reserves
		}
		protected void PgOnOrder(Order order, DateTime et)
		{
			if (order == null) return;
			if (order.Name == "PG_Flat") { pgFlatOrder = order; pgFlattenSent = true; if (PgTerminal(order)) pgFlatSentEt = et; }   // the resend wait runs from the final update
			bool entry = order.OrderAction == OrderAction.Buy || order.OrderAction == OrderAction.SellShort;
			if (entry && !PgTerminal(order) && !pgEntries.Contains(order)) pgEntries.Add(order);
			if (entry && State == State.Realtime)   // max contracts reservation: link, then end on reject / cancel, mark the fill (also a cancel after a part fill)
			{
				bool ended = order.OrderState == OrderState.Rejected || order.OrderState == OrderState.Cancelled;
				PropGuardShared.ContractsOnOrder(pgId, order, order.OrderState == OrderState.Filled || (ended && order.Filled > 0), ended && order.Filled <= 0, Core.Globals.Now);
			}
			if (order.Filled > 0 && (order.OrderState == OrderState.Filled || order.OrderState == OrderState.PartFilled) && State == State.Realtime && Account != null)
				PropGuardShared.NoteFill(Account.Name, Core.Globals.Now);   // fill-quiet: own fills, also when ExecutionUpdate is late
			if (entry && order.Filled > 0 && (order.OrderState == OrderState.Filled || order.OrderState == OrderState.PartFilled))
			{
				pgEntryFillDay = PgSessionDay(et);
				if (State == State.Realtime && Account != null)
				{
					PropGuardShared.HedgeEntryFilled(Account.Name, PgFamily(), pgId, Name, order.OrderAction == OrderAction.Buy ? 1 : -1, DateTime.UtcNow);
				}
			}
			if (order.OrderState == OrderState.Rejected)
			{
				if (order.Name == "PG_Flat") pgFlatRejects++;
				if (!PgBlocked(et)) PgBlock(et, "OrderRejected " + order.Name);
			}
		}
		protected override void OnMarketData(MarketDataEventArgs e)
		{
			if (State != State.Realtime || e.MarketDataType != MarketDataType.Last) return;
			if ((Core.Globals.Now - pgLastPnlCheck).TotalMilliseconds < 1000) return;
			pgLastPnlCheck = Core.Globals.Now;
			PgTickLag(Core.Globals.Now, e.Time, BarsArray[BarsInProgress].Instrument.FullName);   // tick stamp vs NT clock, labelled with the tick's own series
			PgHardChecks(PgToEt(Core.Globals.Now));
		}

		// ---- hedge guard: first entry wins per product family per account ----
		// Two sources, both must be clear: (1) the shared registry of guarded instances in this NinjaTrader process (PropGuardShared.cs), which
		// also settles two instances deciding at the same bar close; (2) the account's own positions, which also covers strategies
		// that do not use the guard, manual trades and a second NinjaTrader process.
		// Cancels an order in ANY state in which it can still fill and a cancel can be asked for (not only Working / Accepted).
		// Initialized (no update from NinjaTrader yet) and an order already being cancelled are left alone; the next check sees them again.
		private bool PgCancelIfLive(Order o)
		{
			if (o == null) return false;
			if (o.OrderState != OrderState.Working && o.OrderState != OrderState.Accepted && o.OrderState != OrderState.Submitted && o.OrderState != OrderState.TriggerPending
				&& o.OrderState != OrderState.PartFilled && o.OrderState != OrderState.ChangePending && o.OrderState != OrderState.ChangeSubmitted) return false;
			if (State == State.Realtime)   // one cancel request per order per check (the block, the retry and the flatten each cancel)
			{
				DateTime at;
				if (pgCancelAsked.TryGetValue(o, out at) && at == pgLastEt) return true;   // pgLastEt: the time of the bar or check now running
				if (pgCancelAsked.Count > 64) pgCancelAsked.Clear();
				pgCancelAsked[o] = pgLastEt;
			}
			CancelOrder(o);
			return true;
		}
		// Net account position in this instance's instrument (all holders); int.MinValue when not readable or not realtime (then the
		// flatten goes ahead).
		private int PgAccountNet()
		{
			if (State != State.Realtime || Account == null) return int.MinValue;
			try
			{
				string mine = BarsArray[0].Instrument.FullName; int q = 0;
				lock (Account.Positions)
					foreach (NinjaTrader.Cbi.Position p in Account.Positions)
						if (p != null && p.Instrument != null && p.Instrument.FullName == mine && p.MarketPosition != MarketPosition.Flat) q += p.MarketPosition == MarketPosition.Long ? p.Quantity : -p.Quantity;
				return q;
			}
			catch (Exception) { return int.MinValue; }
		}
		private int PgOwnSide() { return Positions[0].MarketPosition == MarketPosition.Long ? 1 : (Positions[0].MarketPosition == MarketPosition.Short ? -1 : 0); }
		private string PgAccountOpposite(int side)   // null = the account shows no position of other holders opposite to `side` in this family
		{
			try
			{
				string fam = PgFamily(), mine = BarsArray[0].Instrument.FullName;
				int own = PgOwnSide() * Positions[0].Quantity;
				lock (Account.Positions)
				{
					foreach (NinjaTrader.Cbi.Position p in Account.Positions)
					{
						if (p == null || p.Instrument == null || p.MarketPosition == MarketPosition.Flat) continue;
						if (PgFam(p.Instrument.MasterInstrument.Name) != fam) continue;
						int q = p.MarketPosition == MarketPosition.Long ? p.Quantity : -p.Quantity;
						if (p.Instrument.FullName == mine) q -= own;   // the account nets this instance's own position in
						if (q != 0 && (q > 0 ? 1 : -1) == -side) return "account position " + p.Instrument.FullName + (q > 0 ? " long " : " short ") + Math.Abs(q);
					}
				}
			}
			catch (Exception ex)
			{
				if (!pgAcctErrLogged) { pgAcctErrLogged = true; PgNote("PROPGUARD HEDGE GUARD: account positions not readable (" + ex.GetType().Name + ": " + ex.Message + "); registry check only", LogLevel.Warning); }
			}
			return null;
		}
		// Last gate before an entry order. resting = false for a market entry (the side is reserved at once), true for a limit or
		// stop entry that may never fill (checked now and watched by PgHedgeSync while it works). Historical bars: always true.
		protected bool PgHedgeOk(int side, bool resting, DateTime et)
		{
			if (!PgHedgeEff() || State != State.Realtime || Account == null || side == 0) return true;
			string fam = PgFamily(), blocker;
			DateTime now = DateTime.UtcNow;
			bool ok;
			if (resting) { blocker = PropGuardShared.HedgeOpposite(Account.Name, fam, pgId, side, now); ok = blocker == null; }
			else ok = PropGuardShared.HedgeTryReserve(Account.Name, fam, pgId, Name, side, now, out blocker);
			if (ok)
			{
				blocker = PgAccountOpposite(side);
				if (blocker != null) { ok = false; if (!resting) PropGuardShared.HedgeUnreserve(pgId); }
			}
			if (!ok) PgSkip(et, "hedge guard: " + (side > 0 ? "long" : "short") + " entry opposite to " + blocker + " in family " + fam + " on " + Account.Name);
			return ok;
		}
		// About once a second: report this instance's position to the registry (also when its own HedgeGuard is off, so guarded
		// instances see it) and cancel a working entry order whose side has become opposite to an open position.
		private void PgHedgeSync()
		{
			string fam = PgFamily();
			DateTime now = DateTime.UtcNow;
			PropGuardShared.HedgeSetPosition(Account.Name, fam, pgId, Name, PgOwnSide(), now);
			if (!PgHedgeEff()) return;
			// While this instance is in a position: if the family holds both sides on the account, the guard was beaten (a resting
			// entry filled before its cancel, two fills in the same moment, or a manual trade). It must last a second, because the
			// position objects can lag a fill. One Alert per breach; nothing is flattened by this check.
			int bs = PgOwnSide();
			string opp = bs == 0 ? null : PropGuardShared.HedgeOpposite(Account.Name, fam, pgId, bs, now) ?? PgAccountOpposite(bs);
			if (opp == null) { pgBreachSince = DateTime.MinValue; pgBreachTold = false; }
			else if (!pgBreachTold)
			{
				if (pgBreachSince == DateTime.MinValue) pgBreachSince = Core.Globals.Now;
				else if ((Core.Globals.Now - pgBreachSince).TotalSeconds >= 1.0)
				{
					pgBreachTold = true;
					PgNote("PROPGUARD HEDGE BREACH: this instance is " + (bs > 0 ? "long" : "short") + " " + Positions[0].Quantity + " while " + opp + " is open in family " + fam
						+ " on " + Account.Name + ". Nothing is flattened automatically: close one side by hand if the account's rules require it.", LogLevel.Alert);
				}
			}
			for (int side = 1; side >= -1; side -= 2)
			{
				string blocker = PropGuardShared.HedgeOpposite(Account.Name, fam, pgId, side, now);
				if (blocker == null) blocker = PgAccountOpposite(side);
				if (blocker != null && PgCancelEntries(side))
					PgNote("PROPGUARD HEDGE GUARD: working " + (side > 0 ? "long" : "short") + " entry cancelled, opposite to " + blocker + " in family " + fam, LogLevel.Information);
			}
		}
		// ---- runtime settings file ----
		// Timing: pgFNext is the latest accepted file, pgFNow the file in force since this instance's last session start.
		// Every loss stop, cap, flat time, stale limit, max contracts, guard and added day or family member uses the stricter of
		// pgFNow and pgFNext (and of the screen), so a tightening applies at the next check and a loosening at the next session
		// start. The session start and the expected contracts come from pgFNow only (next session start). Size and stage are taken
		// at the session start once this instance is flat with no working entry, and never resize an open position. Pause
		// applies at once; un-pause at the next check while flat. None of this runs on historical bars.
		private PropGuardFile pgFNow, pgFNext;
		private DateTime pgFDay = DateTime.MinValue, pgFAsideDay = DateTime.MinValue, pgRollDay = DateTime.MinValue;
		private bool pgFApplied, pgPauseHeld, pgSizeDue;
		private int pgSizeFile = -1;                 // size multiplier from the file in force; -1 = none (screen)
		private string pgStageNow, pgFErr, pgFAside, pgFAsideLogged = "";
		private int pgFGen = -1;
		private static readonly HashSet<string> PgMicroRoots = new HashSet<string> { "MNQ", "MES", "MYM", "M2K", "MGC", "MCL", "SIL", "MHG", "MBT", "MET", "M6E", "M6A", "M6B", "M6J" };
		private bool PgFileRt() { return State == State.Realtime && pgFApplied; }
		private PropGuardAccountSettings PgFA(PropGuardFile f) { return f == null || Account == null ? null : f.Account(Account.Name); }
		private PropGuardStrategySettings PgFS(PropGuardFile f) { return f == null ? null : f.Strategy(GetType().Name); }
		private static double PgMinOn(double a, double b) { return a <= 0 ? b : b <= 0 ? a : Math.Min(a, b); }   // 0 = not set
		private static int PgMinOn(int a, int b) { return a <= 0 ? b : b <= 0 ? a : Math.Min(a, b); }
		private double PgFileD(Func<PropGuardAccountSettings, double> g)
		{
			if (!PgFileRt()) return 0;
			PropGuardAccountSettings n = PgFA(pgFNow), x = PgFA(pgFNext);
			return PgMinOn(n == null ? 0 : g(n), x == null ? 0 : g(x));
		}
		private int PgFileI(Func<PropGuardAccountSettings, int> g) { return (int)PgFileD(a => g(a)); }
		// The values in force (screen values on historical bars, before the first realtime check, and without a file).
		private double PgLossEff() { return PgMinOn(DailyLossStop, PgFileD(a => a.DailyLossStop)); }
		private double PgSoftEff() { return PgMinOn(SoftStopDollars, PgFileD(a => a.SoftStop)); }
		private double PgCapEff() { return PgMinOn(PortfolioLossCap, PgFileD(a => a.Cap)); }
		private int PgFirmFlatEff() { return PgMinOn(FirmFlatTimeEt, PgFileI(a => a.FlatBy)); }
		private int PgMaxMinisEff() { return PgMinOn(MaxMinis, PgFileI(a => a.MaxMinis)); }
		private int PgMaxMicrosEff() { return PgMinOn(MaxMicros, PgFileI(a => a.MaxMicros)); }
		private bool PgSparesEff()
		{
			if (!PgFileRt()) return SoftStopSparesTraded;
			PropGuardAccountSettings n = PgFA(pgFNow), x = PgFA(pgFNext);
			return SoftStopSparesTraded && (n == null || n.Spares) && (x == null || x.Spares);
		}
		private int PgStaleEff()
		{
			int v = StaleDataSeconds;
			if (!PgFileRt()) return v;
			PropGuardStrategySettings n = PgFS(pgFNow), x = PgFS(pgFNext);
			if (n != null && n.Stale > 0) v = Math.Min(v, n.Stale);
			if (x != null && x.Stale > 0) v = Math.Min(v, x.Stale);
			return v;
		}
		private bool PgHedgeEff() { return HedgeGuard || (PgFileRt() && (PgFA(pgFNow) != null || PgFA(pgFNext) != null)); }   // a file account section always has hedge_guard = on
		private bool PgCalEff() { return CalendarGuard || (PgFileRt() && ((pgFNow != null && pgFNow.CalendarGuard) || (pgFNext != null && pgFNext.CalendarGuard))); }
		private int PgCalCloseEff(DateTime tradingDay)   // embedded calendar plus the file's added days (add only: the earlier close wins, 0 = closed)
		{
			int c = PgCalClose(tradingDay);
			if (!PgFileRt()) return c;
			int k = tradingDay.Year * 10000 + tradingDay.Month * 100 + tradingDay.Day, v;
			foreach (PropGuardFile f in new[] { pgFNow, pgFNext })
				if (f != null && f.ExtraDays.TryGetValue(k, out v)) c = c < 0 ? v : Math.Min(c, v);
			return c;
		}
		private int PgSessionStartRaw() { PropGuardAccountSettings n = PgFileRt() ? PgFA(pgFNow) : null; return n != null ? n.SessionStart : SessionStartEt; }
		private string PgFam(string masterName)   // product family; the file can only add roots (hedge_family_add)
		{
			string f = PropGuardShared.Family(masterName);
			if (!PgFileRt()) return f;
			string r = (masterName ?? "").Trim().ToUpperInvariant(), v;
			foreach (PropGuardFile s in new[] { pgFNext, pgFNow })
			{
				PropGuardAccountSettings a = PgFA(s);
				if (a != null && a.FamilyAdd.TryGetValue(r, out v)) return v;
			}
			return f;
		}
		// Size multiplier for the next entry: the smaller of the screen SizeMultiplier (the ceiling) and the file's size for this
		// strategy and stage. Hosts use it where they used SizeMultiplier. Historical bars: SizeMultiplier, as before.
		protected int PgSizeMult() { return !PgFileRt() || pgSizeFile < 0 ? SizeMultiplier : Math.Max(1, Math.Min(SizeMultiplier, pgSizeFile)); }
		private bool PgHasLiveEntry() { foreach (Order o in pgEntries) if (!PgTerminal(o)) return true; return false; }

		private void PgSettingsApply(DateTime et)
		{
			PropGuardSettings.Poll(Core.Globals.Now);   // the clock only paces the 10 s poll
			PropGuardFile good; string err; int gen;
			PropGuardSettings.Snapshot(out good, out err, out gen);
			pgFErr = err; pgFNext = good;
			bool first = !pgFApplied;
			pgFApplied = true;
			if (first || PgSessionDay(et) != pgFDay)   // a session start (or this instance's first realtime check)
			{
				pgFNow = good; pgSizeDue = true;
				pgFDay = PgSessionDay(et);             // with the session start now in force
			}
			bool flat = Positions[0].MarketPosition == MarketPosition.Flat && !PgHasLiveEntry();
			PropGuardStrategySettings sn = PgFS(good);
			bool pauseNext = good != null && (good.PauseAll || (sn != null && sn.Pause));
			if (pauseNext) pgPauseHeld = true; else if (flat) pgPauseHeld = false;
			if (flat && (pgSizeDue || (pgSizeFile < 0 && pgFNow == null && good != null)))   // the first good file is always at or below the screen
			{
				PropGuardFile src = pgSizeDue ? pgFNow : good;   // size only: the session start and expected contracts still wait for the session start
				pgSizeDue = false;
				PropGuardAccountSettings an = PgFA(src); PropGuardStrategySettings ss = PgFS(src);
				int was = pgSizeFile; string wasStage = pgStageNow;
				pgSizeFile = an != null && ss != null ? ss.Size(an.Stage) : -1;
				pgStageNow = an == null ? null : an.Stage;
				if (!first && (was != pgSizeFile || wasStage != pgStageNow))
					PgNote("PROPGUARD SETTINGS size now " + (pgSizeFile < 0 ? "screen " + SizeMultiplier : pgSizeFile + " (stage " + pgStageNow + "), in force " + PgSizeMult()) + " (was " + (was < 0 ? "screen" : was.ToString()) + ")", LogLevel.Information);
			}
			string aside = PgSetAsideReason();
			DateTime day = PgSessionDay(et);
			if (gen != pgFGen) { pgFGen = gen; PgSettingsLog(et); }
			if (aside != null && (aside != pgFAsideLogged || pgFAsideDay != day))
			{
				pgFAsideLogged = aside; pgFAsideDay = day;
				bool mistake = !(aside.StartsWith("pause") || aside.StartsWith("un-paused") || aside.StartsWith("size 0"));   // pause and size 0 are wanted states, the rest are mistakes
				string msg = "PROPGUARD SETTINGS STAND ASIDE " + et.ToString("yyyy-MM-dd HH:mm:ss") + " ET: " + aside + ". No new entries; working entries cancelled; open positions keep their own exits and the protection block.";
				Print(Name + " " + msg);
				// A rejected file already raised its pop-up in the load line (PgSettingsLog), so its stand-aside line is a Warning.
				Log(Name + " " + msg, !mistake ? LogLevel.Information : err != null ? LogLevel.Warning : PropGuardShared.AlertFirst("SET|" + day.ToString("yyyyMMdd") + "|" + aside) ? LogLevel.Alert : LogLevel.Warning);
			}
			else if (aside == null && pgFAside != null) PgNote("PROPGUARD SETTINGS: entries allowed again (" + pgFAside + " no longer applies)", LogLevel.Information);
			pgFAside = aside;
			if (aside != null) { PgCancelEntries(1); PgCancelEntries(-1); }
			PgRollCheck(et, good);
		}
		private string PgSetAsideReason()
		{
			if (pgFErr != null) return "settings file " + PropGuardSettings.FilePath + " rejected: " + pgFErr;
			if (pgFNext == null) return "no settings file accepted yet";
			if (PgFA(pgFNext) == null) return "the settings file has no [account " + (Account == null ? "?" : Account.Name) + "] section";
			if (PgFS(pgFNext) == null) return "the settings file has no [strategy " + GetType().Name + "] section";
			if (pgPauseHeld) return pgFNext.PauseAll ? "pause_all = yes" : (PgFS(pgFNext).Pause ? "pause = yes for " + GetType().Name : "un-paused, waiting until flat");
			if (pgSizeFile == 0) return "size 0 for " + GetType().Name + " in stage " + pgStageNow;
			if (pgFNow != null)
				foreach (NinjaTrader.Data.Bars b in BarsArray)
				{
					if (b == null || b.Instrument == null) continue;
					string want, root = b.Instrument.MasterInstrument.Name.ToUpperInvariant();
					if (pgFNow.Expected.TryGetValue(root, out want) && PropGuardSettings.NormContract(b.Instrument.FullName) != want)
						return "runs on " + b.Instrument.FullName + " but the settings file expects " + want + " (expected_contract " + root + "); roll by hand while flat";
				}
			return null;
		}
		// Max contracts: the account's open contracts plus working entry orders plus this entry, minis and micros
		// separately and as micro-equivalents (1 mini = 10 micros). A root not in PgMicroRoots counts as a mini (stricter). Working
		// entries that share an OCO id count once (the largest). An account that cannot be read refuses the entry.
		// The account is read here (under its own collection locks); the reservations of every guarded instance that this read does not
		// count yet are added and the decision taken and recorded in one locked step in PropGuardShared.ContractsTryReserve.
		private bool PgMaxContractsOk(DateTime et)
		{
			int maxMini = PgMaxMinisEff(), maxMicro = PgMaxMicrosEff();
			if (maxMini <= 0 && maxMicro <= 0) return true;
			int minis = 0, micros = 0, q = PgNextEntryQty();
			HashSet<object> counted = new HashSet<object>();
			try
			{
				lock (Account.Positions)
					foreach (NinjaTrader.Cbi.Position p in Account.Positions)
						if (p != null && p.Instrument != null && p.MarketPosition != MarketPosition.Flat) { if (PgMicroRoots.Contains(p.Instrument.MasterInstrument.Name.ToUpperInvariant())) micros += p.Quantity; else minis += p.Quantity; }
				Dictionary<string, int> oco = new Dictionary<string, int>();
				lock (Account.Orders)
					foreach (Order o in Account.Orders)
					{
						if (o == null || o.Instrument == null || PgTerminal(o) || (o.OrderAction != OrderAction.Buy && o.OrderAction != OrderAction.SellShort)) continue;
						int left = o.Quantity - o.Filled; if (left <= 0) continue;
						counted.Add(o);
						bool micro = PgMicroRoots.Contains(o.Instrument.MasterInstrument.Name.ToUpperInvariant());
						if (string.IsNullOrEmpty(o.Oco)) { if (micro) micros += left; else minis += left; continue; }
						string k = (micro ? "u|" : "m|") + o.Oco; int had;
						if (!oco.TryGetValue(k, out had) || left > had) oco[k] = left;
					}
				foreach (KeyValuePair<string, int> kv in oco) { if (kv.Key.StartsWith("u|")) micros += kv.Value; else minis += kv.Value; }
			}
			catch (Exception ex) { PgSkip(et, "max contracts: account positions or orders not readable (" + ex.GetType().Name + ")"); return false; }
			bool qMicro = PgMicroRoots.Contains(BarsArray[0].Instrument.MasterInstrument.Name.ToUpperInvariant());
			int tMinis, tMicros, reserved;
			string why = PropGuardShared.ContractsTryReserve(Account.Name, pgId, minis, micros, counted, q, qMicro, maxMini, maxMicro, Core.Globals.Now, out tMinis, out tMicros, out reserved);
			if (why == null) return true;
			PgSkip(et, "max contracts: this entry of " + q + " would make the account " + tMinis + " minis and " + tMicros + " micros (" + (tMinis * 10 + tMicros) + " micro-equivalents"
				+ (reserved > 0 ? ", " + reserved + " of them reserved by guarded entries not yet shown by the account" : "") + "), above " + why);
			return false;
		}
		private void PgRollCheck(DateTime et, PropGuardFile f)   // information only, never a gate
		{
			if (f == null || f.RollDates.Count == 0) return;
			DateTime day = PgSessionDay(et);
			if (pgRollDay == day) return;
			pgRollDay = day;
			HashSet<string> done = new HashSet<string>();
			foreach (NinjaTrader.Data.Bars b in BarsArray)
			{
				if (b == null || b.Instrument == null) continue;
				string root = b.Instrument.MasterInstrument.Name.ToUpperInvariant(); DateTime rd;
				if (!done.Add(root) || !f.RollDates.TryGetValue(root, out rd)) continue;
				int days = (int)Math.Round((rd.Date - day.Date).TotalDays);
				if (days < 0 || days > f.RollAlertDays) continue;
				string msg = "PROPGUARD ROLL DUE: " + root + " roll date " + rd.ToString("yyyy-MM-dd") + " (settings file) is " + (days == 0 ? "today" : "in " + days + " day" + (days == 1 ? "" : "s"))
					+ " (trading day " + day.ToString("yyyy-MM-dd") + "); this instance runs on " + b.Instrument.FullName + ". Information only, nothing is blocked. Roll by hand while flat: disable, pick the new contract, re-enable, then update expected_contract.";
				Print(Name + " " + msg);
				Log(Name + " " + msg, PropGuardShared.AlertFirst("ROLL|" + root + "|" + day.ToString("yyyyMMdd")) ? LogLevel.Alert : LogLevel.Information);
			}
		}
		private static string PgOnOff(bool b) { return b ? "on" : "off"; }
		private static string PgSrc(double eff, double screen) { return eff == screen ? "screen" : "file"; }
		private void PgSettingsLog(DateTime et)   // Output window at every load, NinjaTrader log once per change
		{
			PropGuardFile f = pgFNext;
			string head = pgFErr != null
				? "PROPGUARD SETTINGS REJECTED " + PropGuardSettings.FilePath + ": " + pgFErr + (f != null ? "; last good version " + f.Version + " sha256 " + f.Sha256.Substring(0, 16) + " still protects" : "; no good file loaded: screen values protect")
				: "PROPGUARD SETTINGS loaded " + PropGuardSettings.FilePath + " sha256 " + f.Sha256 + " version " + f.Version + " by " + f.EditedBy + " at " + f.EditedAt;
			PropGuardAccountSettings a = PgFA(f); PropGuardStrategySettings s = PgFS(f);
			string stage = a == null ? "none" : a.Stage;
			int pendingSize = a != null && s != null ? s.Size(a.Stage) : -1;
			string v = "; account " + (Account == null ? "?" : Account.Name) + " stage " + stage
				+ "; pause " + (pgPauseHeld ? "yes" : "no")
				+ "; size " + PgSizeMult() + " (" + (pgSizeFile < 0 ? "screen" : "file " + pgSizeFile) + ", screen ceiling " + SizeMultiplier + ")" + (pendingSize >= 0 && pendingSize != pgSizeFile ? ", pending " + pendingSize + " at the next session start when flat" : "")
				+ "; DailyLossStop " + PgLossEff().ToString("F2") + " (" + PgSrc(PgLossEff(), DailyLossStop) + ")"
				+ "; soft stop " + PgSoftEff().ToString("F0") + " (" + PgSrc(PgSoftEff(), SoftStopDollars) + ")"
				+ "; loss cap " + PgCapEff().ToString("F0") + " (" + PgSrc(PgCapEff(), PortfolioLossCap) + ")"
				+ "; flat by " + PgFirmFlatEff() + " (" + PgSrc(PgFirmFlatEff(), FirmFlatTimeEt) + ")"
				+ "; session start " + PgSessionStartEff() + " (" + PgSrc(PgSessionStartRaw(), SessionStartEt) + ")"
				+ "; max minis " + PgMaxMinisEff() + " micros " + PgMaxMicrosEff()
				+ "; hedge guard " + PgOnOff(PgHedgeEff()) + "; calendar guard " + PgOnOff(PgCalEff()) + " (" + (PgCalEff() == CalendarGuard ? "screen" : "file") + ")"
				+ "; stale " + PgStaleEff() + " s (" + PgSrc(PgStaleEff(), StaleDataSeconds) + ")";
			string contract = "";
			if (pgFNow != null)
				foreach (NinjaTrader.Data.Bars b in BarsArray)
				{
					if (b == null || b.Instrument == null) continue;
					string want, root = b.Instrument.MasterInstrument.Name.ToUpperInvariant();
					if (pgFNow.Expected.TryGetValue(root, out want) && contract.IndexOf(" " + root + " ") < 0)
						contract += " " + root + " " + (PropGuardSettings.NormContract(b.Instrument.FullName) == want ? "ok (" + want + ")" : "MISMATCH (runs " + b.Instrument.FullName + ", expects " + want + ")") + " ;";
				}
			string msg = head + v + "; expected contract:" + (contract.Length == 0 ? " no check" : contract);
			Print(Name + " " + msg);
			Log(Name + " " + msg, pgFErr != null ? (PropGuardSettings.AlertFirst("SETLOAD|" + pgFGen) ? LogLevel.Alert : LogLevel.Warning) : LogLevel.Information);
			// a file value looser than the screen does not take effect; say so (one pop-up per file change)
			if (a == null || pgFErr != null) return;
			string loose = "";
			if (DailyLossStop > 0 && a.DailyLossStop > DailyLossStop) loose += " daily_loss_stop " + a.DailyLossStop.ToString("F2") + " > screen DailyLossStop " + DailyLossStop.ToString("F2") + ";";
			if (SoftStopDollars > 0 && (a.SoftStop <= 0 || a.SoftStop > SoftStopDollars)) loose += " soft_stop " + a.SoftStop.ToString("F0") + " looser than screen " + SoftStopDollars.ToString("F0") + ";";
			if (PortfolioLossCap > 0 && (a.Cap <= 0 || a.Cap > PortfolioLossCap)) loose += " portfolio_loss_cap " + a.Cap.ToString("F0") + " looser than screen " + PortfolioLossCap.ToString("F0") + ";";
			if (FirmFlatTimeEt > 0 && (a.FlatBy <= 0 || a.FlatBy > FirmFlatTimeEt)) loose += " flat_by " + (a.FlatBy <= 0 ? "off" : a.FlatBy.ToString()) + " later than screen FirmFlatTimeEt " + FirmFlatTimeEt + ";";
			if (a.Spares && !SoftStopSparesTraded) loose += " soft_stop_spares_traded yes, screen no;";
			if (pendingSize > SizeMultiplier) loose += " size " + pendingSize + " > screen SizeMultiplier " + SizeMultiplier + ";";
			if (s != null && s.Stale > StaleDataSeconds) loose += " stale_data_seconds " + s.Stale + " > screen StaleDataSeconds " + StaleDataSeconds + ";";
			if (loose.Length == 0) return;
			string lm = "PROPGUARD SETTINGS LOOSER THAN SCREEN (not applied, the stricter screen value stays):" + loose + " Raise the screen value if you want the file value.";
			Print(Name + " " + lm);
			Log(Name + " " + lm, PropGuardSettings.AlertFirst("LOOSE|" + pgFGen) ? LogLevel.Alert : LogLevel.Warning);
		}

		// ---- hooks a strategy may override ----------------------------------------------------------------------------------
		// Quantity of this strategy's next entry, for the max contracts rule. Default: SizeMultiplier in force (base quantity 1).
		protected virtual int PgNextEntryQty() { return PgSizeMult(); }
		// Cancel the strategy's OWN working exit limit / stop orders (orders it submitted itself, for example unmanaged brackets).
		// Stops and targets set with SetStopLoss / SetProfitTarget are cancelled by NinjaTrader when the position closes; entry
		// orders are tracked and cancelled by the guard. Default: nothing to cancel.
		protected virtual void PgCancelAllWorking() { }
		// Send ONE market exit for the whole position of series 0; true = an order went out. Default: a managed exit. A strategy
		// with unmanaged orders overrides this. The order's name must be the tag passed in ("PG_Flat").
		protected virtual bool PgFlattenPosition(string tag)
		{
			Order x = null;
			if (Positions[0].MarketPosition == MarketPosition.Long) x = ExitLong(0, Positions[0].Quantity, tag, "");
			else if (Positions[0].MarketPosition == MarketPosition.Short) x = ExitShort(0, Positions[0].Quantity, tag, "");
			return x != null;
		}
	}
}
