"""Writes fixtures/*.txt from config/propguard_settings.example.txt plus one mutation each, and fixtures/expected.txt from
propguard_settings_edit (the Python parser). Run: python3 tests/make_fixtures.py, then review expected.txt by eye: the C# reader
and the Python helper are both tested against it."""
import os, sys
H = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(H, "..", "tools"))
import propguard_settings_edit as Q  # noqa: E402
base = open(os.path.join(H, "..", "config", "propguard_settings.example.txt"), encoding="utf-8").read()
F = os.path.join(H, "fixtures")
os.makedirs(F, exist_ok=True)


def rep(old, new, s=None, count=1):
    s = base if s is None else s
    assert old in s, old
    return s.replace(old, new, count)


cases = {
    "ok_example": base,
    "ok_crlf_bom": "﻿" + base.replace("\n", "\r\n"),
    "ok_prop_profile": rep("daily_loss_stop = 1000 ", "daily_loss_stop = 1200.50 ").replace("flat_by = off  ", "flat_by = 16:45:00").replace(
        "max_minis = 0 ", "max_minis = 10").replace("max_micros = 0 ", "max_micros = 100").replace(
        "# hedge_family_add IDX = RTY, YM", "hedge_family_add IDX = RTY, YM").replace("extra_half_days =   ", "extra_half_days = 2026-12-24 13:00, 2026-12-31 13:15").replace(
        "# roll_alert_days = 5", "roll_alert_days = 5").replace("# roll_date MNQ = YYYY-MM-DD", "roll_date MNQ = 2026-12-10").replace(
        "info_x", "info_x").replace("firm_profile = sim", "firm_profile = example_150k_eval\ninfo_max_loss = 4500 EOD trailing"),
    "ok_missing_strategy_section": rep("[strategy PropGuardDrill]\npause = no\nsize evaluation = 1\nsize funded = 1\nsize after_payout = 1\n", ""),
    "bad_empty": "",
    "bad_no_end": base.replace("\nend = propguard-settings-1\n", "\n"),
    "bad_truncated": base[: base.index("[strategy PropGuardDrill]") + 30],
    "bad_text_after_end": base + "pause_all = yes\n",
    "bad_set_me": rep("daily_loss_stop = 1000 ", "daily_loss_stop = SET_ME "),
    "bad_abc": rep("daily_loss_stop = 1000 ", "daily_loss_stop = abc "),
    "bad_loss_low": rep("daily_loss_stop = 1000 ", "daily_loss_stop = 50 "),
    "bad_loss_comma": rep("daily_loss_stop = 1000 ", "daily_loss_stop = 1,000 "),
    "bad_size_11": rep("size funded = 1", "size funded = 11"),
    "bad_unknown_key": rep("pause_all = no", "pause_all = no\nnews_blackout = on"),
    "bad_dup_key": rep("stage = evaluation", "stage = evaluation\nstage = funded"),
    "bad_dup_section": rep("[strategy PropGuardDrill]", "[strategy PropGuardDrill]\npause = no\nsize evaluation = 1\nsize funded = 1\nsize after_payout = 1\n\n[strategy PropGuardDrill]"),
    "bad_missing_required": rep("max_micros = 0 ", "# max_micros removed "),
    "bad_missing_header": rep("edited_by = you\n", ""),
    "bad_format": rep("format = propguard-settings-1", "format = propguard-settings-2"),
    "bad_flat_1645": rep("flat_by = off  ", "flat_by = 1645  "),
    "bad_session_before_flat": rep("flat_by = off  ", "flat_by = 18:30:00"),
    "bad_session_noon": rep("session_start = 18:00:00", "session_start = 11:00:00"),
    "bad_hedge_off": rep("hedge_guard = on ", "hedge_guard = off "),
    "bad_family_move": rep("# hedge_family_add IDX = RTY, YM", "hedge_family_add MET = MNQ"),
    "bad_account_name": rep("[account Sim101]", "[account My Account!]"),
    "bad_strategy_name": rep("[strategy PropGuardDrill]", "[strategy 2Fast-Strategy]"),
    "bad_stage": rep("stage = evaluation", "stage = eval"),
    "bad_edited_at": rep("edited_at = 2026-01-05 18:00 ET", "edited_at = 05/01/2026 6pm"),
    "bad_roll_no_days": rep("# roll_date MNQ = YYYY-MM-DD", "roll_date MNQ = 2026-12-10"),
    "bad_contract_root": rep("expected_contract MGC = MGC FEB27", "expected_contract MGC = GC FEB27"),
    "bad_half_day": rep("extra_half_days =   ", "extra_half_days = 2026-12-24"),
    "bad_no_all": rep("[all]", "[strategy Dummy]").replace("[strategy Dummy]", "#"),
    "bad_no_equals": rep("pause_all = no", "pause_all no"),
    "bad_header_bracket": rep("[all]", "[all"),
    "bad_version_zero": rep("version = 1", "version = 0"),
    "bad_stale_low": rep("[strategy PropGuardDrill]\npause = no", "[strategy PropGuardDrill]\npause = no\nstale_data_seconds = 2"),
    "bad_end_value": rep("end = propguard-settings-1", "end = done"),
}
exp = []
for n in sorted(cases):
    b = cases[n].encode("utf-8")
    open(os.path.join(F, n + ".txt"), "wb").write(b)
    ok, res = Q.check_bytes(b)
    exp.append(n + "|" + ("OK" if ok else res))
    assert ok == n.startswith("ok_"), (n, res)
open(os.path.join(F, "expected.txt"), "w", encoding="utf-8").write("\n".join(exp) + "\n")
print("\n".join(exp))
