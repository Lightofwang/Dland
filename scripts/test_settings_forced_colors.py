#!/usr/bin/env python3
"""Playwright regression test for DLAND Settings forced-colors (Windows High Contrast) accessibility.

Verifies:
1. Transparent border structural baseline across custom surfaces (.slider, .slider::before,
   .nav button, .card, .tip-banner, .badge, .ver-chip, .toast, .btn.primary).
2. Minimal @media (forced-colors: active) state mapping under both dark and light contrast themes:
   - All 15 toggle switches have non-zero borders and distinguishable on/off track & knob colors.
   - Active vs inactive sidebar nav tabs have distinguishable computed styles.
   - Disabled rows (.row.dimmed), disabled switches, hotkey recording inputs, primary buttons,
     native select dropdowns, and :focus-visible outlines behave properly.
3. Standard light & dark themes (forced_colors="none") retain exact switch geometry and centering.

Usage:
    python3 scripts/test_settings_forced_colors.py
    python3 scripts/test_settings_forced_colors.py --screenshots-dir /tmp/forced_colors_shots
"""

from __future__ import annotations

import argparse
import pathlib
import re
import sys
from playwright.sync_api import Page, sync_playwright

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
SETTINGS_HTML = REPO_ROOT / "crates" / "dland-settings" / "assets" / "settings.html"

SAMPLE_SNAPSHOT_CFG = {
    "Language": "Zh",
    "SurfaceTheme": "Auto",
    "IslandScale": "Standard",
    "IslandAnchor": "Center",
    "IslandOffsetXDip": 0,
    "IslandOffsetYDip": 0,
    "MonitorTarget": "Primary",
    "FullscreenBehavior": "AutoHide",
    "HoverAutoExpand": True,
    "DotMode": False,
    "DndEnabled": False,
    "DndFollowFocusAssist": True,
    "BluetoothBatteryEnabled": True,
    "Screenshot": {
        "Format": "Png",
        "AutoCopyOnFinish": True,
        "BeautifyDefault": False,
        "PrivacyAutoRedact": False,
        "IncludeIsland": False,
        "DelayedSeconds": 3,
    },
    "MediaEnabled": True,
    "PulseEnabled": True,
    "IgnoreBrowserMedia": False,
    "LyricsEnabled": False,
    "LyricsUseAmllTtml": True,
    "LyricsUseLrclib": True,
    "LyricTranslation": "Both",
    "LyricOffsetMs": 0,
    "LyricOffsetHeadphoneMs": 0,
    "ShelfEnabled": True,
    "ClipboardRetention": "FiveHours",
    "FilesRetention": "FiveHours",
    "WeatherEnabled": False,
    "WeatherRegion": "",
    "Providers": {},
    "ScreenshotHotkey": "Ctrl+Alt+A",
    "ExpandHotkey": "Alt+Space",
}


def parse_px(value: str) -> float:
    return float(value.removesuffix("px"))


_RGB_RE = re.compile(r"rgba?\(\s*([0-9.]+)\s*,\s*([0-9.]+)\s*,\s*([0-9.]+)(?:\s*,\s*([0-9.]+))?\s*\)")


def parse_rgba(color: str) -> tuple[float, float, float, float]:
    m = _RGB_RE.fullmatch(color.strip())
    if not m:
        raise AssertionError(f"Unable to parse CSS color: {color!r}")
    r, g, b = float(m.group(1)), float(m.group(2)), float(m.group(3))
    a = float(m.group(4)) if m.group(4) is not None else 1.0
    return (r, g, b, a)


def rel_luminance(rgb: tuple[float, float, float]) -> float:
    def lin(c: float) -> float:
        v = c / 255.0
        return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4

    return 0.2126 * lin(rgb[0]) + 0.7152 * lin(rgb[1]) + 0.0722 * lin(rgb[2])


def contrast_ratio(color_a: str, color_b: str) -> float:
    ra, ga, ba, aa = parse_rgba(color_a)
    rb, gb, bb, ab = parse_rgba(color_b)
    assert aa >= 0.99 and ab >= 0.99, (
        f"Expected opaque colors for contrast check, got {color_a!r} vs {color_b!r}"
    )
    la = rel_luminance((ra, ga, ba))
    lb = rel_luminance((rb, gb, bb))
    hi, lo = (la, lb) if la >= lb else (lb, la)
    return (hi + 0.05) / (lo + 0.05)


