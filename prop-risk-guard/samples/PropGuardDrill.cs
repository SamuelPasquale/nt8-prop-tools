// =====================================================================================================================
// PropGuardDrill.cs - a DRILL strategy, not a trading strategy. Part of nt8-prop-tools / prop-risk-guard. MIT License.
// Purpose : prove on a simulation account, in about five minutes, that the guard's hard block flattens a managed-order
//           position that has a working SetStopLoss stop and SetProfitTarget target, and that the hedge guard skips an
//           opposite entry in the same product family (run a second instance on the other side).
// What it does once enabled, in realtime only: at the close of a 1-minute bar it sends ONE market entry of 1 contract on
//           DrillSide (through PgEntriesAllowed and PgHedgeOk like any guarded strategy) with a stop and a target
//           BracketTicks away; FlattenAfterSeconds after the entry fill, at the next bar close, it calls the guard's hard
//           block (one "PROPGUARD BLOCK: DrillFlatten" Alert), which must cancel and flatten. It never enters twice.
//           Remove the instance after the drill.
// Safety  : it trades only on the account named in DrillAccount, and only if that name starts with Sim, DEMO or Playback.
// Primary series: 1-minute bars of the instrument to trade (for example MNQ or MES), Calculate.OnBarClose.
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
	public class PropGuardDrill : PropGuardStrategy
	{
		private bool entered, drillBlocked, refusedLogged;
		private DateTime fillEt = DateTime.MinValue;
		private Order entryOrder;

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Prop Risk Guard drill (sim only): one 1-contract entry, then a forced protection flatten. Not a trading strategy.";
				Name = "PropGuardDrill";
				Calculate = Calculate.OnBarClose;
				EntriesPerDirection = 1;
				EntryHandling = EntryHandling.AllEntries;
				IsExitOnSessionCloseStrategy = true;
				ExitOnSessionCloseSeconds = 30;
				TimeInForce = TimeInForce.Day;
				TraceOrders = true;                  // the drill is the place to see NinjaTrader's own order trace in the Output window
				StopTargetHandling = StopTargetHandling.PerEntryExecution;
				BarsRequiredToTrade = 0;
				DrillAccount = "Sim101";
				DrillSide = 1;
				BracketTicks = 200;
				FlattenAfterSeconds = 90;
			}
			else if (State == State.Configure)
			{
				PgInit();
			}
			else if (State == State.Terminated)
			{
				PgTerminated();
			}
		}

		protected override int PgNextEntryQty() { return 1; }   // the drill always trades 1

		private bool AccountOk()
		{
			// Only an account that is named in DrillAccount AND looks like a simulation account (name starts with Sim, DEMO or
			// Playback), and only with a side chosen.
			bool ok = Account != null && PgSimAccountName(Account.Name) && Account.Name == (DrillAccount ?? "").Trim() && DrillSide != 0;
			if (!ok && !refusedLogged)
			{
				refusedLogged = true;
				PgNote("PROPGUARD DRILL refused: account " + (Account == null ? "none" : Account.Name) + " must equal DrillAccount (" + DrillAccount + "), start with Sim, DEMO or Playback, and DrillSide (" + DrillSide + ") must be 1 or -1; no order will be sent", LogLevel.Warning);
			}
			return ok;
		}

		protected override void OnBarUpdate()
		{
			if (BarsInProgress != 0) return;
			DateTime etEnd = PgToEt(Time[0]);
			PgOnBar(etEnd);
			if (State != State.Realtime || !AccountOk()) return;
			if (BarsPeriod.BarsPeriodType != BarsPeriodType.Minute || BarsPeriod.Value != 1) return;
			DrillTimer(etEnd);

			if (!entered && Positions[0].MarketPosition == MarketPosition.Flat && PgEntriesAllowed(etEnd) && PgHedgeOk(DrillSide > 0 ? 1 : -1, false, etEnd))
			{
				entered = true;
				string name = DrillSide > 0 ? "DRILL_L" : "DRILL_S";
				SetStopLoss(name, CalculationMode.Ticks, BracketTicks, false);
				SetProfitTarget(name, CalculationMode.Ticks, BracketTicks);
				PgNote("PROPGUARD DRILL " + etEnd.ToString("HH:mm:ss") + " ET: entering " + (DrillSide > 0 ? "long" : "short") + " 1 at market, stop and target " + BracketTicks + " ticks away; protection flatten in " + FlattenAfterSeconds + " s", LogLevel.Information);
				if (DrillSide > 0) EnterLong(0, 1, name); else EnterShort(0, 1, name);
			}
		}

		protected override void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
			MarketPosition marketPosition, string orderId, DateTime time)
		{
			if (execution.Order == null) return;
			if ((execution.Order.Name == "DRILL_L" || execution.Order.Name == "DRILL_S") && fillEt == DateTime.MinValue)
			{
				fillEt = PgToEt(time);
				PgNote("PROPGUARD DRILL: entry filled at " + price + "; Set-method stop and target should now be working", LogLevel.Information);
			}
			else if (execution.Order.Name == "PG_Flat")
				PgNote("PROPGUARD DRILL RESULT: PG_Flat filled at " + price + ", position now " + Positions[0].MarketPosition + ". Flatten path OK if this says Flat and the stop and target show Cancelled.", LogLevel.Information);
		}

		protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled, double averageFillPrice,
			OrderState orderState, DateTime time, ErrorCode error, string comment)
		{
			if (order.Name == "DRILL_L" || order.Name == "DRILL_S") entryOrder = order;
			PgOnOrder(order, PgToEt(time));
		}

		// The forced flatten: at the first 1-minute bar close at least FlattenAfterSeconds after the entry fill.
		private void DrillTimer(DateTime et)
		{
			if (drillBlocked || fillEt == DateTime.MinValue || Positions[0].MarketPosition == MarketPosition.Flat) return;
			if ((et - fillEt).TotalSeconds < FlattenAfterSeconds) return;
			drillBlocked = true;
			PgBlock(et, "DrillFlatten");
		}

		#region Properties
		[NinjaScriptProperty, Display(Name = "DrillAccount (orders only on this account)", Order = 1, GroupName = "Drill")]
		public string DrillAccount { get; set; }
		[NinjaScriptProperty, Range(-1, 1), Display(Name = "DrillSide (1 long, -1 short; 0 refused)", Order = 2, GroupName = "Drill")]
		public int DrillSide { get; set; }
		[NinjaScriptProperty, Range(20, 2000), Display(Name = "BracketTicks (stop and target distance)", Order = 3, GroupName = "Drill")]
		public int BracketTicks { get; set; }
		[NinjaScriptProperty, Range(5, 3600), Display(Name = "FlattenAfterSeconds (after the entry fill)", Order = 4, GroupName = "Drill")]
		public int FlattenAfterSeconds { get; set; }
		#endregion
	}
}
