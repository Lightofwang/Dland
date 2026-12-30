#!/usr/bin/env python3
"""Enforce per-crate line coverage thresholds from `cargo llvm-cov report --json --summary-only`.

Reads the LLVM coverage JSON summary, aggregates line and function coverage by
workspace crate (matching `crates/<crate-name>/`), prints a table to stdout,
appends a Markdown summary to `$GITHUB_STEP_SUMMARY` when set, and exits with
a non-zero code if any configured crate is missing or below its line threshold.
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import re
import sys
from dataclasses import dataclass

# Workspace crate order matches root Cargo.toml members.
DEFAULT_THRESHOLDS: dict[str, float] = {
    "dland-core": 85.0,
    "dland-win32": 85.0,
    "dland-render": 85.0,
    "dland-capture": 85.0,
    "dland-providers": 85.0,
    "dland-settings": 85.0,
    "dland-app": 70.0,
}

CRATE_PATH_RE = re.compile(r"(?:^|/)crates/([^/]+)/")


@dataclass
class CrateStats:
    lines_covered: int = 0
    lines_count: int = 0
    functions_covered: int = 0
    functions_count: int = 0
    files: int = 0

    @property
    def line_percent(self) -> float:
        if self.lines_count <= 0:
            return 0.0
        return (self.lines_covered / self.lines_count) * 100.0

    @property
    def function_percent(self) -> float:
        if self.functions_count <= 0:
            return 0.0
        return (self.functions_covered / self.functions_count) * 100.0


def extract_crate_name(filename: str) -> str | None:
    normalized = filename.replace("\\", "/")
    match = CRATE_PATH_RE.search(normalized)
    if not match:
        return None
    return match.group(1)


def aggregate_crate_stats(payload: dict) -> dict[str, CrateStats]:
    stats: dict[str, CrateStats] = {}
    for export_entry in payload.get("data", []):
        for file_entry in export_entry.get("files", []):
            filename = file_entry.get("filename", "")
            crate = extract_crate_name(filename)
            if not crate:
                continue
            summary = file_entry.get("summary", {})
            lines = summary.get("lines", {})
            functions = summary.get("functions", {})
            crate_stat = stats.setdefault(crate, CrateStats())
            crate_stat.lines_covered += int(lines.get("covered", 0))
            crate_stat.lines_count += int(lines.get("count", 0))
            crate_stat.functions_covered += int(functions.get("covered", 0))
            crate_stat.functions_count += int(functions.get("count", 0))
            crate_stat.files += 1
    return stats


def parse_threshold_override(raw: str) -> tuple[str, float]:
    if "=" not in raw:
        raise argparse.ArgumentTypeError(
            f"invalid --threshold value '{raw}'; expected <crate>=<percent>"
        )
    crate, value = raw.split("=", 1)
    crate = crate.strip()
    if not crate:
        raise argparse.ArgumentTypeError(f"empty crate name in --threshold '{raw}'")
    try:
        pct = float(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(
            f"invalid percentage '{value}' in --threshold '{raw}'"
        ) from exc
    if pct < 0.0 or pct > 100.0:
        raise argparse.ArgumentTypeError(
            f"threshold percentage must be between 0 and 100, got {pct}"
        )
    return crate, pct


def evaluate_crates(
    stats: dict[str, CrateStats],
    thresholds: dict[str, float],
) -> tuple[list[dict], list[str]]:
    rows: list[dict] = []
    failures: list[str] = []

    ordered_crates = list(thresholds.keys()) + sorted(
        crate for crate in stats.keys() if crate not in thresholds
    )

    for crate in ordered_crates:
        stat = stats.get(crate, CrateStats())
        threshold = thresholds.get(crate)

        if threshold is None:
            status = "INFO"
        elif stat.files == 0 or stat.lines_count == 0:
            status = "FAIL"
            failures.append(
                f"{crate}: no coverage data found in report (required >= {threshold:.2f}%)"
            )
        elif stat.line_percent < threshold:
            status = "FAIL"
            failures.append(
                f"{crate}: line coverage {stat.line_percent:.2f}% "
                f"({stat.lines_covered}/{stat.lines_count}) is below minimum {threshold:.2f}%"
            )
        else:
            status = "PASS"

        rows.append(
            {
                "crate": crate,
                "lines_covered": stat.lines_covered,
                "lines_count": stat.lines_count,
                "line_percent": stat.line_percent,
                "functions_covered": stat.functions_covered,
                "functions_count": stat.functions_count,
                "function_percent": stat.function_percent,
                "threshold": threshold,
                "status": status,
            }
        )

    return rows, failures


def format_console_table(rows: list[dict]) -> str:
    header = (
        f"{'Crate':<18} {'Lines':>14} {'Line %':>9} "
        f"{'Functions':>14} {'Func %':>9} {'Min Line':>9} {'Status':>8}"
    )
    divider = "-" * len(header)
    lines = [header, divider]
    for row in rows:
        lines_ratio = f"{row['lines_covered']}/{row['lines_count']}"
        funcs_ratio = f"{row['functions_covered']}/{row['functions_count']}"
        min_str = f"{row['threshold']:.2f}%" if row["threshold"] is not None else "-"
        lines.append(
            f"{row['crate']:<18} {lines_ratio:>14} {row['line_percent']:>8.2f}% "
            f"{funcs_ratio:>14} {row['function_percent']:>8.2f}% {min_str:>9} {row['status']:>8}"
        )
    return "\n".join(lines)


def format_markdown_summary(rows: list[dict], heading: str) -> str:
    lines = [
        f"### {heading}",
        "",
        "| Crate | Lines | Line % | Functions | Function % | Min Line % | Status |",
        "| :--- | ---: | ---: | ---: | ---: | ---: | :---: |",
    ]
    for row in rows:
        lines_ratio = f"{row['lines_covered']}/{row['lines_count']}"
        funcs_ratio = f"{row['functions_covered']}/{row['functions_count']}"
        min_str = f"{row['threshold']:.2f}%" if row["threshold"] is not None else "-"
        lines.append(
            f"| `{row['crate']}` | {lines_ratio} | {row['line_percent']:.2f}% "
            f"| {funcs_ratio} | {row['function_percent']:.2f}% | {min_str} | {row['status']} |"
        )
    lines.append("")
    return "\n".join(lines)


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Verify per-crate line coverage thresholds from cargo-llvm-cov JSON output."
    )
    parser.add_argument(
        "json_path",
        type=pathlib.Path,
        help="Path to JSON file produced by `cargo llvm-cov report --json --summary-only`.",
    )
    parser.add_argument(
        "--threshold",
        action="append",
        default=[],
        type=parse_threshold_override,
        help="Override or add a crate minimum line coverage threshold (<crate>=<percent>).",
    )
    parser.add_argument(
        "--summary-file",
        default=os.environ.get("GITHUB_STEP_SUMMARY", ""),
        help="Markdown file to append per-crate summary to (defaults to $GITHUB_STEP_SUMMARY).",
    )
    parser.add_argument(
        "--heading",
        default="Per-Crate Coverage Breakdown (Linux)",
        help="Markdown heading for the step summary section.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)

    if not args.json_path.is_file():
        print(f"ERROR: Coverage JSON file not found: {args.json_path}", file=sys.stderr)
        return 1

    try:
        payload = json.loads(args.json_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        print(f"ERROR: Failed to parse coverage JSON '{args.json_path}': {exc}", file=sys.stderr)
        return 1

    thresholds = dict(DEFAULT_THRESHOLDS)
    for crate, pct in args.threshold:
        thresholds[crate] = pct

    stats = aggregate_crate_stats(payload)
    rows, failures = evaluate_crates(stats, thresholds)

    print("Per-crate coverage summary:")
    print(format_console_table(rows))

    if args.summary_file:
        summary_path = pathlib.Path(args.summary_file)
        summary_path.parent.mkdir(parents=True, exist_ok=True)
        with summary_path.open("a", encoding="utf-8") as fh:
            fh.write("\n")
            fh.write(format_markdown_summary(rows, args.heading))

    if failures:
        print("\nPer-crate coverage gate FAILED:", file=sys.stderr)
        for failure in failures:
            print(f"  - {failure}", file=sys.stderr)
        return 1

    print("\nAll per-crate coverage thresholds passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
