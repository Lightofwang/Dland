//! Minimal bilingual (`Zh` / `En`) lookup helpers for DLAND.

use crate::config::UiLanguage;
use crate::hotkey::HotkeyKind;

pub fn pick<'a>(lang: UiLanguage, en: &'a str, zh: &'a str) -> &'a str {
    match lang {
        UiLanguage::En => en,
        UiLanguage::Zh => zh,
    }
}

pub fn toolbar_label(lang: UiLanguage, id: &str) -> &'static str {
    match id {
        "media" => pick(lang, "Now Playing", "正在播放"),
        "screenshot" => pick(lang, "Screenshot", "截图"),
        "weather" => pick(lang, "Weather", "天气"),
        "clock" => pick(lang, "Clock", "时钟"),
        "power" => pick(lang, "Battery", "电量"),
        "agy_quota" => pick(lang, "AGY Monitor", "AGY 监控"),
        "shelf:clipboard" => pick(lang, "Clipboard", "剪贴板"),
        "shelf:files" => pick(lang, "File Shelf", "文件中转站"),
        _ => pick(lang, "View", "视图"),
    }
}

pub fn hotkey_label(lang: UiLanguage, kind: HotkeyKind) -> &'static str {
    match kind {
        HotkeyKind::Expand => pick(lang, "Expand / Collapse", "展开 / 收起"),
        HotkeyKind::Dot => pick(lang, "Toggle Dot Mode", "切换灵动点"),
        HotkeyKind::Clipboard => pick(lang, "Open Clipboard", "打开剪贴板"),
        HotkeyKind::Files => pick(lang, "Open File Shelf", "打开文件中转站"),
        HotkeyKind::Settings => pick(lang, "Open Settings", "打开设置"),
        HotkeyKind::Hide => pick(lang, "Hide / Show Island", "暂隐 / 显示灵动岛"),
        HotkeyKind::Screenshot => pick(lang, "Take Screenshot", "区域截图"),
        HotkeyKind::ScreenshotRepeatLast => pick(lang, "Repeat Last Capture", "重复上次截图"),
        HotkeyKind::ScreenshotDelayed => pick(lang, "Delayed Screenshot", "延时截图"),
        HotkeyKind::ScreenshotPinClipboard => pick(lang, "Pin Clipboard Image", "贴图剪贴板图片"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_bilingual_labels() {
        assert_eq!(toolbar_label(UiLanguage::Zh, "screenshot"), "截图");
        assert_eq!(toolbar_label(UiLanguage::En, "agy_quota"), "AGY Monitor");
        assert_eq!(
            hotkey_label(UiLanguage::Zh, HotkeyKind::ScreenshotDelayed),
            "延时截图"
        );
    }
}
