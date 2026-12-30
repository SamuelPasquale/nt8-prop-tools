// NtStub.cs - a stand-in for the part of the NinjaTrader 8 API that Prop Risk Guard uses. NOT NinjaTrader.
// Purpose 1: type-check the guard and the samples with a real C# compiler in CI (signatures written from the NinjaTrader 8
//            help guide; a pass here proves syntax and internal consistency, not that NinjaTrader's own compile passes).
// Purpose 2: a controllable fake for the tests: orders are recorded, nothing fills by itself; a test sets positions, account
//            P&L and order states.
// One NinjaTrader rule is modelled: a managed exit whose fromEntrySignal names an entry that is not open is ignored (no order).
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace NinjaTrader.Core
{
	public class GeneralOptionsT { public TimeZoneInfo TimeZoneInfo = TimeZoneInfo.Utc; }
	public static class Globals
	{
		public static GeneralOptionsT GeneralOptions = new GeneralOptionsT();
		public static DateTime Now = new DateTime(2026, 11, 26, 12, 0, 0);
	}
}

namespace NinjaTrader.Cbi
{
	public enum MarketPosition { Flat, Long, Short }
	public enum OrderState { Initialized, Submitted, Accepted, Working, PartFilled, Filled, Cancelled, CancelPending, CancelSubmitted, ChangePending, ChangeSubmitted, Rejected, TriggerPending, Unknown }
	public enum OrderAction { Buy, BuyToCover, Sell, SellShort }
	public enum OrderType { Limit, Market, MIT, StopMarket, StopLimit }
	public enum AccountItem { RealizedProfitLoss, UnrealizedProfitLoss }
	public enum Currency { UsDollar }
	public enum ErrorCode { NoError, OrderRejected, UnableToChangeOrder, UnableToCancelOrder }
	public enum TimeInForce { Day, Gtc }
	public enum LogLevel { Information, Warning, Error, Alert }
	public class Order
	{
		public string Name = "", FromEntrySignal = "", Oco = "";
		public OrderState OrderState = OrderState.Submitted;
		public OrderAction OrderAction;
		public OrderType OrderType;
		public int Quantity, Filled;
		public double AverageFillPrice, StopPrice, LimitPrice;
		public Instrument Instrument;
		public bool IsMarket { get { return OrderType == OrderType.Market; } }
	}
	public class Execution { public Order Order; }
	public class ExecutionEventArgs : EventArgs { public Execution Execution; public DateTime Time; }
	public class MasterInstrument
	{
		public string Name = "MNQ";
		public double TickSize = 0.25;
		public double RoundToTickSize(double p) { return Math.Round(p / TickSize, MidpointRounding.AwayFromZero) * TickSize; }
		public DateTime GetNextExpiry(DateTime t) { return t; }
	}
	public class Instrument
	{
		public MasterInstrument MasterInstrument = new MasterInstrument();
		public string FullName = "MNQ DEC26";
		public DateTime Expiry = new DateTime(2026, 12, 1);
	}
	public class Position
	{
		public MarketPosition MarketPosition = MarketPosition.Flat;
		public int Quantity;
		public double AveragePrice;
		public Instrument Instrument = new Instrument();
	}
	public class Account
	{
		public string Name = "TESTACCT";
		public double Realized, Unrealized;
		public List<Position> Positions = new List<Position>();
		public List<Order> Orders = new List<Order>();   // the account's orders (all holders)
		public double Get(AccountItem i, Currency c) { return i == AccountItem.RealizedProfitLoss ? Realized : Unrealized; }
		public event EventHandler<ExecutionEventArgs> ExecutionUpdate;          // NinjaTrader raises it for every fill on the account
		public int ExecutionListeners { get { return ExecutionUpdate == null ? 0 : ExecutionUpdate.GetInvocationList().Length; } }   // tests only
		public void FireExecution(DateTime t) { var h = ExecutionUpdate; if (h != null) h(this, new ExecutionEventArgs { Time = t }); }   // tests only
	}
}

namespace NinjaTrader.Data
{
	public enum BarsPeriodType { Tick, Second, Minute, Day }
	public enum MarketDataType { Last, Bid, Ask }
	public class BarsPeriod { public BarsPeriodType BarsPeriodType = BarsPeriodType.Minute; public int Value = 1; }
	public class Bars
	{
		public BarsPeriod BarsPeriod = new BarsPeriod();
		public NinjaTrader.Cbi.Instrument Instrument = new NinjaTrader.Cbi.Instrument();
		public int Count;
		public DateTime GetTime(int i) { return DateTime.MinValue; }
		public double GetClose(int i) { return 0; }
	}
	public class MarketDataEventArgs { public MarketDataType MarketDataType; public double Price; public DateTime Time; }   // Time: the tick's time stamp (NinjaTrader time zone)
}