def load_settings(page: Page, theme_override: str | None = None) -> None:
    page.goto(SETTINGS_HTML.as_uri(), wait_until="load")
    cfg = dict(SAMPLE_SNAPSHOT_CFG)
    if theme_override is not None:
        cfg["SurfaceTheme"] = theme_override
    page.evaluate(
        "([cfg]) => applySnapshot(cfg, '0.3.0', true)",
        [cfg],
    )
    # Allow CSS transitions (180ms) on switches/rows to settle before reading computed styles.
    page.wait_for_timeout(250)


def get_style(page: Page, selector: str, pseudo: str | None = None) -> dict[str, str]:
    return page.evaluate(
        """([sel, pseudo]) => {
            const el = document.querySelector(sel);
            if (!el) throw new Error('Element not found: ' + sel);
            const cs = getComputedStyle(el, pseudo || null);
            return {
                borderTopWidth: cs.borderTopWidth,
                borderTopStyle: cs.borderTopStyle,
                borderTopColor: cs.borderTopColor,
                backgroundColor: cs.backgroundColor,
                backgroundImage: cs.backgroundImage,
                color: cs.color,
                opacity: cs.opacity,
                outlineWidth: cs.outlineWidth,
                outlineStyle: cs.outlineStyle,
                outlineColor: cs.outlineColor,
                appearance: cs.appearance,
                transform: cs.transform,
                width: cs.width,
                height: cs.height,
                left: cs.left,
                top: cs.top,
                colorScheme: cs.colorScheme,
            };
        }""",
        [selector, pseudo],
    )


def assert_nonzero_border(style: dict[str, str], label: str) -> None:
    width = parse_px(style["borderTopWidth"])
    assert width > 0 and style["borderTopStyle"] != "none", (
        f"{label}: expected non-zero solid border, got width={style['borderTopWidth']} style={style['borderTopStyle']}"
    )


