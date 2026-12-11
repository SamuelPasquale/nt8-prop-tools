// Tests for ExecLogWriter (the file side of ExecLogger.cs) with a normal .NET SDK. NOT NinjaTrader. Run: exec-logger/tests/run.sh
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NinjaTrader.NinjaScript.AddOns;

public static class WriterTests
{
	const string Header = "Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session";
	static int checks, fails;
	static void Check(bool ok, string what) { checks++; if (!ok) { fails++; Console.WriteLine("FAIL " + what); } }
	static string Row(string id, string oid, string time, string qty = "1") { return "MNQ MAR26,Buy," + qty + ",21000.25," + time + "," + id + "," + oid + ",Entry,L,0.35,Sim101,Alpha"; }
	static string Fill(string oid, string time, string qty = "1") { return "MNQ MAR26|" + oid + "|" + time + "|21000.25|" + qty + "|Buy"; }

	public static int Main()
	{
		string dir = Path.Combine(Path.GetTempPath(), "execlog_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		string file = Path.Combine(dir, "Alpha_Sim101_execlog.csv"), spill = Path.Combine(dir, "exec_logger.pending"), drop = Path.Combine(dir, "exec_logger_dropped.csv");
		var log = new List<string>();
		const string T1 = "2026-02-02 10:00:00.000", T2 = "2026-02-02 10:00:00.500";

		var w = new ExecLogWriter(spill, drop, Header, log.Add);
		Check(w.Offer(file, Row("e1", "o1", T1), "e1", "o1", Fill("o1", T1)) == "written", "first row is written");
		string[] lines = File.ReadAllLines(file);
		Check(lines.Length == 2 && lines[0] == Header && lines[1].EndsWith("," + w.SessionId), "header once, row carries the logger session");
		Check(w.Offer(file, Row("e1", "o1", T1), "e1", "o1", Fill("o1", T1)) == "duplicate id" && File.ReadAllLines(file).Length == 2, "the same execution ID is written once");
		Check(w.Offer(file, Row("e2", "o1", T1), "e2", "o1", Fill("o1", T1)) == "written" && File.ReadAllLines(file).Length == 3, "two identical partial fills in ONE session are both kept");

		var w2 = new ExecLogWriter(spill, drop, Header, log.Add);   // a new session (NinjaTrader restarted) re-raises an old fill under a new ID
		Check(w2.Offer(file, Row("e9", "o1", T1), "e9", "o1", Fill("o1", T1)) == "duplicate fill" && File.ReadAllLines(file).Length == 3, "the same fill under a new ID from another session is dropped");
		Check(File.Exists(drop) && File.ReadAllText(drop).Contains("e9"), "and copied to the dropped file");
		Check(w2.Offer(file, Row("e3", "o2", T2), "e3", "o2", Fill("o2", T2)) == "written", "a new fill in the new session is written");

		// a program locks the file: the row waits, survives a restart in the spill file, and is written once the lock is gone
		string r4 = Row("e4", "o3", T2, "2");
		using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
		{
			Check(w2.Offer(file, r4, "e4", "o3", Fill("o3", T2, "2")) == "waiting" && w2.PendingCount == 1, "a locked file: the row waits");
			Check(File.Exists(spill) && File.ReadAllText(spill).Contains("e4"), "and is saved to the spill file");
			Check(log.Any(l => l.StartsWith("CANNOT WRITE")), "one Output line says so");
		}
		var w3 = new ExecLogWriter(spill, drop, Header, log.Add);   // restart while the row was waiting
		w3.LoadSpillOnce(); w3.Flush();
		Check(w3.PendingCount == 0 && File.ReadAllLines(file).Count(l => l.Contains(",e4,")) == 1, "after a restart the waiting row is written exactly once");
		Check(!File.Exists(spill), "and the spill file is gone");
		Check(File.ReadAllLines(file).Length == 5, "four rows and the header in the file");

		// an older layout is renamed aside and a new file started
		string old = Path.Combine(dir, "Beta_Sim101_execlog.csv");
		File.WriteAllText(old, "Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy\r\nMNQ MAR26,Buy,1,21000.25," + T1 + ",b1,bo1,Entry,L,0.35,Sim101,Beta\r\n");
		var w4 = new ExecLogWriter(spill, drop, Header, log.Add);
		Check(w4.Offer(old, Row("b2", "bo2", T2), "b2", "bo2", Fill("bo2", T2)) == "written", "a file with an older header: the new row is written");
		Check(Directory.GetFiles(dir, "Beta_Sim101_execlog-old*.csv").Length == 1 && File.ReadAllLines(old)[0] == Header, "the old file is renamed aside and the new file has the current header");
		Check(w4.Offer(old, Row("b1", "bo1", T1), "b1", "bo1", Fill("bo1", T1)) == "duplicate id", "IDs of the renamed file still count as written");

		try { Directory.Delete(dir, true); } catch (Exception) { }
		Console.WriteLine((fails == 0 ? "PASS " : "FAIL ") + (checks - fails) + "/" + checks + " exec logger writer checks");
		return fails == 0 ? 0 : 1;
	}
}
