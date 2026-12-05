#!/usr/bin/env python3
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at http://mozilla.org/MPL/2.0/.

"""How fast the compiler checks code.

Runs `Bjolang.dll --check` with BJOLANG_TIMING on four inputs and reports,
for each, the median of its runs:

- empty: a module that imports only the prelude. Its wall clock is the
  fixed cost of a compile.
- format: bjo/format.bjo, one large module.
- bjo: bjo/*.bjo as one batch.
- std: lib/std/*.bjo as one batch.

For the others it also reports the cost per line: the wall clock less the
fixed cost, divided by the lines of the input. Bytes per line are the
allocation divided by the lines.

Usage:
    bench/compile/run.py                  # 5 runs of each input
    bench/compile/run.py -n 3 empty format
    bench/compile/run.py --save base.json # keep the medians
    bench/compile/run.py --against base.json

One run of each input comes first and is not counted, so that stale imports
are built before the timed runs.
"""

import argparse
import glob
import json
import os
import re
import statistics
import subprocess
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
EMPTY = os.path.join("bench", "compile", "empty.bjo")

CASES = {
    "empty": [EMPTY],
    "format": ["bjo/format.bjo"],
    "bjo": sorted(glob.glob(os.path.join(ROOT, "bjo", "*.bjo"))),
    "std": sorted(glob.glob(os.path.join(ROOT, "lib", "std", "*.bjo"))),
}

# The phases shown per input, in this order, when they ran.
PHASES = ["parse + module graph", "normalize", "letrecify", "type check",
          "monomorphise", "trait inline", "simplify", "loop lowering",
          "span check", "constraint check"]

LINE = re.compile(r"^(.+?)\s+([0-9.]+) ms")
GC = re.compile(r"gc pauses\s+([0-9.]+) ms.*?; ([0-9]+) MB allocated")


def compiler():
    return subprocess.run([os.path.join(ROOT, "build_compiler.sh"), "--path"],
                          capture_output=True, text=True, check=True).stdout.strip()


def lines_of(files):
    total = 0
    for f in files:
        with open(os.path.join(ROOT, f), encoding="utf-8") as h:
            total += sum(1 for _ in h)
    return total


def run_once(dll, files):
    args = ["dotnet", dll, "--check"] + (["--batch"] if len(files) > 1 else []) + files
    env = dict(os.environ, BJOLANG_TIMING="1")
    p = subprocess.run(args, cwd=ROOT, env=env, capture_output=True, text=True)
    if p.returncode != 0:
        sys.exit(f"--check failed on {' '.join(files[:3])}...:\n{p.stdout[-2000:]}{p.stderr[-2000:]}")
    timing = p.stderr[p.stderr.rfind("=== Timing ==="):]
    phases = {}
    for line in timing.splitlines():
        m = LINE.match(line)
        if m:
            phases[m.group(1).strip()] = float(m.group(2))
    g = GC.search(timing)
    return {"wall": phases.get("wall clock", 0.0), "gc": float(g.group(1)), "mb": float(g.group(2)),
            "phases": phases}


def measure(dll, name, runs):
    files = CASES[name]
    run_once(dll, files)
    samples = [run_once(dll, files) for _ in range(runs)]
    med = lambda key: statistics.median(s[key] for s in samples)
    phases = {p: statistics.median(s["phases"].get(p, 0.0) for s in samples) for p in PHASES}
    return {"lines": lines_of(files), "wall": med("wall"), "gc": med("gc"), "mb": med("mb"),
            "phases": phases}


def per_line(r, fixed):
    lines = r["lines"]
    return (r["wall"] - fixed) * 1000.0 / lines, r["mb"] * 1024.0 / lines


def show(results, base):
    fixed = results["empty"]["wall"] if "empty" in results else None
    print(f"{'input':8} {'lines':>7} {'wall ms':>9} {'gc ms':>7} {'MB':>6} {'us/line':>8} {'KB/line':>8}")
    for name, r in results.items():
        us, kb = ("", "")
        if name != "empty" and fixed is not None:
            u, k = per_line(r, fixed)
            us, kb = f"{u:8.1f}", f"{k:8.1f}"
        print(f"{name:8} {r['lines']:7d} {r['wall']:9.1f} {r['gc']:7.1f} {r['mb']:6.0f} {us:>8} {kb:>8}")
        if base and name in base:
            b = base[name]
            print(f"{'  was':8} {'':7} {b['wall']:9.1f} {b['gc']:7.1f} {b['mb']:6.0f}"
                  f"   ({(r['wall'] / b['wall'] - 1) * 100:+.1f}% wall)")
    print()
    names = list(results)
    print(f"{'phase ms':22}" + "".join(f"{n:>9}" for n in names))
    for p in PHASES:
        print(f"{p:22}" + "".join(f"{results[n]['phases'][p]:9.1f}" for n in names))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cases", nargs="*", help="inputs to measure: " + ", ".join(CASES) + " (default all)")
    ap.add_argument("-n", type=int, default=5, help="timed runs of each input (default 5)")
    ap.add_argument("--save", help="write the medians to this JSON file")
    ap.add_argument("--against", help="compare with medians saved by --save")
    a = ap.parse_args()
    cases = a.cases or list(CASES)
    unknown = [c for c in cases if c not in CASES]
    if unknown:
        ap.error("no such input: " + ", ".join(unknown))
    if "empty" not in cases:
        cases = ["empty"] + cases
    dll = compiler()
    results = {}
    for name in cases:
        print(f"measuring {name}...", file=sys.stderr)
        results[name] = measure(dll, name, a.n)
    base = None
    if a.against:
        with open(a.against) as h:
            base = json.load(h)
    show(results, base)
    if a.save:
        with open(a.save, "w") as h:
            json.dump(results, h, indent=1)


if __name__ == "__main__":
    main()