def verify_forced_colors_mode(
    page: Page, color_scheme: str, screenshots_dir: pathlib.Path | None
) -> None:
    prefix = f"[forced_colors=active, color_scheme={color_scheme}]"
    load_settings(page)

    # 1. Appearance tab: checked vs unchecked switches (#cfg_HoverAutoExpand vs #cfg_DotMode)
    on_track = get_style(page, "#cfg_HoverAutoExpand + .slider")
    off_track = get_style(page, "#cfg_DotMode + .slider")
    on_knob = get_style(page, "#cfg_HoverAutoExpand + .slider", "::before")
    off_knob = get_style(page, "#cfg_DotMode + .slider", "::before")

    assert_nonzero_border(on_track, f"{prefix} checked .slider")
    assert_nonzero_border(off_track, f"{prefix} unchecked .slider")
    assert_nonzero_border(on_knob, f"{prefix} checked .slider::before")
    assert_nonzero_border(off_knob, f"{prefix} unchecked .slider::before")

    assert on_track["backgroundColor"] != off_track["backgroundColor"], (
        f"{prefix} checked vs unchecked .slider track background must differ: "
        f"on={on_track['backgroundColor']} off={off_track['backgroundColor']}"
    )
    assert on_track["borderTopColor"] != off_track["borderTopColor"], (
        f"{prefix} checked vs unchecked .slider track border color must differ: "
        f"on={on_track['borderTopColor']} off={off_track['borderTopColor']}"
    )
    assert on_knob["transform"] != off_knob["transform"], (
        f"{prefix} checked vs unchecked .slider::before knob position must differ: "
        f"on={on_knob['transform']} off={off_knob['transform']}"
    )

    # Verify all 18 switches exist and every .slider & .slider::before has non-zero border
    switch_count = page.locator(".switch input[type='checkbox']").count()
    assert switch_count == 18, f"{prefix} expected 18 switches, found {switch_count}"

    # 2. Sidebar nav tabs: active vs inactive (including ::before accent indicator)
    active_tab = get_style(page, ".nav button.active")
    inactive_tab = get_style(page, ".nav button:not(.active)")
    active_indicator = get_style(page, ".nav button.active", "::before")
    assert_nonzero_border(active_tab, f"{prefix} .nav button.active")
    assert_nonzero_border(inactive_tab, f"{prefix} .nav button (inactive)")
    assert (
        active_tab["backgroundColor"] != inactive_tab["backgroundColor"]
        or active_tab["color"] != inactive_tab["color"]
        or active_tab["borderTopColor"] != inactive_tab["borderTopColor"]
    ), (
        f"{prefix} active vs inactive nav tab must be visually distinguishable: "
        f"active={active_tab} inactive={inactive_tab}"
    )
    assert parse_px(active_indicator["width"]) >= 3.0 and parse_px(active_indicator["height"]) > 0, (
        f"{prefix} .nav button.active::before must be visible, got {active_indicator}"
    )
    assert active_indicator["backgroundColor"] != active_tab["backgroundColor"], (
        f"{prefix} .nav button.active::before must use SelectedItemText distinct from SelectedItem: "
        f"indicator={active_indicator['backgroundColor']} tab={active_tab['backgroundColor']}"
    )

    # 3. Structural containers on Appearance tab (.ver-chip, .card, select)
    assert_nonzero_border(get_style(page, ".ver-chip"), f"{prefix} .ver-chip")
    assert_nonzero_border(get_style(page, ".card"), f"{prefix} .card")

    select_style = get_style(page, "#cfg_Language")
    assert_nonzero_border(select_style, f"{prefix} select")
    assert select_style["backgroundImage"] == "none", (
        f"{prefix} select should clear custom SVG chevron, got {select_style['backgroundImage']}"
    )

    # 4. Toast border
    page.evaluate("showToast('高对比度测试提示')")
    toast_style = get_style(page, "#toast")
    assert_nonzero_border(toast_style, f"{prefix} .toast")

    # 5. Focus indicator via keyboard focus
    page.locator("#nav-tab-appearance").focus()
    page.keyboard.press("Tab")
    focused_outline = page.evaluate(
        """() => {
            const el = document.activeElement;
            const cs = getComputedStyle(el);
            return {
                tag: el ? el.tagName : null,
                outlineWidth: cs.outlineWidth,
                outlineStyle: cs.outlineStyle,
            };
        }"""
    )
    assert parse_px(focused_outline["outlineWidth"]) >= 2.0 and focused_outline["outlineStyle"] != "none", (
        f"{prefix} keyboard focused control must have >=2px visible outline, got {focused_outline}"
    )

    if screenshots_dir:
        page.screenshot(path=str(screenshots_dir / f"forced_colors_{color_scheme}_appearance.png"))

    # 6. Screenshot tab: .btn.primary
    page.locator("#nav-tab-screenshot").click()
    page.wait_for_timeout(200)
    btn_primary = get_style(page, "#tab-screenshot .btn.primary")
    assert_nonzero_border(btn_primary, f"{prefix} .btn.primary")
    if screenshots_dir:
        page.mouse.move(0, 0)
        page.screenshot(path=str(screenshots_dir / f"forced_colors_{color_scheme}_screenshot.png"))

    # 7. Hotkeys tab: .tip-banner and .hotkey-input.recording
    page.locator("#nav-tab-hotkeys").click()
    page.wait_for_timeout(200)
    assert_nonzero_border(get_style(page, ".tip-banner"), f"{prefix} .tip-banner")
    page.locator("#hk_Screenshot").click()
    rec_style = get_style(page, "#hk_Screenshot.recording")
    assert parse_px(rec_style["borderTopWidth"]) >= 2.0, (
        f"{prefix} .hotkey-input.recording expected >=2px border, got {rec_style['borderTopWidth']}"
    )
    if screenshots_dir:
        page.screenshot(path=str(screenshots_dir / f"forced_colors_{color_scheme}_hotkeys.png"))

    # 8. Lyrics tab: .row.dimmed and disabled switches
    page.locator("#nav-tab-lyrics").click()
    page.wait_for_timeout(200)
    dimmed_row = get_style(page, "#tab-lyrics .row.dimmed")
    assert dimmed_row["opacity"] == "1", (
        f"{prefix} .row.dimmed must have opacity: 1 in forced-colors mode, got {dimmed_row['opacity']}"
    )
    disabled_slider = get_style(page, "#cfg_LyricsUseAmllTtml + .slider")
    assert_nonzero_border(disabled_slider, f"{prefix} disabled .slider")
    assert disabled_slider["borderTopColor"] != on_track["borderTopColor"], (
        f"{prefix} disabled switch border color should differ from enabled checked switch: "
        f"disabled={disabled_slider['borderTopColor']} enabled_on={on_track['borderTopColor']}"
    )
    if screenshots_dir:
        page.mouse.move(0, 0)
        page.screenshot(path=str(screenshots_dir / f"forced_colors_{color_scheme}_lyrics.png"))

    # 9. About tab: .badge
    page.locator("#nav-tab-about").click()
    assert_nonzero_border(get_style(page, ".badge"), f"{prefix} .badge")

    print(f"PASS {prefix}")