namespace NinjaTrader.NinjaScript
{
	public enum State { SetDefaults, Configure, Active, DataLoaded, Historical, Transition, Realtime, Terminated }
	public enum Calculate { OnBarClose, OnEachTick, OnPriceChange }
	public enum EntryHandling { AllEntries, UniqueEntries }
	public enum MaximumBarsLookBack { TwoHundredFiftySix, Infinite }
	public enum OrderFillResolution { Standard, High }
	public enum StopTargetHandling { PerEntryExecution, ByStrategyPosition }
	public enum RealtimeErrorHandling { StopCancelClose, StopCancelCloseIgnoreRejects, IgnoreAllErrors }
	public enum ConnectionLossHandling { Recalculate, KeepRunning, StopStrategy }
	public enum StartBehavior { AdoptAccountPosition, ImmediatelySubmit, ImmediatelySubmitSynchronizeAccount, WaitUntilFlat, WaitUntilFlatSynchronizeAccount }
	public enum CalculationMode { Currency, Percent, Price, Ticks, Pips }
	[AttributeUsage(AttributeTargets.Property)] public class NinjaScriptPropertyAttribute : Attribute { }
	public class Series<T> { public T V; public T this[int i] { get { return V; } } public T GetValueAt(int i) { return V; } }
}

namespace NinjaTrader.NinjaScript.Strategies
{
	using NinjaTrader.Cbi;
	using NinjaTrader.Data;
	public abstract class Strategy
	{
		public string Description, Name = "Stub";
		public Calculate Calculate; public int EntriesPerDirection; public EntryHandling EntryHandling;
		public bool IsExitOnSessionCloseStrategy; public int ExitOnSessionCloseSeconds; public bool IsFillLimitOnTouch;
		public MaximumBarsLookBack MaximumBarsLookBack; public OrderFillResolution OrderFillResolution; public double Slippage;
		public TimeInForce TimeInForce; public bool TraceOrders; public StopTargetHandling StopTargetHandling; public int BarsRequiredToTrade;
		public bool IsInstantiatedOnEachOptimizationIteration, IsUnmanaged; public RealtimeErrorHandling RealtimeErrorHandling; public StartBehavior StartBehavior; public ConnectionLossHandling ConnectionLossHandling;
		public State State = State.SetDefaults;
		public Bars[] BarsArray = new Bars[] { new Bars(), new Bars(), new Bars() };
		public Bars Bars { get { return BarsArray[BarsInProgress]; } }
		public BarsPeriod BarsPeriod { get { return BarsArray[0].BarsPeriod; } }
		public Instrument Instrument { get { return BarsArray[BarsInProgress].Instrument; } }
		public double TickSize { get { return Instrument.MasterInstrument.TickSize; } }
		public int BarsInProgress, CurrentBar;
		public int[] CurrentBars = new int[3];
		public Series<DateTime> Time = new Series<DateTime>();
		public Series<double> Open = new Series<double>(), High = new Series<double>(), Low = new Series<double>(), Close = new Series<double>(), Volume = new Series<double>();
		public Series<DateTime>[] Times = { new Series<DateTime>(), new Series<DateTime>(), new Series<DateTime>() };
		public Series<double>[] Closes = { new Series<double>(), new Series<double>(), new Series<double>() };
		public Position[] Positions = new Position[] { new Position(), new Position(), new Position() };
		public Position Position { get { return Positions[BarsInProgress]; } }
		public Account Account = new Account();

		// ---- fake order book (tests) ----
		public readonly List<Order> Sent = new List<Order>();        // every order that went out, in order
		public readonly List<Order> Cancels = new List<Order>();     // every CancelOrder call
		public readonly List<string> Lines = new List<string>();     // Print and Log output
		public readonly HashSet<string> OpenEntrySignals = new HashSet<string>();   // entry signal names with an open position
		public bool ReportInsideCall;                                // true: OnOrderUpdate runs inside the exit call, before it returns (seen in NinjaTrader 8.1.9.1)
		public bool RejectInsideCall;                                // true: the exit call reports the order as Rejected and returns null
		public bool RefuseOrders;                                    // true: managed exits return null (as NinjaTrader does when it ignores one)

