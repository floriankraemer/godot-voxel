"""Writes shields.io endpoint JSON for the README badges from a CI test run.

Usage: badges.py <results-dir> <out-dir>
Reads the .trx test results and the coverlet coverage.cobertura.xml under <results-dir>,
writes <out-dir>/tests.json and <out-dir>/coverage.json, and prints a Markdown summary.
"""
import glob
import json
import os
import sys
import xml.etree.ElementTree as ET

results, out = sys.argv[1], sys.argv[2]
os.makedirs(out, exist_ok=True)


def write(name, label, message, color):
    with open(os.path.join(out, name), "w") as f:
        json.dump({"schemaVersion": 1, "label": label, "message": message, "color": color}, f)


passed = failed = total = 0
for trx in glob.glob(os.path.join(results, "**", "*.trx"), recursive=True):
    counters = next(e for e in ET.parse(trx).iter() if e.tag.endswith("Counters"))
    total += int(counters.get("total", 0))
    passed += int(counters.get("passed", 0))
    failed += int(counters.get("failed", 0)) + int(counters.get("error", 0)) + int(counters.get("timeout", 0))
if total == 0:
    write("tests.json", "tests", "no results", "lightgrey")
elif failed:
    write("tests.json", "tests", f"{passed} passed, {failed} failed", "red")
else:
    write("tests.json", "tests", f"{passed} passed", "brightgreen")

covs = glob.glob(os.path.join(results, "**", "coverage.cobertura.xml"), recursive=True)
line = None
if covs:
    root = ET.parse(covs[0]).getroot()
    line = float(root.get("line-rate", 0)) * 100
    branch = float(root.get("branch-rate", 0)) * 100
    color = "brightgreen" if line >= 90 else "green" if line >= 80 else "yellow" if line >= 60 else "red"
    write("coverage.json", "core coverage", f"{line:.0f}%", color)
else:
    write("coverage.json", "core coverage", "unknown", "lightgrey")

print("### Test results\n")
print(f"- Tests: {passed} passed, {failed} failed, {total} total")
if line is not None:
    print(f"- Core coverage: {line:.1f}% lines, {branch:.1f}% branches")
