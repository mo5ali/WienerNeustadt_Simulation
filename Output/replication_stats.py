#!/usr/bin/env python3
"""
replication_stats.py — aggregate replicated stochastic runs of the
Wr. Neustadt DES across replications and compare scenarios.

Standalone script; needs only the Python standard library (uses scipy for the
exact Student-t quantile if it is installed, otherwise a Cornish-Fisher
approximation that is accurate to ~1e-4 for >= 5 degrees of freedom).

Input:  OutputFiles/<SCENARIO>/rep_<k>.json (or .json.gz with --gzip), written by
        dotnet run -c Release -- --scenario=EVERY --replications=20
Output (default OutputFiles/_analysis/):
        kpi_per_replication.csv   one row per scenario × replication × KPI
        kpi_summary.csv           mean of replication means, SD, 95 % CI,
                                  relative half-width, required replications
        paired_comparisons.csv    paired-t CIs on scenario differences
        results_table.html        results table in the layout of
                                  "Simulation_results_per_scenario", with CIs

Usage:
    python Output/replication_stats.py
    python Output/replication_stats.py --root bin/Release/net8.0/OutputFiles
    python Output/replication_stats.py --precision 0.05 --confidence 0.95
    python Output/replication_stats.py --compare GANTRY:ALL --compare BASE:EVA

Method (independent replications; each replication gives one observation per
KPI = the mean over all entities in that run):
  * point estimate  x̄ = mean of the n replication means
  * 95 % CI         x̄ ± t(n-1, 0.975) · s / √n
  * required n      smallest n with t(n-1, 0.975) · s / √n <= h, where
                    h = precision · |x̄| (relative precision, default 5 %),
                    but at least an absolute floor (see ABS_FLOOR) so KPIs
                    with a mean near zero (e.g. waits of a few seconds) do
                    not demand absurd precision. s is the pilot SD.
                    This is the standard confidence-interval method,
                    n ≈ (t · s / h)², iterated because t depends on n.
  * scenario A vs B paired-t on d_k = A_k − B_k (same replication k ⇒ same
                    random numbers via CRN): d̄ ± t(n-1) · s_d / √n.
                    The difference is significant at the 5 % level if the
                    CI excludes 0. The output also reports the correlation
                    between A_k and B_k and the variance ratio
                    Var(d) / (Var(A) + Var(B)); a ratio < 1 means CRN made
                    the comparison more precise than independent runs.
"""

import argparse
import csv
import glob
import gzip
import html
import json
import math
import os
import re
import statistics
import sys
from collections import defaultdict
from datetime import datetime

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.abspath(os.path.join(SCRIPT_DIR, ".."))

SCENARIO_ORDER = ["BASE", "DAC4", "DAC5", "GANTRY", "EVA", "ALL"]
SCENARIO_LABELS = {
    "BASE": "Base (no automation)",
    "DAC4": "DAC Level 4",
    "DAC5": "DAC Level 5",
    "GANTRY": "Auto. brake test + gantry",
    "EVA": "EVA",
    "ALL": "Combined (DAC5 + gantry + EVA)",
}

# (activity type in the log, label in the table)
ACTIVITIES = [
    ("ArrivalDrive", "Arrival drive"),
    ("IncomingTrainPreparation", "Incoming train preparation (ITP)"),
    ("PushOff", "Push-off (compound)"),
    ("PushOffDrive", "Push-off drive"),
    ("Securing", "Securing"),
    ("Coupling", "Coupling"),
    ("OutboundTrainPreparation", "Outbound train preparation (OBTP)"),
    ("DepartureDrive", "Departure drive"),
]

# Absolute floor for the target half-width when computing the required
# number of replications (by unit). Sensible defaults; change if needed.
ABS_FLOOR = {"min": 0.1, "h": 0.05, "count": 1.0}

# Default pairs for the paired comparison (in addition to --compare).
DEFAULT_PAIRS = [("GANTRY", "ALL")] + [(s, "BASE") for s in SCENARIO_ORDER if s != "BASE"]


