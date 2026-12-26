#!/usr/bin/env python3
"""Scale / document-size / concurrency benchmark runner (design 10.3/10.4 gaps).

Runs the PicoDB.ScaleBench harness as independent OS processes:

  A. scale matrix     : count in {100000, 1000000} x mode in {picodb-poco(JIT), picodb-poco(AOT),
                        litedb-poco(JIT), sqlite-poco(JIT)} x ~200 B documents
  B. document size    : docsize in {200, 1024, 8192} at count 100000 for picodb-poco JIT/AOT and litedb-poco JIT
  C. concurrency      : 1 writer + N readers (N = 1, 4, 8) on picodb-poco, 5 seconds each, plus picodb-bson

Each cell: one `preload` process writes the DB file (import throughput + db/bson size), then one fresh
`all_reads` process opens that file and measures point_get / range / orderby_skip / scan_count / update,
then (for picodb) a fresh `concurrency` process. Per-process raw JSON goes to benchmarks/results/scale/,
the summary is rewritten after every process.
"""
import json
import os
import platform
import re
import subprocess
import sys
import time
import datetime

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
BENCH = os.path.join(ROOT, "benchmarks")
OUT = os.path.join(BENCH, "results", "scale")
LOGS = os.path.join(OUT, "logs")
DBROOT = os.path.join(OUT, "dbs")
PUB = os.path.join(BENCH, "results", "publish")
JIT_DIR = os.path.join(PUB, "scale-jit")
JIT_DLL = os.path.join(JIT_DIR, "PicoDB.ScaleBench.dll")
AOT_DIR = os.path.join(PUB, "scale-aot")
AOT_BIN = os.path.join(AOT_DIR, "PicoDB.ScaleBench.Aot")

os.makedirs(LOGS, exist_ok=True)
os.makedirs(DBROOT, exist_ok=True)

# (mode, runtime_kind, count, docsize, want_concurrency)
SCALE_PLAN = [
    ("picodb-poco", "jit", 100000, 200, False),
    ("picodb-poco", "jit", 1000000, 200, False),
    ("picodb-poco", "aot", 100000, 200, False),
    ("picodb-poco", "aot", 1000000, 200, False),
    ("picodb-bson", "jit", 100000, 200, False),
    ("picodb-bson", "aot", 100000, 200, False),
    ("litedb-poco", "jit", 100000, 200, False),
    ("litedb-poco", "jit", 1000000, 200, False),
    ("sqlite-poco", "jit", 100000, 200, False),
    ("sqlite-poco", "jit", 1000000, 200, False),
]

DOCSIZE_PLAN = [
    ("picodb-poco", "jit", 100000, 1024, False),
    ("picodb-poco", "jit", 100000, 8192, False),
    ("picodb-poco", "aot", 100000, 1024, False),
    ("picodb-poco", "aot", 100000, 8192, False),
    ("litedb-poco", "jit", 100000, 1024, False),
    ("litedb-poco", "jit", 100000, 8192, False),
    ("sqlite-poco", "jit", 100000, 8192, False),
]

CONCURRENCY_PLAN = [
    ("picodb-poco", "jit", 1),
    ("picodb-poco", "jit", 4),
    ("picodb-poco", "jit", 8),
    ("picodb-poco", "aot", 1),
    ("picodb-poco", "aot", 4),
    ("picodb-poco", "aot", 8),
    ("picodb-bson", "jit", 4),
]


def db_file(mode, kind, count, docsize):
    return os.path.join(DBROOT, f"{mode}_{kind}_{count}_{docsize}.db")


def base_cmd(kind, args):
    if kind == "jit":
        return ["/usr/bin/time", "-l", "dotnet", "exec", JIT_DLL] + args, JIT_DIR
    return ["/usr/bin/time", "-l", AOT_BIN] + args, AOT_DIR


def parse_rss(stderr_text):
    m = re.search(r"(\d+)\s+maximum resident set size", stderr_text)
    return int(m.group(1)) if m else None


def run(cmd, cwd, log_path, timeout=3600):
    t0 = time.time()
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True, timeout=timeout)
    wall = time.time() - t0
    with open(log_path, "w") as f:
        f.write("CMD: " + " ".join(cmd) + "\nCWD: " + cwd + "\nEXIT: " + str(p.returncode) + "\n")
        f.write("--- STDOUT ---\n" + p.stdout + "\n--- STDERR ---\n" + p.stderr)
    return p.returncode, p.stdout, p.stderr, wall


def now():
    return datetime.datetime.utcnow().isoformat() + "Z"


