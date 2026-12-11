// SettingsTests.cs: the C# reader of the runtime settings file (PropGuardSettings in PropGuardShared.cs). Part 1: every fixture in
// tests/fixtures gives exactly the verdict in expected.txt (the Python helper is tested against the same file).
// Part 2: the reader's poll rules (missing file, version rule, unchanged content, a read during a save). NOT NinjaTrader.
using System;
using System.IO;
using System.Linq;
using NinjaTrader.NinjaScript.Strategies;

public static class SettingsTests
{
	static int checks, fails;
	static void Check(bool ok, string what) { checks++; if (!ok) { fails++; Console.WriteLine("FAIL [settings] " + what); } }
	public static string Fix(string name) { return Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".txt"); }
	static string Err() { PropGuardFile f; string e; int g; PropGuardSettings.Snapshot(out f, out e, out g); return e; }
	static PropGuardFile Good() { PropGuardFile f; string e; int g; PropGuardSettings.Snapshot(out f, out e, out g); return f; }
	static int Gen() { PropGuardFile f; string e; int g; PropGuardSettings.Snapshot(out f, out e, out g); return g; }

	// A file that changes nothing for the block tests (every value at or looser than the screen values they use, so the screen
	// decides): every account the tests use, the test strategy classes, size 10 (the screen SizeMultiplier is the ceiling).
	public static string Permissive(int version, string extraAll = "", string extraAccount = "", string strategyOverride = null, params string[] accounts)
	{
		var sb = new System.Text.StringBuilder();
		sb.Append("format = propguard-settings-1\nversion = " + version + "\nedited_by = test\nedited_at = 2026-01-05 18:00 ET\n\n[all]\npause_all = no\ncalendar_guard = off\n" + extraAll + "\n");
		foreach (string a in accounts.Length > 0 ? accounts : new[] { "ACC", "DEMO1", "OTHER", "PROP50K123", "Sim101", "TESTACCT" })
			sb.Append("[account " + a + "]\nstage = funded\ndaily_loss_stop = 100000\nsoft_stop = 0\nsoft_stop_spares_traded = yes\nportfolio_loss_cap = 0\nflat_by = off\nsession_start = 18:00:00\nmax_minis = 0\nmax_micros = 0\nhedge_guard = on\n" + extraAccount + "\n");
		foreach (string c in new[] { "TestHost", "TestHostB", "GuardedSmaCross", "PropGuardDrill" })
			sb.Append("[strategy " + c + "]\n" + (strategyOverride != null && strategyOverride.StartsWith(c + ":") ? strategyOverride.Substring(c.Length + 1) : "pause = no\nsize evaluation = 10\nsize funded = 10\nsize after_payout = 10\n") + "\n");
		sb.Append("end = propguard-settings-1\n");
		return sb.ToString();
	}
	static string permPath;
	public static void UsePermissive()   // GuardTests.Main: before the block tests
	{
		permPath = Path.Combine(Path.GetTempPath(), "pgset_perm_" + Guid.NewGuid().ToString("N") + ".txt");
		File.WriteAllText(permPath, Permissive(1));
		PropGuardSettings.ResetForTests(); PropGuardSettings.PathForTests = permPath;
		PropGuardSettings.Poll(DateTime.UtcNow); PropGuardFile f; string e; int g; PropGuardSettings.Snapshot(out f, out e, out g);
		PropGuardSettings.AlertFirst("LOOSE|" + g);   // the permissive file is looser than most test screens: its one pop-up is taken here
	}
	public static void UseFile(string text) { File.WriteAllText(permPath, text); File.SetLastWriteTimeUtc(permPath, DateTime.UtcNow.AddMinutes(1)); PropGuardSettings.ResetForTests(); PropGuardSettings.PathForTests = permPath; }
	public static void UseNoFile() { PropGuardSettings.ResetForTests(); PropGuardSettings.PathForTests = Path.Combine(Path.GetTempPath(), "pgset_none_" + Guid.NewGuid().ToString("N") + ".txt"); }
	public static void RestorePermissive() { UseFile(Permissive(1)); }
	static int rewrites;
	public static void Rewrite(string text)   // a later edit of the same file: the reader keeps its accepted version (no reset)
	{
		if (text == null) { if (File.Exists(permPath)) File.Delete(permPath); return; }
		File.WriteAllText(permPath, text); File.SetLastWriteTimeUtc(permPath, DateTime.UtcNow.AddMinutes(2 + ++rewrites));
	}

	public static int Run()
	{
		string[] rows = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "expected.txt")).Where(l => l.Trim().Length > 0).ToArray();
		Check(rows.Length >= 30, "at least 30 fixtures (" + rows.Length + ")");
		foreach (string row in rows)
		{
			int bar = row.IndexOf('|'); string name = row.Substring(0, bar), want = row.Substring(bar + 1);
			string err; PropGuardFile f = PropGuardSettings.Parse(File.ReadAllBytes(Fix(name)), out err);
			string got = f != null ? "OK" : err;
			Check(got == want, name + ": got [" + got + "] expected [" + want + "]");
		}
		PropGuardFile ex = PropGuardSettings.Parse(File.ReadAllBytes(Fix("ok_prop_profile")), out string _e);
		PropGuardAccountSettings a = ex.Account("sim101");
		Check(a != null && a.DailyLossStop == 1200.5 && a.FlatBy == 164500 && a.MaxMinis == 10 && a.MaxMicros == 100 && a.FamilyAdd["RTY"] == "IDX" && ex.ExtraDays[20261231] == 1315 && ex.RollAlertDays == 5, "prop profile values parsed");
		Check(PropGuardSettings.NormContract("mnq dec26") == "MNQ 12-26" && PropGuardSettings.NormContract("MNQ 12-26") == "MNQ 12-26", "contract names: DEC26 = 12-26");

		// ---- poll rules ----
		string dir = Path.Combine(Path.GetTempPath(), "pgset_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
		string p = Path.Combine(dir, "propguard_settings.txt");
		PropGuardSettings.ResetForTests(); PropGuardSettings.PathForTests = p;
		DateTime t = new DateTime(2026, 1, 5, 23, 0, 0, DateTimeKind.Utc);
		PropGuardSettings.Poll(t);
		Check(Err() != null && Err().StartsWith("file missing") && Good() == null, "missing file: rejected, nothing loaded");
		byte[] v1 = File.ReadAllBytes(Fix("ok_example"));
		File.WriteAllBytes(p, v1);
		PropGuardSettings.Poll(t.AddSeconds(5));
		Check(Err() != null && Err().StartsWith("file missing"), "no re-read within 10 s");
		PropGuardSettings.Poll(t.AddSeconds(10));
		Check(Err() == null && Good() != null && Good().Version == 1, "read at the next poll: version 1 accepted");
		int g1 = Gen();
		PropGuardSettings.Poll(t.AddSeconds(20));
		Check(Gen() == g1, "unchanged file: no new generation");
		byte[] same = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(v1).Replace("pause_all = no", "pause_all = yes"));
		File.WriteAllBytes(p, same); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(3));
		PropGuardSettings.Poll(t.AddSeconds(30));
		Check(Err() != null && Err().Contains("version 1 is not higher") && Good().PauseAll == false, "changed content, same version: rejected, last good kept ");
		byte[] half = v1.Take(v1.Length / 2).ToArray();
		File.WriteAllBytes(p, half); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(6));
		PropGuardSettings.Poll(t.AddSeconds(40));
		Check(Err() != null && (Err().Contains("expected 'key = value'") || Err().Contains("no end line")), "half a file (save in progress): rejected");
		byte[] v2 = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(same).Replace("version = 1", "version = 2"));
		File.WriteAllBytes(p, v2);   // same write time on purpose: a rejected file is re-read on every poll
		File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(6));
		PropGuardSettings.Poll(t.AddSeconds(50));
		Check(Err() == null && Good().Version == 2 && Good().PauseAll, "finished save with version 2: accepted");
		File.WriteAllBytes(p, v1); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(9));
		PropGuardSettings.Poll(t.AddSeconds(60));
		Check(Err() != null && Err().Contains("version 1 is not higher than the accepted version 2"), "an older file put back: rejected");
		File.Delete(p);
		PropGuardSettings.Poll(t.AddSeconds(70));
		Check(Err() != null && Err().StartsWith("file missing") && Good().Version == 2, "file deleted: rejected, last good kept");
		using (FileStream hold = new FileStream(p, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))   // an editor holding the file open
		{
			hold.Write(v2, 0, v2.Length); hold.Flush();
			PropGuardSettings.Poll(t.AddSeconds(80));
			Check(Err() == null && Good().Version == 2, "file open in another program: still read (shared read)");
		}
		PropGuardSettings.PathForTests = null; PropGuardSettings.ResetForTests();
		try { Directory.Delete(dir, true); } catch (Exception) { }
		Console.WriteLine((fails == 0 ? "PASS " : "FAIL ") + (checks - fails) + "/" + checks + " settings reader checks");
		return fails;
	}
}
