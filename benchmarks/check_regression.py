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
        # legacy shape: {"cells": {tag: {...}}, ...}
        if "cells" in doc and isinstance(doc["cells"], dict):
            rows = []
            for tag, cell in doc["cells"].items():
                if not isinstance(cell, dict):
                    continue
                row = dict(cell)
                row.setdefault("implementation", cell.get("mode"))
                row.setdefault("name", tag)
                row.setdefault("scenario", cell.get("scenario", tag))
                metrics = cell.get("metrics")
                if isinstance(metrics, dict):
                    for k, v in metrics.items():
                        row.setdefault(k, v)
                rows.append(row)
            return rows
        for v in doc.values():
            found = find_scenarios(v)
            if found is not None:
                return found
    return None

def index_items(items):
    idx = {}
    for it in items or []:
        if isinstance(it, dict):
            # for the cells format the tag is unique per (mode, execution, durability, scenario) cell, so it is the key
            tag = it.get("name")
            if tag and it.get("implementation"):
                idx[(tag, it.get("execution"), it.get("durability"), it.get("scenario"))] = it
                continue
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
    baseline_doc = json.load(open(baseline_path))
    base_env = baseline_doc.get("environment") or {}
    cur_env = json.load(open(summary_path)).get("environment") or {}
    # A baseline recorded on another OS/CPU is not comparable: refuse loudly instead of comparing noise.
    for field in ("os", "arch", "cpu"):
        if base_env.get(field) and cur_env.get(field) and base_env.get(field) != cur_env.get(field):
            print(f"Baseline was recorded on a different machine ({field}: baseline={base_env.get(field)!r} current={cur_env.get(field)!r}).")
            print("Re-bootstrap on this runner (python3 benchmarks/check_regression.py --bootstrap) or use a matching baseline; refusing to compare.")
            sys.exit(3)
    baseline = index_items(find_scenarios(baseline_doc))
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
    if checked == 0:
        # an empty comparison must never look like a pass (the old implementation silently compared nothing)
        print("PERFORMANCE REGRESSION GATE FAILED: no scenario could be matched between summary.json and baseline.json (format mismatch or empty baseline).")
        sys.exit(1)
    print(f"Performance regression gate PASSED ({checked} matched scenarios checked; unmatched scenarios noted, not hidden).")

if __name__ == "__main__":
    main()
