// =====================================================================================================================
// GuardedSmaCross.cs - a plain moving-average crossover that shows how a strategy uses PropGuardStrategy.
// Part of nt8-prop-tools / prop-risk-guard. MIT License. This is a wiring example, NOT a profitable strategy and not
// trading advice. Run it on a simulation account.
// Needs PropGuardStrategy.cs and PropGuardShared.cs in the same Strategies folder.
// Rules: on each primary bar close, long when the fast SMA crosses above the slow SMA, short when it crosses below;
// stop and target in ticks through SetStopLoss / SetProfitTarget; one position at a time.
// =====================================================================================================================
#region Using declarations
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
	public class GuardedSmaCross : PropGuardStrategy
	{
		private double fastSum, slowSum, prevFast = double.NaN, prevSlow = double.NaN;
		private readonly System.Collections.Generic.Queue<double> fastQ = new System.Collections.Generic.Queue<double>(), slowQ = new System.Collections.Generic.Queue<double>();

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Moving-average crossover wired to Prop Risk Guard. A wiring example, not a profitable strategy.";
				Name = "GuardedSmaCross";
				Calculate = Calculate.OnBarClose;
				EntriesPerDirection = 1;
				EntryHandling = EntryHandling.AllEntries;
				IsExitOnSessionCloseStrategy = true;
				ExitOnSessionCloseSeconds = 30;
				BarsRequiredToTrade = 0;
				Fast = 10;
				Slow = 30;
				StopTicks = 40;
				TargetTicks = 80;
				BaseQuantity = 1;
			}
			else if (State == State.Configure)
			{
				PgInit();                                   // 1. guard set-up
			}
			else if (State == State.Terminated)
			{
				PgTerminated();                             // 2. guard tear-down
			}
		}

		// The quantity of the next entry: the max contracts rule needs it before the order is sent.
		protected override int PgNextEntryQty() { return BaseQuantity * PgSizeMult(); }

		protected override void OnBarUpdate()
		{
			if (BarsInProgress != 0) return;
			DateTime etBarEnd = PgToEt(Time[0]);
			PgOnBar(etBarEnd);                              // 3. first thing on every primary bar

			// plain rolling SMAs of the close (kept local so the example has no indicator dependency)
			double c = Close[0];
			fastQ.Enqueue(c); fastSum += c; if (fastQ.Count > Fast) fastSum -= fastQ.Dequeue();
			slowQ.Enqueue(c); slowSum += c; if (slowQ.Count > Slow) slowSum -= slowQ.Dequeue();
			if (slowQ.Count < Slow) return;
			double fast = fastSum / fastQ.Count, slow = slowSum / slowQ.Count;
			bool up = !double.IsNaN(prevFast) && prevFast <= prevSlow && fast > slow;
			bool down = !double.IsNaN(prevFast) && prevFast >= prevSlow && fast < slow;
			prevFast = fast; prevSlow = slow;

			if (Positions[0].MarketPosition != MarketPosition.Flat || (!up && !down)) return;
			int side = up ? 1 : -1;
			// 4. both gates before the entry: PgEntriesAllowed first, PgHedgeOk last (false = a market entry)
			if (!PgEntriesAllowed(etBarEnd) || !PgHedgeOk(side, false, etBarEnd)) return;
			string name = up ? "SMA_L" : "SMA_S";
			SetStopLoss(name, CalculationMode.Ticks, StopTicks, false);
			SetProfitTarget(name, CalculationMode.Ticks, TargetTicks);
			if (up) EnterLong(0, PgNextEntryQty(), name); else EnterShort(0, PgNextEntryQty(), name);
		}

		protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled, double averageFillPrice,
			OrderState orderState, DateTime time, ErrorCode error, string comment)
		{
			PgOnOrder(order, PgToEt(time));                 // 5. every order update goes to the guard
		}

		#region Properties
		[NinjaScriptProperty, Range(1, 500), Display(Name = "Fast (bars)", Order = 1, GroupName = "SMA cross")]
		public int Fast { get; set; }
		[NinjaScriptProperty, Range(2, 1000), Display(Name = "Slow (bars)", Order = 2, GroupName = "SMA cross")]
		public int Slow { get; set; }
		[NinjaScriptProperty, Range(1, 5000), Display(Name = "StopTicks", Order = 3, GroupName = "SMA cross")]
		public int StopTicks { get; set; }
		[NinjaScriptProperty, Range(1, 5000), Display(Name = "TargetTicks", Order = 4, GroupName = "SMA cross")]
		public int TargetTicks { get; set; }
		[NinjaScriptProperty, Range(1, 100), Display(Name = "BaseQuantity (contracts before SizeMultiplier)", Order = 5, GroupName = "SMA cross")]
		public int BaseQuantity { get; set; }
		#endregion
	}
}