# ── Student t quantile ────────────────────────────────────────────────────────
def t_quantile(p, df):
    """Quantile of Student's t with df degrees of freedom at probability p."""
    try:
        from scipy.stats import t as _t  # type: ignore
        return float(_t.ppf(p, df))
    except Exception:
        pass
    z = statistics.NormalDist().inv_cdf(p)
    v = float(df)
    # Cornish-Fisher expansion (Abramowitz & Stegun 26.7.5)
    g1 = (z ** 3 + z) / 4
    g2 = (5 * z ** 5 + 16 * z ** 3 + 3 * z) / 96
    g3 = (3 * z ** 7 + 19 * z ** 5 + 17 * z ** 3 - 15 * z) / 384
    g4 = (79 * z ** 9 + 776 * z ** 7 + 1482 * z ** 5 - 1920 * z ** 3 - 945 * z) / 92160
    return z + g1 / v + g2 / v ** 2 + g3 / v ** 3 + g4 / v ** 4


# ── Per-replication KPI extraction ────────────────────────────────────────────
def _ts(s):
    return datetime.fromisoformat(s)


def kpis_for_run(path):
    """Return {kpi_name: (value, unit)} for one replication log."""
    opener = gzip.open if path.endswith(".gz") else open
    with opener(path, "rt", encoding="utf-8") as f:
        doc = json.load(f)
    ents = doc.get("entities") or {}
    events = doc.get("events") or []

    # Activities: Submitted / Started / Completed per activity id.
    sub, start, done, typ = {}, {}, {}, {}
    train_entry, train_arrived_track = {}, {}
    obt_depd_start, obt_departed = {}, {}
    wg_push_start, wg_arr_classif = {}, {}
    wg_waited = set()

    for ev in events:
        et = ev.get("type")
        if et == "ActivityEvent":
            aid = ev["activityId"]
            typ[aid] = ev.get("activityType", "")
            st = ev.get("status")
            if st == "Submitted":
                sub[aid] = _ts(ev["simTime"])
            elif st == "Started":
                start[aid] = _ts(ev["simTime"])
            elif st == "Completed":
                done[aid] = _ts(ev["simTime"])
        elif et == "TrainEvent":
            a, eid = ev.get("action"), ev.get("entityId", "")
            if a == "Entry":
                train_entry[eid] = _ts(ev["simTime"])
            elif a == "ArrivedArrivalTrack":
                train_arrived_track[eid] = _ts(ev["simTime"])
            elif a == "DEPDStarted":
                obt_depd_start[eid] = _ts(ev["simTime"])
            elif a == "Departed":
                obt_departed[eid] = _ts(ev["simTime"])
        elif et == "WagonGroupEvent":
            a, eid = ev.get("action"), ev.get("entityId", "")
            if a == "PushingToTrack":
                t = _ts(ev["simTime"])
                for one in eid.split("+"):
                    if one not in wg_push_start or t < wg_push_start[one]:
                        wg_push_start[one] = t
            elif a == "ArrivedClassificationTrack":
                wg_arr_classif.setdefault(eid, _ts(ev["simTime"]))
            elif a == "WaitingForClassificationTrack":
                wg_waited.add(eid)

    out = {}

    def put(name, value, unit):
        out[name] = (value, unit)

    by_type_dur = defaultdict(list)
    by_type_wait = defaultdict(list)
    unstarted = 0
    known_types = {t for t, _ in ACTIVITIES}
    for aid, t in typ.items():
        if t not in known_types:
            continue  # e.g. ResourceCU's own "ResourceRequest" rows
        if aid in start and aid in sub:
            by_type_wait[t].append((start[aid] - sub[aid]).total_seconds() / 60.0)
        elif aid in sub:
            unstarted += 1
        if aid in start and aid in done:
            by_type_dur[t].append((done[aid] - start[aid]).total_seconds() / 60.0)

    for t, label in ACTIVITIES:
        d, w = by_type_dur.get(t, []), by_type_wait.get(t, [])
        put(f"{label} | Duration", statistics.fmean(d) if d else float("nan"), "min")
        put(f"{label} | Wait for resources", statistics.fmean(w) if w else float("nan"), "min")
        put(f"{label} | Count", float(len(w)), "count")

    # Wagon groups: parent train and outbound train.
    wg_parent = {}
    for tid, t in (ents.get("inboundTrains") or {}).items():
        for wg in t.get("wagonGroupIds") or []:
            wg_parent[wg] = tid
    wg_obt = {}
    obts = ents.get("outboundTrains") or {}
    for oid, o in obts.items():
        for wg in o.get("wagonGroupIds") or []:
            wg_obt[wg] = oid

    arr_yard, cls_yard, station = [], [], []
    left = 0
    for wg, oid in wg_obt.items():
        if oid not in obt_departed:
            continue
        left += 1
        tid = wg_parent.get(wg)
        if tid in train_arrived_track and wg in wg_push_start:
            arr_yard.append((wg_push_start[wg] - train_arrived_track[tid]).total_seconds() / 3600.0)
        if wg in wg_arr_classif and oid in obt_depd_start:
            cls_yard.append((obt_depd_start[oid] - wg_arr_classif[wg]).total_seconds() / 3600.0)
        if tid in train_entry:
            station.append((obt_departed[oid] - train_entry[tid]).total_seconds() / 3600.0)

    put("Time in arrival yard", statistics.fmean(arr_yard) if arr_yard else float("nan"), "h")
    put("Time in classification yard", statistics.fmean(cls_yard) if cls_yard else float("nan"), "h")
    put("Total time in station", statistics.fmean(station) if station else float("nan"), "h")
    put("Wagon groups that left the station", float(left), "count")
    put("Outbound trains departed", float(len(obt_departed)), "count")
    put("Outbound trains formed", float(len(obts)), "count")
    put("Wagon groups that waited for a classification track", float(len(wg_waited)), "count")
    all_wgs = set(wg_parent)
    put("Wagon groups never classified", float(len(all_wgs - set(wg_arr_classif))), "count")
    put("Wagon groups still on classification tracks at end", float(len(set(wg_arr_classif) - set(wg_obt))), "count")
    put("Activities never started (censored)", float(unstarted), "count")

    run = (doc.get("metadata") or {}).get("run") or {}
    return out, run


