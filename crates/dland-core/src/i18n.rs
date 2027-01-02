//! Minimal bilingual (`Zh` / `En`) lookup helpers for DLAND.

use crate::config::{SystemMonitorCapsuleMetric, UiLanguage};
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
        "system_monitor" => pick(lang, "System Monitor", "系统监控"),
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
        HotkeyKind::ToggleDnd => pick(lang, "Toggle Do Not Disturb", "切换勿扰模式"),
        HotkeyKind::Screenshot => pick(lang, "Take Screenshot", "区域截图"),
        HotkeyKind::ScreenshotFullScreen => pick(lang, "Full Screen Screenshot", "全屏截图"),
        HotkeyKind::ScreenshotActiveWindow => {
            pick(lang, "Active Window Screenshot", "活动窗口截图")
        }
        HotkeyKind::ScreenshotRepeatLast => pick(lang, "Repeat Last Capture", "重复上次截图"),
        HotkeyKind::ScreenshotDelayed => pick(lang, "Delayed Screenshot", "延时截图"),
        HotkeyKind::ScreenshotPinClipboard => pick(lang, "Pin Clipboard Image", "贴图剪贴板图片"),
    }
}

/// Bilingual labels for screenshot overlay contextual subbar controls.
pub fn overlay_subbar_label(lang: UiLanguage, key: &str) -> &'static str {
    match key {
        "filled" => pick(lang, "Filled", "实心"),
        "hollow" => pick(lang, "Hollow", "描边"),
        "dashed" => pick(lang, "Dashed", "虚线"),
        "solid" => pick(lang, "Solid", "实线"),
        "rounded" => pick(lang, "Rounded", "圆角"),
        "sharp" => pick(lang, "Sharp", "直角"),
        "pixelate" => pick(lang, "Pixelate", "像素块"),
        "blur" => pick(lang, "Blur", "高斯模糊"),
        "mosaic_rect" => pick(lang, "Rect", "矩形"),
        "mosaic_brush" => pick(lang, "Brush", "画笔"),
        "text_pill_on" => pick(lang, "Pill BG", "底色胶囊"),
        "text_pill_off" => pick(lang, "Plain", "无底色"),
        "arrow_tapered" => pick(lang, "Tapered", "微信箭头"),
        "arrow_classic" => pick(lang, "Classic", "经典箭头"),
        "arrow_double" => pick(lang, "Double", "双向箭头"),
        _ => "",
    }
}

/// Bilingual labels for the System Monitor expanded panel and capsule metric badges.
pub fn system_monitor_label(lang: UiLanguage, key: &str) -> &'static str {
    match key {
        "title" => pick(lang, "System Monitor", "系统监控"),
        "cpu" => "CPU",
        "memory" => pick(lang, "Memory", "内存"),
        "network" => pick(lang, "Network", "网络"),
        "down" => pick(lang, "Down", "下载"),
        "up" => pick(lang, "Up", "上传"),
        "trend" => pick(lang, "30s Trend", "30 秒趋势"),
        "sampling" => pick(lang, "Sampling...", "采样中..."),
        "live" => pick(lang, "LIVE", "实时"),
        "used_of" => pick(lang, "used", "已用"),
        _ => "",
    }
}

/// Bilingual display name for [`SystemMonitorCapsuleMetric`].
pub fn capsule_metric_label(lang: UiLanguage, metric: SystemMonitorCapsuleMetric) -> &'static str {
    match metric {
        SystemMonitorCapsuleMetric::Off => pick(lang, "Off", "关闭"),
        SystemMonitorCapsuleMetric::Cpu => pick(lang, "CPU Usage", "CPU 占用"),
        SystemMonitorCapsuleMetric::Memory => pick(lang, "Memory Usage", "内存占用"),
        SystemMonitorCapsuleMetric::Network => pick(lang, "Network Speed", "实时网速"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_bilingual_labels() {
        assert_eq!(toolbar_label(UiLanguage::Zh, "screenshot"), "截图");
        assert_eq!(toolbar_label(UiLanguage::En, "agy_quota"), "AGY Monitor");
        assert_eq!(toolbar_label(UiLanguage::Zh, "system_monitor"), "系统监控");
        assert_eq!(
            toolbar_label(UiLanguage::En, "system_monitor"),
            "System Monitor"
        );
        assert_eq!(system_monitor_label(UiLanguage::Zh, "memory"), "内存");
        assert_eq!(system_monitor_label(UiLanguage::En, "memory"), "Memory");
        assert_eq!(system_monitor_label(UiLanguage::Zh, "trend"), "30 秒趋势");
        assert_eq!(system_monitor_label(UiLanguage::En, "trend"), "30s Trend");
        assert_eq!(system_monitor_label(UiLanguage::En, "unknown"), "");
        assert_eq!(
            capsule_metric_label(UiLanguage::Zh, SystemMonitorCapsuleMetric::Off),
            "关闭"
        );
        assert_eq!(
            capsule_metric_label(UiLanguage::En, SystemMonitorCapsuleMetric::Network),
            "Network Speed"
        );
        assert_eq!(
            hotkey_label(UiLanguage::Zh, HotkeyKind::ScreenshotDelayed),
            "延时截图"
        );
        assert_eq!(
            hotkey_label(UiLanguage::Zh, HotkeyKind::ToggleDnd),
            "切换勿扰模式"
        );
        assert_eq!(
            hotkey_label(UiLanguage::En, HotkeyKind::ToggleDnd),
            "Toggle Do Not Disturb"
        );
        assert_eq!(overlay_subbar_label(UiLanguage::Zh, "dashed"), "虚线");
        assert_eq!(overlay_subbar_label(UiLanguage::En, "dashed"), "Dashed");
        assert_eq!(overlay_subbar_label(UiLanguage::Zh, "rounded"), "圆角");
        assert_eq!(overlay_subbar_label(UiLanguage::En, "rounded"), "Rounded");
        assert_eq!(overlay_subbar_label(UiLanguage::Zh, "mosaic_brush"), "画笔");
        assert_eq!(
            overlay_subbar_label(UiLanguage::En, "mosaic_brush"),
            "Brush"
        );
        assert_eq!(overlay_subbar_label(UiLanguage::En, "unknown"), "");
    }
}
