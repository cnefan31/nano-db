#!/usr/bin/env python3
"""Reproducible independent-process matrix runner for PicoDB / LiteDB / SQLite comparison.

Each (mode, durability, scenario) runs as its own OS process invocation, exactly once per cell.
Raw JSON per cell is written to benchmarks/results/raw/<mode>__<durability>__<scenario>.json,
stdout/stderr + /usr/bin/time -l resource stats to benchmarks/results/logs/...log, and
benchmarks/results/summary.json is rewritten incrementally after every process completes.
"""
import json
import os
import re
import subprocess
import sys
import time
import platform
import datetime

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
BENCH = os.path.join(ROOT, "benchmarks")
RAW = os.path.join(BENCH, "results", "raw")
LOGS = os.path.join(BENCH, "results", "logs")
PUB = os.path.join(BENCH, "results", "publish")
DBROOT = os.path.join(BENCH, "results", "tmp_dbs")
os.makedirs(RAW, exist_ok=True)
os.makedirs(LOGS, exist_ok=True)
os.makedirs(DBROOT, exist_ok=True)

JIT_DIR = os.path.join(PUB, "comparison-jit")
JIT_DLL = os.path.join(JIT_DIR, "PicoDB.Comparison.dll")
AOT_DIR = os.path.join(PUB, "comparison-aot")
AOT_BIN = os.path.join(AOT_DIR, "PicoDB.Comparison.Aot")

# Modes that run on JIT published output vs NativeAOT published output.
# Upstream LiteDB cannot be compiled into the same AOT binary (LiteDB.dll fails ILC IL2104/IL3053).
RUN_PLAN = [
    ("picodb-poco", "jit", "balanced", "all"),
    ("picodb-poco", "jit", "durable", "writes"),
    ("picodb-bson", "jit", "balanced", "all"),
    ("picodb-bson", "jit", "durable", "writes"),
    ("picodb-poco", "aot", "balanced", "all"),
    ("picodb-poco", "aot", "durable", "writes"),
    ("picodb-bson", "aot", "balanced", "all"),
    ("picodb-bson", "aot", "durable", "writes"),
    ("litedb-poco", "jit", "balanced", "all"),
    ("litedb-poco", "jit", "durable", "writes"),
    ("litedb-bson", "jit", "balanced", "all"),
    ("litedb-bson", "jit", "durable", "writes"),
    ("sqlite-poco", "jit", "balanced", "all"),
    ("sqlite-poco", "jit", "durable", "writes"),
    ("sqlite-manual", "jit", "balanced", "all"),
    ("sqlite-manual", "jit", "durable", "writes"),
    ("sqlite-poco", "aot", "balanced", "all"),
    ("sqlite-poco", "aot", "durable", "writes"),
    ("sqlite-manual", "aot", "balanced", "all"),
    ("sqlite-manual", "aot", "durable", "writes"),
]

ALL_SCENARIOS = [
    "insert_batch", "single_insert", "point_get", "range",
    "orderby_skip", "scan_count", "update", "upsert", "delete"
]
WRITE_SCENARIOS = ["insert_batch", "single_insert", "update", "upsert", "delete"]
# durable run plan: the five write scenarios plus point_get, which the report documents as the durable read
# reference. The v0.1.0 baseline (150 cells) was recorded with this list, so it must stay in sync with it.
DURABLE_SCENARIOS = WRITE_SCENARIOS + ["point_get"]


def build_cmd(mode, kind, durability, scenario, out_path, extra):
    base_args = [
        "--mode", mode, "--durability", durability, "--count", "10000",
        "--scenario", scenario, "--out", out_path,
        "--dbdir", DBROOT, "--keepdb", "true"
    ] + extra
    if kind == "jit":
        cmd = ["/usr/bin/time", "-l", "dotnet", "exec", JIT_DLL] + base_args
        cwd = JIT_DIR
    else:
        cmd = ["/usr/bin/time", "-l", AOT_BIN] + base_args
        cwd = AOT_DIR  # libe_sqlite3.dylib resolves next to AOT binary
    return cmd, cwd


def parse_time_l(stderr_text):
    info = {}
    m = re.search(r"([\d.]+)\s+real", stderr_text)
    if m:
        info["wall_time_sec"] = float(m.group(1))
    m = re.search(r"(\d+)\s+maximum resident set size", stderr_text)
    if m:
        info["peak_rss_bytes"] = int(m.group(1))
    m = re.search(r"(\d+)\s+peak memory footprint", stderr_text)
    if m:
        info["peak_memory_footprint_bytes"] = int(m.group(1))
    return info