def main():
    t_start = time.time()
    summary = {
        "description": "Scale / document-size / concurrency benchmark (design 10.3/10.4 gaps): independent processes",
        "runner": "benchmarks/run_scale.py",
        "seed": 42,
        "generated_at_utc": now(),
        "scale": {},
        "docsize": {},
        "concurrency": {},
        "failures": [],
    }
    try:
        summary["environment"] = {
            "os": platform.platform(),
            "macos_version": platform.mac_ver()[0],
            "arch": platform.machine(),
            "cpu": subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"], text=True).strip(),
            "ram_bytes": int(subprocess.check_output(["sysctl", "-n", "hw.memsize"], text=True).strip()),
            "logical_cpus": int(subprocess.check_output(["sysctl", "-n", "hw.logicalcpu"], text=True).strip()),
            "dotnet_sdk": subprocess.check_output(["dotnet", "--version"], text=True).strip(),
        }
    except Exception as e:
        summary["environment"] = {"probe_error": str(e)}

    def save():
        summary["generated_at_utc"] = now()
        summary["elapsed_sec"] = time.time() - t_start
        tmp = os.path.join(OUT, "summary.json.tmp")
        with open(tmp, "w") as f:
            json.dump(summary, f, indent=2)
        os.replace(tmp, os.path.join(OUT, "summary.json"))

    def cell_key(mode, kind, count, docsize):
        return f"{mode}_{kind}__{count}__{docsize}"

    def run_read_cell(mode, kind, count, docsize, bucket):
        key = cell_key(mode, kind, count, docsize)
        dbp = db_file(mode, kind, count, docsize)
        for ext in ("", "-log", "-wal", "-shm"):
            if os.path.exists(dbp + ext):
                os.remove(dbp + ext)
        pre_out = os.path.join(OUT, f"preload__{key}.json")
        cmd, cwd = base_cmd(kind, ["--mode", mode, "--scenario", "preload", "--count", str(count),
                                   "--docsize", str(docsize), "--dbpath", dbp, "--dbdir", DBROOT, "--out", pre_out])
        rc, out, err, wall = run(cmd, cwd, os.path.join(LOGS, f"preload__{key}.log"))
        cell = {"mode": mode, "execution": kind, "count": count, "docsize_requested": docsize,
                "preload_exit": rc, "preload_wall_sec": round(wall, 3),
                "preload_peak_rss_bytes": parse_rss(err)}
        if rc != 0 or not os.path.exists(pre_out):
            cell["error"] = "preload failed: " + err[-500:]
            summary["failures"].append(cell)
            summary[bucket][key] = cell
            save()
            return
        pre = json.load(open(pre_out))
        cell["preload"] = pre.get("preload")
        cell["bson_doc_bytes"] = (pre.get("preload") or {}).get("bson_doc_bytes_probe")

        reads_out = os.path.join(OUT, f"reads__{key}.json")
        cmd, cwd = base_cmd(kind, ["--mode", mode, "--scenario", "all_reads", "--count", str(count),
                                   "--docsize", str(docsize), "--dbpath", dbp, "--dbdir", DBROOT, "--out", reads_out])
        rc2, out2, err2, wall2 = run(cmd, cwd, os.path.join(LOGS, f"reads__{key}.log"))
        cell["reads_exit"] = rc2
        cell["reads_wall_sec"] = round(wall2, 3)
        cell["reads_peak_rss_bytes"] = parse_rss(err2)
        if rc2 != 0 or not os.path.exists(reads_out):
            cell["error"] = "reads failed: " + err2[-500:]
            summary["failures"].append(cell)
        else:
            rd = json.load(open(reads_out))
            cell["scenarios"] = rd.get("scenarios", {})
            cell["success"] = rd.get("success")
            if not rd.get("success"):
                summary["failures"].append({"key": key, "error": rd.get("error")})
        summary[bucket][key] = cell
        save()
        print(f"[{bucket}] {key}: " + ", ".join(
            f"{sc}={cell.get('scenarios', {}).get(sc, {}).get('ops_per_sec', 0):,.0f}"
            for sc in ("point_get", "range", "orderby_skip", "scan_count", "update")), flush=True)

    for mode, kind, count, docsize, _ in SCALE_PLAN:
        run_read_cell(mode, kind, count, docsize, "scale")
    for mode, kind, count, docsize, _ in DOCSIZE_PLAN:
        run_read_cell(mode, kind, count, docsize, "docsize")

    # Concurrency: uses the 100k picodb DB built above (fresh process; writer appends new ids)
    for mode, kind, readers in CONCURRENCY_PLAN:
        key = f"{mode}_{kind}__readers{readers}"
        dbp = db_file(mode, kind, 100000, 200)
        if not os.path.exists(dbp):
            summary["failures"].append({"key": key, "error": "db missing: " + dbp})
            continue
        # concurrency mutates the db (writer inserts), so work on a copy to keep the read numbers reproducible
        work = os.path.join(DBROOT, f"conc_{mode}_{kind}_{readers}.db")
        for ext in ("", "-log", "-wal", "-shm"):
            if os.path.exists(work + ext):
                os.remove(work + ext)
        import shutil
        shutil.copyfile(dbp, work)
        outj = os.path.join(OUT, f"conc__{key}.json")
        cmd, cwd = base_cmd(kind, ["--mode", mode, "--scenario", "concurrency", "--count", "100000",
                                   "--docsize", "200", "--readers", str(readers), "--seconds", "5",
                                   "--dbpath", work, "--dbdir", DBROOT, "--out", outj])
        rc, out, err, wall = run(cmd, cwd, os.path.join(LOGS, f"conc__{key}.log"))
        entry = {"mode": mode, "execution": kind, "readers": readers, "exit": rc, "wall_sec": round(wall, 3),
                 "peak_rss_bytes": parse_rss(err)}
        if rc == 0 and os.path.exists(outj):
            cj = json.load(open(outj))
            entry["concurrency"] = cj.get("concurrency")
            entry["success"] = cj.get("success")
            if not cj.get("success"):
                summary["failures"].append({"key": key, "error": cj.get("error")})
        else:
            entry["error"] = err[-500:]
            summary["failures"].append(entry)
        summary["concurrency"][key] = entry
        save()
        c = entry.get("concurrency") or {}
        print(f"[concurrency] {key}: writer={c.get('writer_ops_per_sec', 0):,.0f}/s readers={c.get('reader_ops_per_sec', 0):,.0f}/s errors={c.get('writer_errors')}/{c.get('reader_errors')}", flush=True)

    summary["total_runner_elapsed_sec"] = time.time() - t_start
    save()
    print("SCALE BENCH COMPLETE in %.1fs; failures=%d" % (time.time() - t_start, len(summary["failures"])), flush=True)
    return 0 if not summary["failures"] else 1


if __name__ == "__main__":
    sys.exit(main())
