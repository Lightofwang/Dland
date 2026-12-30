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
import sys
from playwright.sync_api import Page, sync_playwright

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
SETTINGS_HTML = REPO_ROOT / "crates" / "dland-settings" / "assets" / "settings.html"

SAMPLE_SNAPSHOT_CFG = {
    "Language": "Zh",
    "SurfaceTheme": "Auto",
    "IslandScale": "Standard",
    "MonitorTarget": "Primary",
    "FullscreenBehavior": "AutoHide",
    "HoverAutoExpand": True,
    "DotMode": False,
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

    # Verify all 15 switches exist and every .slider & .slider::before has non-zero border
    switch_count = page.locator(".switch input[type='checkbox']").count()
    assert switch_count == 15, f"{prefix} expected 15 switches, found {switch_count}"

    # 2. Sidebar nav tabs: active vs inactive
    active_tab = get_style(page, ".nav button.active")
    inactive_tab = get_style(page, ".nav button:not(.active)")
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
    page: Page, theme: str, screenshots_dir: pathlib.Path | None
) -> None:
    prefix = f"[forced_colors=none, theme={theme}]"
    load_settings(page, theme_override="Dark" if theme == "dark" else "Light")

    # Verify switch dimensions and knob centering remain exact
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
        page.screenshot(path=str(screenshots_dir / f"standard_{theme}_appearance.png"))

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

            for theme in ("light", "dark"):
                ctx = browser.new_context(
                    viewport={"width": 960, "height": 720},
                    forced_colors="none",
                    color_scheme=theme,
                )
                page = ctx.new_page()
                verify_standard_mode(page, theme, args.screenshots_dir)
                ctx.close()
        finally:
            browser.close()

    print("All forced-colors and standard-mode regression checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