def save_summary(summary, t_start):
    summary["generated_at_utc"] = datetime.datetime.utcnow().isoformat() + "Z"
    summary["elapsed_sec"] = time.time() - t_start
    tmp = os.path.join(BENCH, "results", "summary.json.tmp")
    with open(tmp, "w") as f:
        json.dump(summary, f, indent=2)
    os.replace(tmp, os.path.join(BENCH, "results", "summary.json"))


def run_one(cmd, cwd):
    t0 = time.time()
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True, timeout=300)
    wall = time.time() - t0
    return p.returncode, p.stdout, p.stderr, wall


def main():
    t_start = time.time()
    # Remove stale comparison raw files from earlier partial runs (keep micro-*.json)
    for fn in os.listdir(RAW):
        if fn.endswith(".json") and not fn.startswith("micro-"):
            os.remove(os.path.join(RAW, fn))
    summary = {
        "description": "Independent-process end-to-end matrix (one OS process per mode x durability x scenario)",
        "runner": "benchmarks/run_matrix.py",
        "count_arg": 10000,
        "seed": 42,
        "cells": {},
        "cold_open": {},
        "failures": [],
    }
    env_info = {
        "os": platform.platform(),
        "macos_version": platform.mac_ver()[0],
        "arch": platform.machine(),
        "python_platform": platform.platform(),
    }
    try:
        env_info["cpu"] = subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"], text=True).strip()
        env_info["ram_bytes"] = int(subprocess.check_output(["sysctl", "-n", "hw.memsize"], text=True).strip())
        env_info["logical_cpus"] = int(subprocess.check_output(["sysctl", "-n", "hw.logicalcpu"], text=True).strip())
        env_info["dotnet_sdk"] = subprocess.check_output(["dotnet", "--version"], text=True).strip()
    except Exception as e:
        env_info["probe_error"] = str(e)
    summary["environment"] = env_info

    # Reuse published binaries (built with 0 IL warnings for AOT)
    total = sum(len(ALL_SCENARIOS if sc == "all" else (DURABLE_SCENARIOS if sc == "writes" else sc)) for _, _, _, sc in RUN_PLAN)
    done = 0
    for mode, kind, durability, sc_spec in RUN_PLAN:
        scenarios = ALL_SCENARIOS if sc_spec == "all" else (DURABLE_SCENARIOS if sc_spec == "writes" else sc_spec)
        for sc in scenarios:
            done += 1
            tag = f"{mode}_{kind}__{durability}__{sc}"
            out_json = os.path.join(RAW, tag + ".json")
            log_path = os.path.join(LOGS, tag + ".log")
            cmd, cwd = build_cmd(mode, kind, durability, sc, out_json, [])
            print(f"[{done}/{total}] {tag} ...", flush=True)
            rc, out, err, wall = run_one(cmd, cwd)
            with open(log_path, "w") as lf:
                lf.write("CMD: " + " ".join(cmd) + "\nCWD: " + cwd + "\nEXIT: " + str(rc) + "\n")
                lf.write("--- STDOUT ---\n" + out + "\n--- STDERR ---\n" + err)
            tinfo = parse_time_l(err)
            cell_entry = {
                "mode": mode, "execution": kind, "durability": durability, "scenario": sc,
                "exit_code": rc, "wall_time_sec": round(wall, 3),
                "raw_file": "benchmarks/results/raw/" + os.path.basename(out_json),
                "log_file": "benchmarks/results/logs/" + os.path.basename(log_path),
                "peak_rss_bytes": tinfo.get("peak_rss_bytes"),
                "peak_rss_bytes_kind": "/usr/bin/time -l maximum resident set size",
            }
            if os.path.exists(out_json):
                try:
                    with open(out_json) as jf:
                        jd = json.load(jf)
                    cell_entry["success"] = jd.get("success")
                    s = jd.get("scenarios", {}).get(sc)
                    if s:
                        dbsize = s.get("db_size_after_import") or s.get("db_size_after_scenario") or {}
                        cell_entry["metrics"] = {
                            "iterations": s.get("iterations"),
                            "ops_per_sec": s.get("ops_per_sec"),
                            "docs_per_second": s.get("docs_per_second"),
                            "p50_ms": s.get("p50_ms"),
                            "p95_ms": s.get("p95_ms"),
                            "p99_ms": s.get("p99_ms"),
                            "alloc_bytes_per_op": s.get("alloc_bytes_per_op"),
                            "db_size_total_bytes": dbsize.get("total_bytes"),
                            "cold_first_point_get_ms_after_preload": s.get("cold_first_point_get_ms_after_preload"),
                            "import_ms_preload_10000": s.get("import_ms_preload_10000"),
                        }
                    if not jd.get("success"):
                        cell_entry["error"] = jd.get("error")
                        summary["failures"].append(cell_entry)
                except Exception as e:
                    cell_entry["success"] = False
                    cell_entry["parse_error"] = str(e)
                    summary["failures"].append(cell_entry)
            else:
                cell_entry["success"] = False
                cell_entry["error"] = "No output JSON produced (exit " + str(rc) + "): " + err[-600:]
                summary["failures"].append(cell_entry)
            summary["cells"][tag] = cell_entry
            save_summary(summary, t_start)

    # Cold open measurement: pre-populate 10k doc DBs per mode, then fresh process open + first point query
    print("[ColdOpen] Preloading persistent DB files and measuring fresh-process open+first-query...", flush=True)
    cold_modes = [
        ("picodb-poco", "jit"), ("picodb-poco", "aot"),
        ("picodb-bson", "jit"), ("picodb-bson", "aot"),
        ("litedb-poco", "jit"), ("litedb-bson", "jit"),
        ("sqlite-poco", "jit"), ("sqlite-poco", "aot"),
        ("sqlite-manual", "jit"), ("sqlite-manual", "aot"),
    ]
    for mode, kind in cold_modes:
        tag = f"{mode}_{kind}"
        ckey = f"cold_{tag}"
        cold_db_dir = os.path.join(BENCH, "results", "cold_dbs")
        os.makedirs(cold_db_dir, exist_ok=True)
        preload_out = os.path.join(RAW, "cold_preload__" + tag + ".json")
        cmd, cwd = build_cmd(mode, kind, "balanced", "preload_only", preload_out, ["--dbpath", os.path.join(cold_db_dir, tag + ".db")])
        # unique fixed path per mode/kind: delete prior if exists
        db_file = os.path.join(cold_db_dir, tag + ".db")
        for ext in ("", "-log", "-wal", "-shm"):
            if os.path.exists(db_file + ext):
                os.remove(db_file + ext)
        run_one(cmd, cwd)

        samples = []
        for rep in range(3):
            c_out = os.path.join(RAW, f"{tag}__cold_open_{rep}.json")
            cmd, cwd = build_cmd(mode, kind, "balanced", "cold_open", c_out, ["--dbpath", db_file])
            rc, out, err, wall = run_one(cmd, cwd)
            tinfo = parse_time_l(err)
            if os.path.exists(c_out):
                with open(c_out) as jf:
                    jd = json.load(jf)
                cs = jd.get("scenarios", {}).get("cold_open", {})
                cs["process_peak_rss_bytes_time_l"] = tinfo.get("peak_rss_bytes")
                cs["process_wall_sec"] = round(wall, 4)
                with open(c_out, "w") as jf:
                    json.dump(jd, jf, indent=2)
                samples.append({
                    "rep": rep, "rc": rc, "raw_file": "benchmarks/results/raw/" + os.path.basename(c_out),
                    "open_plus_first_query_ms": cs.get("open_plus_first_query_ms_internal"),
                    "second_query_ms": cs.get("second_query_ms_after_first"),
                    "process_wall_sec": round(wall, 4),
                    "peak_rss_bytes": tinfo.get("peak_rss_bytes"),
                    "queried_found": cs.get("queried_found")
                })
        summary["cold_open"][tag] = samples
        save_summary(summary, t_start)

    # Publish sizes (exclude .dSYM and .pdb for fair runtime footprint; report both binary and full dir)
    pub_sizes = {}
    for label, pdir in [("micro_jit_publish_dir", os.path.join(PUB, "micro-jit")),
                        ("micro_aot_publish_dir", os.path.join(PUB, "micro-aot")),
                        ("comparison_jit_publish_dir", JIT_DIR),
                        ("comparison_aot_publish_dir", AOT_DIR)]:
        total_b = 0
        main_bin = 0
        for root, dirs, files in os.walk(pdir):
            # skip the dSYM bundle at any depth (root.endswith(".dSYM") alone missed ...dSYM/Contents/...)
            dirs[:] = [d for d in dirs if not d.endswith(".dSYM")]
            if ".dSYM" in root.split(os.sep):
                continue
            for fn in files:
                fp = os.path.join(root, fn)
                if fn.endswith(".pdb"):
                    continue
                sz = os.path.getsize(fp)
                total_b += sz
                if fn in ("PicoDB.Benchmarks", "PicoDB.Comparison.Aot", "PicoDB.Comparison.dll"):
                    main_bin = sz
        pub_sizes[label] = {"total_files_bytes_excluding_pdb_dsym": total_b, "main_binary_bytes": main_bin}
    summary["publish_sizes"] = pub_sizes
    summary["total_runner_elapsed_sec"] = time.time() - t_start
    save_summary(summary, t_start)
    print("MATRIX COMPLETE in %.1fs; failures=%d" % (time.time() - t_start, len(summary["failures"])), flush=True)


if __name__ == "__main__":
    main()
