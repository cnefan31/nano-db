#!/usr/bin/env python3
"""Noise analysis for the 10k matrix: same code, two runs, compared against the v0.1.0 baseline.

Answers one question before believing a regression-gate failure: is a flagged cell a real
PicoDB regression, or is the gate threshold inside this machine's run-to-run noise?

Inputs (all committed):
  benchmarks/results/baseline.json                 (v0.1.0, recorded 2026-12-23)
  benchmarks/results/repeat_runs/run1_summary.json (v0.1.5 code, run 1)
  benchmarks/results/repeat_runs/run4_summary.json (v0.1.5 code, run 2; also = benchmarks/results/summary.json)
"""
import json
import os
import statistics
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
RES = os.path.join(ROOT, "benchmarks", "results")


def cells(path):
    return json.load(open(path))["cells"]


def m(c, k):
    return (c.get("metrics") or {}).get(k)


def pct(v, q):
    v = sorted(v)
    if not v:
        return None
    return v[min(len(v) - 1, int(q * (len(v) - 1)))]


def main():
    base = cells(os.path.join(RES, "baseline.json"))
    r1 = cells(os.path.join(RES, "repeat_runs", "run1_summary.json"))
    r2 = cells(os.path.join(RES, "repeat_runs", "run4_summary.json"))

    keys = [k for k in r2 if k in r1 and k in base]

    # 1) run-to-run noise of the SAME binary (v0.1.5), which upper-bounds what the gate can resolve
    tp = [m(r2[k], "ops_per_sec") / m(r1[k], "ops_per_sec") for k in keys if m(r1[k], "ops_per_sec") and m(r2[k], "ops_per_sec")]
    p95 = [m(r2[k], "p95_ms") / m(r1[k], "p95_ms") for k in keys if m(r1[k], "p95_ms") and m(r2[k], "p95_ms")]
    print("=== same-code run-to-run noise (v0.1.5, two full matrix runs, n=%d cells) ===" % len(keys))
    print("throughput ratio run2/run1: p05=%.2f median=%.2f p95=%.2f min=%.2f max=%.2f" % (pct(tp, .05), statistics.median(tp), pct(tp, .95), min(tp), max(tp)))
    print("p95 ratio run2/run1:        p05=%.2f median=%.2f p95=%.2f min=%.2f max=%.2f" % (pct(p95, .05), statistics.median(p95), pct(p95, .95), min(p95), max(p95)))
    print("cells where the same code moved >10%% throughput: %d / %d" % (sum(1 for x in tp if x < 0.9 or x > 1.1), len(tp)))
    print("cells where the same code moved >15%% p95:        %d / %d" % (sum(1 for x in p95 if x < 0.85 or x > 1.15), len(p95)))
    print()

    # 2) gate evaluation, split by implementation family
    def flagged(run):
        out = []
        for k in keys:
            bt, ct = m(base[k], "ops_per_sec"), m(run[k], "ops_per_sec")
            bp, cp = m(base[k], "p95_ms"), m(run[k], "p95_ms")
            if bt and ct and ct < bt * 0.90:
                out.append((k, "throughput", ct / bt))
            if bp and cp and cp > bp * 1.15:
                out.append((k, "p95", cp / bp))
        return out

    f1, f2 = flagged(r1), flagged(r2)
    print("=== gate (throughput <90%% of baseline, or p95 >115%% of baseline) ===")
    for name, f in (("run1", f1), ("run2", f2)):
        pic = [x for x in f if x[0].startswith("picodb")]
        peer = [x for x in f if not x[0].startswith("picodb")]
        print(f"{name}: flagged {len(f)} (PicoDB {len(pic)}, peers {len(peer)})")
    consistent = sorted(set(x[0] for x in f1) & set(x[0] for x in f2))
    print("flagged in BOTH runs (consistent): %d -> %s" % (len(consistent), ", ".join(consistent) if consistent else "none"))
    print()

    # 3) the control that matters: PicoDB vs upstream LiteDB normalised ratio (same engine, same host)
    print("=== normalised PicoDB JIT / LiteDB JIT throughput ratio (balanced) ===")
    print("scenario        baseline   today(median of 2)")
    for sc in ["insert_batch", "single_insert", "point_get", "range", "orderby_skip", "scan_count", "update", "upsert", "delete"]:
        kp, kl = f"picodb-poco_jit__balanced__{sc}", f"litedb-poco_jit__balanced__{sc}"
        rb = m(base[kp], "ops_per_sec") / m(base[kl], "ops_per_sec")
        now = statistics.median([m(r1[kp], "ops_per_sec") / m(r1[kl], "ops_per_sec"),
                                 m(r2[kp], "ops_per_sec") / m(r2[kl], "ops_per_sec")])
        print(f"  {sc:14s} {rb:.3f}x      {now:.3f}x   {'better' if now >= rb else 'worse'}")

    # 4) how many of the PicoDB flags are in cells that did NOT move between the two runs (i.e. noise-only)?
    pic_union = sorted(set(x[0] for x in f1 + f2 if x[0].startswith("picodb")))
    print()
    print("PicoDB cells flagged in at least one run: %d" % len(pic_union))
    for k in pic_union:
        a, b = m(r1[k], "ops_per_sec"), m(r2[k], "ops_per_sec")
        pa, pb = m(r1[k], "p95_ms"), m(r2[k], "p95_ms")
        print(f"  {k}: tp {m(base[k],'ops_per_sec'):.0f} -> {a:.0f}, {b:.0f} | p95 {m(base[k],'p95_ms'):.4f} -> {pa:.4f}, {pb:.4f}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
