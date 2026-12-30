// =====================================================================================================================
// PropGuardShared.cs - state shared by every strategy that derives from PropGuardStrategy in one NinjaTrader process.
// Part of nt8-prop-tools / prop-risk-guard. MIT License. Not trading advice; no warranty. Test on a simulation account first.
// Copy to Documents\NinjaTrader 8\bin\Custom\Strategies together with PropGuardStrategy.cs.
//
// Why a plain static class and not an AddOn: NinjaTrader compiles every file under bin\Custom into ONE assembly
// (NinjaTrader.Custom.dll), so a static class is already shared by all strategy instances, on every chart and in the
// Strategies tab. This file uses no NinjaTrader type at all, so the same source is compiled and unit-tested outside
// NinjaTrader (tests/).
//
// What it holds (all in memory; a NinjaTrader restart or a recompile starts empty; the only file it touches is the optional
// settings file of item 5, which it only reads):
//   1. Hedge registry: per account and product family, which guarded instance holds or is about to hold which side.
//   2. Day P&L low-water mark per account and trading day (soft stop and portfolio loss cap read the same number, so
//      every instance on an account reaches the same decision whatever tick it sampled).
//   3. Portfolio loss cap: the caps published by the instances on an account, and the per-day trip latch.
//   4. Account limits published by the instances (DailyLossStop, FirmFlatTimeEt, SessionStartEt; in force for the rest of
//      the session day they were published for) and the per-day hard-stop latch: the first instance that reads the account
//      at or below its daily loss limit latches it, and every guarded instance on the account blocks at its next check.
//   5. Runtime settings file (PropGuardSettings): the one reader of the optional settings file for every instance.
//   6. Fill-quiet: the time of the last fill seen on each account. NinjaTrader's account figure can count a position
//      twice in the instant after it closes (realized already booked, unrealized not yet cleared: observed once as -1152
//      read 71 ms after the position went flat, true value about -612). A reading taken less than FillQuietMs after a fill
//      on the account cannot latch the daily loss stop; a later reading at or below the limit, taken after the quiet window,
//      does, and so does a run of held breach readings that lasts FillQuietMs while fills keep coming. Held readings also do
//      not set the day's P&L low (soft stop, portfolio loss cap).
//   7. Max contracts reservations: the max contracts check and the reservation of the entry's contracts are one step under
//      one lock, so two instances deciding at the same moment cannot both pass on the same account snapshot. A reservation
//      counts until the account itself shows the order, and ends on reject or cancel, FillQuietMs after the fill, or after
//      ContractsReserveMs.
// Limits: instances that run in a second NinjaTrader process, or that still run the code of an earlier compile, do not
// share this state. The strategy-side account position check covers those for the hedge guard; the soft stop and the cap
// then act per process.
// Thread safety: every public method takes one lock; no method calls out while holding it.
// =====================================================================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies
{
	public static class PropGuardShared
	{
		public const string Version = "1.0.0";
		// A market entry reserves its side before the order is sent. If no position shows up within this many seconds
		// (rejected, cancelled) the reservation lapses.
		public const double PendingSeconds = 10.0;

		private static readonly object Sync = new object();

		private sealed class Holder
		{
			public string Scope, Family, Name;
			public int Side;                 // +1 long, -1 short
			public bool Open;                // true once the instance has reported an open position on this side
			public DateTime PendingUtc;      // reservation / entry-fill time (DateTime.MinValue when none)
		}

		private sealed class DayPnl
		{
			public DateTime Day;
			public double Low;
			public bool CapTripped;
			public double CapAtTrip, LowAtTrip;
		}

		private static readonly Dictionary<string, Holder> Holders = new Dictionary<string, Holder>();          // instance id -> holder
		private static readonly Dictionary<string, DayPnl> Days = new Dictionary<string, DayPnl>();              // account -> day state
		private static readonly Dictionary<string, KeyValuePair<string, double>> Caps = new Dictionary<string, KeyValuePair<string, double>>();   // instance id -> (account, cap)

		private sealed class Limits { public string Account, Name; public DateTime Day; public double Loss; public int FirmFlat, SessionStart; public bool Gone; }
		private sealed class Latch { public DateTime Day; public string Id, Name; public double Pnl; }
		private static readonly Dictionary<string, Limits> Lims = new Dictionary<string, Limits>();             // instance id -> published limits
		private static readonly Dictionary<string, Latch> Latches = new Dictionary<string, Latch>();            // account|yyyyMMdd -> hard-stop latch
		private static readonly Dictionary<string, DateTime> LastFill = new Dictionary<string, DateTime>();     // account -> time of the last fill seen (NinjaTrader clock)
		private static readonly Dictionary<string, DateTime> HeldSince = new Dictionary<string, DateTime>();    // account -> first held breach reading of the current run
		private static readonly Dictionary<string, DateTime> HeldLast = new Dictionary<string, DateTime>();     // account -> latest held breach reading of that run
		// A held run is one stretch of breach readings with no gap longer than this (two phantoms far apart are not one run).
		public const double HeldGapMs = 1500.0;

		// fill-quiet: readings closer than this to the last fill on the account do not latch the daily loss stop.
		public const double FillQuietMs = 3000.0;

		// ---- product families -------------------------------------------------------------------------------------------
		// IDX: NQ, ES and their micros. MET: GC and MGC. Anything else is its own family (the guard then only compares
		// positions in the same master instrument).
		public static string Family(string masterInstrumentName)
		{
			string m = (masterInstrumentName ?? "").Trim().ToUpperInvariant();
			if (m == "NQ" || m == "ES" || m == "MNQ" || m == "MES") return "IDX";
			if (m == "GC" || m == "MGC") return "MET";
			return m;
		}

		// Hook for the later extension "one guard across all accounts at one firm": return the same scope string for every
		// account of a firm (for example from a small table) and the registry below applies across them unchanged. The
		// strategy-side account position check would then also have to read the other accounts. Today: one scope per account.
		public static string Scope(string accountName)
		{
			return accountName ?? "";
		}

		// ---- hedge registry ---------------------------------------------------------------------------------------------
		private static bool Live(Holder h, DateTime nowUtc)
		{
			return h.Open || (h.PendingUtc != DateTime.MinValue && (nowUtc - h.PendingUtc).TotalSeconds <= PendingSeconds);
		}

		private static string OppositeLocked(string scope, string family, string id, int side, DateTime nowUtc)
		{
			foreach (KeyValuePair<string, Holder> kv in Holders)
			{
				Holder h = kv.Value;
				if (kv.Key == id || h.Scope != scope || h.Family != family || h.Side != -side || !Live(h, nowUtc)) continue;
				return h.Name + (h.Side > 0 ? " long" : " short") + (h.Open ? "" : " (entry sent)");
			}
			return null;
		}

		// Null when no OTHER instance holds (or has just reserved) the side opposite to `side` in this scope and family;
		// otherwise a short description of the first one found. Check only, nothing is recorded.
		public static string HedgeOpposite(string accountName, string family, string id, int side, DateTime nowUtc)
		{
			lock (Sync) return OppositeLocked(Scope(accountName), family, id, side, nowUtc);
		}

		// Market entries: check and reserve in one step, so of two instances deciding at the same bar close the first one
		// through this call wins and the second is refused. Returns true and records the reservation, or false with the
		// blocker's description.
		public static bool HedgeTryReserve(string accountName, string family, string id, string name, int side, DateTime nowUtc, out string blocker)
		{
			lock (Sync)
			{
				string scope = Scope(accountName);
				blocker = OppositeLocked(scope, family, id, side, nowUtc);
				if (blocker != null) return false;
				Holder h;
				if (!Holders.TryGetValue(id, out h)) { h = new Holder(); Holders[id] = h; }
				bool keepOpen = h.Open && h.Side == side && h.Scope == scope && h.Family == family;
				h.Scope = scope; h.Family = family; h.Name = name; h.Side = side; h.Open = keepOpen; h.PendingUtc = nowUtc;
				return true;
			}
		}

		// Drops a reservation that was not used (the entry was refused after the reservation). An open position is kept.
		public static void HedgeUnreserve(string id)
		{
			lock (Sync)
			{
				Holder h;
				if (!Holders.TryGetValue(id, out h)) return;
				if (h.Open) h.PendingUtc = DateTime.MinValue; else Holders.Remove(id);
			}
		}

		// An entry order of this instance has filled (fully or partly): the side counts at once, before the position object
		// shows it. The next HedgeSetPosition with the real position confirms it.
		public static void HedgeEntryFilled(string accountName, string family, string id, string name, int side, DateTime nowUtc)
		{
			if (side == 0) return;
			lock (Sync)
			{
				Holder h;
				if (!Holders.TryGetValue(id, out h)) { h = new Holder(); Holders[id] = h; }
				string scope = Scope(accountName);
				bool keepOpen = h.Open && h.Side == side && h.Scope == scope && h.Family == family;
				h.Scope = scope; h.Family = family; h.Name = name; h.Side = side; h.Open = keepOpen; h.PendingUtc = nowUtc;
			}
		}

		// The instance reports its real position: side +1 / -1 / 0 (flat). Flat removes the holder unless a reservation or
		// entry fill younger than PendingSeconds is still waiting for the position to show.
		public static void HedgeSetPosition(string accountName, string family, string id, string name, int side, DateTime nowUtc)
		{
			lock (Sync)
			{
				Holder h;
				bool have = Holders.TryGetValue(id, out h);
				if (side == 0)
				{
					if (!have) return;
					bool pending = h.PendingUtc != DateTime.MinValue && (nowUtc - h.PendingUtc).TotalSeconds <= PendingSeconds;
					if (pending) h.Open = false; else Holders.Remove(id);
					return;
				}
				if (!have) { h = new Holder(); Holders[id] = h; }
				h.Scope = Scope(accountName); h.Family = family; h.Name = name; h.Side = side > 0 ? 1 : -1; h.Open = true; h.PendingUtc = DateTime.MinValue;
			}
		}

		// ---- day P&L low-water mark, soft stop and portfolio loss cap ------------------------------------------------------
		// Every instance reports the account's realized + unrealized P&L it has just read. Returns the lowest value reported
		// for this account on this trading day by any instance. A new trading day starts a new mark.
		public static double PnlReport(string accountName, DateTime tradingDay, double pnl)
		{
			lock (Sync)
			{
				string a = accountName ?? "";
				DayPnl d;
				if (!Days.TryGetValue(a, out d)) { d = new DayPnl(); Days[a] = d; d.Day = tradingDay; d.Low = pnl; }
				else if (tradingDay > d.Day) { d.Day = tradingDay; d.Low = pnl; d.CapTripped = false; d.CapAtTrip = 0; d.LowAtTrip = 0; }
				else if (tradingDay == d.Day && pnl < d.Low) d.Low = pnl;
				return d.Low;   // a report stamped with an older trading day changes nothing
			}
		}

		// An instance publishes its PortfolioLossCap setting (0 = it sets none). Called on every check; cheap.
		public static void CapPublish(string accountName, string id, double cap)
		{
			lock (Sync)
			{
				if (cap > 0) Caps[id] = new KeyValuePair<string, double>(accountName ?? "", cap);
				else Caps.Remove(id);
			}
		}

		// The account's cap = the smallest positive cap published by the instances now running on it. Tripped when the day's
		// low-water mark is at or below -cap; the trip is latched for that trading day even if the publishing instance is
		// switched off afterwards. Every guarded instance on the account obeys it, whatever its own PortfolioLossCap setting.
		public static bool CapTripped(string accountName, DateTime tradingDay, out double cap, out double low)
		{
			lock (Sync)
			{
				string a = accountName ?? "";
				cap = 0; low = 0;
				DayPnl d;
				if (!Days.TryGetValue(a, out d) || d.Day != tradingDay) return false;
				if (d.CapTripped) { cap = d.CapAtTrip; low = d.LowAtTrip; return true; }
				double c = 0;
				foreach (KeyValuePair<string, KeyValuePair<string, double>> kv in Caps)
					if (kv.Value.Key == a && kv.Value.Value > 0 && (c == 0 || kv.Value.Value < c)) c = kv.Value.Value;
				if (c <= 0 || d.Low > -c) return false;
				d.CapTripped = true; d.CapAtTrip = c; d.LowAtTrip = d.Low;
				cap = c; low = d.Low;
				return true;
			}
		}

		// ---- account limits and the hard-stop latch ----------------------------------------------------------------------
		// An instance publishes its DailyLossStop, FirmFlatTimeEt and SessionStartEt for the session day it is in. Called on every
		// realtime check; cheap. a published value stays in force for the rest of that session even if the instance is
		// switched off or fails afterwards (Remove does not drop it), so a firm rule set on one instance is not lost mid-session.
		public static void LimitsPublish(string accountName, string id, string name, DateTime sessionDay, double dailyLossStop, int firmFlatEt, int sessionStartEt)
		{
			lock (Sync)
			{
				string a = accountName ?? "";
				List<string> old = new List<string>();
				foreach (KeyValuePair<string, Limits> kv in Lims) if (kv.Value.Account == a && kv.Value.Day < sessionDay) old.Add(kv.Key);
				foreach (string k in old) Lims.Remove(k);   // values of an earlier session day of this account no longer apply
				Lims[id] = new Limits { Account = a, Name = name, Day = sessionDay, Loss = dailyLossStop, FirmFlat = firmFlatEt, SessionStart = sessionStartEt };
			}
		}

		// The account's daily loss limit = smallest positive DailyLossStop published for this session day; firm flat time = earliest
		// positive FirmFlatTimeEt. 0 = none set.
		public static void AccountLimits(string accountName, DateTime sessionDay, out double loss, out int firmFlatEt)
		{
			lock (Sync)
			{
				string a = accountName ?? "";
				loss = 0; firmFlatEt = 0;
				foreach (Limits l in Lims.Values)
				{
					if (l.Account != a || l.Day != sessionDay) continue;
					if (l.Loss > 0 && (loss == 0 || l.Loss < loss)) loss = l.Loss;
					if (l.FirmFlat > 0 && (firmFlatEt == 0 || l.FirmFlat < firmFlatEt)) firmFlatEt = l.FirmFlat;
				}
			}
		}

		// Null when every running instance that published for this account and session day has the same DailyLossStop, FirmFlatTimeEt and
		// SessionStartEt; otherwise a short description of the distinct values (for one Alert per instance and change).
		public static string LimitsDisagree(string accountName, DateTime sessionDay)
		{
			lock (Sync)
			{
				string a = accountName ?? "";
				SortedSet<string> loss = new SortedSet<string>(), ff = new SortedSet<string>(), ss = new SortedSet<string>();
				foreach (Limits l in Lims.Values)
				{
					if (l.Account != a || l.Day != sessionDay || l.Gone) continue;
					loss.Add(l.Loss.ToString("F0")); ff.Add(l.FirmFlat.ToString()); ss.Add(l.SessionStart.ToString());
				}
				if (loss.Count <= 1 && ff.Count <= 1 && ss.Count <= 1) return null;
				return "DailyLossStop {" + string.Join(", ", loss) + "}, FirmFlatTimeEt {" + string.Join(", ", ff) + "}, SessionStartEt {" + string.Join(", ", ss) + "}";
			}
		}

		// First reading at or below the account's limit on a trading day latches it (later readings change nothing that day).
		public static void HardLatch(string accountName, DateTime tradingDay, string id, string name, double pnl)
		{
			lock (Sync)
			{
				string k = (accountName ?? "") + "|" + tradingDay.ToString("yyyyMMdd");   // one latch per account AND session day
				if (Latches.ContainsKey(k)) return;                                          // so a later day never erases an earlier day's latch
				Latches[k] = new Latch { Day = tradingDay, Id = id, Name = name, Pnl = pnl };
			}
		}

		// True when the account is latched for this trading day. byName = the instance that read it (null when it was `id`).
		public static bool HardLatched(string accountName, DateTime tradingDay, string id, out string byName, out double pnl)
		{
			lock (Sync)
			{
				byName = null; pnl = 0;
				Latch l;
				if (!Latches.TryGetValue((accountName ?? "") + "|" + tradingDay.ToString("yyyyMMdd"), out l)) return false;
				pnl = l.Pnl; byName = l.Id == id ? null : l.Name;
				return true;
			}
		}

		// ---- lifecycle ---------------------------------------------------------------------------------------------------
		// State.Terminated of an instance: its position holder and its published cap go; day marks and trip latches stay.
		public static void Remove(string id)
		{
			lock (Sync)
			{
				Holders.Remove(id); Caps.Remove(id);
				Limits l;
				if (Lims.TryGetValue(id, out l)) l.Gone = true;   // published limits and latches stay for their session day
			}
		}

		// One Alert per key across every guarded instance in this NinjaTrader: true only for the first caller
		// with that key. Used for PROPGUARD DATA LAG keyed by instrument and session day, so a delayed feed seen by many instances
		// raises one Alert per instrument per day instead of one each. About one key per instrument and day; never cleared during a run.
		private static readonly HashSet<string> AlertKeys = new HashSet<string>();
		public static bool AlertFirst(string key)
		{
			lock (Sync) return AlertKeys.Add(key);
		}

		// ---- fill-quiet ------------------------------------------------------------------------------------------
		// Any fill on the account (this instance's orders, other guarded instances, non-guarded strategies, manual) at time `now`.
		public static void NoteFill(string accountName, DateTime now)
		{
			lock (Sync)
			{
				string k = accountName ?? "";
				DateTime t;
				if (!LastFill.TryGetValue(k, out t) || now > t) LastFill[k] = now;
			}
		}

		// Time of the last fill seen on the account; DateTime.MinValue when none.
		public static DateTime LastFillAt(string accountName)
		{
			lock (Sync)
			{
				DateTime t;
				return LastFill.TryGetValue(accountName ?? "", out t) ? t : DateTime.MinValue;
			}
		}

		// True when a reading taken at `now` is at least FillQuietMs after the account's last fill (or the account has had none).
		// A reading up to 1 s before the last fill (threads noting it out of order) counts as inside the window; more than 1 s
		// before it means the clock stepped back, and the reading counts as quiet (the safe side: it may latch).
		public static bool FillQuiet(string accountName, DateTime now)
		{
			lock (Sync) { return QuietLocked(accountName ?? "", now); }
		}
		private static bool QuietLocked(string k, DateTime now)
		{
			DateTime t;
			if (!LastFill.TryGetValue(k, out t)) return true;
			return (now - t).TotalMilliseconds >= FillQuietMs || now < t.AddSeconds(-1);
		}

		// The daily-loss decision for one reading (the hold is bounded). breach = the reading is at or below
		// the account's limit. True = latch now: the reading is fill-quiet, or breach readings have been held for FillQuietMs or
		// longer although fills kept coming. A reading above the limit ends the held run. Every instance calls it on every check.
		public static bool LossReadingMayLatch(string accountName, DateTime now, bool breach)
		{
			lock (Sync)
			{
				string k = accountName ?? "";
				if (!breach) { HeldSince.Remove(k); HeldLast.Remove(k); return false; }
				if (QuietLocked(k, now)) { HeldSince.Remove(k); HeldLast.Remove(k); return true; }
				DateTime h, last;
				bool run = HeldSince.TryGetValue(k, out h) && HeldLast.TryGetValue(k, out last) && now >= last && (now - last).TotalMilliseconds <= HeldGapMs;
				if (!run) { HeldSince[k] = now; HeldLast[k] = now; return false; }   // a new run (first held reading, a gap, or the clock stepped back)
				HeldLast[k] = now;
				return (now - h).TotalMilliseconds >= FillQuietMs;
			}
		}

		// Lowest reading reported for the account's trading day, without reporting a new one (0 when none for that day).
		public static double PnlLowPeek(string accountName, DateTime tradingDay)
		{
			lock (Sync)
			{
				DayPnl d;
				return Days.TryGetValue(accountName ?? "", out d) && d.Day == tradingDay ? d.Low : 0.0;
			}
		}

		// ---- max contracts reservations -------------------------------------
		// Without them PgMaxContractsOk was check-then-act: two instances read the same Account.Positions / Account.Orders before
		// either new order was visible and both passed (9 minis held, max_minis 10, two 1-lot entries: 11). Now the caller reads the
		// account first (its own locks, never while holding CtSync, so no lock order with NinjaTrader's collections), then
		// ContractsTryReserve adds every reservation on the account that this snapshot does not already count, decides, and on
		// admission records this entry's contracts, all under CtSync. The second instance then sees the first one's reservation.
		// A reservation is counted while: no order is linked to it yet (the host has not sent it, or NinjaTrader has not reported
		// it); its order is linked but was not among the working entry orders of the caller's snapshot; or its order filled less
		// than FillQuietMs ago (the account's positions can lag a fill: double counting for that moment is the safe side).
		// It ends: on reject or cancel of its order with nothing filled; FillQuietMs after a fill (a cancel after a part fill, or a
		// fill of the instance's other order of the same entry, an OCO leg, also starts that window); ContractsReserveMs after it
		// was taken when no order was ever linked (the host decided not to send, a later gate refused, NinjaTrader returned no
		// order); ContractsReserveMs after the link while the order works (by then the account lists it, so it is counted there);
		// at the instance's next check (its own unlinked ones); when the instance terminates. A NinjaTrader clock step back of more
		// than 1 s ends it. No refusal by a gate ends it early: a host can refuse one side and send the other.
		// With no reservation anywhere (no limit set, the installed case) the order and terminate calls return before the lock.
		public const double ContractsReserveMs = 5000.0;
		private sealed class CtRes { public string Account, Id; public int Qty; public bool Micro; public DateTime At, LinkedAt, FilledAt; public object Order; }
		private static readonly object CtSync = new object();
		private static readonly List<CtRes> CtReserves = new List<CtRes>();
		private static volatile int CtCount;   // CtReserves.Count, written under CtSync; 0 lets the order and terminate calls skip the lock
		private static void CtPurgeLocked(DateTime now)
		{
			CtReserves.RemoveAll(r => now < r.At.AddSeconds(-1)
				|| (r.Order == null && r.FilledAt == DateTime.MinValue && (now - r.At).TotalMilliseconds >= ContractsReserveMs)
				|| (r.FilledAt != DateTime.MinValue && (now - r.FilledAt).TotalMilliseconds >= FillQuietMs)
				|| (r.Order != null && r.FilledAt == DateTime.MinValue && (now - r.LinkedAt).TotalMilliseconds >= ContractsReserveMs));
			CtCount = CtReserves.Count;
		}
		// One atomic decision. minis / micros: the caller's snapshot of the account (positions plus working entry orders, OCO legs
		// once); counted: the order objects that snapshot counted as working entries; q / micro: this entry. Returns null and
		// records the reservation when the entry fits, otherwise the limit it breaks; totals are the counts the decision used.
		public static string ContractsTryReserve(string accountName, string id, int minis, int micros, ICollection<object> counted, int q, bool micro,
			int maxMini, int maxMicro, DateTime now, out int totMinis, out int totMicros, out int reservedOthers)
		{
			string acct = accountName ?? "";
			lock (CtSync)
			{
				CtPurgeLocked(now);
				CtReserves.RemoveAll(r => r.Id == id && r.Order == null && r.FilledAt == DateTime.MinValue);   // this instance's earlier check that sent nothing
				reservedOthers = 0;
				foreach (CtRes r in CtReserves)
				{
					if (r.Account != acct) continue;
					if (r.Order != null && r.FilledAt == DateTime.MinValue && counted != null && counted.Contains(r.Order)) continue;   // the snapshot counts it
					if (r.Micro) micros += r.Qty; else minis += r.Qty;
					reservedOthers += r.Qty;
				}
				if (micro) micros += q; else minis += q;
				totMinis = minis; totMicros = micros;
				int eq = minis * 10 + micros;
				string why = null;
				if (maxMini > 0 && (minis > maxMini || eq > 10 * maxMini)) why = "max_minis " + maxMini;
				else if (maxMicro > 0 && (micros > maxMicro || eq > maxMicro)) why = "max_micros " + maxMicro;
				if (why == null && q > 0) CtReserves.Add(new CtRes { Account = acct, Id = id, Qty = q, Micro = micro, At = now });
				CtCount = CtReserves.Count;
				return why;
			}
		}
		// An entry order of instance id reported by NinjaTrader (OnOrderUpdate). filled = filled, or ended with a part filled;
		// gone = rejected or cancelled with nothing filled. A live (not terminal) report of an order that has no reservation yet
		// links it to the instance's oldest unlinked reservation; a terminal report never links (a late Cancelled
		// of an earlier order must not take and end the reservation of the entry just sent). A fill of an order with no
		// reservation of its own (the other OCO leg of the same entry) starts the fill window of the instance's linked reservations,
		// so the leg that is then cancelled does not end them before the account shows the fill. Orders on accounts without a limit
		// find no reservation and change nothing.
		public static void ContractsOnOrder(string id, object order, bool filled, bool gone, DateTime now)
		{
			if (order == null || CtCount == 0) return;
			lock (CtSync)
			{
				CtRes r = CtReserves.Find(x => x.Id == id && ReferenceEquals(x.Order, order));
				if (r == null)
				{
					if (filled) { foreach (CtRes x in CtReserves) if (x.Id == id && x.Order != null && x.FilledAt == DateTime.MinValue) x.FilledAt = now; return; }
					if (gone) return;
					r = CtReserves.Find(x => x.Id == id && x.Order == null);
					if (r == null) return;
					r.Order = order; r.LinkedAt = now;
					return;
				}
				if (filled) { if (r.FilledAt == DateTime.MinValue) r.FilledAt = now; }
				else if (gone && r.FilledAt == DateTime.MinValue) CtReserves.Remove(r);
				CtCount = CtReserves.Count;
			}
		}
		public static void ContractsRemove(string id)   // instance terminated
		{
			if (CtCount == 0) return;
			lock (CtSync) { CtReserves.RemoveAll(r => r.Id == id); CtCount = CtReserves.Count; }
		}
		public static int ContractsReserved(string accountName, DateTime now)   // tests and the Output line: contracts held in reservations
		{
			lock (CtSync) { CtPurgeLocked(now); int n = 0; foreach (CtRes r in CtReserves) if (r.Account == (accountName ?? "")) n += r.Qty; return n; }
		}

		// Tests only.
		public static void ResetForTests()
		{
			lock (Sync) { Holders.Clear(); Days.Clear(); Caps.Clear(); Lims.Clear(); Latches.Clear(); AlertKeys.Clear(); LastFill.Clear(); HeldSince.Clear(); HeldLast.Clear(); }
			lock (CtSync) { CtReserves.Clear(); CtCount = 0; }
		}

		public static int HolderCount { get { lock (Sync) return Holders.Count; } }
	}

	// =================================================================================================================
	// Optional runtime settings file. One reader for every guarded instance in this NinjaTrader process. The path is fixed
	// (PropGuardSettings.FilePath). The file is only READ here (shared read mode), never written. Nothing in this class acts
	// on orders; PropGuardStrategy decides what the values mean (stricter of file and screen, timing rules) and reads them
	// only in realtime, so historical bars and backtests never see the file.
	// Strict format "propguard-settings-1": whole-file reject on any unknown or duplicate key, missing required key, bad or
	// out of range value, missing end line, or changed content without a higher version. Nothing is guessed and no default is
	// filled in. The same rules are implemented in tools/propguard_settings_edit.py; both are tested against tests/fixtures.
	// =================================================================================================================
	public sealed class PropGuardAccountSettings
	{
		public string Name, Stage, FirmProfile = "";
		public double DailyLossStop, SoftStop, Cap;
		public bool Spares, HedgeGuard;
		public int FlatBy, SessionStart, MaxMinis, MaxMicros;         // HHmmss ET; FlatBy 0 = off; Max 0 = no limit
		public readonly Dictionary<string, string> FamilyAdd = new Dictionary<string, string>();   // instrument root -> family
		public readonly List<string> Info = new List<string>();
	}
	public sealed class PropGuardStrategySettings
	{
		public string Name;
		public bool Pause;
		public int SizeEvaluation = -1, SizeFunded = -1, SizeAfterPayout = -1, Stale;   // Stale 0 = not set
		public int Size(string stage) { return stage == "evaluation" ? SizeEvaluation : stage == "funded" ? SizeFunded : SizeAfterPayout; }
	}
	public sealed class PropGuardFile
	{
		public string Sha256, EditedBy, EditedAt, Note = "";
		public long Version;
		public bool PauseAll, CalendarGuard;
		public int RollAlertDays;
		public readonly Dictionary<int, int> ExtraDays = new Dictionary<int, int>();             // yyyyMMdd -> HHmm close ET (0 = closed)
		public readonly Dictionary<string, string> Expected = new Dictionary<string, string>();  // root -> contract (normalized)
		public readonly Dictionary<string, DateTime> RollDates = new Dictionary<string, DateTime>();
		public readonly Dictionary<string, PropGuardAccountSettings> Accounts = new Dictionary<string, PropGuardAccountSettings>(StringComparer.OrdinalIgnoreCase);
		public readonly Dictionary<string, PropGuardStrategySettings> Strategies = new Dictionary<string, PropGuardStrategySettings>();
		public PropGuardAccountSettings Account(string name) { PropGuardAccountSettings a; return name != null && Accounts.TryGetValue(name, out a) ? a : null; }
		public PropGuardStrategySettings Strategy(string name) { PropGuardStrategySettings s; return name != null && Strategies.TryGetValue(name, out s) ? s : null; }
	}

	public static class PropGuardSettings
	{
		// One fixed place per Windows user: Documents\NinjaTrader 8\PropGuard\propguard_settings.txt. No screen setting can point a
		// strategy at another file.
		public static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NinjaTrader 8", "PropGuard", "propguard_settings.txt");
		public const string Format = "propguard-settings-1";
		public const double PollSeconds = 10.0;
		public const int MaxBytes = 65536;

		private static readonly object Sync = new object();
#pragma warning disable 0649   // assigned only by the unit tests; in NinjaTrader it stays null
		internal static string PathForTests;                 // tests only (same assembly); NinjaTrader always reads FilePath
#pragma warning restore 0649
		private static DateTime lastPollUtc = DateTime.MinValue, lastWriteUtc = DateTime.MinValue;
		private static long lastLen = -1;
		private static PropGuardFile good;                       // last accepted file (kept while a later file is rejected)
		private static string error = "not read yet";        // null = the file on disk is the accepted one
		private static int generation = 1;                   // +1 whenever good or error changes
		private static long acceptedVersion = -1;
		private static string acceptedSha;

		// Polls at most every PollSeconds (any instance's check calls it). Re-reads when the write time or length changed, and on
		// every poll while the current file is rejected (a read during a Notepad save sees half a file: the next poll reads it whole).
		public static void Poll(DateTime nowUtc)   // any clock: only the time between two polls matters
		{
			lock (Sync)
			{
				if (lastPollUtc != DateTime.MinValue && (nowUtc - lastPollUtc).TotalSeconds < PollSeconds && (nowUtc - lastPollUtc).TotalSeconds >= 0) return;
				lastPollUtc = nowUtc;
				string p = PathForTests ?? FilePath;
				try
				{
					FileInfo fi = new FileInfo(p);
					if (!fi.Exists) { SetError("file missing: " + p); lastLen = -1; return; }
					if (error == null && fi.LastWriteTimeUtc == lastWriteUtc && fi.Length == lastLen) return;
					byte[] b;
					using (FileStream fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
					{
						if (fs.Length > MaxBytes) { SetError("file larger than " + MaxBytes + " bytes"); return; }
						b = new byte[fs.Length]; int n = 0;
						while (n < b.Length) { int r = fs.Read(b, n, b.Length - n); if (r <= 0) break; n += r; }
						if (n < b.Length) Array.Resize(ref b, n);
					}
					lastWriteUtc = fi.LastWriteTimeUtc; lastLen = fi.Length;
					Accept(b);
				}
				catch (Exception ex) { SetError("cannot read " + p + ": " + ex.GetType().Name + ": " + ex.Message); }
			}
		}
		private static void Accept(byte[] b)   // under Sync
		{
			string err;
			PropGuardFile f = Parse(b, out err);
			if (f == null) { SetError(err); return; }
			if (f.Sha256 == acceptedSha) { SetError(null); return; }
			if (acceptedVersion >= 0 && f.Version <= acceptedVersion)
			{ SetError("content changed but version " + f.Version + " is not higher than the accepted version " + acceptedVersion + " (raise version on every edit)"); return; }
			good = f; acceptedVersion = f.Version; acceptedSha = f.Sha256; error = null; generation++;
		}
		private static void SetError(string e) { if (error != e) { error = e; generation++; } }
		// One pop-up per key for every instance (keys carry the generation, so: once per file change). Not cleared by PropGuardShared.
		private static readonly HashSet<string> alertKeys = new HashSet<string>();
		public static bool AlertFirst(string key) { lock (Sync) { if (alertKeys.Count > 1000) alertKeys.Clear(); return alertKeys.Add(key); } }
		public static void Snapshot(out PropGuardFile file, out string err, out int gen) { lock (Sync) { file = good; err = error; gen = generation; } }
		internal static void ResetForTests()
		{
			lock (Sync) { lastPollUtc = DateTime.MinValue; lastWriteUtc = DateTime.MinValue; lastLen = -1; good = null; error = "not read yet"; generation++; acceptedVersion = -1; acceptedSha = null; }
		}

		// ---- parser (no state; returns null and "line N: reason" on the first problem) ----
		private sealed class Bad : Exception { public Bad(string m) : base(m) { } }
		public static PropGuardFile Parse(byte[] bytes, out string error)
		{
			error = null;
			try { return ParseOrThrow(bytes); }
			catch (Bad b) { error = b.Message; return null; }
		}
		private static string Hex(byte[] h) { StringBuilder sb = new StringBuilder(); foreach (byte x in h) sb.Append(x.ToString("x2")); return sb.ToString(); }
		private static PropGuardFile ParseOrThrow(byte[] bytes)
		{
			if (bytes == null || bytes.Length == 0) throw new Bad("line 1: the file is empty");
			if (bytes.Length > MaxBytes) throw new Bad("line 1: file larger than " + MaxBytes + " bytes");
			PropGuardFile f = new PropGuardFile();
			using (SHA256 sha = SHA256.Create()) f.Sha256 = Hex(sha.ComputeHash(bytes));
			string text;
			try { text = new UTF8Encoding(false, true).GetString(bytes); }
			catch (Exception) { throw new Bad("line 1: the file is not UTF-8 text"); }
			if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
			string[] lines = text.Split('\n');
			string section = "";                                // "" = header, "all", "account X", "strategy X"
			PropGuardAccountSettings acc = null; PropGuardStrategySettings st = null;
			HashSet<string> keys = new HashSet<string>();       // keys seen in the current section
			HashSet<string> sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			HashSet<string> header = new HashSet<string>(), all = null;
			int endLine = 0, rollLine = 0;
			for (int i = 0; i < lines.Length; i++)
			{
				int ln = i + 1;
				string raw = lines[i].TrimEnd('\r');
				int hash = raw.IndexOf('#');
				string l = (hash >= 0 ? raw.Substring(0, hash) : raw).Trim();
				if (l.Length == 0) continue;
				if (endLine > 0) throw new Bad("line " + ln + ": text after the end line (line " + endLine + ")");
				if (l.StartsWith("["))
				{
					if (!l.EndsWith("]")) throw new Bad("line " + ln + ": a section header must end with ]");
					string h = Regex.Replace(l.Substring(1, l.Length - 2).Trim(), @"\s+", " ");
					if (!sections.Add(h)) throw new Bad("line " + ln + ": section [" + h + "] appears twice");
					CloseSection(section, keys, acc, st, ln);
					keys = new HashSet<string>(); acc = null; st = null;
					if (section == "") Require(header, new[] { "format", "version", "edited_by", "edited_at" }, "the header (before the first section)", ln);
					if (h == "all") { section = "all"; all = keys; }
					else if (h.StartsWith("account "))
					{
						string n = h.Substring(8).Trim();
						if (!Regex.IsMatch(n, @"^[A-Za-z0-9_.\-]{1,40}$")) throw new Bad("line " + ln + ": account name '" + n + "' is not valid");
						acc = new PropGuardAccountSettings { Name = n }; f.Accounts[n] = acc; section = "account";
					}
					else if (h.StartsWith("strategy "))
					{
						string n = h.Substring(9).Trim();
						if (!Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_]{0,63}$")) throw new Bad("line " + ln + ": strategy name '" + n + "' is not valid (use the strategy's class name, for example GuardedSmaCross)");
						st = new PropGuardStrategySettings { Name = n }; f.Strategies[n] = st; section = "strategy";
					}
					else throw new Bad("line " + ln + ": unknown section [" + h + "]");
					continue;
				}
				int eq = l.IndexOf('=');
				if (eq <= 0) throw new Bad("line " + ln + ": expected 'key = value'");
				string key = Regex.Replace(l.Substring(0, eq).Trim(), @"\s+", " ");
				string val = l.Substring(eq + 1).Trim();
				if (key == "end")
				{
					if (val != Format) throw new Bad("line " + ln + ": the end line must be 'end = " + Format + "'");
					endLine = ln; continue;
				}
				HashSet<string> seen = section == "" ? header : keys;
				if (!seen.Add(key)) throw new Bad("line " + ln + ": '" + key + "' appears twice in this section");
				if (section == "") HeaderKey(f, key, val, ln);
				else if (section == "all") { if (AllKey(f, key, val, ln) && rollLine == 0) rollLine = ln; }
				else if (section == "account") AccountKey(acc, key, val, ln);
				else StrategyKey(st, key, val, ln);
			}
			int last = lines.Length;
			if (endLine == 0) throw new Bad("line " + last + ": no end line 'end = " + Format + "' (the file may be cut short or still being saved)");
			CloseSection(section, keys, acc, st, endLine);
			if (section == "") Require(header, new[] { "format", "version", "edited_by", "edited_at" }, "the header", endLine);
			if (all == null) throw new Bad("line " + endLine + ": no [all] section");
			Require(all, new[] { "pause_all", "calendar_guard" }, "[all]", endLine);
			if (f.RollDates.Count > 0 && f.RollAlertDays == 0) throw new Bad("line " + rollLine + ": roll_date needs roll_alert_days (1 to 30) in [all]");
			return f;
		}
		private static void Require(HashSet<string> have, string[] need, string where, int ln)
		{
			foreach (string k in need) if (!have.Contains(k)) throw new Bad("line " + ln + ": '" + k + "' is missing in " + where);
		}
		private static void CloseSection(string section, HashSet<string> keys, PropGuardAccountSettings a, PropGuardStrategySettings s, int ln)
		{
			if (section == "account")
			{
				Require(keys, new[] { "stage", "daily_loss_stop", "soft_stop", "soft_stop_spares_traded", "portfolio_loss_cap", "flat_by", "session_start", "max_minis", "max_micros", "hedge_guard" }, "[account " + a.Name + "]", ln);
				if (a.FlatBy > 0 && a.SessionStart <= a.FlatBy) throw new Bad("line " + ln + ": in [account " + a.Name + "] session_start must be later than flat_by");
			}
			else if (section == "strategy")
				Require(keys, new[] { "pause", "size evaluation", "size funded", "size after_payout" }, "[strategy " + s.Name + "]", ln);
		}
		private static Bad BadVal(int ln, string key, string val, string want) { return new Bad("line " + ln + ": " + key + " = '" + val + "' is not valid (" + want + ")"); }
		private static bool YesNo(string v, string key, int ln) { if (v == "yes") return true; if (v == "no") return false; throw BadVal(ln, key, v, "yes or no"); }
		private static bool OnOff(string v, string key, int ln) { if (v == "on") return true; if (v == "off") return false; throw BadVal(ln, key, v, "on or off"); }
		private static int Int(string v, string key, int ln, int lo, int hi)
		{
			int x;
			if (!Regex.IsMatch(v, @"^[0-9]{1,9}$") || !int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out x) || x < lo || x > hi) throw BadVal(ln, key, v, "a whole number from " + lo + " to " + hi);
			return x;
		}
		private static double Dollars(string v, string key, int ln, bool zeroOk)
		{
			string want = (zeroOk ? "0 or " : "") + "dollars from 100 to 100000, digits only, at most 2 decimals";
			if (!Regex.IsMatch(v, @"^[0-9]{1,6}(\.[0-9]{1,2})?$")) throw BadVal(ln, key, v, want);
			double x = double.Parse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
			if (zeroOk && x == 0) return 0;
			if (x < 100 || x > 100000) throw BadVal(ln, key, v, want);
			return x;
		}
		private static int Hms(string v, string key, int ln)   // HH:MM:SS -> HHmmss
		{
			Match m = Regex.Match(v, @"^([0-9]{2}):([0-9]{2}):([0-9]{2})$");
			if (!m.Success) throw BadVal(ln, key, v, "HH:MM:SS with colons, for example 16:45:00");
			int h = int.Parse(m.Groups[1].Value), mi = int.Parse(m.Groups[2].Value), s = int.Parse(m.Groups[3].Value);
			if (h > 23 || mi > 59 || s > 59) throw BadVal(ln, key, v, "a time from 00:00:00 to 23:59:59");
			return h * 10000 + mi * 100 + s;
		}
		private static DateTime Date(string v, string key, int ln)
		{
			DateTime d;
			if (!Regex.IsMatch(v, @"^[0-9]{4}-[0-9]{2}-[0-9]{2}$") || !DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) || d.Year < 2020 || d.Year > 2099)
				throw BadVal(ln, key, v, "a date YYYY-MM-DD from 2020 to 2099");
			return d;
		}
		private static string[] List(string v) { return v.Length == 0 ? new string[0] : v.Split(','); }
		private static string Root(string r, string key, string val, int ln)
		{
			string x = r.Trim();
			if (!Regex.IsMatch(x, @"^[A-Z0-9]{1,8}$")) throw BadVal(ln, key, val, "instrument roots in capitals, for example MNQ");
			return x;
		}
		private static string Text(string v, string key, int ln, int min, int max)
		{
			if (v.Length < min || v.Length > max) throw BadVal(ln, key, v, "text of " + min + " to " + max + " characters");
			return v;
		}
		private static readonly string[] Months = { "JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC" };
		// "MNQ DEC26" and "MNQ 12-26" name the same contract (NinjaTrader shows both forms in different places): compared as "MNQ 12-26".
		public static string NormContract(string c)
		{
			string x = Regex.Replace((c ?? "").Trim().ToUpperInvariant(), @"\s+", " ");
			Match m = Regex.Match(x, @"^(\S+) ([A-Z]{3})([0-9]{2})$");
			if (m.Success) { int k = Array.IndexOf(Months, m.Groups[2].Value); if (k >= 0) return m.Groups[1].Value + " " + (k + 1).ToString("00") + "-" + m.Groups[3].Value; }
			return x;
		}
		private static void HeaderKey(PropGuardFile f, string key, string v, int ln)
		{
			if (key == "format") { if (v != Format) throw BadVal(ln, key, v, Format); }
			else if (key == "version") { if (!Regex.IsMatch(v, @"^[0-9]{1,9}$") || long.Parse(v) < 1) throw BadVal(ln, key, v, "a whole number from 1, raised by 1 on every edit"); f.Version = long.Parse(v); }
			else if (key == "edited_by") f.EditedBy = Text(v, key, ln, 1, 40);
			else if (key == "edited_at")
			{
				DateTime d;
				if (!Regex.IsMatch(v, @"^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2} ET$") || !DateTime.TryParseExact(v.Substring(0, 16), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
					throw BadVal(ln, key, v, "YYYY-MM-DD HH:MM ET");
				f.EditedAt = v;
			}
			else if (key == "note") f.Note = Text(v, key, ln, 0, 200);
			else throw new Bad("line " + ln + ": unknown key '" + key + "' in the header");
		}
		private static bool AllKey(PropGuardFile f, string key, string v, int ln)   // true = a roll_date line
		{
			if (key == "pause_all") f.PauseAll = YesNo(v, key, ln);
			else if (key == "calendar_guard") f.CalendarGuard = OnOff(v, key, ln);
			else if (key == "extra_closed_days")
			{
				foreach (string d in List(v)) { DateTime x = Date(d.Trim(), key, ln); int k = x.Year * 10000 + x.Month * 100 + x.Day; if (f.ExtraDays.ContainsKey(k)) throw BadVal(ln, key, v, "each date once"); f.ExtraDays[k] = 0; }
			}
			else if (key == "extra_half_days")
			{
				foreach (string d in List(v))
				{
					string t = Regex.Replace(d.Trim(), @"\s+", " ");
					Match m = Regex.Match(t, @"^([0-9]{4}-[0-9]{2}-[0-9]{2}) ([0-9]{2}):([0-9]{2})$");
					if (!m.Success) throw BadVal(ln, key, v, "dates with the early close time in ET, for example 2026-12-24 13:00");
					DateTime x = Date(m.Groups[1].Value, key, ln);
					int hh = int.Parse(m.Groups[2].Value), mm = int.Parse(m.Groups[3].Value);
					if (hh > 23 || mm > 59 || hh * 100 + mm == 0) throw BadVal(ln, key, v, "a close time from 00:01 to 23:59");
					int k = x.Year * 10000 + x.Month * 100 + x.Day;
					if (f.ExtraDays.ContainsKey(k)) throw BadVal(ln, key, v, "each date once, in one of the two lists");
					f.ExtraDays[k] = hh * 100 + mm;
				}
			}
			else if (key.StartsWith("expected_contract "))
			{
				string r = Root(key.Substring(18), key, v, ln);
				string c = NormContract(Text(v, key, ln, 1, 40));
				if (!c.StartsWith(r + " ")) throw BadVal(ln, key, v, "a contract of " + r + ", for example " + r + " 03-27");
				f.Expected[r] = c;
			}
			else if (key.StartsWith("roll_date ")) { f.RollDates[Root(key.Substring(10), key, v, ln)] = Date(v, key, ln); return true; }
			else if (key == "roll_alert_days") f.RollAlertDays = Int(v, key, ln, 1, 30);
			else throw new Bad("line " + ln + ": unknown key '" + key + "' in [all]");
			return false;
		}
		private static void AccountKey(PropGuardAccountSettings a, string key, string v, int ln)
		{
			if (key == "stage") { if (v != "evaluation" && v != "funded" && v != "after_payout") throw BadVal(ln, key, v, "evaluation, funded or after_payout"); a.Stage = v; }
			else if (key == "daily_loss_stop") a.DailyLossStop = Dollars(v, key, ln, false);
			else if (key == "soft_stop") a.SoftStop = Dollars(v, key, ln, true);
			else if (key == "portfolio_loss_cap") a.Cap = Dollars(v, key, ln, true);
			else if (key == "soft_stop_spares_traded") a.Spares = YesNo(v, key, ln);
			else if (key == "flat_by") a.FlatBy = v == "off" ? 0 : Hms(v, key, ln);
			else if (key == "session_start") { a.SessionStart = Hms(v, key, ln); if (a.SessionStart < 120000) throw BadVal(ln, key, v, "12:00:00 to 23:59:59"); }
			else if (key == "max_minis") a.MaxMinis = Int(v, key, ln, 0, 200);
			else if (key == "max_micros") a.MaxMicros = Int(v, key, ln, 0, 200);
			else if (key == "hedge_guard") { if (v != "on") throw BadVal(ln, key, v, "on; the file cannot turn the hedge guard off"); a.HedgeGuard = true; }
			else if (key.StartsWith("hedge_family_add "))
			{
				string fam = key.Substring(17).Trim();
				if (!Regex.IsMatch(fam, @"^[A-Z]{2,8}$")) throw BadVal(ln, key, v, "a family name in capitals, for example IDX");
				foreach (string r0 in List(v))
				{
					string r = Root(r0, key, v, ln);
					string builtIn = PropGuardShared.Family(r);
					if (builtIn != r && builtIn != fam) throw BadVal(ln, key, v, r + " is in family " + builtIn + " in code; a file can only add, never move");
					if (a.FamilyAdd.ContainsKey(r)) throw BadVal(ln, key, v, "each root once");
					a.FamilyAdd[r] = fam;
				}
			}
			else if (key == "firm_profile") a.FirmProfile = Text(v, key, ln, 0, 60);
			else if (Regex.IsMatch(key, @"^info_[a-z0-9_]{1,30}$")) a.Info.Add(key + " = " + Text(v, key, ln, 0, 120));
			else throw new Bad("line " + ln + ": unknown key '" + key + "' in [account " + a.Name + "]");
		}
		private static void StrategyKey(PropGuardStrategySettings s, string key, string v, int ln)
		{
			if (key == "pause") s.Pause = YesNo(v, key, ln);
			else if (key == "size evaluation") s.SizeEvaluation = Int(v, key, ln, 0, 10);
			else if (key == "size funded") s.SizeFunded = Int(v, key, ln, 0, 10);
			else if (key == "size after_payout") s.SizeAfterPayout = Int(v, key, ln, 0, 10);
			else if (key == "stale_data_seconds") s.Stale = Int(v, key, ln, 5, 3600);
			else throw new Bad("line " + ln + ": unknown key '" + key + "' in [strategy " + s.Name + "]");
		}
	}
}