# ── Statistics ────────────────────────────────────────────────────────────────
def summarize(values, confidence, precision, unit):
    vals = [v for v in values if v is not None and not math.isnan(v)]
    n = len(vals)
    res = {"n": n, "mean": float("nan"), "sd": float("nan"), "lo": float("nan"),
           "hi": float("nan"), "hw": float("nan"), "rel_hw": float("nan"),
           "n_required": "", "basis": ""}
    if n == 0:
        return res
    m = statistics.fmean(vals)
    res["mean"] = m
    if n < 2:
        return res
    s = statistics.stdev(vals)
    t = t_quantile(0.5 + confidence / 2, n - 1)
    hw = t * s / math.sqrt(n)
    res.update(sd=s, lo=m - hw, hi=m + hw, hw=hw,
               rel_hw=(hw / abs(m)) if m != 0 else float("nan"))
    # Required replications
    if s == 0:
        # No variation across replications (e.g. a wait that is always 0, or a
        # count fixed by the input): any n gives the same answer.
        res["n_required"], res["basis"] = "", "no variation"
        return res
    h_rel = precision * abs(m)
    h = max(h_rel, ABS_FLOOR.get(unit, 0.0))
    res["basis"] = f"relative {precision:.0%}" if h == h_rel else f"absolute floor {ABS_FLOOR[unit]} {unit}"
    k = 2
    while k < 100000:
        if t_quantile(0.5 + confidence / 2, k - 1) * s / math.sqrt(k) <= h:
            break
        k += 1
    res["n_required"] = k
    return res


def paired(a_vals, b_vals, confidence):
    d = [a - b for a, b in zip(a_vals, b_vals)]
    n = len(d)
    if n < 2:
        return None
    m = statistics.fmean(d)
    s = statistics.stdev(d)
    t = t_quantile(0.5 + confidence / 2, n - 1)
    hw = t * s / math.sqrt(n)
    va, vb = statistics.variance(a_vals), statistics.variance(b_vals)
    rho = float("nan")
    if va > 0 and vb > 0:
        cov = sum((x - statistics.fmean(a_vals)) * (y - statistics.fmean(b_vals))
                  for x, y in zip(a_vals, b_vals)) / (n - 1)
        rho = cov / math.sqrt(va * vb)
    vr = (s * s) / (va + vb) if (va + vb) > 0 else float("nan")
    sig = (m - hw > 0) or (m + hw < 0)
    if s == 0:
        sig = m != 0
    return {"n": n, "mean_diff": m, "sd_diff": s, "lo": m - hw, "hi": m + hw,
            "significant": sig, "rho": rho, "var_ratio": vr}


