"""Validate per-frame clocks and summarize separate receiver processes."""

import argparse
import csv
import gzip
import json
import math
from pathlib import Path
from statistics import median


def trial(path, cpus):
    r = json.loads(path.read_text(encoding="utf-8"))
    t = r["test"]
    valid = r["intact"]
    count = over10 = over90 = 0
    queue = []
    with gzip.open(path.with_suffix(".csv.gz"), "rt", encoding="utf-8") as raw:
        reader = csv.reader(raw)
        next(reader)
        for row in reader:
            seq, sent, returned, native, delivered = map(int, row)
            if seq != count or not 0 < sent <= returned or (valid and not sent <= native <= delivered):
                raise ValueError(f"Invalid sequence or timestamps in {path} at {seq}")
            count += 1
            if valid:
                queue.append(delivered - native)
                over10 += delivered - sent > r["frequency"] * 0.010
                over90 += delivered - sent > r["frequency"] * 0.090
    if valid and not (count * t["Size"] == r["accepted"] == r["ServiceBytes"] == r["Bytes"] == r["expected"]):
        raise ValueError(f"Inconsistent byte totals in {path}")
    mib = 1024**2
    result = dict(batch=path.parent.name, trial=path.stem, scenario=t["Name"], engine=r["engine"],
                  valid=valid, expected=r["expected"], accepted=r["accepted"], received=r["Bytes"],
                  mismatched=r["MismatchedFrames"], overruns=r["Overruns"], warnings=r["Warnings"],
                  chunks=r["Chunks"], seconds=r["Seconds"], cpu_ms=r["CpuMs"],
                  cpu_core_pct=r["cpuOneCore"], cpu_pc_pct=r["cpuOneCore"] / cpus,
                  machine_pct=r["hostCpu"], private_start_mib=r["PrivateStart"] / mib,
                  private_mib=r["PrivateEnd"] / mib, working_mib=r["WorkingSet"] / mib,
                  peak_working_mib=r["PeakWorkingSet"] / mib, allocated_mib=r["Allocated"] / mib,
                  heap_start_mib=r["HeapStart"] / mib, heap_end_mib=r["HeapEnd"] / mib,
                  gen0=r["Collections"], rate_mib_s=r["receiverMiBs"],
                  cpu_ms_mib=r["CpuMs"] * mib / max(1, r["Bytes"]),
                  write_max_ms=r["writeUs"]["Max"] / 1000,
                  above10=over10 if valid else None, above90=over90 if valid else None)
    for stage in ("native", "channel"):
        for q in ("P50", "P95", "P99", "Max"):
            result[f"{stage}_{q.lower()}_ms"] = r[stage + "Us"][q] / 1000 if valid else None
    if valid and queue:
        queue.sort()
        for p in (50, 99):
            result[f"queue_p{p}_ms"] = queue[math.ceil(p * count / 100) - 1] * 1000 / r["frequency"]
    else:
        result["queue_p50_ms"] = result["queue_p99_ms"] = None
    return result


def write(path, data):
    with path.open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(data[0]))
        writer.writeheader()
        for row in data:
            writer.writerow({k: round(v, 6) if isinstance(v, float) else v for k, v in row.items()})


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("directories", type=Path, nargs="+")
    parser.add_argument("--cpus", required=True, type=int, help="Logical processors on the test PC")
    args = parser.parse_args()
    if args.cpus <= 0:
        parser.error("--cpus must be positive")
    rows = []
    for directory in args.directories:
        if list(directory.glob("*.error.txt")) or not list(directory.glob("*.json")):
            raise ValueError(f"Incomplete run in {directory}")
        batch = [trial(p, args.cpus) for p in sorted(directory.glob("*.json"))]
        for scenario in {row["scenario"] for row in batch}:
            order = "".join("A" if row["engine"] == "Rjcp" else "B"
                            for row in batch if row["scenario"] == scenario)
            if "A" in order and order not in ("AB", "BA", "ABBA", "BAAB"):
                raise ValueError(f"Incomplete order in {directory}: {scenario} {order}")
        rows.extend(batch)
    args.output.mkdir(parents=True, exist_ok=True)
    write(args.output / "trials.csv", rows)
    if not all(row["valid"] for row in rows):
        raise ValueError("Incomplete or mismatched transfers. Inspect trials.csv before comparing.")
    summaries = []
    for scenario in dict.fromkeys(row["scenario"] for row in rows):
        for engine in ("Rjcp", "Win32"):
            group = [row for row in rows if row["scenario"] == scenario and row["engine"] == engine]
            if not group:
                continue
            result = dict(scenario=scenario, engine=engine, runs=len(group),
                          total_received=sum(row["received"] for row in group))
            for key in group[0]:
                if key in {"batch", "trial", "scenario", "engine", "valid", "expected", "accepted", "received"}:
                    continue
                result[key] = median(row[key] for row in group)
            summaries.append(result)
    write(args.output / "medians.csv", summaries)
    print(f"{len(rows)} runs, {sum(row['received'] for row in rows):,} bytes verified")


if __name__ == "__main__":
    main()