		protected virtual void OnStateChange() { }
		protected virtual void OnBarUpdate() { }
		protected virtual void OnMarketData(MarketDataEventArgs e) { }
		protected virtual void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled, double averageFillPrice, OrderState orderState, DateTime time, ErrorCode error, string comment) { }
		protected virtual void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity, MarketPosition marketPosition, string orderId, DateTime time) { }
		protected virtual void OnPositionUpdate(Position position, double averagePrice, int quantity, MarketPosition marketPosition) { }

		protected void AddDataSeries(string instrumentName, BarsPeriodType t, int v) { }
		protected void SetStopLoss(string fromEntrySignal, CalculationMode mode, double value, bool isSimulatedStop) { }
		protected void SetProfitTarget(string fromEntrySignal, CalculationMode mode, double value) { }

		private Order Add(OrderAction a, OrderType t, int qty, double limit, double stop, string name, string from)
		{
			Order o = new Order { OrderAction = a, OrderType = t, Quantity = qty, LimitPrice = limit, StopPrice = stop, Name = name, FromEntrySignal = from };
			Sent.Add(o);
			return o;
		}
		private Order Exit(OrderAction a, OrderType t, int qty, double limit, string name, string from)
		{
			MarketPosition need = a == OrderAction.Sell ? MarketPosition.Long : MarketPosition.Short;
			if (RefuseOrders || Positions[0].MarketPosition != need) return null;                     // nothing to exit: ignored
			if (!string.IsNullOrEmpty(from) && !OpenEntrySignals.Contains(from)) return null;          // tied to an entry that is not open: ignored
			Order o = Add(a, t, qty > 0 ? qty : Positions[0].Quantity, limit, 0, name, from);
			if (RejectInsideCall) { DrvOrder(o, OrderState.Rejected, 0, NinjaTrader.Core.Globals.Now); return null; }
			if (ReportInsideCall) DrvOrder(o, OrderState.Submitted, 0, NinjaTrader.Core.Globals.Now);
			return o;
		}
		protected Order EnterLong(int quantity, string signalName) { return Add(OrderAction.Buy, OrderType.Market, quantity, 0, 0, signalName, ""); }
		protected Order EnterLong(int barsInProgressIndex, int quantity, string signalName) { return EnterLong(quantity, signalName); }
		protected Order EnterShort(int quantity, string signalName) { return Add(OrderAction.SellShort, OrderType.Market, quantity, 0, 0, signalName, ""); }
		protected Order EnterShort(int barsInProgressIndex, int quantity, string signalName) { return EnterShort(quantity, signalName); }
		protected Order EnterLongLimit(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double limitPrice, string signalName) { return Add(OrderAction.Buy, OrderType.Limit, quantity, limitPrice, 0, signalName, ""); }
		protected Order EnterLongStopMarket(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double stopPrice, string signalName) { return Add(OrderAction.Buy, OrderType.StopMarket, quantity, 0, stopPrice, signalName, ""); }
		protected Order EnterShortStopMarket(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double stopPrice, string signalName) { return Add(OrderAction.SellShort, OrderType.StopMarket, quantity, 0, stopPrice, signalName, ""); }
		protected Order ExitLong() { return Exit(OrderAction.Sell, OrderType.Market, 0, 0, "Sell", ""); }
		protected Order ExitLong(string fromEntrySignal) { return Exit(OrderAction.Sell, OrderType.Market, 0, 0, "Sell", fromEntrySignal); }
		protected Order ExitLong(string signalName, string fromEntrySignal) { return Exit(OrderAction.Sell, OrderType.Market, 0, 0, signalName, fromEntrySignal); }
		protected Order ExitLong(int barsInProgressIndex, int quantity, string signalName, string fromEntrySignal) { return Exit(OrderAction.Sell, OrderType.Market, quantity, 0, signalName, fromEntrySignal); }
		protected Order ExitShort() { return Exit(OrderAction.BuyToCover, OrderType.Market, 0, 0, "Buy to cover", ""); }
		protected Order ExitShort(string fromEntrySignal) { return Exit(OrderAction.BuyToCover, OrderType.Market, 0, 0, "Buy to cover", fromEntrySignal); }
		protected Order ExitShort(string signalName, string fromEntrySignal) { return Exit(OrderAction.BuyToCover, OrderType.Market, 0, 0, signalName, fromEntrySignal); }
		protected Order ExitShort(int barsInProgressIndex, int quantity, string signalName, string fromEntrySignal) { return Exit(OrderAction.BuyToCover, OrderType.Market, quantity, 0, signalName, fromEntrySignal); }
		protected Order ExitLongStopMarket(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double stopPrice, string signalName, string fromEntrySignal) { Order o = Exit(OrderAction.Sell, OrderType.StopMarket, quantity, 0, signalName, fromEntrySignal); if (o != null) o.StopPrice = stopPrice; return o; }
		protected Order ExitShortStopMarket(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double stopPrice, string signalName, string fromEntrySignal) { Order o = Exit(OrderAction.BuyToCover, OrderType.StopMarket, quantity, 0, signalName, fromEntrySignal); if (o != null) o.StopPrice = stopPrice; return o; }
		protected Order ExitLongLimit(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double limitPrice, string signalName, string fromEntrySignal) { return Exit(OrderAction.Sell, OrderType.Limit, quantity, limitPrice, signalName, fromEntrySignal); }
		protected Order ExitShortLimit(int barsInProgressIndex, bool isLiveUntilCancelled, int quantity, double limitPrice, string signalName, string fromEntrySignal) { return Exit(OrderAction.BuyToCover, OrderType.Limit, quantity, limitPrice, signalName, fromEntrySignal); }
		protected Order SubmitOrderUnmanaged(int selectedBarsInProgress, OrderAction orderAction, OrderType orderType, int quantity, double limitPrice, double stopPrice, string oco, string signalName)
		{ if (RefuseOrders) return null; Order o = Add(orderAction, orderType, quantity, limitPrice, stopPrice, signalName, ""); o.Oco = oco; return o; }
		protected void ChangeOrder(Order order, int quantity, double limitPrice, double stopPrice) { order.Quantity = quantity; order.LimitPrice = limitPrice; order.StopPrice = stopPrice; }
		protected void CancelOrder(Order o) { Cancels.Add(o); }
		// NinjaTrader: the realtime object of an order created on historical bars (null when it did not survive the transition).
		// Tests map historical orders here; an unmapped order is returned unchanged.
		public readonly Dictionary<Order, Order> RealtimeMap = new Dictionary<Order, Order>();
		protected Order GetRealtimeOrder(Order o) { Order r; return o != null && RealtimeMap.TryGetValue(o, out r) ? r : o; }
		protected void Print(object s) { Lines.Add("PRINT " + s); }
		protected void Log(string s, LogLevel l) { Lines.Add("LOG " + l + " " + s); }

		// ---- test driver ----
		public void DrvState(State s) { State = s; OnStateChange(); }
		public void DrvBar(DateTime endLocal) { BarsInProgress = 0; Time.V = endLocal; OnBarUpdate(); }
		public void DrvTick() { OnMarketData(new MarketDataEventArgs { MarketDataType = MarketDataType.Last, Time = NinjaTrader.Core.Globals.Now }); }   // a tick stamped now
		public void DrvTickAt(DateTime stamp) { OnMarketData(new MarketDataEventArgs { MarketDataType = MarketDataType.Last, Time = stamp }); }   // a late tick
		public void DrvOrder(Order o, OrderState st, int filled, DateTime time)
		{
			o.OrderState = st; o.Filled = filled;
			OnOrderUpdate(o, o.LimitPrice, o.StopPrice, o.Quantity, filled, 0, st, time, st == OrderState.Rejected ? ErrorCode.OrderRejected : ErrorCode.NoError, "");
		}
		// The account mirrors the strategy's own position in its instrument (one Position object per test instance), as NinjaTrader's
		// account does when nothing else trades it. DrvAccountFlat closes it on the account only (firm auto-liquidation, manual close).
		public readonly Position AccountMirror = new Position();
		public void DrvPosition(MarketPosition mp, int qty)
		{
			Positions[0].MarketPosition = mp; Positions[0].Quantity = mp == MarketPosition.Flat ? 0 : qty;
			AccountMirror.Instrument = Positions[0].Instrument; AccountMirror.MarketPosition = Positions[0].MarketPosition; AccountMirror.Quantity = Positions[0].Quantity;
			if (!Account.Positions.Contains(AccountMirror)) Account.Positions.Add(AccountMirror);
		}
		public void DrvAccountFlat() { DrvAccount(MarketPosition.Flat, 0); }
		public void DrvAccount(MarketPosition mp, int qty) { AccountMirror.MarketPosition = mp; AccountMirror.Quantity = mp == MarketPosition.Flat ? 0 : qty; }   // account only
	}
}
