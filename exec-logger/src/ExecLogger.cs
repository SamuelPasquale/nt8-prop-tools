#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NinjaTrader.Cbi;
#endregion

// ExecLogger.cs - a NinjaTrader 8 add-on that writes every execution on the accounts you choose to CSV, one file per strategy.
// Part of nt8-prop-tools / exec-logger. MIT License. No warranty.
// READ ONLY toward trading: it places, changes or cancels no order, closes no position and switches no strategy on or off.
// It listens to Account.ExecutionUpdate of the account(s) named in Documents\NinjaTrader 8\ExecLogger\exec_logger.txt and
// appends one row per execution to Documents\NinjaTrader 8\ExecLogger\fills\<strategy>_<account>_execlog.csv, in the layout
// of NinjaTrader's own Executions grid export plus the strategy name and a logger session id. Executions owned by no strategy
// (an order placed or closed by hand) go to manual_<account>_execlog.csv.
//  - Crash-safe: a row is marked as written only after it is on disk; a failed write keeps the row in memory, retries every
//    30 s and on the next execution, and is saved to exec_logger.pending so a restart does not lose it.
//  - One Output line when writing to a file starts failing and one when it works again.
//  - Files are opened for append with read/write sharing, so a reader that shares the file does not block the write (a program
//    that locks the file, for example Excel, still does: the row then waits).
//  - De-duplicated: the same execution ID is written once. The same fill under a NEW execution ID (same instrument, order ID,
//    time, price, quantity and action) is dropped only when another logger session wrote it (NinjaTrader re-raises fills
//    after a restart); two identical partial fills in one session are both kept. Dropped rows are copied to
//    exec_logger_dropped.csv with a line in the Output window.
//  - Accounts are looked up by name every 30 s, so a replaced Account object is picked up; a settings file that cannot be
//    read keeps the last good settings; exec_logger.heartbeat is rewritten every 30 s so a monitor can tell the logger is alive.
//  - A file with an older header is renamed aside (<name>-old<stamp>.csv) and a new file started.
//  - The E/X column is written only from NinjaTrader's own flags (blank when neither is set); the order action (Buy, Sell,
//    BuyToCover, SellShort) says open or close.
namespace NinjaTrader.NinjaScript.AddOns
{
	public class ExecLogger : AddOnBase
	{
		public const string LoggerVersion = "1.3";
		private const string Header = "Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session";

		private readonly object sync = new object();
		private readonly Dictionary<string, Account> attached = new Dictionary<string, Account>(StringComparer.Ordinal);
		private HashSet<string> wanted = new HashSet<string>(StringComparer.Ordinal);
		private Dictionary<string, string> keyMap = DefaultMap();
		private Timer timer;
		private string baseDir, outDir, cfgPath, hbPath;
		private DateTime cfgTime = DateTime.MinValue;
		private bool cfgReadFailed;
		private ExecLogWriter writer;
		private string hbError = "";
		private volatile bool terminated;