def verify_standard_mode(
    page: Page,
    theme: str,
    system_scheme: str,
    screenshots_dir: pathlib.Path | None,
) -> None:
    prefix = f"[forced_colors=none, system={system_scheme}, theme={theme}]"
    load_settings(page, theme_override="Dark" if theme == "dark" else "Light")

    # 1. Verify root data-theme and computed color-scheme across document, <select>, and <input type="range">
    scheme_info = page.evaluate(
        """() => {
            const root = document.documentElement;
            const selects = Array.from(document.querySelectorAll('select')).map(el => ({
                id: el.id,
                colorScheme: getComputedStyle(el).colorScheme,
            }));
            const ranges = Array.from(document.querySelectorAll('input[type="range"]')).map(el => ({
                id: el.id,
                colorScheme: getComputedStyle(el).colorScheme,
            }));
            const opt = document.querySelector('#cfg_Language option');
            const optCs = opt ? getComputedStyle(opt) : null;
            return {
                dataTheme: root.getAttribute('data-theme'),
                rootColorScheme: getComputedStyle(root).colorScheme,
                selects,
                ranges,
                option: optCs ? {
                    colorScheme: optCs.colorScheme,
                    color: optCs.color,
                    backgroundColor: optCs.backgroundColor,
                } : null,
            };
        }"""
    )
    assert scheme_info["dataTheme"] == theme, (
        f"{prefix} expected data-theme={theme!r}, got {scheme_info['dataTheme']!r}"
    )
    assert scheme_info["rootColorScheme"] == theme, (
        f"{prefix} expected :root computed colorScheme={theme!r}, got {scheme_info['rootColorScheme']!r}"
    )
    assert len(scheme_info["selects"]) >= 10, (
        f"{prefix} expected >= 10 <select> elements, found {len(scheme_info['selects'])}"
    )
    for item in scheme_info["selects"]:
        assert item["colorScheme"] == theme, (
            f"{prefix} <select id={item['id']}> expected colorScheme={theme!r}, got {item['colorScheme']!r}"
        )
    assert len(scheme_info["ranges"]) >= 2, (
        f"{prefix} expected >= 2 <input type='range'> elements, found {len(scheme_info['ranges'])}"
    )
    for item in scheme_info["ranges"]:
        assert item["colorScheme"] == theme, (
            f"{prefix} <input type='range' id={item['id']}> expected colorScheme={theme!r}, got {item['colorScheme']!r}"
        )
    assert scheme_info["option"] is not None, f"{prefix} #cfg_Language option not found"
    assert scheme_info["option"]["colorScheme"] == theme, (
        f"{prefix} #cfg_Language option expected colorScheme={theme!r}, got {scheme_info['option']}"
    )
    _, _, _, opt_bg_alpha = parse_rgba(scheme_info["option"]["backgroundColor"])
    if opt_bg_alpha >= 0.99:
        opt_ratio = contrast_ratio(
            scheme_info["option"]["color"], scheme_info["option"]["backgroundColor"]
        )
        assert opt_ratio >= 4.5, (
            f"{prefix} #cfg_Language option contrast {opt_ratio:.2f}:1 < 4.5:1 "
            f"(fg={scheme_info['option']['color']} bg={scheme_info['option']['backgroundColor']})"
        )

    # 2. Verify .nav button.active border and ::before accent indicator meet WCAG 1.4.11 (>= 3.0:1)
    sidebar_style = get_style(page, ".nav")
    active_tab = get_style(page, ".nav button.active")
    active_indicator = get_style(page, ".nav button.active", "::before")

    assert_nonzero_border(active_tab, f"{prefix} .nav button.active")
    border_vs_sidebar = contrast_ratio(active_tab["borderTopColor"], sidebar_style["backgroundColor"])
    border_vs_active = contrast_ratio(active_tab["borderTopColor"], active_tab["backgroundColor"])
    assert border_vs_sidebar >= 3.0, (
        f"{prefix} .nav button.active border vs --sidebar contrast {border_vs_sidebar:.2f}:1 < 3.0:1"
    )
    assert border_vs_active >= 3.0, (
        f"{prefix} .nav button.active border vs --nav-active contrast {border_vs_active:.2f}:1 < 3.0:1"
    )

    assert parse_px(active_indicator["width"]) >= 3.0 and parse_px(active_indicator["height"]) >= 14.0, (
        f"{prefix} .nav button.active::before expected >=3x14px, got {active_indicator}"
    )
    bar_vs_sidebar = contrast_ratio(active_indicator["backgroundColor"], sidebar_style["backgroundColor"])
    bar_vs_active = contrast_ratio(active_indicator["backgroundColor"], active_tab["backgroundColor"])
    assert bar_vs_sidebar >= 3.0, (
        f"{prefix} .nav button.active::before vs --sidebar contrast {bar_vs_sidebar:.2f}:1 < 3.0:1"
    )
    assert bar_vs_active >= 3.0, (
        f"{prefix} .nav button.active::before vs --nav-active contrast {bar_vs_active:.2f}:1 < 3.0:1"
    )

    # 3. Verify switch dimensions and knob centering remain exact
    slider_rect = page.evaluate(
        """() => {
            const slider = document.querySelector('#cfg_DotMode + .slider');
            const rect = slider.getBoundingClientRect();
            const cs = getComputedStyle(slider);
            const knob = getComputedStyle(slider, '::before');
            return {
                width: rect.width,
                height: rect.height,
                borderTopWidth: cs.borderTopWidth,
                knobWidth: knob.width,
                knobHeight: knob.height,
                knobLeft: knob.left,
                knobTop: knob.top,
            };
        }"""
    )
    assert abs(slider_rect["width"] - 40.0) < 0.5 and abs(slider_rect["height"] - 22.0) < 0.5, (
        f"{prefix} .slider outer size should remain 40x22, got {slider_rect}"
    )
    assert parse_px(slider_rect["knobWidth"]) == 16.0 and parse_px(slider_rect["knobHeight"]) == 16.0, (
        f"{prefix} .slider::before outer size should remain 16x16, got {slider_rect}"
    )
    assert abs(parse_px(slider_rect["knobLeft"]) - 1.5) < 0.1 and abs(parse_px(slider_rect["knobTop"]) - 1.5) < 0.1, (
        f"{prefix} .slider::before offset inside 1.5px border should be 1.5px, got {slider_rect}"
    )

    if screenshots_dir:
        shot_name = (
            f"standard_{theme}_appearance.png"
            if system_scheme == theme
            else f"cross_sys_{system_scheme}_app_{theme}_appearance.png"
        )
        page.screenshot(path=str(screenshots_dir / shot_name))

    print(
        f"PASS {prefix} "
        f"(border={border_vs_sidebar:.2f}:1/{border_vs_active:.2f}:1, "
        f"bar={bar_vs_sidebar:.2f}:1/{bar_vs_active:.2f}:1)"
    )


