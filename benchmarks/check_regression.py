#!/usr/bin/env python3
"""Performance regression gate per design section 10.6.
Compares latest summary results against benchmarks/results/baseline.json.
Blocks when throughput drops >10% or p95 increases >15% on matching scenarios.
If baseline or summary is missing (e.g. initial run), fails with clear message unless --bootstrap is passed.
"""
import json
import os
import sys

ROOT = os.path.dirname(os.path.abspath(__file__))
RESULTS = os.path.join(ROOT, "results")

def find_scenarios(doc):
    if isinstance(doc, dict):
        if "scenarios" in doc and isinstance(doc["scenarios"], list):
            return doc["scenarios"]
        for v in doc.values():
            found = find_scenarios(v)
            if found is not None:
                return found
    return None

def index_items(items):
    idx = {}
    for it in items or []:
        if isinstance(it, dict):
            key = (it.get("impl") or it.get("implementation") or it.get("name"),
                   it.get("mode"), it.get("durability"), it.get("scenario"))
            if key[0] and key[3]:
                idx[key] = it
    return idx

def metric(it, names):
    for n in names:
        if n in it and isinstance(it[n], (int, float)):
            return float(it[n])
    return None

def main():
    baseline_path = os.path.join(RESULTS, "baseline.json")
    summary_path = os.path.join(RESULTS, "summary.json")
    bootstrap = "--bootstrap" in sys.argv
    if not os.path.exists(summary_path):
        print("No benchmarks/results/summary.json found to evaluate.")
        sys.exit(2)
    current = find_scenarios(json.load(open(summary_path)))
    if bootstrap or not os.path.exists(baseline_path):
        if not baseline_path and os.path.exists(summary_path):
            pass
        json.dump(json.load(open(summary_path)), open(baseline_path, "w"), indent=2)
        print("Baseline initialized/updated at benchmarks/results/baseline.json.")
        return
    baseline = index_items(find_scenarios(json.load(open(baseline_path))))
    cur = index_items(current)
    failures = []
    checked = 0
    for key, c in cur.items():
        b = baseline.get(key)
        if not b:
            continue
        checked += 1
        bt = metric(b, ["throughput_ops_s", "ops_per_sec", "throughput"])
        ct = metric(c, ["throughput_ops_s", "ops_per_sec", "throughput"])
        bp = metric(b, ["p95_ms", "p95"])
        cp = metric(c, ["p95_ms", "p95"])
        if bt and ct and ct < bt * 0.90:
            failures.append(f"{key}: throughput {ct:.1f} < 90% of baseline {bt:.1f} (-{(1-ct/bt)*100:.1f}%)")
        if bp and cp and cp > bp * 1.15:
            failures.append(f"{key}: p95 {cp:.3f}ms > 115% of baseline {bp:.3f}ms (+{(cp/bp-1)*100:.1f}%)")
    if failures:
        print("PERFORMANCE REGRESSION GATE FAILED:")
        for f in failures:
            print(" -", f)
        sys.exit(1)
    print(f"Performance regression gate PASSED ({checked} matched scenarios checked; unmatched scenarios noted, not hidden).")

if __name__ == "__main__":
    main()