		private static Dictionary<string, string> DefaultMap()
		{
			return new Dictionary<string, string>(StringComparer.Ordinal);      // strategy name -> file key; filled from map= lines
		}

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Name = "ExecLogger";
				Description = "Exec Logger " + LoggerVersion + ": appends every execution on the chosen account(s) to CSV, one file per strategy. Read only.";
			}
			else if (State == State.Configure)
			{
				baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NinjaTrader 8", "ExecLogger");
				outDir = Path.Combine(baseDir, "fills");
				cfgPath = Path.Combine(baseDir, "exec_logger.txt");
				hbPath = Path.Combine(baseDir, "exec_logger.heartbeat");
				writer = new ExecLogWriter(Path.Combine(baseDir, "exec_logger.pending"), Path.Combine(baseDir, "exec_logger_dropped.csv"),
											 Header, msg => Print("ExecLogger " + LoggerVersion + ": " + msg));
				try
				{
					Directory.CreateDirectory(outDir);
				}
				catch (Exception ex)
				{
					Print("ExecLogger " + LoggerVersion + ": cannot create " + outDir + ": " + ex.Message);
				}
				timer = new Timer(_ => Tick(), null, 0, 30000);
			}
			else if (State == State.Terminated)
			{
				lock (sync)
					terminated = true;                  // a Tick still running must not subscribe again after this point
				if (timer != null)
				{
					timer.Dispose();
					timer = null;
				}
				List<Account> drop;
				lock (sync)
				{
					drop = attached.Values.ToList();
					attached.Clear();
					if (writer != null)
						writer.SaveSpill();
				}
				foreach (Account a in drop)
				{
					try
					{
						a.ExecutionUpdate -= OnExecutionUpdate;
					}
					catch (Exception)
					{
					}
				}
			}
		}

		// ------------------------------------------------------------------------------------------------ timer: every 30 s
		private void Tick()
		{
			try
			{
				if (terminated)
					return;
				lock (sync)
				{
					writer.LoadSpillOnce();
					ReadConfigIfChanged();
				}
				ResolveAccounts();
				lock (sync)
				{
					writer.Flush();
					WriteHeartbeat();
				}
			}
			catch (Exception ex)
			{
				Print("ExecLogger " + LoggerVersion + ": timer error: " + ex.Message);
			}
		}

		private void ReadConfigIfChanged()      // lock held
		{
			if (!File.Exists(cfgPath))
			{
				try
				{
					File.WriteAllText(cfgPath,
						"# Exec Logger settings. One setting per line.\r\n" +
						"# account=<the NinjaTrader account to log, exactly as NinjaTrader shows it>   (repeat the line for more accounts)\r\n" +
						"# map=<NinjaScript strategy name>=<short file key>   (optional: a shorter name for that strategy's file)\r\n" +
						"# Remove the # in front of the next line and put your simulation account name after the = sign:\r\n" +
						"#account=YourSimAccountName\r\n");
					cfgTime = File.GetLastWriteTimeUtc(cfgPath);
					wanted = new HashSet<string>(StringComparer.Ordinal);
					Print("ExecLogger " + LoggerVersion + ": created " + cfgPath + " ; set account=<name> in it. Nothing is logged until then.");
				}
				catch (Exception ex)
				{
					Print("ExecLogger " + LoggerVersion + ": cannot create " + cfgPath + ": " + ex.Message);
				}
				return;
			}
			DateTime t;
			string[] lines;
			try
			{
				t = File.GetLastWriteTimeUtc(cfgPath);
				if (t == cfgTime && !cfgReadFailed)
					return;
				lines = File.ReadAllLines(cfgPath);
			}
			catch (Exception ex)
			{
				if (!cfgReadFailed)
					Print("ExecLogger " + LoggerVersion + ": cannot read " + cfgPath + " (" + ex.Message + "); keeping the last good settings");
				cfgReadFailed = true;
				return;
			}
			HashSet<string> w = new HashSet<string>(StringComparer.Ordinal);
			Dictionary<string, string> m = DefaultMap();
			foreach (string raw in lines)
			{
				string line = raw.Trim();
				if (line.Length == 0 || line.StartsWith("#"))
					continue;
				if (line.StartsWith("account=", StringComparison.OrdinalIgnoreCase))
				{
					string acct = line.Substring(8).Trim();
					if (acct.Length > 0)
						w.Add(acct);
				}
				else if (line.StartsWith("map=", StringComparison.OrdinalIgnoreCase))
				{
					string rest = line.Substring(4);
					int eq = rest.LastIndexOf('=');
					if (eq > 0)
						m[rest.Substring(0, eq).Trim()] = rest.Substring(eq + 1).Trim().ToLowerInvariant();
				}
			}
			wanted = w;
			keyMap = m;
			cfgTime = t;
			if (cfgReadFailed)
				Print("ExecLogger " + LoggerVersion + ": settings file readable again");
			cfgReadFailed = false;
			Print("ExecLogger " + LoggerVersion + ": logging account(s) [" + string.Join(", ", wanted) + "] to " + outDir);
		}

		private void ResolveAccounts()
		{
			Dictionary<string, Account> now = new Dictionary<string, Account>(StringComparer.Ordinal);
			lock (Account.All)
			{
				foreach (Account a in Account.All)
					if (a != null && !now.ContainsKey(a.Name))
						now[a.Name] = a;
			}
			List<Account> add = new List<Account>(), drop = new List<Account>();
			lock (sync)
			{
				if (terminated)
					return;
				foreach (string name in attached.Keys.ToList())
				{
					Account cur;
					bool same = now.TryGetValue(name, out cur) && ReferenceEquals(cur, attached[name]);
					bool goneButWanted = wanted.Contains(name) && !now.ContainsKey(name);
					if (!(wanted.Contains(name) && same) && !goneButWanted)
					{
						drop.Add(attached[name]);         // no longer wanted, or replaced by a new Account object of the same name
						attached.Remove(name);
					}
				}
				foreach (string name in wanted)
				{
					Account cur;
					if (now.TryGetValue(name, out cur) && !attached.ContainsKey(name))
					{
						attached[name] = cur;
						add.Add(cur);
					}
				}
			}
			// (un)subscribe outside our lock, so it is never held while NinjaTrader's event plumbing is entered
			foreach (Account a in drop)
			{
				try
				{
					a.ExecutionUpdate -= OnExecutionUpdate;
				}
				catch (Exception)
				{
				}
				Print("ExecLogger " + LoggerVersion + ": detached from account object " + a.Name);
			}
			foreach (Account a in add)
			{
				a.ExecutionUpdate += OnExecutionUpdate;
				bool undo;
				lock (sync)
					undo = terminated;                 // shut down while we subscribed: take it back (Terminated may have run already)
				if (undo)
				{
					try
					{
						a.ExecutionUpdate -= OnExecutionUpdate;
					}
					catch (Exception)
					{
					}
					continue;
				}
				Print("ExecLogger " + LoggerVersion + ": attached to account " + a.Name);
			}
		}

		// ------------------------------------------------------------------------------------------------ executions
		private string KeyFor(string strategyName)      // lock held
		{
			if (string.IsNullOrEmpty(strategyName))
				return "manual";                       // no owning strategy (e.g. placed or closed by hand): its own file
			string key;
			if (keyMap.TryGetValue(strategyName, out key))
				return key;
			return SafeKey(strategyName);              // no map= line: the strategy's own name, made safe for a file name
		}

		// letters, digits, '-' and '.' kept; anything else (also '_', which separates key and account in the file name) becomes '-'
		private static string SafeKey(string name)
		{
			StringBuilder sb = new StringBuilder();
			foreach (char c in name)
				sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '-');
			return sb.Length == 0 ? "unnamed" : sb.ToString();
		}

		private static string Csv(string s)
		{
			if (s == null)
				return "";
			return (s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0) ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
		}

		private void OnExecutionUpdate(object sender, ExecutionEventArgs e)
		{
			try
			{
				Execution x = e.Execution;
				if (x == null || x.Instrument == null || x.Account == null)
					return;
				string strategyName = "";
				string action = x.MarketPosition == MarketPosition.Long ? "Buy" : "Sell";
				Order o = x.Order;
				if (o != null)
				{
					StrategyBase owner = o.GetOwnerStrategy();
					if (owner != null)
						strategyName = owner.Name;
					action = o.OrderAction.ToString();       // Buy, Sell, BuyToCover, SellShort
				}
				// what NinjaTrader says; when neither flag is set the column stays blank (never guessed): the drift report
				// uses the order action (Buy / SellShort open, Sell / BuyToCover close) and names blank flags in the report
				string ex = x.IsEntryStrategy ? "Entry" : (x.IsExitStrategy ? "Exit" : "");
				string acct = x.Account.Name.Replace("_", "-");     // file names are split on '_' by the drift report
				CultureInfo inv = CultureInfo.InvariantCulture;
				string instr = Csv(x.Instrument.FullName), qty = x.Quantity.ToString(inv), price = x.Price.ToString("0.##########", inv);
				string time = x.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", inv), id = Csv(x.ExecutionId), oid = Csv(x.OrderId);
				string row = string.Join(",", new[]
				{
					instr, action, qty, price, time, id, oid, ex, Csv(x.Name), x.Commission.ToString("0.####", inv), Csv(x.Account.Name),
					Csv(strategyName)
				});
				string fill = instr + "|" + oid + "|" + time + "|" + price + "|" + qty + "|" + action;
				// file I/O runs here, on NinjaTrader's event thread, under our lock: one short append (about 150 bytes, flushed to disk)
				// per execution. Moving it to a worker thread would keep rows only in memory for a while; this way a row is on disk
				// (or in the spill file) before the event returns.
				lock (sync)
				{
					if (terminated)
						return;
					writer.Offer(Path.Combine(outDir, KeyFor(strategyName) + "_" + acct + "_execlog.csv"), row, id, oid, fill);
				}
			}
			catch (Exception ex)
			{
				Print("ExecLogger " + LoggerVersion + ": could not log an execution: " + ex.Message);
			}
		}

		private void WriteHeartbeat()      // lock held
		{
			try
			{
				string text = "utc=" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\r\n" +
							  "version=" + LoggerVersion + "\r\n" +
							  "wanted=" + string.Join(";", wanted) + "\r\n" +
							  "attached=" + string.Join(";", attached.Keys) + "\r\n" +
							  "pending_rows=" + writer.PendingCount.ToString(CultureInfo.InvariantCulture) + "\r\n" +
							  "last_error=" + (writer.LastError + " " + hbError).Trim().Replace("\r", " ").Replace("\n", " ") + "\r\n";
				string tmp = hbPath + ".tmp";
				File.WriteAllText(tmp, text, new UTF8Encoding(false));
				if (File.Exists(hbPath))
					File.Replace(tmp, hbPath, null);
				else
					File.Move(tmp, hbPath);
				hbError = "";
			}
			catch (Exception ex)
			{
				hbError = "heartbeat: " + ex.Message;
			}
		}
	}

	// The file side of the logger, kept free of NinjaTrader types so it can be exercised outside NinjaTrader (tests/).
	// Not thread-safe by itself: the add-on calls it under its own lock.
	//  - every row carries the writer's session (one per NinjaTrader start of the add-on) when the header ends with "Logger session";
	//    the same fill under a new execution ID is dropped only when it was written by ANOTHER session (a re-raise after a restart);
	//    two identical partial fills raised in the same session are both written;
	//  - the spill file of an earlier session that cannot be read is never deleted or overwritten: this session saves its own
	//    waiting rows under a new name and merges the old file as soon as it can be read; unreadable spill lines are kept aside;
	//  - a strategy file whose header is not this version's is renamed aside (<name>-old<stamp>.csv)
	//    and a new file is started.
	public sealed class ExecLogWriter
	{
		private sealed class Pending
		{
			public string Path, Row, Id, DupKey, Oid, Session;
		}

		private sealed class FileIndex
		{
			public readonly HashSet<string> Ids = new HashSet<string>(StringComparer.Ordinal);
			public readonly Dictionary<string, HashSet<string>> Fills = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

			public void AddFill(string key, string session)
			{
				HashSet<string> s;
				if (!Fills.TryGetValue(key, out s))
					Fills[key] = s = new HashSet<string>(StringComparer.Ordinal);
				s.Add(session ?? "");
			}

			public bool FillFromOtherSession(string key, string session)
			{
				HashSet<string> s;
				return Fills.TryGetValue(key, out s) && s.Any(x => x != session);
			}
		}

		private readonly Dictionary<string, FileIndex> index = new Dictionary<string, FileIndex>(StringComparer.OrdinalIgnoreCase);
		private readonly List<Pending> pending = new List<Pending>();
		private readonly HashSet<string> failing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> unmerged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private readonly string spillPath, dropPath, header;
		private readonly bool withSession;
		private readonly Action<string> print;
		private string ownSpill;
		private bool firstLoadTried;

		public string LastError { get; private set; }
		public int PendingCount { get { return pending.Count; } }
		public string SessionId { get; private set; }

		public ExecLogWriter(string spillPath, string dropPath, string header, Action<string> print)
		{
			this.spillPath = spillPath;
			this.dropPath = dropPath;
			this.header = header;
			this.print = print;
			withSession = header.EndsWith(",Logger session", StringComparison.Ordinal);
			ownSpill = spillPath;
			LastError = "";
			SessionId = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
		}

		private static string Stamp()
		{
			return DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
		}

		// one execution row for one file. Returns "written", "waiting" (write failed, kept and retried), "duplicate id" (already
		// written or waiting) or "duplicate fill" (same fill under a new execution ID from another session: copied to the dropped file).
		public string Offer(string path, string row, string id, string oid, string fill)
		{
			if (!string.IsNullOrEmpty(id) && pending.Any(p => p.Path == path && p.Id == id))
				return "duplicate id";
			Pending q = new Pending { Path = path, Row = row, Id = id, DupKey = fill, Oid = oid, Session = SessionId };
			pending.Add(q);
			lastOutcome = "";
			Flush();
			if (pending.Contains(q))
				return "waiting";
			return lastOutcome == "" ? "written" : lastOutcome;
		}

		private string lastOutcome = "";

		private void Drop(string path, string row, string id, string fill)
		{
			print("same fill again under a new execution ID " + id + " from another session (" + fill + "): not logged, copied to " + dropPath);
			try
			{
				File.AppendAllText(dropPath, (File.Exists(dropPath) ? "" : header + ",File\r\n") + row + "," + path + "\r\n", new UTF8Encoding(false));
			}
			catch (Exception ex)
			{
				print("cannot write " + dropPath + ": " + ex.Message);
			}
		}

		private FileIndex IndexFor(string path)
		{
			FileIndex ix;
			if (index.TryGetValue(path, out ix))
				return ix;
			if (Directory.Exists(path))
				throw new IOException("a folder has the file's name: " + path);   // never build an index from something that is not the file
			ix = new FileIndex();
			if (File.Exists(path))
			{
				string first = null;
				int sessCol = -1;
				using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				using (StreamReader r = new StreamReader(fs))
				{
					first = r.ReadLine();
					if (first != null)
						sessCol = Array.IndexOf(first.Split(','), "Logger session");
					string line;
					while ((line = r.ReadLine()) != null)
					{
						// Instrument,Action,Quantity,Price,Time,ID,Order ID never contain commas (instrument, action, numbers, ISO time,
						// NinjaTrader IDs), so the first seven fields split safely; the session is the last field when present
						string[] f = line.Split(',');
						if (f.Length > 6)
						{
							ix.Ids.Add(f[5]);
							ix.AddFill(f[0] + "|" + f[6] + "|" + f[4] + "|" + f[3] + "|" + f[2] + "|" + f[1], sessCol >= 0 ? f[f.Length - 1] : "");
						}
					}
				}
				if (first != null && first != header)
				{
					// an older layout: keep it (renamed) and start a new file; its IDs stay in the index
					string aside = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "-old" + Stamp() + ".csv");
					File.Move(path, aside);
					print("the file " + path + " has an older header; renamed to " + aside + " and a new file started");
				}
			}
			index[path] = ix;
			return ix;
		}

		// write every waiting row, in order per file; a row leaves the queue (and its ID counts as written) only once it is on disk
		public void Flush()
		{
			if (!firstLoadTried)
				LoadSpillOnce();                      // never save over an earlier session's spill before it has been read
			if (pending.Count == 0)
				return;
			HashSet<string> blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			List<Pending> done = new List<Pending>();
			foreach (Pending p in pending)
			{
				if (blocked.Contains(p.Path))
					continue;
				try
				{
					FileIndex ix = IndexFor(p.Path);           // a file that cannot even be read blocks this path until the next try
					if (!string.IsNullOrEmpty(p.Id) && ix.Ids.Contains(p.Id))
					{
						done.Add(p);                              // already on disk: the same execution reported twice
						lastOutcome = "duplicate id";
						continue;
					}
					if (!string.IsNullOrEmpty(p.Oid) && ix.FillFromOtherSession(p.DupKey, p.Session))
					{
						Drop(p.Path, p.Row, p.Id, p.DupKey);       // same fill under a new execution ID, written by another session
						done.Add(p);
						lastOutcome = "duplicate fill";
						continue;
					}
					AppendRow(p.Path, p.Row + (withSession ? "," + p.Session : ""));
					if (!string.IsNullOrEmpty(p.Id))
						ix.Ids.Add(p.Id);
					ix.AddFill(p.DupKey, p.Session);
					done.Add(p);
					if (failing.Remove(p.Path))
						print("writing to " + p.Path + " works again; waiting rows written");
				}
				catch (Exception ex)
				{
					blocked.Add(p.Path);
					LastError = Path.GetFileName(p.Path) + ": " + ex.Message;
					if (failing.Add(p.Path))
						print("CANNOT WRITE " + p.Path + " (" + ex.Message + "). The row is kept and retried every 30 s; close any program that has the file open.");
				}
			}
			foreach (Pending p in done)
				pending.Remove(p);
			if (pending.Count == 0)
				LastError = "";
			SaveSpill();
		}

		private void AppendRow(string path, string row)
		{
			using (FileStream fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
			{
				fs.Seek(0, SeekOrigin.End);
				string text = (fs.Length == 0 ? header + "\r\n" : "") + row + "\r\n";
				byte[] b = new UTF8Encoding(false).GetBytes(text);
				fs.Write(b, 0, b.Length);
				fs.Flush(true);
			}
		}

		// this session's waiting rows -> its own spill file (never a file of an earlier session that has not been merged)
		public void SaveSpill()
		{
			try
			{
				if (unmerged.Contains(ownSpill))
					ownSpill = spillPath + "." + SessionId + ".pending";
				if (pending.Count == 0)
				{
					if (File.Exists(ownSpill))
						File.Delete(ownSpill);
					return;
				}
				StringBuilder sb = new StringBuilder();
				foreach (Pending p in pending)
					sb.Append(p.Path).Append('\t').Append(p.Id).Append('\t').Append(p.Oid).Append('\t').Append(p.Session).Append('\t')
					  .Append(p.DupKey).Append('\t').Append(p.Row).Append("\r\n");
				string tmp = ownSpill + ".tmp";
				File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
				if (File.Exists(ownSpill))
					File.Replace(tmp, ownSpill, null);
				else
					File.Move(tmp, ownSpill);
			}
			catch (Exception ex)
			{
				print("cannot save waiting rows to " + ownSpill + ": " + ex.Message);
			}
		}

		// merge every spill file of earlier sessions that can be read now (called at start and on every timer tick). A file that
		// cannot be read stays untouched and is tried again; this session then saves under its own name until it is merged.
		public void LoadSpillOnce()
		{
			firstLoadTried = true;
			List<string> files = new List<string>();
			try
			{
				string dir = Path.GetDirectoryName(spillPath), name = Path.GetFileName(spillPath);
				if (File.Exists(spillPath) && (!string.Equals(ownSpill, spillPath, StringComparison.OrdinalIgnoreCase) || unmerged.Contains(spillPath) || !mergedMain))
					files.Add(spillPath);
				if (Directory.Exists(dir))
					foreach (string f in Directory.GetFiles(dir, name + ".*.pending"))
						if (!string.Equals(f, ownSpill, StringComparison.OrdinalIgnoreCase))
							files.Add(f);
			}
			catch (Exception ex)
			{
				print("cannot list waiting-row files: " + ex.Message);
				return;
			}
			foreach (string f in files)
			{
				string[] lines;
				try
				{
					lines = File.ReadAllLines(f);
				}
				catch (Exception ex)
				{
					if (unmerged.Add(f))
						print("cannot read " + f + " (" + ex.Message + "); it is kept untouched and read again every 30 s");
					continue;
				}
				int n = 0;
				List<string> bad = new List<string>();
				foreach (string line in lines)
				{
					if (line.Length == 0)
						continue;
					string[] t = line.Split('\t');
					Pending p = null;
					if (t.Length == 6)
						p = new Pending { Path = t[0], Id = t[1], Oid = t[2], Session = t[3], DupKey = t[4], Row = t[5] };
					else if (t.Length == 5)                     // older spill line: no session
						p = new Pending { Path = t[0], Id = t[1], Oid = t[2], Session = "", DupKey = t[3], Row = t[4] };
					if (p == null || p.Path.Length == 0 || p.Row.Length == 0)
					{
						bad.Add(line);
						continue;
					}
					if (pending.Any(x => x.Path == p.Path && x.Id == p.Id && !string.IsNullOrEmpty(p.Id)))
						continue;
					pending.Add(p);
					n++;
				}
				if (bad.Count > 0)
				{
					string side = spillPath + ".unreadable-lines-" + Stamp() + ".txt";
					try
					{
						File.AppendAllText(side, string.Join("\r\n", bad) + "\r\n", new UTF8Encoding(false));
						print(bad.Count + " line(s) of " + f + " could not be read as rows; kept in " + side);
					}
					catch (Exception ex)
					{
						print(bad.Count + " line(s) of " + f + " could not be read as rows and could not be kept (" + ex.Message + "); the file is left as it is");
						unmerged.Add(f);
						continue;
					}
				}
				print(n + " waiting row(s) from before the restart taken back from " + f);
				unmerged.Remove(f);
				if (string.Equals(f, spillPath, StringComparison.OrdinalIgnoreCase))
				{
					mergedMain = true;
					string alt = ownSpill;
					ownSpill = spillPath;                       // back to the usual name; save, then remove this session's other file
					SaveSpill();
					if (!string.Equals(alt, spillPath, StringComparison.OrdinalIgnoreCase) && File.Exists(alt))
						try { File.Delete(alt); } catch (Exception) { }
				}
				else
				{
					SaveSpill();                                // rows are safe in this session's file before the old one goes
					try { File.Delete(f); } catch (Exception) { }
				}
			}
			if (!File.Exists(spillPath))
				mergedMain = true;
		}

		private bool mergedMain;
	}
}
