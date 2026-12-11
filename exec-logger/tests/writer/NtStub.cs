// A stand-in for the few NinjaTrader 8 types ExecLogger.cs touches, so the file compiles and its NinjaTrader-free writer
// (ExecLogWriter) can be tested with a normal .NET SDK. NOT NinjaTrader.
using System;
using System.Collections.Generic;

namespace NinjaTrader.Cbi
{
	public enum MarketPosition { Flat, Long, Short }
	public enum OrderAction { Buy, BuyToCover, Sell, SellShort }
	public class Instrument { public string FullName = ""; }
	public class Order
	{
		public OrderAction OrderAction;
		public NinjaTrader.NinjaScript.StrategyBase GetOwnerStrategy() { return null; }
	}
	public class Execution
	{
		public Instrument Instrument; public Account Account; public Order Order; public MarketPosition MarketPosition;
		public bool IsEntryStrategy, IsExitStrategy; public int Quantity; public double Price, Commission; public DateTime Time;
		public string ExecutionId = "", OrderId = "", Name = "";
	}
	public class ExecutionEventArgs : EventArgs { public Execution Execution; }
	public class Account
	{
		public static readonly List<Account> All = new List<Account>();
		public string Name = "";
		public event EventHandler<ExecutionEventArgs> ExecutionUpdate;
		public void Raise(Execution x) { var h = ExecutionUpdate; if (h != null) h(this, new ExecutionEventArgs { Execution = x }); }
	}
}

namespace NinjaTrader.NinjaScript
{
	public enum State { SetDefaults, Configure, Active, DataLoaded, Historical, Transition, Realtime, Terminated }
	public class StrategyBase { public string Name = ""; }
	namespace AddOns { }
	public abstract class AddOnBase
	{
		public string Name, Description;
		public State State;
		protected virtual void OnStateChange() { }
		protected void Print(object o) { }
	}
}