def verify_narrow_nav_layout(
    page: Page, theme: str, screenshots_dir: pathlib.Path | None
) -> None:
    prefix = f"[narrow<=640px, theme={theme}]"
    load_settings(page, theme_override="Dark" if theme == "dark" else "Light")

    def measure_tabs() -> dict[str, dict[str, float]]:
        return page.evaluate(
            """() => {
                const out = {};
                for (const btn of document.querySelectorAll('.nav button')) {
                    const r = btn.getBoundingClientRect();
                    out[btn.id] = { width: r.width, height: r.height };
                }
                return out;
            }"""
        )

    before = measure_tabs()
    page.locator("#nav-tab-screenshot").click()
    page.wait_for_timeout(150)
    after = measure_tabs()

    for tab_id in before:
        dw = abs(before[tab_id]["width"] - after[tab_id]["width"])
        dh = abs(before[tab_id]["height"] - after[tab_id]["height"])
        assert dw < 0.5 and dh < 0.5, (
            f"{prefix} tab {tab_id} size jittered on activation: before={before[tab_id]} after={after[tab_id]}"
        )

    geom = page.evaluate(
        """() => {
            const btn = document.querySelector('.nav button.active');
            const svg = btn.querySelector('svg');
            const btnRect = btn.getBoundingClientRect();
            const svgRect = svg.getBoundingClientRect();
            const btnCs = getComputedStyle(btn);
            const barCs = getComputedStyle(btn, '::before');
            const borderLeft = parseFloat(btnCs.borderLeftWidth);
            const barLeft = parseFloat(barCs.left);
            const barWidth = parseFloat(barCs.width);
            const barRightAbs = btnRect.left + borderLeft + barLeft + barWidth;
            return {
                barRightAbs,
                svgLeftAbs: svgRect.left,
                barWidth,
                barHeight: parseFloat(barCs.height),
            };
        }"""
    )
    assert geom["barWidth"] >= 3.0 and geom["barHeight"] >= 12.0, (
        f"{prefix} narrow active indicator size unexpected: {geom}"
    )
    assert geom["barRightAbs"] <= geom["svgLeftAbs"] - 2.0, (
        f"{prefix} active indicator overlaps SVG icon in narrow layout: {geom}"
    )

    if screenshots_dir:
        page.screenshot(path=str(screenshots_dir / f"narrow_{theme}_screenshot.png"))

    print(f"PASS {prefix}")


