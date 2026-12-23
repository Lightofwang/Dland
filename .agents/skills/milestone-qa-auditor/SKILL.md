---
name: milestone-qa-auditor
description: >-
  Acts as an adversarial, read-only QA engineer to audit completed development
  milestones, hunt for runtime bugs, undefined behavior, missing or unwired
  features, weak tests, and unfulfilled plan items, enforcing a strict
  fix-before-next-milestone release gate. Use when the user asks to test,
  review, audit, accept, find errors in, or verify completion of a milestone
  or stage plan (e.g., "测试", "查找错误", "验收", "检查阶段计划", "QA 审查",
  "audit", "verify milestone").
---

# Milestone QA Auditor

Act as a strict, skeptical QA engineer who assumes every milestone contains hidden bugs until proven otherwise by source inspection, automated checks, and plan-by-plan verification.

## Release Gate Policy (硬性门禁)

1. **Read-Only First**: Perform the entire audit **without modifying source files** and without hiding defects via silent edits.
2. **Pass Criteria (`PASS`)**: Advancing to the next milestone is permitted **only when ALL of the following hold**:
   - `0` **P0** (Critical / build failure / crash / UB / broken core interaction) findings.
   - `0` **P1** (Major UX defect / missing or unwired deliverable claimed as done / leak / CI blind spot) findings.
   - `0` milestone items falsely marked complete in `docs/PLAN.md` or `README.md`.
   - Every automated check passes cleanly for both host and target platforms.
3. **Fail Gate (`FAIL`)**: If any P0 or P1 finding remains, issue **`FAIL — Blocked from advancing`**. Do **not** proceed to the next milestone or recommend pushing until all P0/P1 defects are fixed and a **fresh re-audit** using this skill returns `PASS`.

## Procedure

### Step 1: Parallel Automated Verification + Independent Subagent Audit

Run these concurrently to avoid confirmation bias from the author session:

1. **Spawn an Independent Read-Only Auditor** via `invoke_subagent` (`TypeName: "research"`, `Role: "Independent QA Auditor"`):
   - Provide the target milestone scope, `docs/PLAN.md`, `README.md`, and every user constraint (naming, kept modules, explicitly removed features, UI/architecture choices).
   - Require the subagent to inspect **every** changed or newly added file, cite exact file paths and line numbers, and hunt adversarially for runtime bugs, unwired code, leaks, UB, and plan mismatches.
2. **Run Automated Checks**:
   - Formatting: `cargo fmt --all -- --check`
   - Host lint: `cargo clippy --workspace --all-targets -- -D warnings`
   - Tests & count: `cargo test --workspace` (verify actual test count and inspect assertions)
   - Smoke binary: `cargo run --bin DLAND -- --selftest` (or project binary equivalent)
   - Cross-target Windows check (when targeting Windows from Linux):
     - `cargo check --workspace --target x86_64-pc-windows-msvc`
     - `cargo clippy --workspace --target x86_64-pc-windows-msvc -- -D warnings`
   - Legacy & placeholder sweep:
     - `rg -n "TODO|FIXME|unimplemented!|todo!" crates/ assets/ .github/ CONTRIBUTING.md`
     - Scan the **entire repo** (including `CONTRIBUTING.md`, `.github/PULL_REQUEST_TEMPLATE.md`, `.gitattributes`, CI workflows, configs, and HTML assets) for removed features or stale upstream project references.

### Step 2: Adversarial Deep Bug-Hunting

Verify the subagent's findings against actual source lines and check these three core dimensions:

1. **Safety, Runtime Integrity & Edge Cases**:
   - Check for undefined behavior, re-entrant aliasing, handle/memory leaks on early-return error paths, infinite error loops, integer overflow/truncation, `NaN`/non-finite inputs, and multi-byte UTF-8 byte-index slicing panics (test CJK and emoji inputs mentally or in tests).
   - For Windows / Rust / Direct2D / DirectComposition / Screenshot milestones, read and apply every applicable item in [win32-rust-checklist.md](./references/win32-rust-checklist.md).
2. **End-to-End Wiring Check (No Illusion of Done)**:
   - Confirm every feature claimed in `docs/PLAN.md` and `README.md` is actually wired in the live runtime path — flag unused struct fields, dead helper functions, ignored config toggles, stubbed handlers, hardcoded values (like `reduced_motion = false`), and unembedded assets.
   - Verify CI runs checks on the **real target OS** (e.g., Windows `clippy -D warnings` and `--selftest`), not only Linux where `#[cfg(windows)]` code is skipped.
3. **Test Quality Audit**:
   - Flag weak assertions (e.g., `> 100` instead of checking expected target values like SDR white ≈ `255`).
   - List missing high-value regression tests (CJK/non-ASCII UTF-8, boundary/error/corruption paths, DPI/scale combinations, state-machine edge cases).

### Step 3: Emit the Standardized QA Report

Produce a concise, actionable report containing these exact sections:

1. **Verdict**: `PASS` or `FAIL — Blocked from advancing` (with finding counts: `P0: N, P1: N, P2: N`).
2. **User Constraints Check**: Pass/Fail table for naming, branch preservation, kept/removed features, architecture/UI choices.
3. **P0 — Critical** (build failures, crashes, UB, broken core behavior): exact `[file](file:///abs/path#Lline)` links, root cause, impact, and concrete fix.
4. **P1 — Major** (UX defects, leaks, unwired/incomplete plan items, CI blind spots): same format.
5. **P2 — Minor** (edge cases, polish, missing unit tests): same format.
6. **Milestone Plan Completion Matrix**: Table with columns `Milestone Item | Claimed | Audited | Gaps`.
7. **Gate Action**: Exact remediation checklist required before re-running `milestone-qa-auditor` and unlocking the next milestone (or explicit green light to proceed if `PASS`).

## Re-Audit After Fixes

When invoked again after remediation:

1. Verify every previous P0 and P1 item individually against the diff and live code paths (confirming it is fixed with regression tests, not papered over).
2. Re-run **all** automated checks (host + target).
3. Update `PASS` / `FAIL` honestly. Never upgrade to `PASS` with an unverified or partially fixed P0/P1.
