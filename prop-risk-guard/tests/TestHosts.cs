// TestHosts.cs: two minimal strategies derived from PropGuardStrategy for the tests (tests only; not for NinjaTrader).
using System;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;

namespace NinjaTrader.NinjaScript.Strategies
{
	public class TestHost : PropGuardStrategy
	{
		public int BaseQuantity = 1;
		protected override void OnStateChange()
		{
			if (State == State.SetDefaults) { Name = GetType().Name; DailyLossStop = 1000; StaleDataSeconds = 60; UseSettingsFile = true; }
			else if (State == State.Configure) PgInit();
			else if (State == State.Terminated) PgTerminated();
		}
		protected override int PgNextEntryQty() { return BaseQuantity * PgSizeMult(); }
		protected override void OnBarUpdate() { if (BarsInProgress == 0) PgOnBar(PgToEt(Time[0])); }
		protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled, double averageFillPrice,
			OrderState orderState, DateTime time, ErrorCode error, string comment) { PgOnOrder(order, PgToEt(time)); }
		// what a host does at a signal: both gates, then a market entry
		public bool TryEnter(int side, DateTime et)
		{
			if (!PgEntriesAllowed(et) || !PgHedgeOk(side, false, et)) return false;
			if (side > 0) EnterLong(0, PgNextEntryQty(), "T_L"); else EnterShort(0, PgNextEntryQty(), "T_S");
			return true;
		}
	}
	public class TestHostB : TestHost { }
}