# ── Formatting ────────────────────────────────────────────────────────────────
def fmt_num(x, unit):
    if x is None or (isinstance(x, float) and math.isnan(x)):
        return "–"
    if unit == "count":
        return f"{x:.0f}" if abs(x - round(x)) < 1e-9 else f"{x:.1f}"
    if unit == "h":
        sign = "-" if x < 0 else ""
        x = abs(x)
        hh = int(x)
        mm = int(round((x - hh) * 60))
        if mm == 60:
            hh, mm = hh + 1, 0
        return f"{sign}{hh}:{mm:02d}"
    if abs(x) < 1:
        return f"{x:.2f}"
    return f"{x:.1f}"


def unit_suffix(unit):
    return {"min": " min", "h": " h", "count": ""}[unit]


def find_root(arg_root):
    if arg_root:
        return os.path.abspath(arg_root)
    candidates = []
    for cfg in ("Release", "Debug"):
        p = os.path.join(REPO_ROOT, "bin", cfg, "net8.0", "OutputFiles")
        reps = glob.glob(os.path.join(p, "*", "rep_*.json")) + glob.glob(os.path.join(p, "*", "rep_*.json.gz"))
        if reps:
            candidates.append((max(os.path.getmtime(r) for r in reps), p))
    if not candidates:
        sys.exit("No OutputFiles/<SCENARIO>/rep_<k>.json found under bin/Release or bin/Debug. "
                 "Run the replications first, or pass --root.")
    return sorted(candidates)[-1][1]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--root", help="OutputFiles folder (default: newest of bin/Release|Debug/net8.0/OutputFiles)")
    ap.add_argument("--out", help="output folder (default: <root>/_analysis)")
    ap.add_argument("--scenarios", nargs="*", help="subset of scenarios (default: all found)")
    ap.add_argument("--confidence", type=float, default=0.95)
    ap.add_argument("--precision", type=float, default=0.05,
                    help="target relative CI half-width for the required-n estimate (default 0.05)")
    ap.add_argument("--compare", action="append", default=[],
                    help="extra paired comparison A:B (A minus B), e.g. GANTRY:ALL")
    args = ap.parse_args()

    root = find_root(args.root)
    out_dir = os.path.abspath(args.out or os.path.join(root, "_analysis"))
    os.makedirs(out_dir, exist_ok=True)
    print(f"Reading replications from {root}")

    # Load
    data = {}       # scenario -> rep -> {kpi: value}
    units = {}
    runinfo = {}
    for sdir in sorted(glob.glob(os.path.join(root, "*"))):
        scen = os.path.basename(sdir)
        if scen.startswith("_") or not os.path.isdir(sdir):
            continue
        if args.scenarios and scen not in args.scenarios:
            continue
        files = glob.glob(os.path.join(sdir, "rep_*.json")) + glob.glob(os.path.join(sdir, "rep_*.json.gz"))
        if not files:
            continue
        for fpath in sorted(files, key=lambda p: int(re.findall(r"rep_(\d+)", p)[0])):
            rep = int(re.findall(r"rep_(\d+)", fpath)[0])
            k, run = kpis_for_run(fpath)
            data.setdefault(scen, {})[rep] = {name: v for name, (v, u) in k.items()}
            for name, (v, u) in k.items():
                units[name] = u
            runinfo.setdefault(scen, run)
            if run and run.get("replication") not in (None, rep):
                print(f"  WARNING: {fpath} says replication {run.get('replication')}")
        print(f"  {scen:7s} {len(data[scen])} replications")

    scenarios = [s for s in SCENARIO_ORDER if s in data] + sorted(s for s in data if s not in SCENARIO_ORDER)
    seeds = {s: runinfo[s].get("masterSeed") for s in scenarios}
    if len(set(seeds.values())) > 1:
        print(f"  WARNING: different master seeds across scenarios: {seeds} — CRN pairing is invalid.")
    kpi_names = list(units)

    # Per-replication CSV
    with open(os.path.join(out_dir, "kpi_per_replication.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["scenario", "replication", "kpi", "unit", "value"])
        for s in scenarios:
            for rep in sorted(data[s]):
                for k in kpi_names:
                    w.writerow([s, rep, k, units[k], data[s][rep].get(k)])

    # Summary
    summary = {}
    for s in scenarios:
        reps = sorted(data[s])
        for k in kpi_names:
            summary[(s, k)] = summarize([data[s][r].get(k) for r in reps], args.confidence, args.precision, units[k])
    with open(os.path.join(out_dir, "kpi_summary.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["scenario", "kpi", "unit", "n", "mean", "sd", "ci_low", "ci_high", "half_width",
                    "rel_half_width", f"n_required_{args.precision:.0%}", "n_required_basis"])
        for s in scenarios:
            for k in kpi_names:
                r = summary[(s, k)]
                w.writerow([s, k, units[k], r["n"], r["mean"], r["sd"], r["lo"], r["hi"], r["hw"],
                            r["rel_hw"], r["n_required"], r["basis"]])

    # Paired comparisons
    pairs = []
    for spec in args.compare:
        a, b = spec.split(":")
        pairs.append((a.strip().upper(), b.strip().upper()))
    for p in DEFAULT_PAIRS:
        if p not in pairs:
            pairs.append(p)
    pairs = [(a, b) for a, b in pairs if a in data and b in data]
    comps = {}
    with open(os.path.join(out_dir, "paired_comparisons.csv"), "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["A", "B", "kpi", "unit", "n_pairs", "mean_A", "mean_B", "mean_diff_A_minus_B",
                    "ci_low", "ci_high", "significant", "corr_A_B", "var_ratio_paired_vs_independent"])
        for a, b in pairs:
            common = sorted(set(data[a]) & set(data[b]))
            for k in kpi_names:
                av = [data[a][r].get(k) for r in common]
                bv = [data[b][r].get(k) for r in common]
                if any(v is None or math.isnan(v) for v in av + bv):
                    continue
                c = paired(av, bv, args.confidence)
                if c is None:
                    continue
                comps[(a, b, k)] = c
                w.writerow([a, b, k, units[k], c["n"], statistics.fmean(av), statistics.fmean(bv),
                            c["mean_diff"], c["lo"], c["hi"], c["significant"], c["rho"], c["var_ratio"]])

    # Console: headline test
    k_itp = "Incoming train preparation (ITP) | Duration"
    if ("GANTRY", "ALL", k_itp) in comps:
        c = comps[("GANTRY", "ALL", k_itp)]
        ga, al = summary[("GANTRY", k_itp)], summary[("ALL", k_itp)]
        print("\nTest case — ITP duration, GANTRY vs ALL (paired-t, CRN):")
        print(f"  GANTRY {ga['mean']:.3f} min [{ga['lo']:.3f}, {ga['hi']:.3f}]   "
              f"ALL {al['mean']:.3f} min [{al['lo']:.3f}, {al['hi']:.3f}]")
        print(f"  difference GANTRY − ALL = {c['mean_diff']:.3f} min, {args.confidence:.0%} CI "
              f"[{c['lo']:.3f}, {c['hi']:.3f}] → {'SIGNIFICANT' if c['significant'] else 'not significant'}"
              f" (corr {c['rho']:.2f}, Var(d)/(VarA+VarB) = {c['var_ratio']:.2f})")

    # Console: required replications (max over scenarios per KPI)
    print(f"\nRequired replications for ±{args.precision:.0%} relative precision at {args.confidence:.0%} "
          f"(max over scenarios; absolute floors {ABS_FLOOR}):")
    for k in kpi_names:
        ns = [(summary[(s, k)]["n_required"], s) for s in scenarios if summary[(s, k)]["n_required"] != ""]
        if ns:
            n_max, s_max = max(ns)
            print(f"  {k:62s} {n_max:5d}  ({s_max})")

    write_html(out_dir, scenarios, summary, comps, units, data, args, runinfo, pairs)
    print(f"\nWrote {out_dir}{os.sep}kpi_per_replication.csv, kpi_summary.csv, paired_comparisons.csv, results_table.html")


# ── HTML results table (same layout as the deterministic results PDF) ────────
CSS = """
body{font-family:Arial,Helvetica,sans-serif;font-size:11px;color:#111;margin:28px}
h1{font-size:20px;margin:0 0 4px}h2{font-size:15px;margin:18px 0 6px}
.sub{color:#444;margin-bottom:10px}
table{border-collapse:collapse;width:100%;margin-bottom:6px}
th,td{border:1px solid #999;padding:3px 6px;text-align:center;vertical-align:middle}
th{background:#e6edf7;font-weight:bold}
td.act{background:#f2f2f2;font-weight:bold;text-align:left;width:130px}
td.row{text-align:left;font-weight:bold;font-size:10px;width:78px}
td.rowg{text-align:left;font-weight:bold;background:#f2f2f2}
tr.grp td{border-top:2px solid #555}
.m{font-weight:bold;font-size:12px}.ci{color:#666;font-size:9.5px}
.cnt{color:#555}.sig{color:#0a6b2a;font-weight:bold}.ns{color:#a33;font-weight:bold}
ul{margin:4px 0 0 16px;padding:0}li{margin:2px 0}
.small{font-size:10px;color:#333}
@page{size:A4 landscape;margin:10mm}
@media print{body{margin:0}.pb{page-break-before:always}}
"""


def cell(r, unit, show_ci=True):
    if r["n"] == 0 or math.isnan(r["mean"]):
        return "<td>–</td>"
    m = fmt_num(r["mean"], unit) + unit_suffix(unit)
    if not show_ci or math.isnan(r["hw"]):
        return f'<td><span class="m">{html.escape(m)}</span></td>'
    if r["hw"] == 0:
        ci = "(no variation)"
    else:
        ci = f"[{fmt_num(r['lo'], unit)}, {fmt_num(r['hi'], unit)}]"
    return f'<td><span class="m">{html.escape(m)}</span> <span class="ci">{html.escape(ci)}</span></td>'


def write_html(out_dir, scenarios, summary, comps, units, data, args, runinfo, pairs):
    n_reps = {s: len(data[s]) for s in scenarios}
    seed = next((runinfo[s].get("masterSeed") for s in scenarios if runinfo[s].get("masterSeed")), "?")
    conf = f"{args.confidence:.0%}"
    hdr = "".join(f"<th>{html.escape(SCENARIO_LABELS.get(s, s))}</th>" for s in scenarios)
    h = [f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>Simulation results per scenario (replications)</title><style>{CSS}</style></head><body>"]
    h.append("<h1>Simulation results per scenario – Wr. Neustadt DES (stochastic, replicated)</h1>")
    reps_txt = ", ".join(f"{s} {n_reps[s]}" for s in scenarios)
    h.append(f"<div class='sub'>{datetime.now():%d %b %Y} · Input: InboundTrains_WN_2025-01 (331 inbound trains, January 2025). "
             f"Each cell: <b>mean of the replication means</b> and its {conf} confidence interval [low, high] "
             f"across replications (replications: {html.escape(reps_txt)}; master seed {html.escape(str(seed))}; "
             f"common random numbers across scenarios). Process times: V4 values as means of the distributions in "
             f"Models/ProcessTimes.cs.</div>")

    h.append("<h2>Activity durations and waits</h2>")
    h.append(f"<table><tr><th>Activity</th><th></th>{hdr}</tr>")
    for _, label in ACTIVITIES:
        for i, (row, rk) in enumerate([("Duration", "Duration"), ("Wait for resources", "Wait for resources"), ("Count", "Count")]):
            k = f"{label} | {rk}"
            cls = " class='grp'" if i == 0 else ""
            first = f"<td class='act' rowspan='3'>{html.escape(label)}</td>" if i == 0 else ""
            cells = "".join(cell(summary[(s, k)], units[k], show_ci=(rk != "Count") or True) for s in scenarios)
            h.append(f"<tr{cls}>{first}<td class='row'>{row}</td>{cells}</tr>")
    h.append("</table>")

    h.append("<h2 class='pb'>Wagon groups and trains</h2>")
    h.append(f"<table><tr><th></th>{hdr}</tr>")
    for k in ["Time in arrival yard", "Time in classification yard", "Total time in station",
              "Wagon groups that left the station", "Outbound trains departed", "Outbound trains formed",
              "Wagon groups that waited for a classification track", "Wagon groups never classified",
              "Wagon groups still on classification tracks at end"]:
        cells = "".join(cell(summary[(s, k)], units[k]) for s in scenarios)
        h.append(f"<tr class='grp'><td class='rowg'>{html.escape(k)}</td>{cells}</tr>")
    h.append("</table>")

    # Headline comparison
    k_itp = "Incoming train preparation (ITP) | Duration"
    if ("GANTRY", "ALL", k_itp) in comps:
        c = comps[("GANTRY", "ALL", k_itp)]
        verdict = "<span class='sig'>significant</span>" if c["significant"] else "<span class='ns'>not significant</span>"
        h.append("<h2>Test case: ITP duration, GANTRY vs ALL</h2>")
        h.append(f"<p>Paired-t on the {c['n']} replication pairs (CRN): difference GANTRY − ALL = "
                 f"<b>{c['mean_diff']:.2f} min</b>, {conf} CI [{c['lo']:.2f}, {c['hi']:.2f}] min → {verdict} at the "
                 f"{1 - args.confidence:.0%} level. Correlation between paired replications {c['rho']:.2f}; "
                 f"Var(d) / (Var(A)+Var(B)) = {c['var_ratio']:.2f}.</p>")

    # All paired comparisons (compact: significant or not per KPI)
    h.append("<h2>Paired comparisons (A − B, " + conf + " CI)</h2>")
    key_kpis = [f"{lbl} | Duration" for _, lbl in ACTIVITIES] + \
               [f"{lbl} | Wait for resources" for _, lbl in ACTIVITIES] + \
               ["Time in arrival yard", "Time in classification yard", "Total time in station",
                "Outbound trains departed"]
    phdr = "".join(f"<th>{html.escape(a)} − {html.escape(b)}</th>" for a, b in pairs)
    h.append(f"<table><tr><th>KPI</th>{phdr}</tr>")
    for k in key_kpis:
        row = []
        for a, b in pairs:
            c = comps.get((a, b, k))
            if c is None:
                row.append("<td>–</td>")
                continue
            u = units[k]
            mark = "sig" if c["significant"] else "ns"
            sym = "✔" if c["significant"] else "✘"
            row.append(f"<td><span class='m'>{fmt_num(c['mean_diff'], u)}{unit_suffix(u)}</span> "
                       f"<span class='ci'>[{fmt_num(c['lo'], u)}, {fmt_num(c['hi'], u)}]</span> "
                       f"<span class='{mark}'>{sym}</span></td>")
        h.append(f"<tr><td class='rowg'>{html.escape(k)}</td>{''.join(row)}</tr>")
    h.append("</table><div class='small'>✔ = CI excludes 0 (significant at the "
             f"{1 - args.confidence:.0%} level); ✘ = not significant. No multiple-comparison correction "
             "(Bonferroni would use a wider CI per comparison).</div>")

    # Required replications
    h.append(f"<h2 class='pb'>Required replications (±{args.precision:.0%} relative precision, {conf} CI)</h2>")
    h.append(f"<table><tr><th>KPI</th>{hdr}</tr>")
    for k in [k for k in units if not k.startswith("Activities never") and not k.startswith("Wagon groups never")]:
        cells = []
        for s in scenarios:
            r = summary[(s, k)]
            nreq = r["n_required"]
            rel = r["rel_hw"]
            relt = f"{rel:.1%}" if not math.isnan(rel) else "–"
            star = "*" if r["basis"].startswith("absolute") else ""
            if nreq == "":
                cells.append("<td><span class='ci'>no variation</span></td>" if r["basis"] == "no variation" else "<td>–</td>")
            else:
                cells.append(f"<td><span class='m'>{nreq}{star}</span> <span class='ci'>(now ±{relt})</span></td>")
        h.append(f"<tr><td class='rowg'>{html.escape(k)}</td>{''.join(cells)}</tr>")
    h.append("</table>")

    h.append("<h2>Notes</h2><ul>")
    h.append("<li><b>Wait</b> = activity requested → started (waiting for workers / locos / passage track / exit gate), "
             "over all activities that started. <b>Count</b> = number of started activities per replication.</li>")
    h.append("<li><b>Wagon-group times</b> cover groups that left the station: arrival yard = train on arrival track → "
             "the group's push-off drive starts; classification yard = group on classification track → its outbound "
             "train starts the departure drive; station = inbound train entry → outbound train exit.</li>")
    h.append("<li><b>Bug fixes in this version:</b> departed train locos go back to the train-loco pool; wagon groups "
             "without a free classification track wait on the arrival track (residual push-off) instead of being dropped.</li>")
    h.append("<li><b>Required replications</b>: smallest n with t(n−1) · s / √n ≤ h, h = "
             f"{args.precision:.0%} × |mean| (pilot SD s). * = an absolute floor governs "
             f"({ABS_FLOOR['min']} min, {ABS_FLOOR['h']} h, {ABS_FLOOR['count']:.0f} for counts) because the mean is "
             "close to zero. \"now ±x %\" = relative half-width reached with the pilot.</li>")
    h.append("<li>Stochastic process times: triangular / uniform factors around the V4 values (mean-preserving); "
             "distributions and sources in Models/ProcessTimes.cs. Ranges marked [source needed] are assumptions.</li>")
    h.append("</ul></body></html>")
    with open(os.path.join(out_dir, "results_table.html"), "w", encoding="utf-8") as f:
        f.write("\n".join(h))


if __name__ == "__main__":
    main()
