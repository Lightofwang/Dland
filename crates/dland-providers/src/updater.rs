//! In-app GitHub Releases update checker, streaming downloader, and Windows self-updater.
//!
//! Zero idle threads and zero idle CPU: background threads are spawned strictly on demand
//! for a single check or download and exit immediately on completion.

use std::path::PathBuf;

use dland_core::config::UiLanguage;
use dland_core::updater::{
    InstallKind, ReleaseAsset, ReleaseInfo, UpdateSnapshot, is_newer_version,
    parse_github_release_json, parse_sha256sums, select_release_assets,
};

/// Download target cached from a successful update check so "Update Now" can start immediately.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DownloadPlan {
    pub version: String,
    pub release_url: String,
    pub release_notes: String,
    pub binary_asset: ReleaseAsset,
    pub expected_sha256: Option<String>,
    pub install_kind: InstallKind,
}

/// Asynchronous events emitted by background update check/download workers to the UI thread.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum UpdateWorkerEvent {
    CheckUpToDate {
        manual: bool,
        checked_at_unix_secs: i64,
    },
    CheckAvailable {
        manual: bool,
        plan: DownloadPlan,
    },
    CheckFailed {
        manual: bool,
        message: String,
    },
    DownloadProgress {
        version: String,
        downloaded_bytes: u64,
        total_bytes: u64,
    },
    Verifying {
        version: String,
    },
    DownloadReady {
        version: String,
        staged_path: PathBuf,
        install_kind: InstallKind,
        checksum_verified: bool,
    },
    DownloadCancelled {
        version: String,
    },
    DownloadFailed {
        version: String,
        message: String,
    },
}

/// Evaluates a fetched GitHub Release JSON payload and optional `SHA256SUMS.txt` text against
/// `current_version` and `install_kind`.
pub fn evaluate_release_response(
    current_version: &str,
    install_kind: InstallKind,
    release_json: &str,
    checksums_text: Option<&str>,
    manual: bool,
    now_unix_secs: i64,
) -> UpdateWorkerEvent {
    let release: ReleaseInfo = match parse_github_release_json(release_json) {
        Ok(r) => r,
        Err(e) => {
            return UpdateWorkerEvent::CheckFailed {
                manual,
                message: e.to_string(),
            };
        }
    };

    if !is_newer_version(current_version, &release.version) {
        return UpdateWorkerEvent::CheckUpToDate {
            manual,
            checked_at_unix_secs: now_unix_secs,
        };
    }

    let selected = match select_release_assets(&release, install_kind) {
        Ok(s) => s,
        Err(e) => {
            return UpdateWorkerEvent::CheckFailed {
                manual,
                message: e.to_string(),
            };
        }
    };

    let expected_sha256 =
        checksums_text.and_then(|txt| parse_sha256sums(txt, &selected.binary.name));

    UpdateWorkerEvent::CheckAvailable {
        manual,
        plan: DownloadPlan {
            version: release.version,
            release_url: release.html_url,
            release_notes: release.notes_summary,
            binary_asset: selected.binary,
            expected_sha256,
            install_kind: selected.effective_install_kind,
        },
    }
}

/// Converts a [`DownloadPlan`] into the public [`UpdateSnapshot::Available`] view.
pub fn snapshot_from_plan(plan: &DownloadPlan) -> UpdateSnapshot {
    UpdateSnapshot::Available {
        version: plan.version.clone(),
        release_notes: plan.release_notes.clone(),
        release_url: plan.release_url.clone(),
        asset_name: plan.binary_asset.name.clone(),
        asset_size: plan.binary_asset.size,
        install_kind: plan.install_kind,
        has_checksum: plan.expected_sha256.is_some(),
    }
}

/// Formats a byte count cleanly (`1.4 MB`, `820 KB`).
pub fn format_bytes_compact(bytes: u64) -> String {
    if bytes >= 1024 * 1024 {
        format!("{:.1} MB", bytes as f64 / (1024.0 * 1024.0))
    } else if bytes >= 1024 {
        format!("{} KB", bytes / 1024)
    } else {
        format!("{bytes} B")
    }
}

/// Returns a concise bilingual Dynamic Island notice title for a newly available update.
pub fn format_update_notice_title(lang: UiLanguage, version: &str) -> String {
    let ver = dland_core::version::format_display_version(version);
    match lang {
        UiLanguage::Zh => format!("发现新版本 {ver} · 点击更新"),
        UiLanguage::En => format!("Update {ver} available · Click to update"),
    }
}