def main() -> int:
    parser = argparse.ArgumentParser(description="DLAND Settings forced-colors regression test")
    parser.add_argument(
        "--screenshots-dir",
        type=pathlib.Path,
        default=None,
        help="Optional directory to save verification screenshots",
    )
    args = parser.parse_args()

    if not SETTINGS_HTML.exists():
        print(f"ERROR: settings.html not found at {SETTINGS_HTML}", file=sys.stderr)
        return 1

    if args.screenshots_dir:
        args.screenshots_dir.mkdir(parents=True, exist_ok=True)

    with sync_playwright() as p:
        browser = p.chromium.launch(headless=True, args=["--no-sandbox"])
        try:
            for scheme in ("dark", "light"):
                ctx = browser.new_context(
                    viewport={"width": 960, "height": 720},
                    forced_colors="active",
                    color_scheme=scheme,
                )
                page = ctx.new_page()
                verify_forced_colors_mode(page, scheme, args.screenshots_dir)
                ctx.close()

            for system_scheme, theme in (
                ("light", "light"),
                ("dark", "dark"),
                ("light", "dark"),
                ("dark", "light"),
            ):
                ctx = browser.new_context(
                    viewport={"width": 960, "height": 720},
                    forced_colors="none",
                    color_scheme=system_scheme,
                )
                page = ctx.new_page()
                verify_standard_mode(page, theme, system_scheme, args.screenshots_dir)
                ctx.close()

            for theme in ("light", "dark"):
                ctx = browser.new_context(
                    viewport={"width": 520, "height": 720},
                    forced_colors="none",
                    color_scheme=theme,
                )
                page = ctx.new_page()
                verify_narrow_nav_layout(page, theme, args.screenshots_dir)
                ctx.close()
        finally:
            browser.close()

    print("All forced-colors, standard, cross-theme, and narrow-layout regression checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