/// Returns a concise bilingual notice when a manual check confirms the app is up to date.
pub fn format_up_to_date_notice(lang: UiLanguage, current_version: &str) -> String {
    let ver = dland_core::version::format_display_version(current_version);
    match lang {
        UiLanguage::Zh => format!("已是最新版本 ({ver})"),
        UiLanguage::En => format!("DLAND is up to date ({ver})"),
    }
}

/// Returns a concise bilingual notice when an update check or download fails.
pub fn format_update_error_notice(lang: UiLanguage) -> &'static str {
    match lang {
        UiLanguage::Zh => "检查更新失败，请在设置中重试",
        UiLanguage::En => "Update check failed — retry in Settings",
    }
}

/// Returns `true` when progress UI should emit another notification (throttles noisy chunks).
pub fn should_emit_progress(
    last_emitted_bytes: u64,
    downloaded_bytes: u64,
    total_bytes: u64,
) -> bool {
    if downloaded_bytes == 0 || (total_bytes > 0 && downloaded_bytes >= total_bytes) {
        return true;
    }
    let delta = downloaded_bytes.saturating_sub(last_emitted_bytes);
    if total_bytes > 0 {
        let one_percent = (total_bytes / 100).max(32 * 1024);
        delta >= one_percent
    } else {
        delta >= 64 * 1024
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::os::windows::process::CommandExt;
    use std::path::{Path, PathBuf};
    use std::process::Command;
    use std::sync::Arc;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::mpsc::{self, Receiver, Sender};

    use dland_core::updater::{
        GITHUB_LATEST_RELEASE_API_URL, INNO_UNINSTALL_REG_SUBKEY, InstallKind,
        MAX_UPDATE_DOWNLOAD_BYTES, MAX_UPDATE_REDIRECTS, build_installer_update_script,
        build_portable_update_script, detect_install_kind, parse_github_release_json,
        select_release_assets, validate_download_url, validate_redirect_url,
        validate_release_api_url, validate_release_page_url, verify_downloaded_artifact,
    };
    use windows::Win32::Foundation::{HWND, LPARAM, WPARAM};
    use windows::Win32::System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_SZ, RegGetValueW};
    use windows::Win32::UI::Shell::ShellExecuteW;
    use windows::Win32::UI::WindowsAndMessaging::{PostMessageW, SW_SHOWNORMAL};
    use windows::core::{PCWSTR, w};

    use super::{DownloadPlan, UpdateWorkerEvent, evaluate_release_response, should_emit_progress};
    use crate::http::win32::{http_download_file_validated, http_get_text_with_headers};

    const GITHUB_API_HEADERS: &str =
        "Accept: application/vnd.github+json\r\nX-GitHub-Api-Version: 2022-11-28\r\n";
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    const DETACHED_PROCESS: u32 = 0x0000_0008;

    fn to_wide_null(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn read_inno_install_location() -> Option<PathBuf> {
        let subkey_w = to_wide_null(INNO_UNINSTALL_REG_SUBKEY);
        let value_w = to_wide_null("InstallLocation");
        let mut size_bytes: u32 = 0;
        let _ = unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                PCWSTR(subkey_w.as_ptr()),
                PCWSTR(value_w.as_ptr()),
                RRF_RT_REG_SZ,
                None,
                None,
                Some(&mut size_bytes),
            )
        };
        if !(2..=4096).contains(&size_bytes) {
            return None;
        }
        let mut buf = vec![0u16; (size_bytes as usize).div_ceil(2)];
        let mut actual = (buf.len() * 2) as u32;
        unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                PCWSTR(subkey_w.as_ptr()),
                PCWSTR(value_w.as_ptr()),
                RRF_RT_REG_SZ,
                None,
                Some(buf.as_mut_ptr().cast()),
                Some(&mut actual),
            )
        }
        .ok()
        .ok()?;
        let text = String::from_utf16_lossy(&buf)
            .trim_end_matches('\0')
            .trim()
            .to_string();
        (!text.is_empty()).then(|| PathBuf::from(text))
    }

    /// Detects whether the current running `DLAND.exe` is an Inno Setup installation or portable.
    pub fn detect_current_install_kind() -> InstallKind {
        let Ok(exe_path) = std::env::current_exe() else {
            return InstallKind::Portable;
        };
        let has_unins = exe_path
            .parent()
            .is_some_and(|dir| dir.join("unins000.exe").is_file());
        let reg_loc = read_inno_install_location();
        detect_install_kind(&exe_path, reg_loc.as_deref(), has_unins)
    }

    /// On-demand background update worker manager. Holds zero background threads when idle.
    pub struct UpdateService {
        hwnd: HWND,
        wm_update: u32,
        tx: Sender<UpdateWorkerEvent>,
        rx: Receiver<UpdateWorkerEvent>,
        cancel_flag: Arc<AtomicBool>,
    }

    impl UpdateService {
        pub fn new(hwnd: HWND, wm_update: u32) -> Self {
            let (tx, rx) = mpsc::channel();
            Self {
                hwnd,
                wm_update,
                tx,
                rx,
                cancel_flag: Arc::new(AtomicBool::new(false)),
            }
        }

        pub fn drain_events(&self) -> Vec<UpdateWorkerEvent> {
            let mut out = Vec::new();
            while let Ok(ev) = self.rx.try_recv() {
                out.push(ev);
            }
            out
        }

        pub fn cancel_download(&self) {
            self.cancel_flag.store(true, Ordering::Relaxed);
        }

        /// Spawns a short-lived background thread to check GitHub Releases for a newer version.
        pub fn start_check(&self, manual: bool) {
            let tx = self.tx.clone();
            let hwnd_raw = self.hwnd.0 as usize;
            let wm_update = self.wm_update;
            let current_version = dland_core::version::APP_VERSION.to_string();
            let install_kind = detect_current_install_kind();

            let _ = std::thread::Builder::new()
                .name("dland-update-check".into())
                .spawn(move || {
                    let now_secs = std::time::SystemTime::now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .map_or(0, |d| d.as_secs() as i64);

                    let event = if let Err(e) =
                        validate_release_api_url(GITHUB_LATEST_RELEASE_API_URL)
                    {
                        UpdateWorkerEvent::CheckFailed {
                            manual,
                            message: e.to_string(),
                        }
                    } else {
                        match http_get_text_with_headers(
                            GITHUB_LATEST_RELEASE_API_URL,
                            10_000,
                            Some(GITHUB_API_HEADERS),
                        ) {
                            Ok(release_json) => {
                                // Best-effort fetch of SHA256SUMS.txt if present in the release.
                                let checksums_text = parse_github_release_json(&release_json)
                                    .ok()
                                    .and_then(|rel| select_release_assets(&rel, install_kind).ok())
                                    .and_then(|sel| sel.checksums)
                                    .and_then(|sum_asset| {
                                        let tmp = std::env::temp_dir()
                                            .join(format!("dland-sums-{}.txt", std::process::id()));
                                        let dummy_cancel = AtomicBool::new(false);
                                        let ok = http_download_file_validated(
                                            &sum_asset.download_url,
                                            &tmp,
                                            10_000,
                                            256 * 1024,
                                            MAX_UPDATE_REDIRECTS,
                                            &dummy_cancel,
                                            |u| validate_redirect_url(u).map_err(|e| e.to_string()),
                                            |_, _| {},
                                        )
                                        .is_ok();
                                        let txt = if ok {
                                            std::fs::read_to_string(&tmp).ok()
                                        } else {
                                            None
                                        };
                                        let _ = std::fs::remove_file(&tmp);
                                        txt
                                    });

                                evaluate_release_response(
                                    &current_version,
                                    install_kind,
                                    &release_json,
                                    checksums_text.as_deref(),
                                    manual,
                                    now_secs,
                                )
                            }
                            Err(e) => UpdateWorkerEvent::CheckFailed { manual, message: e },
                        }
                    };

                    let _ = tx.send(event);
                    post_update_ready(HWND(hwnd_raw as *mut core::ffi::c_void), wm_update);
                });
        }

        /// Spawns a short-lived background thread to download and verify the update binary.
        pub fn start_download(&self, plan: DownloadPlan) {
            self.cancel_flag.store(false, Ordering::Relaxed);
            let cancel = Arc::clone(&self.cancel_flag);
            let tx = self.tx.clone();
            let hwnd_raw = self.hwnd.0 as usize;
            let wm_update = self.wm_update;

            let _ = std::thread::Builder::new()
                .name("dland-update-dl".into())
                .spawn(move || {
                    let target_hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
                    let version = plan.version.clone();

                    if let Err(e) = validate_download_url(&plan.binary_asset.download_url) {
                        let _ = tx.send(UpdateWorkerEvent::DownloadFailed {
                            version,
                            message: e.to_string(),
                        });
                        post_update_ready(target_hwnd, wm_update);
                        return;
                    }

                    let stage_dir = std::env::temp_dir().join("dland-update");
                    let safe_name: String = plan
                        .binary_asset
                        .name
                        .chars()
                        .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_'))
                        .collect();
                    let final_name = if safe_name.ends_with(".exe") {
                        safe_name
                    } else {
                        format!("DLAND-{version}-update.exe")
                    };
                    let part_path = stage_dir.join(format!("{final_name}.part"));
                    let staged_path = stage_dir.join(final_name);

                    let mut last_emitted = 0u64;
                    let expected_total = plan.binary_asset.size;

                    let dl_res = http_download_file_validated(
                        &plan.binary_asset.download_url,
                        &part_path,
                        25_000,
                        MAX_UPDATE_DOWNLOAD_BYTES,
                        MAX_UPDATE_REDIRECTS,
                        &cancel,
                        |u| validate_redirect_url(u).map_err(|e| e.to_string()),
                        |downloaded, total| {
                            let effective_total = if total > 0 { total } else { expected_total };
                            if should_emit_progress(last_emitted, downloaded, effective_total) {
                                last_emitted = downloaded;
                                let _ = tx.send(UpdateWorkerEvent::DownloadProgress {
                                    version: version.clone(),
                                    downloaded_bytes: downloaded,
                                    total_bytes: effective_total,
                                });
                                post_update_ready(target_hwnd, wm_update);
                            }
                        },
                    );

                    match dl_res {
                        Err(err) if err == "cancelled" => {
                            let _ = std::fs::remove_file(&part_path);
                            let _ = tx.send(UpdateWorkerEvent::DownloadCancelled { version });
                            post_update_ready(target_hwnd, wm_update);
                        }
                        Err(err) => {
                            let _ = std::fs::remove_file(&part_path);
                            let _ = tx.send(UpdateWorkerEvent::DownloadFailed {
                                version,
                                message: err,
                            });
                            post_update_ready(target_hwnd, wm_update);
                        }
                        Ok(_) => {
                            let _ = tx.send(UpdateWorkerEvent::Verifying {
                                version: version.clone(),
                            });
                            post_update_ready(target_hwnd, wm_update);

                            let expected_size =
                                (plan.binary_asset.size > 0).then_some(plan.binary_asset.size);
                            match verify_downloaded_artifact(
                                &part_path,
                                expected_size,
                                plan.expected_sha256.as_deref(),
                            ) {
                                Ok(verified) => {
                                    let _ = std::fs::remove_file(&staged_path);
                                    if let Err(e) = std::fs::rename(&part_path, &staged_path) {
                                        let _ = std::fs::remove_file(&part_path);
                                        let _ = tx.send(UpdateWorkerEvent::DownloadFailed {
                                            version,
                                            message: format!("stage rename failed: {e}"),
                                        });
                                    } else {
                                        let _ = tx.send(UpdateWorkerEvent::DownloadReady {
                                            version,
                                            staged_path,
                                            install_kind: plan.install_kind,
                                            checksum_verified: verified.checksum_verified,
                                        });
                                    }
                                    post_update_ready(target_hwnd, wm_update);
                                }
                                Err(e) => {
                                    let _ = std::fs::remove_file(&part_path);
                                    let _ = tx.send(UpdateWorkerEvent::DownloadFailed {
                                        version,
                                        message: e.to_string(),
                                    });
                                    post_update_ready(target_hwnd, wm_update);
                                }
                            }
                        }
                    }
                });
        }
    }

    fn post_update_ready(target_hwnd: HWND, wm_update: u32) {
        if !target_hwnd.is_invalid() {
            unsafe {
                let _ = PostMessageW(Some(target_hwnd), wm_update, WPARAM(0), LPARAM(0));
            }
        }
    }

    /// Spawns the detached update helper script for either Inno Setup or Portable self-update.
    /// The caller should cleanly exit the current DLAND process immediately after this returns `Ok`.
    pub fn launch_staged_update(
        staged_path: &Path,
        install_kind: InstallKind,
    ) -> Result<(), String> {
        if !staged_path.is_file() {
            return Err("staged update file not found".into());
        }
        let current_exe =
            std::env::current_exe().map_err(|e| format!("current_exe failed: {e}"))?;
        let pid = std::process::id();
        let script_text = match install_kind {
            InstallKind::Installer => build_installer_update_script(pid, &current_exe, staged_path)
                .map_err(|e| e.to_string())?,
            InstallKind::Portable => {
                let backup_exe = current_exe.with_extension("exe.old");
                build_portable_update_script(pid, &current_exe, staged_path, &backup_exe)
                    .map_err(|e| e.to_string())?
            }
        };

        let script_path = std::env::temp_dir().join(format!("dland-apply-update-{pid}.cmd"));
        std::fs::write(&script_path, script_text)
            .map_err(|e| format!("failed to write update script: {e}"))?;

        let comspec = std::env::var("COMSPEC").unwrap_or_else(|_| "cmd.exe".to_string());
        Command::new(comspec)
            .args(["/C", &script_path.to_string_lossy()])
            .creation_flags(CREATE_NO_WINDOW | DETACHED_PROCESS)
            .spawn()
            .map_err(|e| format!("failed to launch update helper: {e}"))?;

        Ok(())
    }

    /// Opens a validated official `Lightofwang/Dland` GitHub Releases URL in the default browser.
    pub fn open_release_page(url: &str) -> Result<(), String> {
        validate_release_page_url(url).map_err(|e| e.to_string())?;
        let url_w = to_wide_null(url);
        let hinst = unsafe {
            ShellExecuteW(
                None,
                w!("open"),
                PCWSTR(url_w.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
        if (hinst.0 as isize) > 32 {
            Ok(())
        } else {
            Err("ShellExecuteW failed".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SAMPLE_RELEASE_JSON: &str = r#"{
        "tag_name": "v0.4.0",
        "name": "DLAND v0.4.0",
        "draft": false,
        "prerelease": false,
        "html_url": "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0",
        "body": "- Added auto update",
        "assets": [
            {
                "name": "DLAND-0.4.0-win-x64.exe",
                "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64.exe",
                "size": 1572864
            },
            {
                "name": "DLAND-0.4.0-win-x64-setup.exe",
                "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64-setup.exe",
                "size": 2097152
            },
            {
                "name": "SHA256SUMS.txt",
                "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/SHA256SUMS.txt",
                "size": 256
            }
        ]
    }"#;

    #[test]
    fn evaluate_release_response_handles_available_up_to_date_and_errors() {
        let sums = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  DLAND-0.4.0-win-x64.exe\n";
        let ev = evaluate_release_response(
            "0.3.0",
            InstallKind::Portable,
            SAMPLE_RELEASE_JSON,
            Some(sums),
            false,
            1_700_000_000,
        );
        match ev {
            UpdateWorkerEvent::CheckAvailable { manual, plan } => {
                assert!(!manual);
                assert_eq!(plan.version, "0.4.0");
                assert_eq!(plan.binary_asset.name, "DLAND-0.4.0-win-x64.exe");
                assert!(plan.expected_sha256.is_some());
                let snap = snapshot_from_plan(&plan);
                assert!(matches!(
                    snap,
                    UpdateSnapshot::Available {
                        has_checksum: true,
                        ..
                    }
                ));
            }
            other => panic!("expected CheckAvailable, got {other:?}"),
        }

        let up_to_date = evaluate_release_response(
            "0.4.0",
            InstallKind::Portable,
            SAMPLE_RELEASE_JSON,
            None,
            true,
            1_700_000_000,
        );
        assert_eq!(
            up_to_date,
            UpdateWorkerEvent::CheckUpToDate {
                manual: true,
                checked_at_unix_secs: 1_700_000_000
            }
        );

        let bad_json = evaluate_release_response(
            "0.3.0",
            InstallKind::Installer,
            "{not valid json",
            None,
            true,
            0,
        );
        assert!(matches!(
            bad_json,
            UpdateWorkerEvent::CheckFailed { manual: true, .. }
        ));
    }

    #[test]
    fn formatting_and_progress_throttling_helpers() {
        assert_eq!(format_bytes_compact(512), "512 B");
        assert_eq!(format_bytes_compact(4096), "4 KB");
        assert_eq!(format_bytes_compact(2 * 1024 * 1024), "2.0 MB");

        assert!(format_update_notice_title(UiLanguage::Zh, "0.4.0").contains("v0.4.0"));
        assert!(format_update_notice_title(UiLanguage::En, "0.4.0").contains("v0.4.0"));
        assert!(format_up_to_date_notice(UiLanguage::Zh, "0.3.0").contains("v0.3.0"));
        assert!(format_up_to_date_notice(UiLanguage::En, "0.3.0").contains("v0.3.0"));
        assert!(!format_update_error_notice(UiLanguage::Zh).is_empty());
        assert!(!format_update_error_notice(UiLanguage::En).is_empty());

        assert!(should_emit_progress(0, 0, 1_000_000));
        assert!(!should_emit_progress(0, 8_192, 1_000_000));
        assert!(should_emit_progress(0, 64 * 1024, 1_000_000));
        assert!(should_emit_progress(990_000, 1_000_000, 1_000_000));
        assert!(!should_emit_progress(0, 16_384, 0));
        assert!(should_emit_progress(0, 65_536, 0));
    }
}
